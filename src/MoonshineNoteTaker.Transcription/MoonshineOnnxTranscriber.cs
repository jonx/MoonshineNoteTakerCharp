using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using MoonshineNoteTaker.Core.Audio;
using MoonshineNoteTaker.Core.Services;
using MoonshineNoteTaker.Core.Models;
using System.Threading.Channels;

namespace MoonshineNoteTaker.Transcription;

/// <summary>
/// DEPRECATED — Failed experiment. Kept as reference only.
///
/// This was an attempt to run the Moonshine streaming pipeline directly in C# using
/// ONNX Runtime, manually managing the frontend state buffers, encoder, adapter,
/// cross-attention KV cache, and autoregressive decoder. While the pipeline runs,
/// it produces repetitive/degenerate output because the native C library manages
/// internal streaming state (VAD, buffering, line segmentation, speaker diarization)
/// that cannot be replicated by driving the ONNX models directly.
///
/// The working implementation is <see cref="Native.NativeMoonshineTranscriber"/>,
/// which delegates all inference and state management to the native moonshine.dll.
///
/// Pipeline (streaming):
///   audio_chunk → frontend (stateful) → encoder → adapter → cross_kv → decoder_kv (autoregressive) → tokens → text
///
/// Audio input: 16kHz mono float32.
/// </summary>
[Obsolete("Use NativeMoonshineTranscriber instead. This pure-ONNX approach produces degenerate output.")]
public sealed class MoonshineOnnxTranscriber : ITranscriber
{
    private const int ModelSampleRate = 16000;
    private const int Depth = 14;
    private const int NHeads = 10;
    private const int HeadDim = 64;

    private InferenceSession? _frontend;
    private InferenceSession? _encoder;
    private InferenceSession? _decoderKv;
    private InferenceSession? _crossKv;
    private InferenceSession? _adapter;
    private BpeTokenizer? _tokenizer;
    private StreamingConfig? _config;

    // Frontend streaming state buffers
    private DenseTensor<float>? _sampleBuffer;
    private DenseTensor<long>? _sampleLen;
    private DenseTensor<float>? _conv1Buffer;
    private DenseTensor<float>? _conv2Buffer;
    private DenseTensor<long>? _frameCount;

    // Encoder position tracking for adapter
    private long _posOffset;

    // Cross-attention KV cache (accumulated across audio chunks)
    private DenseTensor<float>? _kCross;
    private DenseTensor<float>? _vCross;

    // Self-attention KV cache (accumulated across decoder steps)
    private DenseTensor<float>? _kSelf;
    private DenseTensor<float>? _vSelf;

    private readonly Channel<AudioQueueEntry> _audioQueue = Channel.CreateUnbounded<AudioQueueEntry>();
    private CancellationTokenSource? _processingCts;
    private Task? _processingTask;

    private readonly List<float> _micBuffer = [];
    private readonly List<float> _systemBuffer = [];
    private readonly List<float> _importedBuffer = [];

    private ulong _nextLineId;
    private ulong _currentLineId;
    private readonly List<int> _currentTokens = [];
    private bool _hasActiveLine;

    public event Action<TranscriptEvent>? OnTranscriptEvent;

    public async Task InitializeAsync(string modelPath)
    {
        var sessionOptions = new SessionOptions();
        sessionOptions.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;

        _frontend = new InferenceSession(Path.Combine(modelPath, "frontend.ort"), sessionOptions);
        _encoder = new InferenceSession(Path.Combine(modelPath, "encoder.ort"), sessionOptions);
        _decoderKv = new InferenceSession(Path.Combine(modelPath, "decoder_kv.ort"), sessionOptions);
        _crossKv = new InferenceSession(Path.Combine(modelPath, "cross_kv.ort"), sessionOptions);
        _adapter = new InferenceSession(Path.Combine(modelPath, "adapter.ort"), sessionOptions);

        _tokenizer = BpeTokenizer.Load(Path.Combine(modelPath, "tokenizer.bin"));

        var configPath = Path.Combine(modelPath, "streaming_config.json");
        if (File.Exists(configPath))
        {
            var json = await File.ReadAllTextAsync(configPath);
            _config = JsonSerializer.Deserialize<StreamingConfig>(json);
        }

        ResetStreamingState();

        _processingCts = new CancellationTokenSource();
        _processingTask = Task.Run(() => ProcessAudioQueueAsync(_processingCts.Token));
    }

    private void ResetStreamingState()
    {
        _sampleBuffer = new DenseTensor<float>(new float[79], new int[] { 1, 79 });
        _sampleLen = new DenseTensor<long>(new long[] { 0 }, new int[] { 1 });
        _conv1Buffer = new DenseTensor<float>(new float[768 * 4], new int[] { 1, 768, 4 });
        _conv2Buffer = new DenseTensor<float>(new float[1536 * 4], new int[] { 1, 1536, 4 });
        _frameCount = new DenseTensor<long>(new long[] { 0 }, new int[] { 1 });
        _posOffset = 0;

        _kCross = null;
        _vCross = null;
        _kSelf = CreateEmptyKvCache();
        _vSelf = CreateEmptyKvCache();

        _currentTokens.Clear();
        _hasActiveLine = false;
    }

    private static DenseTensor<float> CreateEmptyKvCache()
    {
        return new DenseTensor<float>(Array.Empty<float>(), new int[] { Depth, 1, NHeads, 0, HeadDim });
    }

    public async Task AddAudioAsync(ReadOnlyMemory<float> samples, AudioCaptureType sourceType, int sampleRate = 48000)
    {
        await _audioQueue.Writer.WriteAsync(new AudioQueueEntry
        {
            Samples = samples,
            SourceType = sourceType,
            SampleRate = sampleRate,
            IsImported = false
        });
    }

    public async Task AddImportedAudioAsync(ReadOnlyMemory<float> samples, int sampleRate = 16000)
    {
        await _audioQueue.Writer.WriteAsync(new AudioQueueEntry
        {
            Samples = samples,
            SourceType = AudioCaptureType.Microphone,
            SampleRate = sampleRate,
            IsImported = true
        });
    }

    public async Task StopAsync()
    {
        // Signal no more audio, then let the processing loop drain naturally
        _audioQueue.Writer.Complete();

        if (_processingTask is not null)
        {
            try { await _processingTask; }
            catch (OperationCanceledException) { }
            _processingTask = null;
        }

        if (_processingCts is not null)
        {
            _processingCts.Dispose();
            _processingCts = null;
        }

        FlushRemainingBuffers();
        FinalizeCurrentLine();
    }

    private void FlushRemainingBuffers()
    {
        ProcessBuffer(_micBuffer, AudioSource.Microphone, flush: true);
        ProcessBuffer(_systemBuffer, AudioSource.SystemAudio, flush: true);
        ProcessBuffer(_importedBuffer, AudioSource.Microphone, flush: true);
    }

    private void ProcessBuffer(List<float> buffer, AudioSource source, bool flush = false)
    {
        int chunkSize = ModelSampleRate / 2;
        while (buffer.Count >= chunkSize || (flush && buffer.Count > 0))
        {
            int take = Math.Min(buffer.Count, chunkSize);
            var chunk = buffer.GetRange(0, take).ToArray();
            buffer.RemoveRange(0, take);
            RunStreamingInference(chunk, source);
        }
    }

    private async Task ProcessAudioQueueAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var entry in _audioQueue.Reader.ReadAllAsync(ct))
            {
                var buffer = entry.IsImported ? _importedBuffer
                    : entry.SourceType == AudioCaptureType.Microphone ? _micBuffer
                    : _systemBuffer;

                var samples = entry.Samples.ToArray();
                int sourceRate = entry.SampleRate;
                if (sourceRate != ModelSampleRate)
                    samples = AudioResampler.Resample(samples, sourceRate, ModelSampleRate);

                buffer.AddRange(samples);

                var source = entry.SourceType == AudioCaptureType.Microphone
                    ? AudioSource.Microphone
                    : AudioSource.SystemAudio;

                int chunkSize = entry.IsImported ? ModelSampleRate * 5 : ModelSampleRate / 2;
                while (buffer.Count >= chunkSize)
                {
                    var chunk = buffer.GetRange(0, chunkSize).ToArray();
                    buffer.RemoveRange(0, chunkSize);
                    RunStreamingInference(chunk, source);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void RunStreamingInference(float[] audioChunk, AudioSource source)
    {
        if (_frontend is null || _encoder is null || _decoderKv is null ||
            _crossKv is null || _adapter is null || _tokenizer is null)
            return;

        try
        {
            // === Step 1: Frontend (stateful) ===
            var audioTensor = new DenseTensor<float>(audioChunk, new int[] { 1, audioChunk.Length });
            var frontendInputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("audio_chunk", audioTensor),
                NamedOnnxValue.CreateFromTensor("sample_buffer", _sampleBuffer!),
                NamedOnnxValue.CreateFromTensor("sample_len", _sampleLen!),
                NamedOnnxValue.CreateFromTensor("conv1_buffer", _conv1Buffer!),
                NamedOnnxValue.CreateFromTensor("conv2_buffer", _conv2Buffer!),
                NamedOnnxValue.CreateFromTensor("frame_count", _frameCount!)
            };

            using var frontendResults = _frontend.Run(frontendInputs);
            var frList = frontendResults.ToList();

            var features = ExtractTensorFloat(frList[0]);
            _sampleBuffer = ExtractTensorFloat(frList[1]);
            _sampleLen = ExtractTensorLong(frList[2]);
            _conv1Buffer = ExtractTensorFloat(frList[3]);
            _conv2Buffer = ExtractTensorFloat(frList[4]);
            _frameCount = ExtractTensorLong(frList[5]);

            if (features.Dimensions[1] == 0)
                return;

            // === Step 2: Encoder ===
            var encoderInputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("features", features)
            };

            using var encoderResults = _encoder.Run(encoderInputs);
            var encoded = ExtractTensorFloat(encoderResults.First());

            // === Step 3: Adapter ===
            var posOffsetTensor = new DenseTensor<long>(new long[] { _posOffset }, new int[] { 1 });
            var adapterInputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("encoded", encoded),
                NamedOnnxValue.CreateFromTensor("pos_offset", posOffsetTensor)
            };

            using var adapterResults = _adapter.Run(adapterInputs);
            var memory = ExtractTensorFloat(adapterResults.First());

            _posOffset += memory.Dimensions[1];

            // === Step 4: Cross KV ===
            var crossKvInputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("memory", memory)
            };

            using var crossKvResults = _crossKv.Run(crossKvInputs);
            var crossKvList = crossKvResults.ToList();
            var newKCross = ExtractTensorFloat(crossKvList[0]);
            var newVCross = ExtractTensorFloat(crossKvList[1]);

            _kCross = _kCross is null || _kCross.Dimensions[3] == 0
                ? newKCross
                : ConcatKvCache(_kCross, newKCross);
            _vCross = _vCross is null || _vCross.Dimensions[3] == 0
                ? newVCross
                : ConcatKvCache(_vCross, newVCross);

            // === Step 5: Decoder ===
            RunDecoder(source);
        }
        catch (Exception ex)
        {
            OnTranscriptEvent?.Invoke(new TranscriptEvent
            {
                Type = TranscriptEventType.Error,
                ErrorMessage = ex.ToString()
            });
        }
    }

    /// <summary>
    /// Runs the decoder against the accumulated cross-KV cache.
    /// In streaming mode, EOS means "end of this sentence" — we finalize the line,
    /// then immediately try decoding again (there may be more sentences in the audio).
    /// Two consecutive EOS tokens (or EOS as first token) means nothing more to decode.
    /// </summary>
    private void RunDecoder(AudioSource source)
    {
        if (_decoderKv is null || _tokenizer is null || _kCross is null || _vCross is null)
            return;

        int maxTokens = _config?.MaxTokens ?? 256;
        int eosToken = _tokenizer.EosTokenId;
        int sotToken = _tokenizer.SotTokenId;
        int consecutiveEos = 0;
        int totalSteps = 0;

        while (consecutiveEos < 2 && totalSteps < maxTokens)
        {
            // Start a new line if needed
            if (!_hasActiveLine)
            {
                _currentLineId = AllocateLineId();
                _currentTokens.Clear();
                _hasActiveLine = true;
                _kSelf = CreateEmptyKvCache();
                _vSelf = CreateEmptyKvCache();
            }

            var tokenInput = new DenseTensor<long>(new long[] { sotToken }, new int[] { 1, 1 });
            bool producedTokens = false;

            for (int step = 0; step < maxTokens && totalSteps < maxTokens; step++, totalSteps++)
            {
                var decoderInputs = new List<NamedOnnxValue>
                {
                    NamedOnnxValue.CreateFromTensor("token", tokenInput),
                    NamedOnnxValue.CreateFromTensor("k_self", _kSelf!),
                    NamedOnnxValue.CreateFromTensor("v_self", _vSelf!),
                    NamedOnnxValue.CreateFromTensor("out_k_cross", _kCross),
                    NamedOnnxValue.CreateFromTensor("out_v_cross", _vCross)
                };

                using var decoderResults = _decoderKv.Run(decoderInputs);
                var decList = decoderResults.ToList();

                var logits = ExtractTensorFloat(decList[0]);
                _kSelf = ExtractTensorFloat(decList[1]);
                _vSelf = ExtractTensorFloat(decList[2]);

                int vocabSize = _config?.VocabSize ?? 32768;
                int lastPos = logits.Dimensions[1] - 1;
                int nextToken = ArgMaxAtPosition(logits, lastPos, vocabSize);

                if (nextToken == eosToken)
                {
                    if (producedTokens)
                    {
                        FinalizeCurrentLine();
                        consecutiveEos = 0; // Reset: we got a real sentence
                    }
                    else
                    {
                        // EOS without any tokens = nothing to decode
                        consecutiveEos++;
                        _hasActiveLine = false;
                    }
                    break;
                }

                consecutiveEos = 0;

                if (nextToken != sotToken)
                {
                    if (!producedTokens)
                    {
                        producedTokens = true;
                        OnTranscriptEvent?.Invoke(new TranscriptEvent
                        {
                            Type = TranscriptEventType.LineStarted,
                            LineId = _currentLineId,
                            Text = "",
                            Source = source
                        });
                    }

                    _currentTokens.Add(nextToken);
                    var text = _tokenizer.Decode(_currentTokens);

                    OnTranscriptEvent?.Invoke(new TranscriptEvent
                    {
                        Type = TranscriptEventType.LineTextChanged,
                        LineId = _currentLineId,
                        Text = text,
                        Source = source
                    });
                }

                tokenInput = new DenseTensor<long>(new long[] { nextToken }, new int[] { 1, 1 });
            }
        }
    }

    private void FinalizeCurrentLine()
    {
        if (!_hasActiveLine || _currentTokens.Count == 0)
            return;

        var text = _tokenizer!.Decode(_currentTokens);
        OnTranscriptEvent?.Invoke(new TranscriptEvent
        {
            Type = TranscriptEventType.LineCompleted,
            LineId = _currentLineId,
            Text = text
        });

        _hasActiveLine = false;
        _currentTokens.Clear();
    }

    /// <summary>
    /// Concatenates two KV cache tensors along dimension 3 (sequence length).
    /// Shape: [depth, batch, heads, seq_len, head_dim]
    /// </summary>
    private static DenseTensor<float> ConcatKvCache(DenseTensor<float> existing, DenseTensor<float> newCache)
    {
        int depth = existing.Dimensions[0];
        int batch = existing.Dimensions[1];
        int heads = existing.Dimensions[2];
        int existingSeq = existing.Dimensions[3];
        int newSeq = newCache.Dimensions[3];
        int headDim = existing.Dimensions[4];
        int totalSeq = existingSeq + newSeq;

        var result = new DenseTensor<float>(
            new float[depth * batch * heads * totalSeq * headDim],
            new int[] { depth, batch, heads, totalSeq, headDim });

        for (int d = 0; d < depth; d++)
        for (int b = 0; b < batch; b++)
        for (int h = 0; h < heads; h++)
        {
            for (int s = 0; s < existingSeq; s++)
            for (int hd = 0; hd < headDim; hd++)
                result[d, b, h, s, hd] = existing[d, b, h, s, hd];

            for (int s = 0; s < newSeq; s++)
            for (int hd = 0; hd < headDim; hd++)
                result[d, b, h, existingSeq + s, hd] = newCache[d, b, h, s, hd];
        }

        return result;
    }

    private static int ArgMaxAtPosition(DenseTensor<float> logits, int position, int vocabSize)
    {
        int maxIdx = 0;
        float maxVal = float.MinValue;
        for (int i = 0; i < vocabSize; i++)
        {
            float val = logits[0, position, i];
            if (val > maxVal)
            {
                maxVal = val;
                maxIdx = i;
            }
        }
        return maxIdx;
    }

    /// <summary>
    /// Extracts a float tensor from a DisposableNamedOnnxValue, copying the data
    /// so it survives after the result collection is disposed.
    /// </summary>
    private static DenseTensor<float> ExtractTensorFloat(DisposableNamedOnnxValue value)
    {
        var tensor = value.AsTensor<float>();
        var dims = new int[tensor.Dimensions.Length];
        for (int i = 0; i < dims.Length; i++)
            dims[i] = tensor.Dimensions[i];
        var data = new float[tensor.Length];
        int idx = 0;
        foreach (var v in tensor)
            data[idx++] = v;
        return new DenseTensor<float>(data, dims);
    }

    private static DenseTensor<long> ExtractTensorLong(DisposableNamedOnnxValue value)
    {
        var tensor = value.AsTensor<long>();
        var dims = new int[tensor.Dimensions.Length];
        for (int i = 0; i < dims.Length; i++)
            dims[i] = tensor.Dimensions[i];
        var data = new long[tensor.Length];
        int idx = 0;
        foreach (var v in tensor)
            data[idx++] = v;
        return new DenseTensor<long>(data, dims);
    }

    private ulong AllocateLineId() => Interlocked.Increment(ref _nextLineId);

    public void Dispose()
    {
        _processingCts?.Cancel();
        _processingCts?.Dispose();
        _frontend?.Dispose();
        _encoder?.Dispose();
        _decoderKv?.Dispose();
        _crossKv?.Dispose();
        _adapter?.Dispose();
    }

    private sealed class AudioQueueEntry
    {
        public required ReadOnlyMemory<float> Samples { get; init; }
        public AudioCaptureType SourceType { get; init; }
        public int SampleRate { get; init; } = 48000;
        public bool IsImported { get; init; }
    }
}

/// <summary>
/// Only used by the deprecated <see cref="MoonshineOnnxTranscriber"/>. Kept as reference.
/// </summary>
public sealed class StreamingConfig
{
    [JsonPropertyName("encoder_dim")]
    public int EncoderDim { get; set; } = 768;

    [JsonPropertyName("decoder_dim")]
    public int DecoderDim { get; set; } = 640;

    [JsonPropertyName("depth")]
    public int Depth { get; set; } = 14;

    [JsonPropertyName("nheads")]
    public int NHeads { get; set; } = 10;

    [JsonPropertyName("head_dim")]
    public int HeadDim { get; set; } = 64;

    [JsonPropertyName("vocab_size")]
    public int VocabSize { get; set; } = 32768;

    [JsonPropertyName("bos_id")]
    public int BosId { get; set; } = 1;

    [JsonPropertyName("eos_id")]
    public int EosId { get; set; } = 2;

    [JsonPropertyName("frame_len")]
    public int FrameLen { get; set; } = 80;

    [JsonPropertyName("total_lookahead")]
    public int TotalLookahead { get; set; } = 16;

    public int MaxTokens { get; set; } = 256;
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using MoonshineNoteTaker.Core.Audio;
using MoonshineNoteTaker.Core.Models;
using MoonshineNoteTaker.Core.Services;
using static MoonshineNoteTaker.Transcription.Native.MoonshineNativeApi;

namespace MoonshineNoteTaker.Transcription.Native;

/// <summary>
/// ITranscriber implementation backed by the native Moonshine C library (moonshine.dll).
/// This delegates all inference, streaming state, and tokenization to the native engine.
/// </summary>
public sealed class NativeMoonshineTranscriber : ITranscriber
{
    // The native moonshine library is NOT thread-safe for concurrent calls,
    // even with different transcriber/stream handles. Serialize all native access.
    private static readonly object s_nativeLock = new();

    private int _transcriberHandle = -1;
    private int _streamHandle = -1;

    private readonly Channel<AudioQueueEntry> _audioQueue = Channel.CreateUnbounded<AudioQueueEntry>();
    private CancellationTokenSource? _processingCts;
    private Task? _processingTask;

    private double _streamTime;
    private double _lastUpdateTime;
    private const double UpdateIntervalSeconds = 0.5;
    private const int ModelSampleRate = 16000;

    // Track line states for event emission
    private readonly Dictionary<ulong, TrackedLine> _trackedLines = new();

    /// <summary>Called with (level, message) for debug logging.</summary>
    public event Action<string, string>? OnLog;

    public event Action<TranscriptEvent>? OnTranscriptEvent;

    public Task InitializeAsync(string modelPath)
    {
        MoonshineLibraryResolver.Register();

        // Determine model arch from the directory name
        var dirName = Path.GetFileName(modelPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var arch = dirName switch
        {
            "tiny-streaming-en" => ModelArch.TinyStreaming,
            "small-streaming-en" => ModelArch.SmallStreaming,
            "medium-streaming-en" => ModelArch.MediumStreaming,
            "tiny" or "tiny-en" => ModelArch.Tiny,
            "base" or "base-en" => ModelArch.Base,
            _ => ModelArch.MediumStreaming
        };

        lock (s_nativeLock)
        {
            _transcriberHandle = LoadTranscriberFromFiles(
                modelPath, (uint)arch, IntPtr.Zero, 0, MOONSHINE_HEADER_VERSION);

            if (_transcriberHandle < 0)
                throw new MoonshineNativeException(_transcriberHandle, GetErrorString(_transcriberHandle));

            _streamHandle = CreateStream(_transcriberHandle, 0);
            CheckError(_streamHandle);

            var startResult = StartStream(_transcriberHandle, _streamHandle);
            CheckError(startResult);
        }

        _processingCts = new CancellationTokenSource();
        _processingTask = Task.Run(() => ProcessAudioQueueAsync(_processingCts.Token));

        return Task.CompletedTask;
    }

    public async Task AddAudioAsync(ReadOnlyMemory<float> samples, AudioCaptureType sourceType, int sampleRate = 48000)
    {
        await _audioQueue.Writer.WriteAsync(new AudioQueueEntry
        {
            Samples = samples,
            SourceType = sourceType,
            SampleRate = sampleRate,
        });
    }

    public async Task AddImportedAudioAsync(ReadOnlyMemory<float> samples, int sampleRate = 16000)
    {
        await _audioQueue.Writer.WriteAsync(new AudioQueueEntry
        {
            Samples = samples,
            SourceType = AudioCaptureType.Microphone,
            SampleRate = sampleRate,
        });
    }

    public async Task StopAsync()
    {
        // Cancel processing immediately — don't drain the queue (user wants to stop now)
        _processingCts?.Cancel();
        _audioQueue.Writer.TryComplete();

        if (_processingTask is not null)
        {
            try { await _processingTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { }
            _processingTask = null;
        }

        _processingCts?.Dispose();
        _processingCts = null;

        if (_transcriberHandle >= 0 && _streamHandle >= 0)
        {
            lock (s_nativeLock)
            {
                StopStream(_transcriberHandle, _streamHandle);
            }
            // Final update to get remaining transcript
            UpdateTranscription(AudioSource.Microphone);
        }
    }

    private async Task ProcessAudioQueueAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var entry in _audioQueue.Reader.ReadAllAsync(ct))
            {
                var samples = entry.Samples.ToArray();
                int sampleRate = entry.SampleRate;

                // Resample if needed
                if (sampleRate != ModelSampleRate)
                    samples = AudioResampler.Resample(samples, sampleRate, ModelSampleRate);

                // Feed audio to native library
                FeedAudio(samples, ModelSampleRate);

                var source = entry.SourceType == AudioCaptureType.Microphone
                    ? AudioSource.Microphone
                    : AudioSource.SystemAudio;

                _streamTime += samples.Length / (double)ModelSampleRate;

                // Periodically request transcription updates
                if (_streamTime - _lastUpdateTime >= UpdateIntervalSeconds)
                {
                    var sw = Stopwatch.StartNew();
                    UpdateTranscription(source);
                    sw.Stop();
                    var queueDepth = _audioQueue.Reader.Count;
                    if (sw.ElapsedMilliseconds > 100 || queueDepth > 5)
                        OnLog?.Invoke("warn", $"TranscribeStream took {sw.ElapsedMilliseconds}ms, queue depth={queueDepth}, stream time={_streamTime:F1}s");
                    _lastUpdateTime = _streamTime;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void FeedAudio(float[] samples, int sampleRate)
    {
        var handle = GCHandle.Alloc(samples, GCHandleType.Pinned);
        try
        {
            lock (s_nativeLock)
            {
                var result = AddAudioToStream(
                    _transcriberHandle,
                    _streamHandle,
                    handle.AddrOfPinnedObject(),
                    (ulong)samples.Length,
                    sampleRate,
                    0);
                CheckError(result);
            }
        }
        finally
        {
            handle.Free();
        }
    }

    private void UpdateTranscription(AudioSource source)
    {
        TranscriptLineC[] lines;
        lock (s_nativeLock)
        {
            var result = TranscribeStream(
                _transcriberHandle,
                _streamHandle,
                0,
                out var transcriptPtr);
            CheckError(result);
            lines = ParseTranscript(transcriptPtr);
        }
        EmitEvents(lines, source);
    }

    private void EmitEvents(TranscriptLineC[] lines, AudioSource source)
    {
        foreach (var line in lines)
        {
            var text = GetLineText(line);
            var lineId = line.Id;
            bool isNew = line.IsNew != 0;
            bool isComplete = line.IsComplete != 0;
            bool hasTextChanged = line.HasTextChanged != 0;
            bool isUpdated = line.IsUpdated != 0;
            bool hasSpeaker = line.HasSpeakerId != 0;
            uint speakerIdx = line.SpeakerIndex;

            if (!isUpdated && !isNew)
                continue;

            if (isNew)
            {
                _trackedLines[lineId] = new TrackedLine { Text = text };
                OnTranscriptEvent?.Invoke(new TranscriptEvent
                {
                    Type = TranscriptEventType.LineStarted,
                    LineId = lineId,
                    Text = text,
                    Source = source,
                    HasSpeakerId = hasSpeaker,
                    SpeakerIndex = speakerIdx,
                });
            }

            if (hasTextChanged && !isNew)
            {
                if (_trackedLines.TryGetValue(lineId, out var tracked))
                    tracked.Text = text;

                OnTranscriptEvent?.Invoke(new TranscriptEvent
                {
                    Type = TranscriptEventType.LineTextChanged,
                    LineId = lineId,
                    Text = text,
                    Source = source,
                    HasSpeakerId = hasSpeaker,
                    SpeakerIndex = speakerIdx,
                });
            }

            if (isComplete && isUpdated)
            {
                OnTranscriptEvent?.Invoke(new TranscriptEvent
                {
                    Type = TranscriptEventType.LineCompleted,
                    LineId = lineId,
                    Text = text,
                    Source = source,
                    HasSpeakerId = hasSpeaker,
                    SpeakerIndex = speakerIdx,
                });
            }
        }
    }

    public void Dispose()
    {
        _processingCts?.Cancel();
        _processingCts?.Dispose();

        lock (s_nativeLock)
        {
            if (_transcriberHandle >= 0 && _streamHandle >= 0)
            {
                FreeStream(_transcriberHandle, _streamHandle);
                _streamHandle = -1;
            }

            if (_transcriberHandle >= 0)
            {
                FreeTranscriber(_transcriberHandle);
                _transcriberHandle = -1;
            }
        }
    }

    private sealed class AudioQueueEntry
    {
        public required ReadOnlyMemory<float> Samples { get; init; }
        public AudioCaptureType SourceType { get; init; }
        public int SampleRate { get; init; } = 48000;
    }

    private sealed class TrackedLine
    {
        public string Text { get; set; } = "";
    }
}

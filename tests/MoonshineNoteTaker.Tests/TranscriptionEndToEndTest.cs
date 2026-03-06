using MoonshineNoteTaker.Core.Audio;
using MoonshineNoteTaker.Core.Services;
using MoonshineNoteTaker.Transcription;
using MoonshineNoteTaker.Transcription.Native;
using Xunit;
using Xunit.Abstractions;

namespace MoonshineNoteTaker.Tests;

public class TranscriptionEndToEndTest
{
    private readonly ITestOutputHelper _output;

    public TranscriptionEndToEndTest(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task TokenizerLoadsCorrectly()
    {
        var modelPath = GetModelPath();
        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"SKIP: Model not found at {modelPath}");
            return;
        }

        var tokenizer = BpeTokenizer.Load(Path.Combine(modelPath, "tokenizer.bin"));

        Assert.Equal(32768, tokenizer.VocabSize);
        Assert.Equal(1, tokenizer.SotTokenId);
        Assert.Equal(2, tokenizer.EosTokenId);
        Assert.Equal("<unk>", tokenizer.GetToken(0));
        Assert.Equal("<s>", tokenizer.GetToken(1));
        Assert.Equal("</s>", tokenizer.GetToken(2));

        // Token 35 should be space (ASCII 0x20 = 32, but offset by special tokens: index 35)
        Assert.Equal(" ", tokenizer.GetToken(35));

        _output.WriteLine($"Tokenizer loaded: {tokenizer.VocabSize} tokens, SOT={tokenizer.SotTokenId}, EOS={tokenizer.EosTokenId}");
    }

    /// <summary>
    /// Tests the deprecated pure-ONNX transcriber. This approach produces degenerate/repetitive
    /// output because the native library manages internal streaming state that can't be replicated
    /// by driving ONNX models directly. Kept as reference for the ONNX pipeline structure.
    /// The working transcriber is tested in <see cref="TranscribeWavFileNative"/>.
    /// </summary>
    [Fact]
    public async Task TranscribeWavFile()
    {
        var modelPath = GetModelPath();
        var wavPath = GetTestWavPath();

        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"SKIP: Model not found at {modelPath}");
            return;
        }
        if (!File.Exists(wavPath))
        {
            _output.WriteLine($"SKIP: Test WAV not found at {wavPath}");
            return;
        }

#pragma warning disable CS0618 // Type or member is obsolete
        var transcriber = new MoonshineOnnxTranscriber();
#pragma warning restore CS0618

        var events = new List<TranscriptEvent>();
        transcriber.OnTranscriptEvent += evt =>
        {
            events.Add(evt);
            _output.WriteLine($"[{evt.Type}] Line {evt.LineId}: {evt.Text}");
            if (evt.ErrorMessage is not null)
                _output.WriteLine($"  ERROR: {evt.ErrorMessage}");
        };

        _output.WriteLine("Initializing transcriber...");
        await transcriber.InitializeAsync(modelPath);

        // Read WAV at 16kHz (the test file is already 16kHz 16-bit mono)
        var audioSamples = ReadWav16kHz(wavPath);
        _output.WriteLine($"Audio: {audioSamples.Length} samples ({audioSamples.Length / 16000.0:F1}s)");

        // Feed in 0.5-second chunks (simulating streaming)
        int chunkSize = 8000; // 0.5s at 16kHz
        for (int i = 0; i < audioSamples.Length; i += chunkSize)
        {
            int remaining = Math.Min(chunkSize, audioSamples.Length - i);
            var chunk = audioSamples.AsMemory(i, remaining);
            await transcriber.AddAudioAsync(chunk, AudioCaptureType.Microphone, sampleRate: 16000);
        }

        // StopAsync drains the queue and flushes remaining audio
        await transcriber.StopAsync();

        _output.WriteLine($"\nTotal events: {events.Count}");

        var completedLines = events.Where(e => e.Type == TranscriptEventType.LineCompleted).ToList();
        _output.WriteLine($"Completed lines: {completedLines.Count}");
        foreach (var line in completedLines)
            _output.WriteLine($"  => {line.Text}");

        var errors = events.Where(e => e.Type == TranscriptEventType.Error).ToList();
        if (errors.Count > 0)
        {
            _output.WriteLine($"\nErrors: {errors.Count}");
            foreach (var err in errors)
                _output.WriteLine($"  ERROR: {err.ErrorMessage}");
        }

        // At minimum we should get some text output with no errors
        Assert.Empty(errors);
        Assert.NotEmpty(completedLines);

        transcriber.Dispose();
    }

    [Fact]
    public async Task TranscribeWavFileNative()
    {
        var modelPath = GetModelPath();
        var wavPath = GetTestWavPath();

        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"SKIP: Model not found at {modelPath}");
            return;
        }
        if (!File.Exists(wavPath))
        {
            _output.WriteLine($"SKIP: Test WAV not found at {wavPath}");
            return;
        }

        using var transcriber = new NativeMoonshineTranscriber();

        var events = new List<TranscriptEvent>();
        transcriber.OnTranscriptEvent += evt =>
        {
            events.Add(evt);
            _output.WriteLine($"[{evt.Type}] Line {evt.LineId}: {evt.Text}");
            if (evt.ErrorMessage is not null)
                _output.WriteLine($"  ERROR: {evt.ErrorMessage}");
        };

        _output.WriteLine("Initializing native transcriber...");
        await transcriber.InitializeAsync(modelPath);

        var audioSamples = ReadWav16kHz(wavPath);
        _output.WriteLine($"Audio: {audioSamples.Length} samples ({audioSamples.Length / 16000.0:F1}s)");

        // Feed in 0.1-second chunks (matching the Python reference)
        int chunkSize = 1600; // 0.1s at 16kHz
        for (int i = 0; i < audioSamples.Length; i += chunkSize)
        {
            int remaining = Math.Min(chunkSize, audioSamples.Length - i);
            var chunk = audioSamples.AsMemory(i, remaining);
            await transcriber.AddAudioAsync(chunk, AudioCaptureType.Microphone, sampleRate: 16000);
        }

        await transcriber.StopAsync();

        _output.WriteLine($"\nTotal events: {events.Count}");

        var completedLines = events.Where(e => e.Type == TranscriptEventType.LineCompleted).ToList();
        _output.WriteLine($"Completed lines: {completedLines.Count}");
        foreach (var line in completedLines)
            _output.WriteLine($"  => {line.Text}");

        var errors = events.Where(e => e.Type == TranscriptEventType.Error).ToList();
        if (errors.Count > 0)
        {
            _output.WriteLine($"\nErrors: {errors.Count}");
            foreach (var err in errors)
                _output.WriteLine($"  ERROR: {err.ErrorMessage}");
        }

        Assert.Empty(errors);
        Assert.NotEmpty(completedLines);
    }

    /// <summary>
    /// Reads a 16kHz 16-bit mono WAV file directly to float samples.
    /// (Not using WavHelper which is 48kHz oriented.)
    /// </summary>
    private static float[] ReadWav16kHz(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));

        // Skip RIFF header
        reader.ReadBytes(4); // "RIFF"
        reader.ReadInt32();  // file size
        reader.ReadBytes(4); // "WAVE"

        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            var chunkId = new string(reader.ReadChars(4));
            var chunkSize = reader.ReadInt32();

            if (chunkId == "data")
            {
                int sampleCount = chunkSize / 2;
                var samples = new float[sampleCount];
                for (int i = 0; i < sampleCount; i++)
                    samples[i] = reader.ReadInt16() / (float)short.MaxValue;
                return samples;
            }

            reader.ReadBytes(chunkSize);
        }

        return [];
    }

    private static string GetModelPath()
    {
        // Check multiple locations
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "models", "medium-streaming-en"),
            @"C:\Users\JohnKNIPPER\AppData\Local\moonshine_voice\moonshine_voice\Cache\download.moonshine.ai\model\medium-streaming-en\quantized",
        };

        foreach (var path in candidates)
            if (Directory.Exists(path) && File.Exists(Path.Combine(path, "encoder.ort")))
                return path;

        return candidates[0]; // Return first for error message
    }

    private static string GetTestWavPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "beckett.wav"),
            @"d:\john-knipper-personal\MoonshineNoteTaker-charp\tests\beckett.wav",
        };

        foreach (var path in candidates)
            if (File.Exists(path))
                return path;

        return candidates[0];
    }
}

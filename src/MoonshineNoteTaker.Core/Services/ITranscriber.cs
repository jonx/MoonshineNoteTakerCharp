using MoonshineNoteTaker.Core.Audio;
using MoonshineNoteTaker.Core.Models;

namespace MoonshineNoteTaker.Core.Services;

public enum TranscriptEventType
{
    LineStarted,
    LineTextChanged,
    LineCompleted,
    Error
}

public sealed class TranscriptEvent
{
    public required TranscriptEventType Type { get; init; }
    public ulong LineId { get; init; }
    public string Text { get; init; } = string.Empty;
    public AudioSource Source { get; init; }
    public bool HasSpeakerId { get; init; }
    public uint SpeakerIndex { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Interface for the speech-to-text transcription engine.
/// </summary>
public interface ITranscriber : IDisposable
{
    event Action<TranscriptEvent>? OnTranscriptEvent;

    Task InitializeAsync(string modelPath);
    Task AddAudioAsync(ReadOnlyMemory<float> samples, AudioCaptureType sourceType, int sampleRate = 48000);
    Task AddImportedAudioAsync(ReadOnlyMemory<float> samples, int sampleRate = 16000);
    Task StopAsync();
}

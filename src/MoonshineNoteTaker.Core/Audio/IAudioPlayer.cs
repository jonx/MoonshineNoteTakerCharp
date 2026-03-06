namespace MoonshineNoteTaker.Core.Audio;

public enum AudioPlayerEvent
{
    PlaybackStarted,
    PlaybackStopped,
    PlaybackReachedEnd
}

/// <summary>
/// Abstraction for audio playback with position tracking.
/// Playback line highlighting is done via timer-based polling of CurrentSampleOffset
/// in RecordingService (5Hz), rather than an event from the audio callback, because
/// the SDL2 callback runs on a real-time audio thread where SignalR calls are unsafe.
/// </summary>
public interface IAudioPlayer : IDisposable
{
    bool IsPlaying { get; }
    long CurrentSampleOffset { get; }

    event Action<AudioPlayerEvent>? OnEvent;

    void Play(Func<long, int, float[]> audioDataProvider, long startOffset = 0, long? endOffset = null);
    void Stop();
    void Seek(long sampleOffset);
}

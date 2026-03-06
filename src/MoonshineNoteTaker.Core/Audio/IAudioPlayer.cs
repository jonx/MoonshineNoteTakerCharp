namespace MoonshineNoteTaker.Core.Audio;

public enum AudioPlayerEvent
{
    PlaybackStarted,
    PlaybackStopped,
    PlaybackReachedEnd,
    PlaybackLineIdsUpdated
}

/// <summary>
/// Abstraction for audio playback with position tracking.
/// </summary>
public interface IAudioPlayer : IDisposable
{
    bool IsPlaying { get; }
    long CurrentSampleOffset { get; }

    event Action<AudioPlayerEvent>? OnEvent;
    event Action<List<ulong>>? OnPlayingLineIdsChanged;

    void Play(Func<long, int, float[]> audioDataProvider, long startOffset = 0, long? endOffset = null);
    void Stop();
    void Seek(long sampleOffset);
}

using System.Runtime.InteropServices;
using MoonshineNoteTaker.Core.Audio;
using SDL2;

namespace MoonshineNoteTaker.Audio.Sdl2;

/// <summary>
/// Audio playback using SDL2. Feeds mixed audio from the document via a callback.
/// </summary>
public sealed class Sdl2AudioPlayer : IAudioPlayer
{
    private uint _deviceId;
    private Func<long, int, float[]>? _audioDataProvider;
    private long _currentOffset;
    private long _endOffset;

    // Hold delegate reference to prevent GC
    private SDL.SDL_AudioCallback? _callbackDelegate;

    public bool IsPlaying { get; private set; }
    public long CurrentSampleOffset => _currentOffset;

    public event Action<AudioPlayerEvent>? OnEvent;
    public event Action<List<ulong>>? OnPlayingLineIdsChanged;

    public void Play(Func<long, int, float[]> audioDataProvider, long startOffset = 0, long? endOffset = null)
    {
        if (IsPlaying) Stop();

        _audioDataProvider = audioDataProvider;
        _currentOffset = startOffset;
        _endOffset = endOffset ?? long.MaxValue;

        SDL.SDL_Init(SDL.SDL_INIT_AUDIO);

        _callbackDelegate = PlaybackCallback;

        var spec = new SDL.SDL_AudioSpec
        {
            freq = 48000,
            format = SDL.AUDIO_F32SYS,
            channels = 1,
            samples = 1024,
            callback = _callbackDelegate
        };

        // Pass default device name explicitly — ppy.SDL2-CS doesn't handle null strings.
        var defaultDevice = SDL.SDL_GetNumAudioDevices(0) > 0
            ? SDL.SDL_GetAudioDeviceName(0, 0)
            : null;

        _deviceId = SDL.SDL_OpenAudioDevice(
            device: defaultDevice!,
            iscapture: 0,
            desired: ref spec,
            obtained: out _,
            allowed_changes: 0);

        if (_deviceId == 0)
            throw new InvalidOperationException($"Failed to open audio playback device: {SDL.SDL_GetError()}");

        IsPlaying = true;
        SDL.SDL_PauseAudioDevice(_deviceId, 0);
        OnEvent?.Invoke(AudioPlayerEvent.PlaybackStarted);
    }

    private void PlaybackCallback(IntPtr userdata, IntPtr stream, int len)
    {
        int sampleCount = len / sizeof(float);

        if (_audioDataProvider is null || _currentOffset >= _endOffset)
        {
            // Write silence
            var silence = new float[sampleCount];
            Marshal.Copy(silence, 0, stream, sampleCount);

            if (IsPlaying)
            {
                IsPlaying = false;
                OnEvent?.Invoke(AudioPlayerEvent.PlaybackReachedEnd);
            }
            return;
        }

        var samples = _audioDataProvider(_currentOffset, sampleCount);
        Marshal.Copy(samples, 0, stream, Math.Min(samples.Length, sampleCount));

        _currentOffset += sampleCount;
    }

    public void Stop()
    {
        if (!IsPlaying) return;

        SDL.SDL_PauseAudioDevice(_deviceId, 1);
        SDL.SDL_CloseAudioDevice(_deviceId);

        IsPlaying = false;
        _deviceId = 0;
        OnEvent?.Invoke(AudioPlayerEvent.PlaybackStopped);
    }

    public void Seek(long sampleOffset)
    {
        _currentOffset = sampleOffset;
    }

    public void Dispose()
    {
        if (IsPlaying) Stop();
    }
}

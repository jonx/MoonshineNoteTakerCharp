using System.Runtime.InteropServices;
using System.Threading.Channels;
using MoonshineNoteTaker.Core.Audio;
using SDL2;

namespace MoonshineNoteTaker.Audio.Sdl2;

/// <summary>
/// Microphone capture using SDL2 audio subsystem.
/// Cross-platform: Windows, macOS, Linux.
/// </summary>
public sealed class Sdl2MicCapture : IAudioCapture
{
    private uint _deviceId;
    private ChannelWriter<AudioChunk>? _output;
    private bool _isCapturing;

    // SDL2 requires we hold a reference to the callback delegate to prevent GC
    private SDL.SDL_AudioCallback? _callbackDelegate;

    public AudioCaptureType CaptureType => AudioCaptureType.Microphone;
    public int SampleRate => 48000;

    public Task StartAsync(ChannelWriter<AudioChunk> output, CancellationToken ct = default)
    {
        if (_isCapturing) return Task.CompletedTask;

        _output = output;

        SDL.SDL_Init(SDL.SDL_INIT_AUDIO);

        _callbackDelegate = AudioCallback;

        var spec = new SDL.SDL_AudioSpec
        {
            freq = SampleRate,
            format = SDL.AUDIO_F32SYS,
            channels = 1,
            samples = 1024,
            callback = _callbackDelegate
        };

        // Pass default device name explicitly — the ppy.SDL2-CS binding
        // doesn't handle null strings (NullReferenceException in Utf8Size).
        var defaultDevice = SDL.SDL_GetNumAudioDevices(1) > 0
            ? SDL.SDL_GetAudioDeviceName(0, 1)
            : null;

        _deviceId = SDL.SDL_OpenAudioDevice(
            device: defaultDevice!,
            iscapture: 1,
            desired: ref spec,
            obtained: out _,
            allowed_changes: 0);

        if (_deviceId == 0)
            throw new InvalidOperationException($"Failed to open audio capture device: {SDL.SDL_GetError()}");

        SDL.SDL_PauseAudioDevice(_deviceId, 0); // Start capture
        _isCapturing = true;

        return Task.CompletedTask;
    }

    private void AudioCallback(IntPtr userdata, IntPtr stream, int len)
    {
        if (_output is null) return;

        int sampleCount = len / sizeof(float);
        var samples = new float[sampleCount];
        Marshal.Copy(stream, samples, 0, sampleCount);

        _output.TryWrite(new AudioChunk
        {
            Samples = samples,
            Type = AudioCaptureType.Microphone
        });
    }

    public Task StopAsync()
    {
        if (!_isCapturing) return Task.CompletedTask;

        SDL.SDL_PauseAudioDevice(_deviceId, 1);
        SDL.SDL_CloseAudioDevice(_deviceId);
        _isCapturing = false;
        _deviceId = 0;

        return Task.CompletedTask;
    }

    public IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        SDL.SDL_Init(SDL.SDL_INIT_AUDIO);

        var devices = new List<AudioDeviceInfo>();
        int count = SDL.SDL_GetNumAudioDevices(1); // 1 = capture devices

        for (int i = 0; i < count; i++)
        {
            var name = SDL.SDL_GetAudioDeviceName(i, 1);
            devices.Add(new AudioDeviceInfo
            {
                Id = i.ToString(),
                Name = name,
                IsDefault = i == 0
            });
        }

        return devices;
    }

    public void Dispose()
    {
        if (_isCapturing)
            StopAsync().GetAwaiter().GetResult();
    }
}

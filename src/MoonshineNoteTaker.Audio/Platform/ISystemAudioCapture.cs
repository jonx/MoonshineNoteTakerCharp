using System.Threading.Channels;
using MoonshineNoteTaker.Core.Audio;

namespace MoonshineNoteTaker.Audio.Platform;

/// <summary>
/// Platform-specific system audio loopback capture.
/// SDL2 cannot do loopback, so this needs native implementations:
///   - Windows: WASAPI loopback (via NAudio or raw COM interop)
///   - Linux: PulseAudio/PipeWire monitor source
///   - macOS: ScreenCaptureKit via native interop
///
/// For now, this provides a stub that can be swapped out per platform.
/// </summary>
public sealed class StubSystemAudioCapture : IAudioCapture
{
    public AudioCaptureType CaptureType => AudioCaptureType.SystemLoopback;
    public int SampleRate => 48000;

    public Task StartAsync(ChannelWriter<AudioChunk> output, CancellationToken ct = default)
    {
        // TODO: Implement platform-specific system audio capture
        // Windows: Use WASAPI loopback via NAudio's WasapiLoopbackCapture
        // Linux: Open PulseAudio monitor source
        // macOS: Use ScreenCaptureKit via P/Invoke
        return Task.CompletedTask;
    }

    public Task StopAsync() => Task.CompletedTask;

    public IReadOnlyList<AudioDeviceInfo> GetDevices() => [];

    public void Dispose() { }
}

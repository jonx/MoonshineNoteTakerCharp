using System.Runtime.InteropServices;
using MoonshineNoteTaker.Core.Audio;

namespace MoonshineNoteTaker.Audio.Platform;

/// <summary>
/// Creates the platform-appropriate system audio loopback capture implementation.
/// </summary>
public static class SystemAudioCaptureFactory
{
    public static IAudioCapture Create()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return new WasapiLoopbackCapture();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return new PulseAudioLoopbackCapture();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return new CoreAudioLoopbackCapture();

        return new StubSystemAudioCapture();
    }

    /// <summary>
    /// Returns true if system audio capture is supported on this platform.
    /// </summary>
    public static bool IsSupported()
    {
        return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            || RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
            || RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
    }
}

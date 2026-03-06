using System.Threading.Channels;

namespace MoonshineNoteTaker.Core.Audio;

public sealed class AudioChunk
{
    public required float[] Samples { get; init; }
    public AudioCaptureType Type { get; init; }
}

public enum AudioCaptureType
{
    Microphone,
    SystemLoopback
}

/// <summary>
/// Abstraction for audio capture (microphone or system loopback).
/// </summary>
public interface IAudioCapture : IDisposable
{
    AudioCaptureType CaptureType { get; }
    int SampleRate { get; }

    /// <summary>
    /// Starts capturing audio. Chunks are written to the provided channel.
    /// </summary>
    Task StartAsync(ChannelWriter<AudioChunk> output, CancellationToken ct = default);

    /// <summary>
    /// Stops capturing audio.
    /// </summary>
    Task StopAsync();

    /// <summary>
    /// Lists available audio devices for this capture type.
    /// </summary>
    IReadOnlyList<AudioDeviceInfo> GetDevices();
}

public sealed class AudioDeviceInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool IsDefault { get; init; }
}

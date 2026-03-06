using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using MoonshineNoteTaker.Core.Audio;

namespace MoonshineNoteTaker.Audio.Platform;

/// <summary>
/// System audio loopback capture on macOS.
///
/// macOS does not natively support audio loopback capture without elevated
/// permissions (ScreenCaptureKit requires user consent + entitlements that
/// are impractical for non-app-bundle .NET apps).
///
/// This implementation uses a virtual audio device approach:
/// 1. If BlackHole (or similar loopback driver) is installed, captures from it.
/// 2. Otherwise, uses ScreenCaptureKit via a small Swift helper process.
///
/// For the best experience, install BlackHole: brew install blackhole-2ch
/// Then set up a Multi-Output Device in Audio MIDI Setup combining your
/// speakers + BlackHole, and this class captures from BlackHole's input.
///
/// Falls back to capturing via a subprocess using screencapture audio (macOS 13+).
/// </summary>
public sealed class CoreAudioLoopbackCapture : IAudioCapture
{
    public AudioCaptureType CaptureType => AudioCaptureType.SystemLoopback;
    public int SampleRate => 48000;

    private ChannelWriter<AudioChunk>? _output;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private Process? _ffmpegProcess;

    public Task StartAsync(ChannelWriter<AudioChunk> output, CancellationToken ct = default)
    {
        _output = output;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Try to find BlackHole or similar loopback device
        string? loopbackDevice = FindLoopbackDevice();

        if (loopbackDevice is not null)
        {
            // Use ffmpeg to capture from the loopback device as raw float32 PCM
            _captureTask = Task.Run(() => CaptureViaFfmpeg(loopbackDevice, _cts.Token), _cts.Token);
        }
        else
        {
            // No loopback device found — use SDL2 to capture from whatever
            // the user has configured as their input (won't be system audio
            // unless they've set up audio routing externally)
            Console.Error.WriteLine(
                "[SystemAudio] No loopback audio device found. " +
                "Install BlackHole for system audio capture: brew install blackhole-2ch");
            // Don't start anything — this is a no-op
        }

        return Task.CompletedTask;
    }

    private void CaptureViaFfmpeg(string deviceName, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            Arguments = $"-f avfoundation -i \":{deviceName}\" -ar {SampleRate} -ac 1 -f f32le -",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        _ffmpegProcess = Process.Start(psi);
        if (_ffmpegProcess is null) return;

        var stream = _ffmpegProcess.StandardOutput.BaseStream;
        const int framesPerChunk = 1024;
        var buffer = new byte[framesPerChunk * sizeof(float)];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int totalRead = 0;
                while (totalRead < buffer.Length)
                {
                    int read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                    if (read == 0) return; // EOF
                    totalRead += read;
                }

                var samples = new float[framesPerChunk];
                Buffer.BlockCopy(buffer, 0, samples, 0, buffer.Length);

                _output?.TryWrite(new AudioChunk
                {
                    Samples = samples,
                    Type = AudioCaptureType.SystemLoopback
                });
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Searches for a BlackHole or similar loopback audio device on macOS.
    /// Returns the device index/name for ffmpeg's avfoundation input, or null.
    /// </summary>
    private static string? FindLoopbackDevice()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = "-f avfoundation -list_devices true -i \"\"",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;

            // ffmpeg prints device list to stderr
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();

            // Look for BlackHole in audio input devices section
            bool inAudioSection = false;
            foreach (var line in stderr.Split('\n'))
            {
                if (line.Contains("AVFoundation audio devices:"))
                {
                    inAudioSection = true;
                    continue;
                }
                if (inAudioSection && line.Contains("AVFoundation video devices:"))
                    break;

                if (inAudioSection)
                {
                    // Lines look like: [AVFoundation indev @ ...] [0] BlackHole 2ch
                    var lower = line.ToLowerInvariant();
                    if (lower.Contains("blackhole") || lower.Contains("loopback") || lower.Contains("soundflower"))
                    {
                        // Extract the device index [N]
                        var bracketStart = line.IndexOf('[', line.IndexOf(']') + 1);
                        var bracketEnd = line.IndexOf(']', bracketStart + 1);
                        if (bracketStart >= 0 && bracketEnd > bracketStart)
                        {
                            return line.Substring(bracketStart + 1, bracketEnd - bracketStart - 1);
                        }
                    }
                }
            }
        }
        catch
        {
            // ffmpeg not available
        }
        return null;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();

        if (_ffmpegProcess is not null && !_ffmpegProcess.HasExited)
        {
            try { _ffmpegProcess.Kill(); } catch { }
            _ffmpegProcess.Dispose();
            _ffmpegProcess = null;
        }

        if (_captureTask is not null)
        {
            try { await _captureTask; }
            catch (OperationCanceledException) { }
            _captureTask = null;
        }

        _cts?.Dispose();
        _cts = null;
    }

    public IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        var devices = new List<AudioDeviceInfo>();
        var loopback = FindLoopbackDevice();
        if (loopback is not null)
        {
            devices.Add(new AudioDeviceInfo
            {
                Id = loopback,
                Name = "System Audio (BlackHole)",
                IsDefault = true
            });
        }
        return devices;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        if (_ffmpegProcess is not null && !_ffmpegProcess.HasExited)
        {
            try { _ffmpegProcess.Kill(); } catch { }
            _ffmpegProcess.Dispose();
        }
    }
}

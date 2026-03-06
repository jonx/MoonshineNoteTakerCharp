using System.Runtime.InteropServices;
using System.Threading.Channels;
using MoonshineNoteTaker.Core.Audio;

namespace MoonshineNoteTaker.Audio.Platform;

/// <summary>
/// System audio loopback capture on Linux using PulseAudio simple API.
/// Captures from the default monitor source (system audio output).
/// Requires libpulse-simple (libpulse-dev / pulseaudio-libs-devel).
/// </summary>
public sealed class PulseAudioLoopbackCapture : IAudioCapture
{
    public AudioCaptureType CaptureType => AudioCaptureType.SystemLoopback;
    public int SampleRate => 48000;

    private IntPtr _paSimple;
    private ChannelWriter<AudioChunk>? _output;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;

    // PulseAudio simple API P/Invoke
    private const string LibPulseSimple = "libpulse-simple.so.0";

    private const int PA_STREAM_RECORD = 2;
    private const int PA_SAMPLE_FLOAT32LE = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct pa_sample_spec
    {
        public int format;
        public uint rate;
        public byte channels;
    }

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_new")]
    private static extern IntPtr pa_simple_new(
        IntPtr server,  // null = default
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int dir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dev,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string streamName,
        ref pa_sample_spec ss,
        IntPtr channelMap,  // null = default
        IntPtr bufferAttr,  // null = default
        out int error);

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_read")]
    private static extern int pa_simple_read(IntPtr s, IntPtr data, nuint bytes, out int error);

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_free")]
    private static extern void pa_simple_free(IntPtr s);

    [DllImport(LibPulseSimple, EntryPoint = "pa_strerror")]
    private static extern IntPtr pa_strerror(int error);

    public Task StartAsync(ChannelWriter<AudioChunk> output, CancellationToken ct = default)
    {
        _output = output;

        // Find the monitor source name for the default sink
        string? monitorSource = GetDefaultMonitorSource();

        var spec = new pa_sample_spec
        {
            format = PA_SAMPLE_FLOAT32LE,
            rate = (uint)SampleRate,
            channels = 1
        };

        _paSimple = pa_simple_new(
            IntPtr.Zero,
            "MoonshineNoteTaker",
            PA_STREAM_RECORD,
            monitorSource,  // null = default source; we want the monitor
            "System Audio Capture",
            ref spec,
            IntPtr.Zero,
            IntPtr.Zero,
            out int error);

        if (_paSimple == IntPtr.Zero)
        {
            var errMsg = Marshal.PtrToStringUTF8(pa_strerror(error)) ?? "Unknown error";
            throw new InvalidOperationException($"Failed to open PulseAudio capture: {errMsg}");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _captureTask = Task.Run(() => CaptureLoop(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    private unsafe void CaptureLoop(CancellationToken ct)
    {
        const int framesPerChunk = 1024;
        int bufferSize = framesPerChunk * sizeof(float);
        var buffer = new float[framesPerChunk];

        fixed (float* bufPtr = buffer)
        {
            while (!ct.IsCancellationRequested)
            {
                int result = pa_simple_read(_paSimple, (IntPtr)bufPtr, (nuint)bufferSize, out int error);
                if (result < 0) break;

                var samples = new float[framesPerChunk];
                Array.Copy(buffer, samples, framesPerChunk);

                _output?.TryWrite(new AudioChunk
                {
                    Samples = samples,
                    Type = AudioCaptureType.SystemLoopback
                });
            }
        }
    }

    /// <summary>
    /// Attempts to find the default sink's monitor source using pactl.
    /// Falls back to null (PulseAudio default source) if not found.
    /// </summary>
    private static string? GetDefaultMonitorSource()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "pactl",
                Arguments = "get-default-sink",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return null;
            var sinkName = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit();
            if (!string.IsNullOrEmpty(sinkName))
                return sinkName + ".monitor";
        }
        catch
        {
            // pactl not available; fall through
        }
        return null;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_captureTask is not null)
        {
            try { await _captureTask; }
            catch (OperationCanceledException) { }
            _captureTask = null;
        }
        _cts?.Dispose();
        _cts = null;

        if (_paSimple != IntPtr.Zero)
        {
            pa_simple_free(_paSimple);
            _paSimple = IntPtr.Zero;
        }
    }

    public IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        return [new AudioDeviceInfo { Id = "default.monitor", Name = "System Audio (Monitor)", IsDefault = true }];
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        if (_paSimple != IntPtr.Zero)
        {
            pa_simple_free(_paSimple);
            _paSimple = IntPtr.Zero;
        }
    }
}

using System.Runtime.InteropServices;
using System.Threading.Channels;
using MoonshineNoteTaker.Core.Audio;

namespace MoonshineNoteTaker.Audio.Platform;

/// <summary>
/// System audio loopback capture on Windows using WASAPI.
/// Captures the audio output from the default render device.
/// </summary>
public sealed class WasapiLoopbackCapture : IAudioCapture
{
    public AudioCaptureType CaptureType => AudioCaptureType.SystemLoopback;
    public int SampleRate { get; private set; } = 48000;

    private ChannelWriter<AudioChunk>? _output;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;

    // COM interfaces and constants
    private const int CLSCTX_ALL = 23;
    private const int eRender = 0;
    private const int eConsole = 0;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000; // kept for reference
    private const int WAVE_FORMAT_IEEE_FLOAT = 3;
    private const int WAVE_FORMAT_EXTENSIBLE = unchecked((int)0xFFFE);

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00aa00389b71");

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid, out IntPtr result);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, int flags);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("kernel32.dll")]
    private static extern IntPtr CreateEventW(IntPtr attributes, bool manualReset, bool initialState, IntPtr name);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    // Pack = 1 matches Windows headers (#pragma pack(1) for WAVEFORMATEX).
    // Without it, C# pads WAVEFORMATEX to 20 bytes (from 18), shifting
    // WAVEFORMATEXTENSIBLE.SubFormat to the wrong offset.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    public Task StartAsync(ChannelWriter<AudioChunk> output, CancellationToken ct = default)
    {
        _output = output;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _captureTask = Task.Run(() => CaptureLoop(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Set after the capture loop exits (null = still running, empty = success, non-empty = error).
    /// </summary>
    public string? CaptureError { get; private set; }

    private unsafe void CaptureLoop(CancellationToken ct)
    {
        CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED
        try
        {
            CaptureLoopInner(ct);
            CaptureError = "";
        }
        catch (Exception ex)
        {
            CaptureError = ex.Message;
            Console.Error.WriteLine($"[WASAPI] Capture error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            CoUninitialize();
        }
    }

    private unsafe void CaptureLoopInner(CancellationToken ct)
    {
        // Get default render device
        var clsid = CLSID_MMDeviceEnumerator;
        var iid = IID_IMMDeviceEnumerator;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_ALL, ref iid, out var enumeratorPtr);
        if (hr < 0) throw new COMException("Failed to create MMDeviceEnumerator", hr);

        try
        {
            // IMMDeviceEnumerator::GetDefaultAudioEndpoint
            var enumeratorVtbl = *(IntPtr**)enumeratorPtr;
            var getDefaultEndpoint = (delegate* unmanaged[Stdcall]<IntPtr, int, int, out IntPtr, int>)enumeratorVtbl[4];
            hr = getDefaultEndpoint(enumeratorPtr, eRender, eConsole, out var devicePtr);
            if (hr < 0) throw new COMException("Failed to get default audio endpoint", hr);

            try
            {
                // IMMDevice::Activate -> IAudioClient
                var deviceVtbl = *(IntPtr**)devicePtr;
                var activate = (delegate* unmanaged[Stdcall]<IntPtr, ref Guid, int, IntPtr, out IntPtr, int>)deviceVtbl[3];
                var audioClientIid = IID_IAudioClient;
                hr = activate(devicePtr, ref audioClientIid, CLSCTX_ALL, IntPtr.Zero, out var audioClientPtr);
                if (hr < 0) throw new COMException("Failed to activate IAudioClient", hr);

                try
                {
                    var clientVtbl = *(IntPtr**)audioClientPtr;

                    // IAudioClient::GetMixFormat
                    var getMixFormat = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)clientVtbl[8];
                    hr = getMixFormat(audioClientPtr, out var mixFormatPtr);
                    if (hr < 0) throw new COMException("Failed to get mix format", hr);

                    var wfx = Marshal.PtrToStructure<WAVEFORMATEX>(mixFormatPtr);
                    SampleRate = (int)wfx.nSamplesPerSec;
                    int channels = wfx.nChannels;
                    int bitsPerSample = wfx.wBitsPerSample;

                    // Determine if float format
                    bool isFloat = false;
                    if (wfx.wFormatTag == WAVE_FORMAT_IEEE_FLOAT)
                    {
                        isFloat = true;
                    }
                    else if (wfx.wFormatTag == WAVE_FORMAT_EXTENSIBLE)
                    {
                        var wfxExt = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(mixFormatPtr);
                        isFloat = wfxExt.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                        if (!isFloat)
                            Console.WriteLine($"[WASAPI] SubFormat: {wfxExt.SubFormat} (expected IEEE_FLOAT: {KSDATAFORMAT_SUBTYPE_IEEE_FLOAT})");
                    }

                    // IAudioClient::Initialize (loopback mode, polling — event-driven is unreliable with loopback)
                    var initialize = (delegate* unmanaged[Stdcall]<IntPtr, int, int, long, long, IntPtr, IntPtr, int>)clientVtbl[3];
                    long bufferDuration = 200 * 10000L; // 200ms in 100ns units
                    hr = initialize(audioClientPtr, AUDCLNT_SHAREMODE_SHARED,
                        AUDCLNT_STREAMFLAGS_LOOPBACK,
                        bufferDuration, 0, mixFormatPtr, IntPtr.Zero);
                    if (hr < 0) throw new COMException($"Failed to initialize audio client (0x{hr:X8})", hr);

                    Marshal.FreeCoTaskMem(mixFormatPtr);

                    // IAudioClient::GetService -> IAudioCaptureClient
                    var getService = (delegate* unmanaged[Stdcall]<IntPtr, ref Guid, out IntPtr, int>)clientVtbl[14];
                    var captureClientIid = IID_IAudioCaptureClient;
                    hr = getService(audioClientPtr, ref captureClientIid, out var captureClientPtr);
                    if (hr < 0) throw new COMException("Failed to get IAudioCaptureClient", hr);

                    try
                    {
                        var captureVtbl = *(IntPtr**)captureClientPtr;

                        // IAudioClient::Start (vtable index 10)
                        var start = (delegate* unmanaged[Stdcall]<IntPtr, int>)clientVtbl[10];
                        hr = start(audioClientPtr);
                        if (hr < 0) throw new COMException($"Failed to start audio client (0x{hr:X8})", hr);

                        // IAudioCaptureClient::GetNextPacketSize (vtable index 5)
                        var getNextPacketSize = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)captureVtbl[5];
                        var getBuffer = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, out uint, out uint, out long, out long, int>)captureVtbl[3];
                        var releaseBuffer = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)captureVtbl[4];

                        Console.WriteLine($"[WASAPI] Loopback capture started: {SampleRate}Hz, {channels}ch, {bitsPerSample}bit, float={isFloat}");

                        while (!ct.IsCancellationRequested)
                        {
                            // Poll for available packets (10ms sleep between polls)
                            Thread.Sleep(10);

                            hr = getNextPacketSize(captureClientPtr, out var packetSize);
                            if (hr < 0) break;

                            while (packetSize > 0)
                            {
                                hr = getBuffer(captureClientPtr, out var dataPtr, out var numFrames, out var flags, out _, out _);
                                if (hr < 0) break;

                                bool isSilent = (flags & 0x2) != 0; // AUDCLNT_BUFFERFLAGS_SILENT

                                if (!isSilent && _output is not null && numFrames > 0)
                                {
                                    var monoSamples = new float[numFrames];

                                    if (isFloat && bitsPerSample == 32)
                                    {
                                        var src = (float*)dataPtr;
                                        for (int i = 0; i < numFrames; i++)
                                        {
                                            float sum = 0;
                                            for (int ch = 0; ch < channels; ch++)
                                                sum += src[i * channels + ch];
                                            monoSamples[i] = sum / channels;
                                        }
                                    }
                                    else if (!isFloat && bitsPerSample == 32)
                                    {
                                        // 32-bit integer PCM
                                        var src = (int*)dataPtr;
                                        for (int i = 0; i < numFrames; i++)
                                        {
                                            float sum = 0;
                                            for (int ch = 0; ch < channels; ch++)
                                                sum += src[i * channels + ch] / (float)int.MaxValue;
                                            monoSamples[i] = sum / channels;
                                        }
                                    }
                                    else if (!isFloat && bitsPerSample == 16)
                                    {
                                        var src = (short*)dataPtr;
                                        for (int i = 0; i < numFrames; i++)
                                        {
                                            float sum = 0;
                                            for (int ch = 0; ch < channels; ch++)
                                                sum += src[i * channels + ch] / 32768f;
                                            monoSamples[i] = sum / channels;
                                        }
                                    }

                                    _output.TryWrite(new AudioChunk
                                    {
                                        Samples = monoSamples,
                                        Type = AudioCaptureType.SystemLoopback
                                    });
                                }

                                releaseBuffer(captureClientPtr, numFrames);

                                hr = getNextPacketSize(captureClientPtr, out packetSize);
                                if (hr < 0) break;
                            }
                        }

                        // IAudioClient::Stop (vtable index 11)
                        var stop = (delegate* unmanaged[Stdcall]<IntPtr, int>)clientVtbl[11];
                        stop(audioClientPtr);
                    }
                    finally
                    {
                        Marshal.Release(captureClientPtr);
                    }
                }
                finally
                {
                    Marshal.Release(audioClientPtr);
                }
            }
            finally
            {
                Marshal.Release(devicePtr);
            }
        }
        finally
        {
            Marshal.Release(enumeratorPtr);
        }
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
    }

    public IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        // WASAPI loopback always captures the default render device
        return [new AudioDeviceInfo { Id = "default", Name = "System Audio (Loopback)", IsDefault = true }];
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }
}

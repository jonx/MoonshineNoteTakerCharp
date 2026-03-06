using System.Runtime.InteropServices;

namespace MoonshineNoteTaker.Transcription.Native;

/// <summary>
/// P/Invoke bindings for the Moonshine C library (moonshine.dll / libmoonshine.so / libmoonshine.dylib).
/// Based on the C API exposed via moonshine-c-api.h (MIT licensed).
/// </summary>
internal static partial class MoonshineNativeApi
{
    private const string LibName = "moonshine";

    public const int MOONSHINE_HEADER_VERSION = 20000;
    public const uint MOONSHINE_FLAG_FORCE_UPDATE = 1 << 0;

    // --- Structs ---

    [StructLayout(LayoutKind.Sequential)]
    public struct TranscriptLineC
    {
        public IntPtr Text;             // char*
        public IntPtr AudioData;        // float*
        public nuint AudioDataCount;    // size_t
        public float StartTime;
        public float Duration;
        public ulong Id;
        public sbyte IsComplete;
        public sbyte IsUpdated;
        public sbyte IsNew;
        public sbyte HasTextChanged;
        public sbyte HasSpeakerId;
        public ulong SpeakerId;
        public uint SpeakerIndex;
        public uint LastTranscriptionLatencyMs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TranscriptC
    {
        public IntPtr Lines;        // TranscriptLineC*
        public ulong LineCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TranscriberOptionC
    {
        public IntPtr Name;     // const char*
        public IntPtr Value;    // const char*
    }

    public enum ModelArch : uint
    {
        Tiny = 0,
        Base = 1,
        TinyStreaming = 2,
        BaseStreaming = 3,
        SmallStreaming = 4,
        MediumStreaming = 5,
    }

    // --- Functions ---

    [LibraryImport(LibName, EntryPoint = "moonshine_get_version")]
    public static partial int GetVersion();

    [LibraryImport(LibName, EntryPoint = "moonshine_error_to_string")]
    public static partial IntPtr ErrorToString(int errorCode);

    [LibraryImport(LibName, EntryPoint = "moonshine_load_transcriber_from_files")]
    public static partial int LoadTranscriberFromFiles(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint modelArch,
        IntPtr options,     // TranscriberOptionC* or IntPtr.Zero
        ulong optionsCount,
        int moonshineVersion);

    [LibraryImport(LibName, EntryPoint = "moonshine_free_transcriber")]
    public static partial void FreeTranscriber(int handle);

    [LibraryImport(LibName, EntryPoint = "moonshine_transcribe_without_streaming")]
    public static partial int TranscribeWithoutStreaming(
        int transcriberHandle,
        IntPtr audioData,       // float*
        ulong audioLength,
        int sampleRate,
        uint flags,
        out IntPtr outTranscript);  // TranscriptC**

    [LibraryImport(LibName, EntryPoint = "moonshine_create_stream")]
    public static partial int CreateStream(int transcriberHandle, uint flags);

    [LibraryImport(LibName, EntryPoint = "moonshine_free_stream")]
    public static partial int FreeStream(int transcriberHandle, int streamHandle);

    [LibraryImport(LibName, EntryPoint = "moonshine_start_stream")]
    public static partial int StartStream(int transcriberHandle, int streamHandle);

    [LibraryImport(LibName, EntryPoint = "moonshine_stop_stream")]
    public static partial int StopStream(int transcriberHandle, int streamHandle);

    [LibraryImport(LibName, EntryPoint = "moonshine_transcribe_add_audio_to_stream")]
    public static partial int AddAudioToStream(
        int transcriberHandle,
        int streamHandle,
        IntPtr audioData,       // float*
        ulong audioLength,
        int sampleRate,
        uint flags);

    [LibraryImport(LibName, EntryPoint = "moonshine_transcribe_stream")]
    public static partial int TranscribeStream(
        int transcriberHandle,
        int streamHandle,
        uint flags,
        out IntPtr outTranscript);  // TranscriptC**

    // --- Helpers ---

    public static string GetErrorString(int errorCode)
    {
        var ptr = ErrorToString(errorCode);
        return ptr == IntPtr.Zero ? $"Unknown error ({errorCode})" : Marshal.PtrToStringUTF8(ptr) ?? $"Error {errorCode}";
    }

    public static void CheckError(int result)
    {
        if (result < 0)
            throw new MoonshineNativeException(result, GetErrorString(result));
    }

    public static TranscriptLineC[] ParseTranscript(IntPtr transcriptPtr)
    {
        if (transcriptPtr == IntPtr.Zero)
            return [];

        var transcript = Marshal.PtrToStructure<TranscriptC>(transcriptPtr);
        var lines = new TranscriptLineC[transcript.LineCount];
        int structSize = Marshal.SizeOf<TranscriptLineC>();

        for (ulong i = 0; i < transcript.LineCount; i++)
        {
            lines[i] = Marshal.PtrToStructure<TranscriptLineC>(
                transcript.Lines + (int)(i * (ulong)structSize));
        }

        return lines;
    }

    public static string GetLineText(TranscriptLineC line)
    {
        return line.Text == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(line.Text) ?? "";
    }
}

public class MoonshineNativeException : Exception
{
    public int ErrorCode { get; }
    public MoonshineNativeException(int errorCode, string message) : base(message) => ErrorCode = errorCode;
}

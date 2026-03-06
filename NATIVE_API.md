# Moonshine Native Library Wrapper

This document describes the C# P/Invoke wrapper for the [Moonshine Voice](https://github.com/moonshine-ai/moonshine) native C library. The wrapper lives in `src/MoonshineNoteTaker.Transcription/Native/`.

## Overview

The Moonshine Voice library is a native C library (`moonshine.dll` / `libmoonshine.so` / `libmoonshine.dylib`) that provides on-device speech-to-text using ONNX Runtime. It handles the entire inference pipeline internally: audio preprocessing, model execution, streaming state management, BPE token decoding, and line segmentation.

The C# wrapper uses .NET 7+ `LibraryImport` source generators for P/Invoke, which produces AOT-compatible marshalling code at compile time.

## Files

| File | Purpose |
|------|---------|
| `MoonshineNativeApi.cs` | P/Invoke function imports, struct definitions, helper methods |
| `NativeMoonshineTranscriber.cs` | `ITranscriber` implementation that uses the native API |
| `MoonshineLibraryResolver.cs` | Runtime DLL resolution (finds the library from Python package) |

## Installation

The native library is distributed via the Python package:

```bash
pip install moonshine-voice
```

The library is located at `site-packages/moonshine_voice/moonshine.dll` (Windows) or the equivalent `.so`/`.dylib` on other platforms. `MoonshineLibraryResolver` automatically searches these locations at runtime via `NativeLibrary.SetDllImportResolver`.

## C API Surface

The wrapper exposes 12 functions from the Moonshine C API (header version 20000):

### Lifecycle

```csharp
// Load a transcriber from model files on disk
// Returns: handle >= 0 on success, negative error code on failure
int LoadTranscriberFromFiles(string path, uint modelArch, IntPtr options, ulong optionsCount, int moonshineVersion);

// Free a transcriber and all associated resources
void FreeTranscriber(int handle);
```

### Streaming

```csharp
// Create a new stream for incremental audio processing
// Returns: stream handle >= 0 on success
int CreateStream(int transcriberHandle, uint flags);

// Start the stream (must be called before adding audio)
int StartStream(int transcriberHandle, int streamHandle);

// Feed audio samples to the stream
// audioData: pointer to float[] of PCM samples
// sampleRate: audio sample rate (library resamples internally to 16kHz)
int AddAudioToStream(int transcriberHandle, int streamHandle, IntPtr audioData, ulong audioLength, int sampleRate, uint flags);

// Request transcription of buffered audio
// outTranscript: pointer to TranscriptC struct (owned by library, do not free)
int TranscribeStream(int transcriberHandle, int streamHandle, uint flags, out IntPtr outTranscript);

// Stop the stream (finalizes any pending transcription)
int StopStream(int transcriberHandle, int streamHandle);

// Free stream resources
int FreeStream(int transcriberHandle, int streamHandle);
```

### Non-streaming

```csharp
// Transcribe a complete audio buffer in one shot
int TranscribeWithoutStreaming(int transcriberHandle, IntPtr audioData, ulong audioLength, int sampleRate, uint flags, out IntPtr outTranscript);
```

### Utility

```csharp
// Get the library version
int GetVersion();

// Convert error code to human-readable string
IntPtr ErrorToString(int errorCode);
```

## Data Structures

### TranscriptC

Top-level result returned by `TranscribeStream`:

```csharp
struct TranscriptC
{
    IntPtr Lines;       // TranscriptLineC* — array of transcript lines
    ulong LineCount;    // Number of lines in the array
}
```

### TranscriptLineC

Individual transcript line with metadata and change tracking flags:

```csharp
struct TranscriptLineC
{
    IntPtr Text;                    // char* — UTF-8 transcribed text
    IntPtr AudioData;               // float* — corresponding audio samples
    nuint AudioDataCount;           // Number of audio samples
    float StartTime;                // Start time in seconds
    float Duration;                 // Duration in seconds
    ulong Id;                       // Unique line identifier
    sbyte IsComplete;               // 1 if the line is finalized
    sbyte IsUpdated;                // 1 if anything changed since last call
    sbyte IsNew;                    // 1 if this line was just created
    sbyte HasTextChanged;           // 1 if the text was modified
    sbyte HasSpeakerId;             // 1 if speaker diarization is available
    ulong SpeakerId;                // Speaker identifier
    uint SpeakerIndex;              // Sequential speaker index (0, 1, 2...)
    uint LastTranscriptionLatencyMs;// Latency of last transcription in ms
}
```

### ModelArch

Model architecture enum passed to `LoadTranscriberFromFiles`:

```csharp
enum ModelArch : uint
{
    Tiny = 0,
    Base = 1,
    TinyStreaming = 2,
    BaseStreaming = 3,
    SmallStreaming = 4,
    MediumStreaming = 5,
}
```

The architecture is determined from the model directory name (e.g., `medium-streaming-en` maps to `MediumStreaming`).

## Usage Pattern

The typical streaming flow:

```
LoadTranscriberFromFiles  →  handle
CreateStream(handle)      →  stream
StartStream(handle, stream)
loop:
    AddAudioToStream(handle, stream, samples...)
    TranscribeStream(handle, stream)  →  lines[]
    for each line: check IsNew, HasTextChanged, IsComplete
StopStream(handle, stream)
TranscribeStream(handle, stream)      →  final lines
FreeStream(handle, stream)
FreeTranscriber(handle)
```

## Thread Safety

**The native library is NOT thread-safe**, even when using different transcriber or stream handles. All calls to the native library must be serialized. The wrapper uses a static lock:

```csharp
private static readonly object s_nativeLock = new();

// All native calls are wrapped:
lock (s_nativeLock)
{
    var result = AddAudioToStream(...);
    CheckError(result);
}
```

This means that when two transcriber instances exist (e.g., one for microphone and one for system audio), their native calls are interleaved but never concurrent. This is correct — the library crashes with `STATUS_ACCESS_VIOLATION (0xC0000005)` if called concurrently.

## Error Handling

All functions that return `int` use negative values for errors. The wrapper provides:

```csharp
// Throws MoonshineNativeException if result < 0
MoonshineNativeApi.CheckError(result);

// Get human-readable error message
string msg = MoonshineNativeApi.GetErrorString(errorCode);
```

## Library Resolution

`MoonshineLibraryResolver.Register()` must be called once before any native API use. It registers a `NativeLibrary.SetDllImportResolver` that searches:

1. **Application directory** — for bundled deployments
2. **Python user packages** — `%APPDATA%/Python/Python3xx/site-packages/moonshine_voice/` (Windows) or `~/.local/lib/python3.xx/site-packages/moonshine_voice/` (Linux/macOS)
3. **Python global packages** — `%LOCALAPPDATA%/Programs/Python/Python3xx/Lib/site-packages/moonshine_voice/` (Windows)
4. **System paths** — `/usr/local/lib`, `/usr/lib` (Linux/macOS)

Searches Python 3.10 through 3.13.

## Key Implementation Notes

- **Memory ownership**: The `TranscriptC` pointer returned by `TranscribeStream` is owned by the native library. Do not free it. It remains valid until the next call to `TranscribeStream` or `FreeStream`.
- **Audio pinning**: When passing `float[]` to native code, the array must be pinned with `GCHandle.Alloc(samples, GCHandleType.Pinned)` to prevent the GC from relocating it during the native call.
- **Line IDs are `ulong`**: These can exceed JavaScript's `Number.MAX_SAFE_INTEGER` (2^53-1), so they must be serialized as strings when sent to browser clients.
- **Internal resampling**: The native library resamples audio internally to 16kHz (the model's native rate). You can pass audio at any sample rate and specify it in the `sampleRate` parameter.
- **Change tracking flags**: Each `TranscribeStream` call returns the full set of lines, but only lines with `IsUpdated=1` or `IsNew=1` need processing. `HasTextChanged` distinguishes text updates from metadata-only updates.

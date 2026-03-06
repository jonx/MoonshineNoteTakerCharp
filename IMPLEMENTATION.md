# Implementation Notes

This document describes the key implementation choices, challenges, and results from porting [MoonshineNoteTaker](https://github.com/moonshine-ai/MoonshineNoteTaker) from Swift/macOS to C#/.NET.

## Why this port?

The original app is a macOS-only Swift application using SwiftUI, ScreenCaptureKit, and AVFoundation. This port makes it cross-platform (Windows, macOS, Linux) by replacing Apple-specific frameworks with cross-platform equivalents, while keeping the same core functionality: record audio, transcribe in real-time, and edit the transcript.

## Architecture Choices

### Browser UI instead of native desktop UI

The original uses SwiftUI. Instead of choosing a single .NET GUI framework (WPF, Avalonia, MAUI), we went with a browser-based UI served by ASP.NET. This gives us:

- Zero UI framework dependencies
- Works on any OS with a browser
- Real-time updates via SignalR (WebSocket-based)
- Simple vanilla HTML/CSS/JS — no build tools, no npm

The trade-off is that it requires a running web server, but for a local tool this is fine.

### P/Invoke to native Moonshine library instead of pure ONNX

This was the most significant pivot during development.

**First approach (failed):** We initially tried to run the Moonshine ONNX models directly using ONNX Runtime for .NET. This required reimplementing the entire streaming inference pipeline in C#:

- 5 separate ONNX models (frontend, encoder, decoder_kv, cross_kv, adapter)
- Complex streaming state management (KV caches, chunked audio, overlapping windows)
- BPE tokenizer with a proprietary binary format
- Beam search / greedy decoding

The result: the pure-ONNX approach produced repetitive garbage output ("Try. Try. Try.") because the streaming protocol — how audio chunks are windowed, how KV caches are managed between inference calls, how partial results are merged — is complex and undocumented.

**Second approach (succeeded):** The Moonshine Voice project ships an MIT-licensed native C library (`moonshine.dll` / `libmoonshine.so`) that handles all of this correctly. We switched to calling it via P/Invoke (`LibraryImport` with source generators). The native library:

- Manages the streaming state machine internally
- Handles audio resampling, windowing, and overlap
- Returns structured transcript data with line management (new/updated/completed flags)
- Produces high-quality output matching the original Swift app

The C API surface is small (12 functions) and the P/Invoke bindings are straightforward.

### SDL2 for audio

The original uses AVFoundation (macOS-only). SDL2 is cross-platform and has .NET bindings via the `ppy.SDL2-CS` NuGet package. We use it for:

- Microphone capture (48kHz float32 mono via callback)
- Audio playback (48kHz float32 mono via callback)
- Device enumeration

**Caveat:** SDL2 cannot capture system/loopback audio. The original app uses ScreenCaptureKit for this. Implementing system audio capture would require platform-specific code (WASAPI on Windows, PulseAudio on Linux, ScreenCaptureKit on macOS). This is not yet implemented.

### SignalR for real-time communication

The browser UI receives transcript updates via SignalR (WebSocket transport). This provides:

- Push-based updates (server sends new text as soon as it's available)
- Automatic reconnection
- Typed event handling (RecordingStarted, TranscriptUpdate, PlaybackHighlight, etc.)

## Challenges and Solutions

### 1. JavaScript integer precision loss (the "single line" bug)

**Problem:** The native Moonshine library assigns line IDs as `uint64` values (e.g., `7343959307115377584`). These exceed JavaScript's `Number.MAX_SAFE_INTEGER` (2^53 - 1). When SignalR serializes these as JSON numbers, JavaScript loses precision on the last digits. All line IDs (which differ only in the last digit) mapped to the same value, so the UI only ever showed one line.

**Solution:** Serialize `LineId` as a string in the SignalR payload: `LineId = evt.LineId.ToString()`. The JavaScript side already used `.toString()` for DOM lookups, so no frontend changes were needed.

### 2. SDL2-CS null string crash

**Problem:** The `ppy.SDL2-CS` NuGet package's `SDL_OpenAudioDevice(string device, ...)` binding crashes with `NullReferenceException` when passed `null` for the default device name (the underlying `Utf8Size` helper doesn't handle null).

**Solution:** Explicitly query the default device name via `SDL_GetAudioDeviceName(0, ...)` and pass that instead of null. Applied to both mic capture and playback.

### 3. Audio pipeline: sample rate management

**Pipeline:** SDL2 captures at 48kHz -> RecordingOrchestrator stores at 48kHz (document audio) -> Transcriber receives at 48kHz -> Native library expects 16kHz

The transcriber internally resamples from 48kHz to 16kHz (the model's native rate) using linear interpolation before feeding audio to the native library. Sample rates are passed explicitly through the pipeline to avoid silent mismatches.

### 4. Native library resolution at runtime

**Problem:** The Moonshine native library (`moonshine.dll`) is installed as part of the Python `moonshine-voice` package, not as a system library or NuGet dependency.

**Solution:** `MoonshineLibraryResolver` registers a `NativeLibrary.SetDllImportResolver` that searches:
1. The application directory
2. Python package installation paths for Python 3.10-3.13 (`site-packages/moonshine_voice/assets/`)

## Results

The port successfully replicates the core functionality of the original Swift app:

- **Real-time transcription** works with sub-second latency, matching the original app's behavior
- **Multi-line output** — the native library segments speech into natural lines (~5-10 seconds each), with lines appearing as `LineStarted`, updating via `LineTextChanged`, and finalizing via `LineCompleted`
- **Audio import** — WAV files can be transcribed by dropping them onto the UI
- **Playback with highlighting** — recorded audio plays back with the corresponding transcript line highlighted
- **Cross-platform** — tested on Windows; should work on macOS and Linux with SDL2 and Moonshine native library installed

### System audio capture

System audio loopback is implemented per-platform via `SystemAudioCaptureFactory`:

| Platform | Implementation | Dependencies | Status |
|----------|---------------|-------------|--------|
| Windows | WASAPI loopback via raw COM P/Invoke | None (built into Windows) | **Tested, working** |
| Linux | PulseAudio simple API (`libpulse-simple`) | `libpulse-dev` package | Untested |
| macOS | BlackHole virtual audio device + ffmpeg | `brew install blackhole-2ch ffmpeg` | Untested |

The Windows implementation captures directly from the default render device's loopback stream using WASAPI COM interfaces. Key implementation details:

- Uses polling mode (`GetNextPacketSize` + `Thread.Sleep(10)`) rather than event-driven mode for reliability
- Struct packing (`Pack = 1`) is critical for `WAVEFORMATEX` / `WAVEFORMATEXTENSIBLE` to match native Windows layout
- Handles both IEEE float and 32-bit integer PCM audio formats
- Each audio source (mic, system) uses a separate transcriber instance to prevent interleaved audio corruption
- All native Moonshine library calls are serialized via a static lock — the library is not thread-safe for concurrent calls

The Linux implementation connects to PulseAudio's monitor source (auto-detected via `pactl`). macOS lacks a built-in loopback API, so it relies on BlackHole (free, open-source virtual audio driver) with ffmpeg for format conversion. **The Linux and macOS implementations have not been tested** — they compile and follow the expected platform APIs, but may require fixes for real-world use.

### Speaker diarization

The "Show speaker IDs" setting is currently disabled in the UI. The native Moonshine library exposes `HasSpeakerId` and `SpeakerIndex` fields in its transcript output, and the code propagates these through to the frontend, but the current streaming models (`tiny-streaming-en`, `small-streaming-en`, `medium-streaming-en`) do not produce speaker diarization data. The feature is wired end-to-end and will activate if a diarization-capable model is used in the future.

### What's not ported yet

- **SwiftUI-style rich editing** — the browser contenteditable div is functional but simpler than the original's NSTextView integration

### Code size comparison

| | Original (Swift) | Port (C#) |
|---|---|---|
| Source files | ~14 | ~25 |
| Lines of code (app) | ~3,500 | ~2,500 |
| Lines of code (tests) | 0 | ~100 |
| UI framework | SwiftUI | Vanilla HTML/CSS/JS |
| Transcription | Native (direct) | Native (P/Invoke) |
| Audio | AVFoundation + ScreenCaptureKit | SDL2 + WASAPI/PulseAudio/BlackHole |

The C# port is somewhat smaller because it delegates more to the native library (no ONNX pipeline code, no tokenizer) and uses a simpler UI approach.

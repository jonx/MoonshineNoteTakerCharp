# Moonshine Note Taker (C#)

A cross-platform audio recorder and real-time transcriber, ported from the [original macOS Swift app](https://github.com/moonshine-ai/MoonshineNoteTaker) by [Moonshine AI](https://github.com/moonshine-ai). Records speech, transcribes it in real-time using on-device AI (Moonshine Voice models), and lets you edit the transcript — all offline, no cloud required.

See [IMPLEMENTATION.md](IMPLEMENTATION.md) for technical details on the port: architecture choices, challenges encountered, and how they were solved.

## What it does

- **Live transcription** — Click Record and speak. Text appears in real-time as sentences are recognized.
- **File import** — Drop a WAV file onto the UI to transcribe existing audio.
- **Playback with highlighting** — Play back recorded audio with synchronized line highlighting.
- **Edit in place** — The transcript is editable. Fix mistakes inline.
- **Export** — Save as SRT captions or WAV audio.
- **Fully offline** — All processing happens on your machine. No data leaves your computer.

## Architecture

```
Browser UI (HTML/JS)  <--SignalR-->  ASP.NET Backend (C#)
                                        |
                    +-------------------+-------------------+
                    |                   |                   |
               SDL2 Audio       Moonshine Native       TranscriptDocument
            (mic + playback)    (C library, P/Invoke)   (data model + I/O)
```

- **Frontend**: Vanilla HTML/CSS/JS with a contenteditable transcript editor and SignalR client
- **Backend**: ASP.NET Minimal API with SignalR for real-time transcript streaming
- **Audio**: SDL2 for cross-platform microphone capture and playback
- **Transcription**: Moonshine Voice native C library via P/Invoke ([moonshine-ai/moonshine](https://github.com/moonshine-ai/moonshine), MIT licensed)
- **Export**: WAV audio, SRT captions

### Moonshine Voice Library

The transcription engine is the **Moonshine Voice** native C library, developed by [Useful Sensors](https://usefulsensors.com/). It provides:

- On-device speech-to-text using ONNX Runtime for inference
- Streaming transcription with sub-second latency
- Speaker diarization fields (not yet active in current streaming models)
- BPE tokenizer with 32,768 tokens

The native library (`moonshine.dll` / `libmoonshine.so` / `libmoonshine.dylib`) is installed via `pip install moonshine-voice` and automatically resolved at runtime from the Python package's `site-packages/moonshine_voice/` directory. The app uses the C API (header version 20000) via P/Invoke.

Models are quantized ONNX files downloaded from Moonshine's CDN. Each model consists of 5 ONNX components (encoder, decoder, frontend, adapter, cross-KV) plus a streaming config and tokenizer.

## Platform Setup

### Windows

```powershell
# 1. Install .NET 9 SDK
#    Download from https://dotnet.microsoft.com/download/dotnet/9.0

# 2. Install SDL2 (for microphone capture and playback)
choco install sdl2
# Or download SDL2.dll from https://github.com/libsdl-org/SDL/releases

# 3. Install Moonshine Voice (transcription engine)
pip install moonshine-voice

# 4. Clone and build
git clone https://github.com/jonx/MoonshineNoteTakerCharp.git
cd MoonshineNoteTakerCharp
dotnet build

# 5. Download a transcription model (see "Available models" below)
dotnet run --project src/MoonshineNoteTaker.Web
# In another terminal:
curl -X POST http://localhost:5000/api/models/download/medium-streaming-en
```

System audio capture uses **WASAPI loopback** — works out of the box, no extra setup needed. Check "Record system audio" in Settings. **Tested and working.**

### macOS

```bash
# 1. Install .NET 9 SDK
brew install dotnet-sdk

# 2. Install SDL2
brew install sdl2

# 3. Install Moonshine Voice
pip3 install moonshine-voice

# 4. Install BlackHole for system audio capture (optional)
brew install blackhole-2ch
# Then open Audio MIDI Setup, create a Multi-Output Device combining
# your speakers + BlackHole 2ch, and set it as the default output.
# The app will automatically detect BlackHole for system audio capture.

# 5. Install ffmpeg (needed for system audio routing through BlackHole)
brew install ffmpeg

# 6. Clone and build
git clone https://github.com/jonx/MoonshineNoteTakerCharp.git
cd MoonshineNoteTakerCharp
dotnet build

# 7. Download a transcription model (see "Available models" below)
dotnet run --project src/MoonshineNoteTaker.Web
# In another terminal:
curl -X POST http://localhost:5000/api/models/download/medium-streaming-en
```

System audio capture on macOS requires **BlackHole** (free, open source virtual audio driver) and **ffmpeg** (for capturing audio from the BlackHole device). Both are installed via Homebrew in the steps above. Without BlackHole, only microphone capture is available. **Not yet tested** — the implementation follows the expected APIs but may need fixes.

### Linux (Debian/Ubuntu)

```bash
# 1. Install .NET 9 SDK
#    Follow https://learn.microsoft.com/en-us/dotnet/core/install/linux-ubuntu
#    Or: sudo apt install dotnet-sdk-9.0

# 2. Install SDL2
sudo apt install libsdl2-dev

# 3. Install PulseAudio development libraries (for system audio capture)
sudo apt install libpulse-dev

# 4. Install Python and Moonshine Voice
sudo apt install python3-pip
pip3 install moonshine-voice

# 5. Clone and build
git clone https://github.com/jonx/MoonshineNoteTakerCharp.git
cd MoonshineNoteTakerCharp
dotnet build

# 6. Download a transcription model (see "Available models" below)
dotnet run --project src/MoonshineNoteTaker.Web
# In another terminal:
curl -X POST http://localhost:5000/api/models/download/medium-streaming-en
```

System audio capture uses **PulseAudio monitor sources** — works out of the box on most desktop Linux distributions. The app automatically finds the default sink's monitor source. For PipeWire-based systems, the PulseAudio compatibility layer (`pipewire-pulse`) is required (usually installed by default). **Not yet tested** — the implementation follows the expected APIs but may need fixes.

### Linux (Fedora/RHEL)

```bash
sudo dnf install dotnet-sdk-9.0 SDL2-devel pulseaudio-libs-devel python3-pip
pip3 install moonshine-voice
```

### Linux (Arch)

```bash
sudo pacman -S dotnet-sdk sdl2 libpulse python-pip
pip install moonshine-voice
```

## Running the App

```bash
dotnet run --project src/MoonshineNoteTaker.Web
```

Open `http://localhost:5000` in your browser.

Use `--Port=<number>` to change the port if 5000 is in use.

### Available models

All models are English-only, streaming-capable, and run entirely on-device. You can switch between them in Settings without restarting the app — the selected model is used for the next recording session.

| Model | Parameters | Download Size | Speed | Accuracy (WER) |
|-------|-----------|--------------|-------|-----------------|
| `medium-streaming-en` | 245M | ~300 MB | Good | Best (6.65%) |
| `small-streaming-en` | 123M | ~150 MB | Fast | Good (7.84%) |
| `tiny-streaming-en` | 34M | ~40 MB | Fastest | Fair (12.00%) |

WER = Word Error Rate on LibriSpeech test-clean (lower is better). The **medium** model is selected by default. Use the **tiny** model on lower-end hardware for real-time performance, or the **small** model for a good balance.

To download a model:
```bash
# Start the app first, then in another terminal:
curl -X POST http://localhost:5000/api/models/download/medium-streaming-en
curl -X POST http://localhost:5000/api/models/download/small-streaming-en
curl -X POST http://localhost:5000/api/models/download/tiny-streaming-en
```

Or download all three and switch between them in the Settings panel.

## Project Structure

```
MoonshineNoteTaker-charp/
├── src/
│   ├── MoonshineNoteTaker.Core/           # Data models, interfaces, exporters
│   │   ├── Models/                        # TranscriptLine, RecordingBlock, TranscriptDocument
│   │   ├── Audio/                         # IAudioCapture, IAudioPlayer, WavHelper, Resampler
│   │   ├── Export/                        # SRT exporter
│   │   └── Services/                      # ITranscriber, RecordingOrchestrator, BundleIO
│   ├── MoonshineNoteTaker.Transcription/  # Transcription engine
│   │   ├── Native/                        # P/Invoke bindings for moonshine.dll
│   │   │   ├── MoonshineNativeApi.cs      # C API function imports + struct definitions
│   │   │   ├── NativeMoonshineTranscriber.cs  # ITranscriber implementation
│   │   │   └── MoonshineLibraryResolver.cs    # Runtime native library resolution
│   │   └── ModelDownloader.cs             # Downloads models from Moonshine CDN
│   ├── MoonshineNoteTaker.Audio/          # Audio capture and playback
│   │   ├── Sdl2/                          # SDL2 microphone + playback
│   │   └── Platform/                      # System audio loopback (WASAPI/PulseAudio/CoreAudio)
│   └── MoonshineNoteTaker.Web/            # ASP.NET web host
│       ├── Hubs/TranscriptHub.cs          # SignalR real-time communication
│       ├── RecordingService.cs            # Orchestration singleton
│       ├── Program.cs                     # App entry point + API routes
│       └── wwwroot/                       # Browser UI (HTML/CSS/JS)
└── tests/
    └── MoonshineNoteTaker.Tests/          # xUnit tests
```

## Status

- [x] Live microphone recording with real-time transcription
- [x] Multi-line transcript display (lines created by the model based on speech patterns)
- [x] Audio file import (drag-and-drop or browse)
- [x] Playback with line highlighting
- [x] Inline text editing
- [x] SRT and WAV export
- [x] Model download from CDN
- [x] Graceful shutdown and port conflict handling
- [ ] Speaker diarization display (wired end-to-end, but current streaming models don't produce speaker data)
- [x] Document save/load (.transcript bundle)
- [x] System audio loopback capture
  - **Windows (WASAPI)**: Tested, working
  - **Linux (PulseAudio)**: Implemented, untested
  - **macOS (BlackHole+ffmpeg)**: Implemented, untested

## License

MIT — same as the [original project](https://github.com/moonshine-ai/MoonshineNoteTaker/blob/main/LICENSE.txt). See [LICENSE](LICENSE).

## Author

John Knipper — [code@jkn.me](mailto:code@jkn.me) — [github.com/jonx](https://github.com/jonx)

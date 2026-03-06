using Microsoft.AspNetCore.SignalR;
using MoonshineNoteTaker.Audio.Platform;
using MoonshineNoteTaker.Audio.Sdl2;
using MoonshineNoteTaker.Core.Audio;
using MoonshineNoteTaker.Core.Models;
using MoonshineNoteTaker.Core.Services;
using MoonshineNoteTaker.Transcription;
using MoonshineNoteTaker.Transcription.Native;
using MoonshineNoteTaker.Web.Hubs;

namespace MoonshineNoteTaker.Web;

/// <summary>
/// Singleton service that owns the document, transcriber, and audio devices.
/// Bridges between the SignalR hub and the core libraries.
/// </summary>
public sealed class RecordingService : IDisposable
{
    private readonly IHubContext<TranscriptHub> _hubContext;
    private readonly ILogger<RecordingService> _logger;

    private TranscriptDocument _document = new();
    private RecordingOrchestrator? _orchestrator;
    private ITranscriber? _micTranscriber;
    private ITranscriber? _systemTranscriber;
    private Sdl2AudioPlayer? _player;
    private Timer? _playbackSyncTimer;
    private string _activeModelName;
    private readonly string _modelsBaseDir;

    public string ActiveModelName => _activeModelName;

    public RecordingService(IHubContext<TranscriptHub> hubContext, ILogger<RecordingService> logger, IConfiguration config)
    {
        _hubContext = hubContext;
        _logger = logger;
        _modelsBaseDir = Path.Combine(AppContext.BaseDirectory, "models");
        _activeModelName = config.GetValue<string>("MoonshineModel") ?? "medium-streaming-en";
    }

    public async Task StartAsync(bool captureMic, bool captureSystem)
    {
        var modelPath = Path.Combine(_modelsBaseDir, _activeModelName);
        bool modelExists = Directory.Exists(modelPath);

        PushLog("info", $"Starting session: mic={captureMic} system={captureSystem} model={_activeModelName}");

        if (!modelExists)
        {
            _logger.LogWarning("Model path not found: {Path}. Transcription will not work.", modelPath);
            PushLog("warn", $"Model not found at {modelPath}");
        }

        // Create separate transcriber per audio source so their streams don't interleave
        if (captureMic && modelExists)
        {
            PushLog("info", "Initializing mic transcriber...");
            var micT = new NativeMoonshineTranscriber();
            micT.OnTranscriptEvent += HandleTranscriptEvent;
            micT.OnLog += (level, msg) => PushLog(level, $"[mic] {msg}");
            _micTranscriber = micT;
            await _micTranscriber.InitializeAsync(modelPath);
            PushLog("info", "Mic transcriber ready");
        }

        if (captureSystem && modelExists)
        {
            PushLog("info", "Initializing system audio transcriber...");
            var sysT = new NativeMoonshineTranscriber();
            sysT.OnTranscriptEvent += HandleTranscriptEvent;
            sysT.OnLog += (level, msg) => PushLog(level, $"[sys] {msg}");
            _systemTranscriber = sysT;
            await _systemTranscriber.InitializeAsync(modelPath);
            PushLog("info", "System audio transcriber ready");
        }

        // Set up capture devices
        IAudioCapture? mic = captureMic ? new Sdl2MicCapture() : null;
        IAudioCapture? system = null;
        if (captureSystem)
        {
            try
            {
                PushLog("info", "Creating system audio capture device...");
                system = SystemAudioCaptureFactory.Create();
                PushLog("info", $"System audio capture: {system.GetType().Name}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Failed to create system audio capture: {Error}. Continuing with mic only.", ex.Message);
                PushLog("error", $"System audio capture failed: {ex.Message}");
            }
        }

        _orchestrator = new RecordingOrchestrator(_document, _micTranscriber, _systemTranscriber, mic, system);
        await _orchestrator.StartAsync();
        PushLog("info", "Recording started");
    }

    public async Task StopAsync()
    {
        PushLog("info", "Stopping session...");

        if (_orchestrator is not null)
        {
            PushLog("info", "Stopping audio capture...");
            await _orchestrator.StopAsync();
            _orchestrator.Dispose();
            _orchestrator = null;
        }

        if (_micTranscriber is not null)
        {
            PushLog("info", "Stopping mic transcriber...");
            await _micTranscriber.StopAsync();
            _micTranscriber.Dispose();
            _micTranscriber = null;
        }

        if (_systemTranscriber is not null)
        {
            PushLog("info", "Stopping system audio transcriber...");
            await _systemTranscriber.StopAsync();
            _systemTranscriber.Dispose();
            _systemTranscriber = null;
        }

        PushLog("info", "Session stopped");
    }

    public void StartPlayback(long? startOffset, long? endOffset)
    {
        StopPlayback();

        _player = new Sdl2AudioPlayer();

        _player.OnEvent += evt =>
        {
            if (evt == AudioPlayerEvent.PlaybackReachedEnd)
                StopPlaybackSyncTimer();
            _ = _hubContext.Clients.All.SendAsync("PlaybackEvent", evt.ToString());
        };

        _player.Play(
            (offset, length) => _document.GetMixedAudio(offset, length),
            startOffset ?? 0,
            endOffset);

        // Start periodic sync timer to highlight current line during playback
        StartPlaybackSyncTimer();
    }

    public void StopPlayback()
    {
        StopPlaybackSyncTimer();
        _player?.Stop();
        _player?.Dispose();
        _player = null;
    }

    private void StartPlaybackSyncTimer()
    {
        _playbackSyncTimer?.Dispose();
        _playbackSyncTimer = new Timer(PlaybackSyncTick, null, 0, 200); // 5 Hz updates
    }

    private void StopPlaybackSyncTimer()
    {
        _playbackSyncTimer?.Dispose();
        _playbackSyncTimer = null;
    }

    private void PlaybackSyncTick(object? state)
    {
        if (_player is not { IsPlaying: true }) return;

        var sampleOffset = _player.CurrentSampleOffset;
        var sessionStart = _document.SessionStartTime;
        if (sessionStart is null) return;

        // Convert sample offset (48kHz) to a DateTime
        var playbackTime = sessionStart.Value.AddSeconds(sampleOffset / 48000.0);
        var lineIds = _document.GetLineIdsForTime(playbackTime);

        _ = _hubContext.Clients.All.SendAsync("PlaybackHighlight", lineIds);
    }

    public void UpdateLineText(ulong lineId, string newText)
    {
        var line = _document.Lines.FirstOrDefault(l => l.Id == lineId);
        if (line is not null)
        {
            line.Text = newText;
            _document.LineIdsNeedingRendering[lineId] = false; // Client already has this
        }
    }

    public void SaveDocument(string path)
    {
        TranscriptBundleIO.Save(_document, path);
    }

    public void LoadDocument(string path)
    {
        _document = TranscriptBundleIO.Load(path);
        // Push full document to clients
        var lines = _document.Lines.Select(l => new
        {
            Id = l.Id.ToString(),
            l.Text,
            StartTime = l.StartTime.ToString("o"),
            Duration = l.Duration.TotalSeconds,
            Source = l.Source.ToString(),
            l.HasSpeakerId,
            l.SpeakerIndex
        });
        _ = _hubContext.Clients.All.SendAsync("DocumentLoaded", lines);
    }

    public IReadOnlyList<AudioDeviceInfo> GetMicDevices()
    {
        using var mic = new Sdl2MicCapture();
        return mic.GetDevices();
    }

    public async Task ImportAudioAsync(Stream audioStream)
    {
        var (samples, sampleRate) = WavHelper.ReadWavWithFormat(audioStream);
        if (samples.Length == 0)
            throw new InvalidOperationException("No audio data found in file.");

        _logger.LogInformation("Importing {Samples} samples at {Rate}Hz ({Duration:F1}s)",
            samples.Length, sampleRate, samples.Length / (double)sampleRate);

        using var transcriber = new NativeMoonshineTranscriber();
        transcriber.OnTranscriptEvent += HandleTranscriptEvent;
        await transcriber.InitializeAsync(Path.Combine(_modelsBaseDir, _activeModelName));

        int chunkSize = sampleRate / 10; // 0.1s chunks
        for (int i = 0; i < samples.Length; i += chunkSize)
        {
            int remaining = Math.Min(chunkSize, samples.Length - i);
            await transcriber.AddImportedAudioAsync(samples.AsMemory(i, remaining), sampleRate);
        }

        await transcriber.StopAsync();
    }

    public void SetActiveModel(string modelName) => _activeModelName = modelName;

    public TranscriptDocument GetDocument() => _document;

    private void HandleTranscriptEvent(TranscriptEvent evt)
    {
        if (evt.Type == TranscriptEventType.Error)
        {
            _logger.LogError("Transcription error: {Error}", evt.ErrorMessage);
            return;
        }

        // Update document
        var line = _document.Lines.FirstOrDefault(l => l.Id == evt.LineId);
        if (line is null)
        {
            line = new TranscriptLine
            {
                Id = evt.LineId,
                Text = evt.Text,
                StartTime = DateTime.UtcNow,
                Source = evt.Source,
                HasSpeakerId = evt.HasSpeakerId,
                SpeakerIndex = evt.SpeakerIndex
            };
            _document.AddOrUpdateLine(line);
        }
        else
        {
            line.Text = evt.Text;
            line.HasSpeakerId = evt.HasSpeakerId;
            line.SpeakerIndex = evt.SpeakerIndex;
            _document.LineIdsNeedingRendering[line.Id] = true;
        }

        // Push to browser via SignalR
        // LineId is ulong — must send as string to avoid JavaScript precision loss (>2^53)
        _ = _hubContext.Clients.All.SendAsync("TranscriptUpdate", new
        {
            Type = evt.Type.ToString(),
            LineId = evt.LineId.ToString(),
            evt.Text,
            Source = evt.Source.ToString(),
            evt.HasSpeakerId,
            evt.SpeakerIndex
        });
    }

    private void PushLog(string level, string message)
    {
        _ = _hubContext.Clients.All.SendAsync("ServerLog", level, message);
    }

    public void Dispose()
    {
        StopPlaybackSyncTimer();
        _orchestrator?.Dispose();
        _micTranscriber?.Dispose();
        _systemTranscriber?.Dispose();
        _player?.Dispose();
    }
}

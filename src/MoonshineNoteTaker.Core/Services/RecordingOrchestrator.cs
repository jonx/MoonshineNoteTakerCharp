using System.Threading.Channels;
using MoonshineNoteTaker.Core.Audio;
using MoonshineNoteTaker.Core.Models;

namespace MoonshineNoteTaker.Core.Services;

/// <summary>
/// Orchestrates recording sessions: captures audio, feeds transcriber, stores in document.
/// </summary>
public sealed class RecordingOrchestrator : IDisposable
{
    private readonly TranscriptDocument _document;
    private readonly IAudioCapture? _micCapture;
    private readonly IAudioCapture? _systemCapture;
    private readonly ITranscriber? _micTranscriber;
    private readonly ITranscriber? _systemTranscriber;
    private CancellationTokenSource? _cts;
    private Channel<AudioChunk>? _audioChannel;
    private Task? _processingTask;

    public bool IsRecording { get; private set; }

    public RecordingOrchestrator(
        TranscriptDocument document,
        ITranscriber? micTranscriber,
        ITranscriber? systemTranscriber,
        IAudioCapture? micCapture = null,
        IAudioCapture? systemCapture = null)
    {
        _document = document;
        _micTranscriber = micTranscriber;
        _systemTranscriber = systemTranscriber;
        _micCapture = micCapture;
        _systemCapture = systemCapture;
    }

    public async Task StartAsync()
    {
        if (IsRecording) return;
        IsRecording = true;

        _cts = new CancellationTokenSource();
        _document.StartSession();

        _audioChannel = Channel.CreateUnbounded<AudioChunk>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        // Start capture sources (system audio failure should not prevent mic recording)
        if (_micCapture is not null)
            await _micCapture.StartAsync(_audioChannel.Writer, _cts.Token);
        if (_systemCapture is not null)
        {
            try
            {
                await _systemCapture.StartAsync(_audioChannel.Writer, _cts.Token);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Orchestrator] System audio capture failed to start: {ex.Message}");
            }
        }

        // Process incoming audio chunks (reads until cancelled or channel completed)
        _processingTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var chunk in _audioChannel.Reader.ReadAllAsync(_cts.Token))
                {
                    // Resample to 48kHz if needed
                    var samples = chunk.Samples;
                    var sourceRate = chunk.Type == AudioCaptureType.Microphone
                        ? _micCapture?.SampleRate ?? 48000
                        : _systemCapture?.SampleRate ?? 48000;

                    if (sourceRate != RecordingBlock.SampleRate)
                        samples = AudioResampler.Resample(samples, sourceRate, RecordingBlock.SampleRate);

                    // Store in document
                    if (chunk.Type == AudioCaptureType.Microphone)
                    {
                        _document.AddMicAudio(samples);
                        if (_micTranscriber is not null)
                            await _micTranscriber.AddAudioAsync(samples, chunk.Type, RecordingBlock.SampleRate);
                    }
                    else
                    {
                        _document.AddSystemAudio(samples);
                        if (_systemTranscriber is not null)
                            await _systemTranscriber.AddAudioAsync(samples, chunk.Type, RecordingBlock.SampleRate);
                    }
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    public async Task StopAsync()
    {
        if (!IsRecording) return;

        // 1. Stop capture sources so no new audio is produced
        if (_micCapture is not null) await _micCapture.StopAsync();
        if (_systemCapture is not null) await _systemCapture.StopAsync();

        // 2. Cancel the processing loop immediately (don't drain — user wants to stop now)
        _cts?.Cancel();

        // 3. Wait briefly for the processing task to exit
        if (_processingTask is not null)
        {
            try { await _processingTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { }
            _processingTask = null;
        }

        _audioChannel?.Writer.TryComplete();
        _cts?.Dispose();
        _cts = null;

        _document.EndSession();
        IsRecording = false;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _micCapture?.Dispose();
        _systemCapture?.Dispose();
    }
}

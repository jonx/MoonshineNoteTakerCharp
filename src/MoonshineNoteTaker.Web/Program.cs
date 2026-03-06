using System.Net;
using System.Runtime.InteropServices;
using MoonshineNoteTaker.Transcription;
using MoonshineNoteTaker.Web;
using MoonshineNoteTaker.Web.Hubs;

var builder = WebApplication.CreateBuilder(args);

// Configure Kestrel to handle port-in-use gracefully
var port = builder.Configuration.GetValue("Port", 5000);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, port, listenOptions =>
    {
        // Will throw AddressInUseException if port is taken — caught below
    });
});

builder.Services.AddSignalR();
builder.Services.AddSingleton<RecordingService>();

WebApplication app;
try
{
    app = builder.Build();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Failed to start: {ex.Message}");
    return;
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapHub<TranscriptHub>("/hub/transcript");

// Model management endpoints
app.MapGet("/api/models", (RecordingService svc) =>
{
    var modelsDir = Path.Combine(AppContext.BaseDirectory, "models");
    return new
    {
        ActiveModel = svc.ActiveModelName,
        Models = ModelDownloader.AvailableModels.Values.Select(m => new
        {
            m.Name,
            m.DisplayName,
            m.Description,
            IsDownloaded = ModelDownloader.IsModelComplete(Path.Combine(modelsDir, m.Name))
        })
    };
});

app.MapPost("/api/models/switch/{modelName}", (string modelName, RecordingService svc) =>
{
    if (!ModelDownloader.AvailableModels.ContainsKey(modelName))
        return Results.BadRequest($"Unknown model: {modelName}");

    var modelDir = Path.Combine(AppContext.BaseDirectory, "models", modelName);
    if (!ModelDownloader.IsModelComplete(modelDir))
        return Results.BadRequest($"Model not downloaded: {modelName}. Download it first.");

    svc.SetActiveModel(modelName);
    return Results.Ok(new { ActiveModel = modelName });
});

app.MapPost("/api/models/download/{modelName}", async (string modelName, HttpContext ctx) =>
{
    var modelPath = Path.Combine(AppContext.BaseDirectory, "models", modelName);
    var progress = new Progress<(string file, double percent)>(p =>
    {
        Console.WriteLine($"  Downloading {p.file}: {p.percent:F0}%");
    });

    try
    {
        await ModelDownloader.DownloadModelAsync(modelName, modelPath, progress, ctx.RequestAborted);
        return Results.Ok(new { ModelPath = modelPath, Success = true });
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message);
    }
});

// System info endpoint
app.MapGet("/api/info", () =>
{
    return new
    {
        App = "Moonshine Note Taker",
        Runtime = RuntimeInformation.FrameworkDescription,
        OS = $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})",
        NativeLibrary = new
        {
            Name = "moonshine-voice",
            HeaderVersion = MoonshineInfo.HeaderVersion,
            LoadedVersion = MoonshineInfo.GetNativeVersion(),
            Source = "pip install moonshine-voice (MIT, github.com/moonshine-ai/moonshine)"
        },
        Inference = "ONNX Runtime (bundled in native library)",
        Tokenizer = "BPE, 32768 tokens",
        AudioCapture = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "WASAPI Loopback + SDL2"
            : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "PulseAudio + SDL2"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "BlackHole/ffmpeg + SDL2"
            : "SDL2"
    };
});

// REST endpoints for file operations
app.MapGet("/api/document/lines", (RecordingService svc) =>
{
    var doc = svc.GetDocument();
    return doc.Lines.Select(l => new
    {
        Id = l.Id.ToString(),
        l.Text,
        StartTime = l.StartTime.ToString("o"),
        Duration = l.Duration.TotalSeconds,
        Source = l.Source.ToString(),
        l.HasSpeakerId,
        l.SpeakerIndex
    });
});

app.MapGet("/api/devices", (RecordingService svc) => svc.GetMicDevices());

app.MapPost("/api/export/srt", (RecordingService svc) =>
{
    var doc = svc.GetDocument();
    var srt = MoonshineNoteTaker.Core.Export.SrtExporter.Export(doc);
    return Results.Text(srt, "text/plain");
});

app.MapPost("/api/export/wav", async (RecordingService svc, HttpContext ctx) =>
{
    var doc = svc.GetDocument();
    var totalSamples = doc.GetTotalSampleCount();
    if (totalSamples == 0) return Results.NoContent();

    var ms = new MemoryStream();
    var mixed = doc.GetMixedAudio(0, (int)totalSamples);
    MoonshineNoteTaker.Core.Audio.WavHelper.WriteWav(ms, mixed);
    ms.Position = 0;
    return Results.File(ms, "audio/wav", "recording.wav");
});

// Audio file import
app.MapPost("/api/import", async (HttpRequest req, RecordingService svc) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest("Expected multipart form data");

    var form = await req.ReadFormAsync();
    var file = form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
        return Results.BadRequest("No file uploaded");

    var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
    if (ext is not ".wav")
        return Results.BadRequest($"Unsupported file format: {ext}. Only .wav files are supported.");

    try
    {
        await using var stream = file.OpenReadStream();
        await svc.ImportAudioAsync(stream);
        return Results.Ok(new { Success = true, FileName = file.FileName });
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message);
    }
});

// Document save/load
var documentsDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
    "MoonshineNoteTaker");

app.MapGet("/api/documents", () =>
{
    if (!Directory.Exists(documentsDir))
        return Results.Ok(Array.Empty<object>());

    var docs = Directory.GetDirectories(documentsDir)
        .Where(d => File.Exists(Path.Combine(d, "transcript.json")))
        .Select(d => new
        {
            Name = Path.GetFileName(d),
            Modified = Directory.GetLastWriteTimeUtc(d).ToString("o")
        })
        .OrderByDescending(d => d.Modified)
        .ToList();
    return Results.Ok(docs);
});

app.MapPost("/api/documents/save", (HttpRequest req, RecordingService svc) =>
{
    var name = req.Query["name"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(name))
        name = $"transcript-{DateTime.Now:yyyy-MM-dd-HHmmss}";

    // Sanitize name
    foreach (var c in Path.GetInvalidFileNameChars())
        name = name.Replace(c, '_');

    var path = Path.Combine(documentsDir, name);
    svc.SaveDocument(path);
    return Results.Ok(new { Name = name, Path = path });
});

app.MapPost("/api/documents/load", (HttpRequest req, RecordingService svc) =>
{
    var name = req.Query["name"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(name))
        return Results.BadRequest("Missing document name");

    var path = Path.Combine(documentsDir, name);
    if (!Directory.Exists(path) || !File.Exists(Path.Combine(path, "transcript.json")))
        return Results.NotFound($"Document not found: {name}");

    svc.LoadDocument(path);
    return Results.Ok(new { Name = name });
});

// Graceful shutdown: stop any active recording on Ctrl+C / SIGTERM
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStopping.Register(() =>
{
    var svc = app.Services.GetRequiredService<RecordingService>();
    svc.StopAsync().GetAwaiter().GetResult();
    svc.Dispose();
});

Console.WriteLine($"Moonshine Note Taker running at http://localhost:{port}");

// Auto-download default model on first run if no models are present
var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
var downloadTask = Task.Run(async () =>
{
    var modelsDir = Path.Combine(AppContext.BaseDirectory, "models");
    var hasAnyModel = ModelDownloader.AvailableModels.Keys
        .Any(name => ModelDownloader.IsModelComplete(Path.Combine(modelsDir, name)));

    if (!hasAnyModel)
    {
        var defaultModel = "medium-streaming-en";
        var modelPath = Path.Combine(modelsDir, defaultModel);
        Console.WriteLine($"No models found. Downloading {defaultModel} (this may take a few minutes)...");
        try
        {
            var progress = new Progress<(string file, double percent)>(p =>
                Console.WriteLine($"  [{defaultModel}] {p.file}: {p.percent:F0}%"));
            await ModelDownloader.DownloadModelAsync(defaultModel, modelPath, progress, downloadCts.Token);
            Console.WriteLine($"Model {defaultModel} downloaded successfully. Ready to record.");
        }
        catch (OperationCanceledException) { Console.WriteLine("Model download cancelled."); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Auto-download failed: {ex.Message}");
            Console.Error.WriteLine("Download manually: curl -X POST http://localhost:{0}/api/models/download/medium-streaming-en", port);
        }
    }
}, downloadCts.Token);

try
{
    app.Run();
}
catch (IOException ex) when (ex.InnerException is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse })
{
    Console.Error.WriteLine($"Port {port} is already in use. Stop the other instance or use --Port=<number> to pick a different port.");
}
finally
{
    downloadCts.Cancel();
    try { downloadTask.Wait(TimeSpan.FromSeconds(3)); } catch { }
    downloadCts.Dispose();
}

namespace MoonshineNoteTaker.Transcription;

/// <summary>
/// Downloads Moonshine ONNX model files from the official CDN.
/// </summary>
public static class ModelDownloader
{
    private const string BaseUrl = "https://download.moonshine.ai/model";

    public static readonly IReadOnlyDictionary<string, ModelInfo> AvailableModels = new Dictionary<string, ModelInfo>
    {
        ["medium-streaming-en"] = new("medium-streaming-en", "English (Medium, Streaming)", "245M params, best accuracy", ModelType.Streaming),
        ["small-streaming-en"] = new("small-streaming-en", "English (Small, Streaming)", "123M params, balanced", ModelType.Streaming),
        ["tiny-streaming-en"] = new("tiny-streaming-en", "English (Tiny, Streaming)", "34M params, fastest", ModelType.Streaming),
    };

    private static readonly string[] StreamingComponents =
    [
        "adapter.ort",
        "cross_kv.ort",
        "decoder_kv.ort",
        "encoder.ort",
        "frontend.ort",
        "streaming_config.json",
        "tokenizer.bin"
    ];

    public static string GetDefaultModelPath()
    {
        return Path.Combine(AppContext.BaseDirectory, "models", "medium-streaming-en");
    }

    /// <summary>
    /// Downloads a model to the specified directory. Reports progress per file.
    /// </summary>
    public static async Task DownloadModelAsync(
        string modelName,
        string destinationDir,
        IProgress<(string file, double percent)>? progress = null,
        CancellationToken ct = default)
    {
        if (!AvailableModels.ContainsKey(modelName))
            throw new ArgumentException($"Unknown model: {modelName}. Available: {string.Join(", ", AvailableModels.Keys)}");

        Directory.CreateDirectory(destinationDir);

        var components = StreamingComponents;
        using var http = new HttpClient();
        http.Timeout = TimeSpan.FromMinutes(10);

        foreach (var component in components)
        {
            var destPath = Path.Combine(destinationDir, component);

            // Skip if already downloaded
            if (File.Exists(destPath) && new FileInfo(destPath).Length > 0)
            {
                progress?.Report((component, 100));
                continue;
            }

            var url = $"{BaseUrl}/{modelName}/quantized/{component}";
            progress?.Report((component, 0));

            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1;
            long downloaded = 0;

            await using var contentStream = await response.Content.ReadAsStreamAsync(ct);
            await using var fileStream = File.Create(destPath);

            var buffer = new byte[81920];
            int bytesRead;
            while ((bytesRead = await contentStream.ReadAsync(buffer, ct)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                downloaded += bytesRead;

                if (totalBytes > 0)
                    progress?.Report((component, (double)downloaded / totalBytes * 100));
            }

            progress?.Report((component, 100));
        }
    }

    /// <summary>
    /// Checks if a model directory has all required files.
    /// </summary>
    public static bool IsModelComplete(string modelDir)
    {
        if (!Directory.Exists(modelDir)) return false;
        return StreamingComponents.All(c =>
        {
            var path = Path.Combine(modelDir, c);
            return File.Exists(path) && new FileInfo(path).Length > 0;
        });
    }
}

public enum ModelType
{
    Streaming,
    NonStreaming
}

public sealed record ModelInfo(string Name, string DisplayName, string Description, ModelType Type);

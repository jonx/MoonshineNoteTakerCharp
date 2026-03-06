using System.Text.Json;
using MoonshineNoteTaker.Core.Audio;
using MoonshineNoteTaker.Core.Models;

namespace MoonshineNoteTaker.Core.Services;

/// <summary>
/// Reads and writes .transcript bundle directories (JSON metadata + WAV audio files).
/// </summary>
public static class TranscriptBundleIO
{
    private const string MetadataFile = "transcript.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static void Save(TranscriptDocument document, string bundlePath)
    {
        Directory.CreateDirectory(bundlePath);

        var data = new DocumentData
        {
            SessionStartTime = document.SessionStartTime,
            SessionEndTime = document.SessionEndTime,
            Lines = document.Lines.Select(l => new TranscriptLineData
            {
                Id = l.Id,
                Text = l.Text,
                StartTime = l.StartTime,
                DurationSeconds = l.Duration.TotalSeconds,
                Source = l.Source,
                HasSpeakerId = l.HasSpeakerId,
                SpeakerIndex = l.SpeakerIndex
            }).ToList()
        };

        // Write audio blocks
        for (int i = 0; i < document.RecordingBlocks.Count; i++)
        {
            var block = document.RecordingBlocks[i];
            var blockData = new RecordingBlockData { StartTime = block.StartTime };

            if (block.MicAudio.Count > 0)
            {
                var micFile = $"block_{i}_mic.wav";
                WavHelper.WriteWav(Path.Combine(bundlePath, micFile), block.MicAudio.ToArray());
                blockData.MicAudioFile = micFile;
            }

            if (block.SystemAudio.Count > 0)
            {
                var sysFile = $"block_{i}_system.wav";
                WavHelper.WriteWav(Path.Combine(bundlePath, sysFile), block.SystemAudio.ToArray());
                blockData.SystemAudioFile = sysFile;
            }

            data.RecordingBlocks.Add(blockData);
        }

        var json = JsonSerializer.Serialize(data, JsonOptions);
        File.WriteAllText(Path.Combine(bundlePath, MetadataFile), json);
    }

    public static TranscriptDocument Load(string bundlePath)
    {
        var jsonPath = Path.Combine(bundlePath, MetadataFile);
        var json = File.ReadAllText(jsonPath);
        var data = JsonSerializer.Deserialize<DocumentData>(json, JsonOptions)
            ?? throw new InvalidDataException("Failed to deserialize transcript metadata.");

        var document = new TranscriptDocument
        {
            SessionStartTime = data.SessionStartTime,
            SessionEndTime = data.SessionEndTime
        };

        foreach (var lineData in data.Lines)
        {
            document.Lines.Add(new TranscriptLine
            {
                Id = lineData.Id,
                Text = lineData.Text,
                StartTime = lineData.StartTime,
                Duration = TimeSpan.FromSeconds(lineData.DurationSeconds),
                Source = lineData.Source,
                HasSpeakerId = lineData.HasSpeakerId,
                SpeakerIndex = lineData.SpeakerIndex
            });
        }

        foreach (var blockData in data.RecordingBlocks)
        {
            var block = new RecordingBlock { StartTime = blockData.StartTime };

            if (blockData.MicAudioFile is not null)
            {
                var micPath = Path.Combine(bundlePath, blockData.MicAudioFile);
                if (File.Exists(micPath))
                    block.MicAudio.AddRange(WavHelper.ReadWav(micPath));
            }

            if (blockData.SystemAudioFile is not null)
            {
                var sysPath = Path.Combine(bundlePath, blockData.SystemAudioFile);
                if (File.Exists(sysPath))
                    block.SystemAudio.AddRange(WavHelper.ReadWav(sysPath));
            }

            document.RecordingBlocks.Add(block);
        }

        return document;
    }
}

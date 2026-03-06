using MoonshineNoteTaker.Core.Models;

namespace MoonshineNoteTaker.Core.Export;

public static class SrtExporter
{
    public static string Export(TranscriptDocument document)
    {
        var lines = document.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)).ToList();
        if (lines.Count == 0) return string.Empty;

        var baseTime = document.SessionStartTime ?? lines[0].StartTime;
        var sb = new System.Text.StringBuilder();
        DateTime? previousEnd = null;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var startTime = line.StartTime - baseTime;
            if (previousEnd.HasValue && line.StartTime < previousEnd.Value)
                startTime = previousEnd.Value - baseTime;

            var endTime = line.EndTime - baseTime;
            previousEnd = line.EndTime;

            sb.AppendLine((i + 1).ToString());
            sb.Append(FormatSrtTime(startTime));
            sb.Append(" --> ");
            sb.AppendLine(FormatSrtTime(endTime));
            sb.AppendLine(line.Text.Trim());
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static void ExportToFile(TranscriptDocument document, string path)
    {
        File.WriteAllText(path, Export(document));
    }

    private static string FormatSrtTime(TimeSpan time)
    {
        return $"{(int)time.TotalHours:D2}:{time.Minutes:D2}:{time.Seconds:D2},{time.Milliseconds:D3}";
    }
}

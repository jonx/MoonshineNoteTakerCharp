using MoonshineNoteTaker.Core.Audio;
using MoonshineNoteTaker.Core.Models;

namespace MoonshineNoteTaker.Core.Export;

public static class WavExporter
{
    public static void Export(TranscriptDocument document, string path)
    {
        var totalSamples = document.GetTotalSampleCount();
        if (totalSamples == 0) return;

        var mixed = document.GetMixedAudio(0, (int)totalSamples);
        WavHelper.WriteWav(path, mixed);
    }
}

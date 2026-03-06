namespace MoonshineNoteTaker.Core.Audio;

/// <summary>
/// Simple linear-interpolation resampler for converting audio between sample rates.
/// </summary>
public static class AudioResampler
{
    public static float[] Resample(ReadOnlySpan<float> input, int inputRate, int outputRate)
    {
        if (inputRate == outputRate)
            return input.ToArray();

        double ratio = (double)inputRate / outputRate;
        int outputLength = (int)(input.Length / ratio);
        var output = new float[outputLength];

        for (int i = 0; i < outputLength; i++)
        {
            double srcIndex = i * ratio;
            int srcFloor = (int)srcIndex;
            double frac = srcIndex - srcFloor;

            float s0 = input[srcFloor];
            float s1 = srcFloor + 1 < input.Length ? input[srcFloor + 1] : s0;
            output[i] = (float)(s0 + frac * (s1 - s0));
        }

        return output;
    }
}

namespace MoonshineNoteTaker.Core.Audio;

/// <summary>
/// Reads and writes WAV files (48kHz, 16-bit PCM, mono).
/// </summary>
public static class WavHelper
{
    public const int SampleRate = 48000;
    public const int BitsPerSample = 16;
    public const int Channels = 1;

    public static void WriteWav(string path, ReadOnlySpan<float> samples)
    {
        using var fs = File.Create(path);
        WriteWav(fs, samples);
    }

    public static void WriteWav(Stream stream, ReadOnlySpan<float> samples)
    {
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);

        int dataSize = samples.Length * 2; // 16-bit = 2 bytes per sample
        int byteRate = SampleRate * Channels * BitsPerSample / 8;
        short blockAlign = (short)(Channels * BitsPerSample / 8);

        // RIFF header
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVE"u8);

        // fmt chunk
        writer.Write("fmt "u8);
        writer.Write(16);                     // chunk size
        writer.Write((short)1);               // PCM format
        writer.Write((short)Channels);
        writer.Write(SampleRate);
        writer.Write(byteRate);
        writer.Write(blockAlign);
        writer.Write((short)BitsPerSample);

        // data chunk
        writer.Write("data"u8);
        writer.Write(dataSize);

        foreach (var sample in samples)
        {
            var clamped = Math.Clamp(sample, -1f, 1f);
            writer.Write((short)(clamped * short.MaxValue));
        }
    }

    public static float[] ReadWav(string path)
    {
        using var fs = File.OpenRead(path);
        return ReadWav(fs);
    }

    public static float[] ReadWav(Stream stream)
    {
        var (samples, _) = ReadWavWithFormat(stream);
        return samples;
    }

    /// <summary>
    /// Reads a WAV file and returns the samples along with the actual sample rate.
    /// Supports 16-bit and 32-bit float PCM, mono and stereo (stereo is downmixed).
    /// </summary>
    public static (float[] Samples, int SampleRate) ReadWavWithFormat(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

        reader.ReadBytes(4); // "RIFF"
        reader.ReadInt32();  // file size
        reader.ReadBytes(4); // "WAVE"

        short audioFormat = 1;
        short numChannels = 1;
        int fileSampleRate = SampleRate;
        short bitsPerSample = 16;

        while (stream.Position < stream.Length)
        {
            var chunkId = new string(reader.ReadChars(4));
            var chunkSize = reader.ReadInt32();

            if (chunkId == "fmt ")
            {
                audioFormat = reader.ReadInt16();
                numChannels = reader.ReadInt16();
                fileSampleRate = reader.ReadInt32();
                reader.ReadInt32(); // byte rate
                reader.ReadInt16(); // block align
                bitsPerSample = reader.ReadInt16();
                int remaining = chunkSize - 16;
                if (remaining > 0) reader.ReadBytes(remaining);
            }
            else if (chunkId == "data")
            {
                float[] samples;
                if (audioFormat == 3 && bitsPerSample == 32) // IEEE float
                {
                    int totalFloats = chunkSize / 4;
                    int sampleCount = totalFloats / numChannels;
                    samples = new float[sampleCount];
                    for (int i = 0; i < sampleCount; i++)
                    {
                        float sum = 0;
                        for (int ch = 0; ch < numChannels; ch++)
                            sum += reader.ReadSingle();
                        samples[i] = sum / numChannels;
                    }
                }
                else // PCM 16-bit
                {
                    int totalShorts = chunkSize / 2;
                    int sampleCount = totalShorts / numChannels;
                    samples = new float[sampleCount];
                    for (int i = 0; i < sampleCount; i++)
                    {
                        float sum = 0;
                        for (int ch = 0; ch < numChannels; ch++)
                            sum += reader.ReadInt16() / (float)short.MaxValue;
                        samples[i] = sum / numChannels;
                    }
                }
                return (samples, fileSampleRate);
            }
            else
            {
                reader.ReadBytes(chunkSize);
            }
        }

        return ([], fileSampleRate);
    }

    public static (float[] Samples, int SampleRate) ReadWavWithFormat(string path)
    {
        using var fs = File.OpenRead(path);
        return ReadWavWithFormat(fs);
    }
}

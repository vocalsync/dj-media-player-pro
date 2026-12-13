using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DjMixPro.Core.Audio;

/// <summary>A fully decoded track, resampled to 44.1 kHz stereo float.</summary>
public sealed class AudioClip
{
    public const int SampleRate = 44100;

    public float[] Left { get; }
    public float[] Right { get; }
    public int Length => Left.Length;
    public double Duration => (double)Length / SampleRate;

    public AudioClip(float[] left, float[] right)
    {
        if (left.Length != right.Length) throw new ArgumentException("Channel lengths differ");
        Left = left; Right = right;
    }

    public float[] ToMono()
    {
        var m = new float[Length];
        for (int i = 0; i < m.Length; i++) m[i] = 0.5f * (Left[i] + Right[i]);
        return m;
    }

    public static AudioClip FromSampleProvider(ISampleProvider src, CancellationToken ct = default)
    {
        if (src.WaveFormat.Channels > 2)
            throw new NotSupportedException("Only mono and stereo files are supported");
        if (src.WaveFormat.SampleRate != SampleRate)
            src = new WdlResamplingSampleProvider(src, SampleRate);

        int ch = src.WaveFormat.Channels;
        var chunks = new List<float[]>();
        var buf = new float[16384 * ch];
        int total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = src.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            var c = new float[n];
            Array.Copy(buf, c, n);
            chunks.Add(c);
            total += n;
        }
        int frames = total / ch;
        var l = new float[frames];
        var r = new float[frames];
        int f = 0;
        foreach (var c in chunks)
        {
            if (ch == 1)
            {
                for (int i = 0; i < c.Length && f < frames; i++, f++) { l[f] = c[i]; r[f] = c[i]; }
            }
            else
            {
                for (int i = 0; i + 1 < c.Length && f < frames; i += 2, f++) { l[f] = c[i]; r[f] = c[i + 1]; }
            }
        }
        return new AudioClip(l, r);
    }

    /// <summary>Writes the clip as a 32-bit float WAV (handy for tests and offline renders).</summary>
    public void SaveWav(string path)
    {
        using var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        var buf = new float[8192];
        for (int i = 0; i < Length; i += 4096)
        {
            int n = Math.Min(4096, Length - i);
            for (int j = 0; j < n; j++) { buf[2 * j] = Left[i + j]; buf[2 * j + 1] = Right[i + j]; }
            w.WriteSamples(buf, 0, n * 2);
        }
    }
}

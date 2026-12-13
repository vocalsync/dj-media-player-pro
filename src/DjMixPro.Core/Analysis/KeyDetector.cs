using DjMixPro.Core.Audio;
using DjMixPro.Core.Dsp;

namespace DjMixPro.Core.Analysis;

/// <summary>
/// Key detection: a long-window chromagram correlated against Krumhansl-Kessler key profiles
/// (24 rotations, major and minor).
/// </summary>
public static class KeyDetector
{
    private static readonly double[] Major = { 6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88 };
    private static readonly double[] Minor = { 6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17 };

    private const int Decim = 4;
    private const int Sr = AudioClip.SampleRate / Decim; // 11025 Hz
    private const int N = 4096;
    private const int Hop = 1024;

    /// <summary>Returns key index (0-11 major, 12-23 minor) and a 0..1 confidence.</summary>
    public static (int key, double confidence) Detect(float[] mono44k) => Detect(ChromaFrames(mono44k));

    /// <summary>Key from pre-computed chroma frames (see <see cref="ChromaFrames"/>).</summary>
    public static (int key, double confidence) Detect(IReadOnlyList<double[]> frames)
    {
        var chroma = new double[12];
        foreach (var f in frames)
        {
            double mx = f.Max();
            if (mx <= 0) continue;
            for (int p = 0; p < 12; p++) chroma[p] += f[p] / mx;
        }
        if (chroma.Sum() <= 0) return (-1, 0);

        var scores = new double[24];
        for (int k = 0; k < 24; k++)
        {
            var prof = k < 12 ? Major : Minor;
            int tonic = k % 12;
            var rotated = new double[12];
            for (int i = 0; i < 12; i++) rotated[(i + tonic) % 12] = prof[i];
            scores[k] = Pearson(chroma, rotated);
        }
        int best = Array.IndexOf(scores, scores.Max());
        double second = scores.Where((_, i) => i != best).Max();
        return (best, Math.Clamp((scores[best] - second) * 5, 0, 1));
    }

    /// <summary>Seconds between consecutive chroma frames.</summary>
    public const double FrameSeconds = (double)Hop / Sr;
    /// <summary>Time of the centre of frame 0.</summary>
    public const double FrameOffsetSeconds = N / 2.0 / Sr;

    /// <summary>
    /// Pitch-class energy (C..B) every <see cref="FrameSeconds"/>; silent frames are all zero.
    /// Frame i is centred at i * FrameSeconds + N / 2 / Sr.
    /// </summary>
    public static List<double[]> ChromaFrames(float[] mono44k)
    {
        // crude low-pass + decimate to 11.025 kHz (we only need content below ~2 kHz)
        var lp = Biquad.LowPass(AudioClip.SampleRate, 2400);
        var lp2 = Biquad.LowPass(AudioClip.SampleRate, 2400);
        var x = new float[mono44k.Length / Decim];
        for (int i = 0, j = 0; j < x.Length; i++)
        {
            float v = lp2.Process(lp.Process(mono44k[i]));
            if (i % Decim == 0) x[j++] = v;
        }

        var win = Fft.Hann(N);
        var re = new float[N];
        var im = new float[N];
        var result = new List<double[]>();
        const double fMin = 55, fMax = 1760;
        int kMin = (int)(fMin * N / Sr), kMax = (int)(fMax * N / Sr);
        var binPc = new int[kMax + 1];
        var binW = new double[kMax + 1];
        for (int k = kMin; k <= kMax; k++)
        {
            double f = (double)k * Sr / N;
            double midi = 69 + 12 * Math.Log2(f / 440);
            double r = Math.Round(midi);
            binPc[k] = (((int)r % 12) + 12) % 12;
            double dev = Math.Abs(midi - r); // 0..0.5 semitones
            binW[k] = Math.Cos(dev * Math.PI) * Math.Cos(dev * Math.PI); // favour bins near note centres
        }

        for (int off = 0; off + N <= x.Length; off += Hop)
        {
            for (int i = 0; i < N; i++) { re[i] = x[off + i] * win[i]; im[i] = 0; }
            Fft.Forward(re, im);
            var frame = new double[12];
            double tot = 0;
            for (int k = kMin; k <= kMax; k++)
            {
                double mag = Math.Sqrt(re[k] * re[k] + im[k] * im[k]);
                double v = mag * binW[k];
                frame[binPc[k]] += v;
                tot += v;
            }
            if (tot < 1e-3) Array.Clear(frame); // silence
            result.Add(frame);
        }
        return result;
    }

    private static double Pearson(double[] a, double[] b)
    {
        double ma = a.Average(), mb = b.Average(), ab = 0, aa = 0, bb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            double x = a[i] - ma, y = b[i] - mb;
            ab += x * y; aa += x * x; bb += y * y;
        }
        return aa > 0 && bb > 0 ? ab / Math.Sqrt(aa * bb) : 0;
    }
}

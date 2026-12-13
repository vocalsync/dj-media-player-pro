using DjMixPro.Core.Dsp;

namespace DjMixPro.Core.Audio;

/// <summary>
/// Three-band waveform summary for display: peak level of the low (&lt;250 Hz), mid and high (&gt;2.5 kHz) bands
/// for every 10 ms of the track.
/// </summary>
public sealed class WaveformData
{
    public const int ColumnsPerSecond = 100;
    public float[] Low { get; }
    public float[] Mid { get; }
    public float[] High { get; }
    public int Length => Low.Length;

    private WaveformData(float[] low, float[] mid, float[] high) { Low = low; Mid = mid; High = high; }

    public static WaveformData Compute(AudioClip clip)
    {
        int hop = AudioClip.SampleRate / ColumnsPerSecond;
        int cols = clip.Length / hop + 1;
        var low = new float[cols]; var mid = new float[cols]; var high = new float[cols];
        var lp1 = Biquad.LowPass(AudioClip.SampleRate, 250); var lp2 = Biquad.LowPass(AudioClip.SampleRate, 250);
        var hp1 = Biquad.HighPass(AudioClip.SampleRate, 2500); var hp2 = Biquad.HighPass(AudioClip.SampleRate, 2500);
        for (int i = 0; i < clip.Length; i++)
        {
            float x = 0.5f * (clip.Left[i] + clip.Right[i]);
            float l = lp2.Process(lp1.Process(x));
            float h = hp2.Process(hp1.Process(x));
            float m = x - l - h;
            int c = i / hop;
            low[c] = Math.Max(low[c], Math.Abs(l));
            mid[c] = Math.Max(mid[c], Math.Abs(m));
            high[c] = Math.Max(high[c], Math.Abs(h));
        }
        return new WaveformData(low, mid, high);
    }
}

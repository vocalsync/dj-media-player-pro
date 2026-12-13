using DjMixPro.Core.Audio;
using DjMixPro.Core.Dsp;
using Xunit;

namespace DjMixPro.Tests;

public class StretcherTests
{
    private static AudioClip Sine(double hz, double seconds)
    {
        int n = (int)(seconds * AudioClip.SampleRate);
        var l = new float[n];
        for (int i = 0; i < n; i++) l[i] = 0.5f * (float)Math.Sin(2 * Math.PI * hz * i / AudioClip.SampleRate);
        return new AudioClip(l, (float[])l.Clone());
    }

    [Fact]
    public void UnityTempoIsTransparent()
    {
        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bars = 4 });
        var ts = new TimeStretcher(clip);
        ts.Seek(1000);
        var l = new float[50000]; var r = new float[50000]; var pos = new double[50000];
        ts.Read(l, r, pos, 0, l.Length);
        for (int i = 0; i < l.Length; i++)
        {
            Assert.True(Math.Abs(l[i] - clip.Left[1000 + i]) < 1e-5, $"sample {i}");
            Assert.Equal(1000 + i, pos[i], 6);
        }
    }

    [Theory]
    [InlineData(0.92)]
    [InlineData(1.08)]
    public void ChangesTempoKeepsPitchAndTracksPosition(double tempo)
    {
        var clip = Sine(440, 6);
        var ts = new TimeStretcher(clip) { Tempo = tempo };
        ts.Seek(0);
        int n = 4 * AudioClip.SampleRate;
        var l = new float[n]; var r = new float[n]; var pos = new double[n];
        ts.Read(l, r, pos, 0, n);
        Assert.InRange(pos[n - 1] / (n - 1), tempo - 0.01, tempo + 0.01);

        // dominant frequency of the output is still 440 Hz
        int N = 16384;
        var re = new float[N]; var im = new float[N];
        var w = Fft.Hann(N);
        for (int i = 0; i < N; i++) re[i] = l[AudioClip.SampleRate + i] * w[i];
        Fft.Forward(re, im);
        int best = 1; double bv = 0;
        for (int k = 1; k < N / 2; k++) { double m = re[k] * re[k] + im[k] * im[k]; if (m > bv) { bv = m; best = k; } }
        double hz = (double)best * AudioClip.SampleRate / N;
        Assert.InRange(hz, 436, 444);
    }
}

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

    [Theory]
    [InlineData(0.93)]
    [InlineData(1.02)]
    [InlineData(1.07)]
    public void BeatSynchronousSplicingKeepsDrumHitsOnTheGrid(double tempo)
    {
        const double bpm = 125;
        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = bpm, Bars = 16, MarkerHz = 3000 });
        var ts = new TimeStretcher(clip) { Tempo = tempo };
        double period = 60.0 / bpm * AudioClip.SampleRate;
        ts.SetBeatGrid(0, period);
        ts.Seek(0);
        int n = 20 * AudioClip.SampleRate;
        var l = new float[n]; var r = new float[n]; var pos = new double[n];
        ts.Read(l, r, pos, 0, n);

        // where each beat should sound in the output, according to the reported positions
        var expected = new List<int>();
        for (int i = 1; i < n; i++) if (Math.Floor(pos[i] / period) > Math.Floor(pos[i - 1] / period)) expected.Add(i);

        // where the 3 kHz beat markers actually are
        var f = new[] { Biquad.HighPass(44100, 2700, 4), Biquad.LowPass(44100, 3300, 4) };
        var env = new float[n]; float e = 0;
        for (int i = 0; i < n; i++) { float v = f[1].Process(f[0].Process(l[i])); e = Math.Max(Math.Abs(v), e * 0.99f); env[i] = e; }
        float max = env.Max();
        var actual = new List<int>();
        for (int i = 1; i < n; i++) if (env[i] > 0.4f * max && env[i - 1] <= 0.4f * max) { actual.Add(i); i += 4000; }

        var errs = expected.Skip(1).Select(x => actual.Min(a => Math.Abs(a - x)) * 1000.0 / AudioClip.SampleRate).ToList();
        Assert.True(errs.Count > 30);
        Assert.True(errs.Max() < 3.0, $"max beat error {errs.Max():0.0} ms");
        Assert.True(ts.Splices < 20 * 5, $"{ts.Splices} splices");
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.9)]
    [InlineData(0.97)]
    [InlineData(1.04)]
    [InlineData(1.12)]
    public void StretchingNeverDoublesAHit(double tempo)
    {
        // A splice that repeats a drum hit is heard as a flam / "doubling". Count every beat marker that sounds:
        // there must be exactly one per beat, with nothing echoing a few milliseconds after it.
        const double bpm = 122;
        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = bpm, Bars = 16, MarkerHz = 3000 });
        var ts = new TimeStretcher(clip) { Tempo = tempo };
        double period = 60.0 / bpm * AudioClip.SampleRate;
        ts.SetBeatGrid(0, period);
        ts.Seek(0);
        int n = 20 * AudioClip.SampleRate;
        var l = new float[n]; var r = new float[n]; var pos = new double[n];
        ts.Read(l, r, pos, 0, n);
        // Same detector on the original audio over the same stretch of music: the hit count must match
        // (beat marker plus off-beat hat per beat); a doubled hit would add extra ones.
        int srcLen = (int)pos[n - 1];
        int hits = CountHits(l, n), srcHits = CountHits(clip.Left, srcLen);
        Assert.InRange(hits, srcHits - 1, srcHits + 1);
    }

    private static int CountHits(float[] x, int n)
    {
        var f = new[] { Biquad.HighPass(44100, 2700, 4), Biquad.LowPass(44100, 3300, 4) };
        var env = new float[n]; float e = 0;
        for (int i = 0; i < n; i++) { float v = f[1].Process(f[0].Process(x[i])); e = Math.Max(Math.Abs(v), e * 0.995f); env[i] = e; }
        float max = env.Max();
        int hits = 0;
        // short hold-off (8 ms) so a doubled hit right after the first one is counted too
        for (int i = 1; i < n; i++) if (env[i] > 0.3f * max && env[i - 1] <= 0.3f * max) { hits++; i += 350; }
        return hits;
    }
}

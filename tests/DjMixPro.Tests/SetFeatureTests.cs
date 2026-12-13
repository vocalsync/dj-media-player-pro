using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;
using DjMixPro.Core.Dsp;
using DjMixPro.Core.Library;
using DjMixPro.Core.Mixing;
using Xunit;
using Xunit.Abstractions;

namespace DjMixPro.Tests;

public class SetFeatureTests
{
    private readonly ITestOutputHelper _out;
    public SetFeatureTests(ITestOutputHelper o) => _out = o;

    private static readonly (string label, int bars)[] Short = { ("intro", 8), ("verse", 8), ("chorus", 8), ("outro", 8) };

    private static (Track t, AudioClip c) Make(string id, double bpm, int key, double marker = 0, double ring = 0, (string, int)[]? form = null, double leadIn = 0.1)
    {
        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = bpm, Key = key, Form = form ?? Short, MarkerHz = marker, RingOutSeconds = ring, LeadIn = leadIn, Seed = id.GetHashCode() });
        return (new Track($"mem://{id}") { Title = id, Analysis = new TrackAnalyzer().Analyze(clip) }, clip);
    }

    private static List<string> Run(MixEngine e, List<Track> q, double maxSeconds, List<float>? audio = null, Func<List<string>, bool>? stop = null)
    {
        var log = new List<string>();
        e.Log += log.Add;
        e.Play(q);
        var buf = new float[1024];
        double t = 0;
        while (!e.IsFinished && t < maxSeconds && (stop == null || !stop(log)))
        {
            e.Read(buf, 0, buf.Length);
            if (audio != null) for (int i = 0; i < buf.Length; i += 2) audio.Add(buf[i]);
            t += 512.0 / 44100;
        }
        return log;
    }

    [Theory]
    [InlineData(126.0)]
    [InlineData(124.0)]
    public void MixNowStartsTheTransitionRightAway(double bpmB)
    {
        var (a, ca) = Make("a", 124, 21);
        var (b, cb) = Make("b", bpmB, 16);
        var clips = new Dictionary<string, AudioClip> { [a.Path] = ca, [b.Path] = cb };
        var e = new MixEngine(new MixSettings(), 3) { OfflineMode = true, Decoder = (p, _) => clips[p] };
        var log = new List<string>();
        e.Log += log.Add;
        e.Play(new List<Track> { a, b });
        var buf = new float[1024];
        double t = 0, pressedAt = 20, droppedAt = -1, swappedAt = -1;
        bool pressed = false;
        while (!e.IsFinished && t < 120)
        {
            if (!pressed && t >= pressedAt) { e.MixNow(); pressed = true; }
            e.Read(buf, 0, buf.Length);
            t += 512.0 / 44100;
            var st = e.Status;
            if (droppedAt < 0 && st.InTransition) droppedAt = t;
            if (swappedAt < 0 && st.Current == b) swappedAt = t;
        }
        foreach (var l in log) _out.WriteLine(l);
        _out.WriteLine($"pressed at {pressedAt}s, next song in at {droppedAt:0.00}s, fully in at {swappedAt:0.00}s");
        Assert.Contains(log, l => l.StartsWith("Mix now:"));
        double bar = 4 * 60 / 124.0;
        Assert.InRange(droppedAt - pressedAt, 0, 2 * bar + 0.1); // next bar line (one more if the tempo has to ramp)
        Assert.InRange(swappedAt - droppedAt, 0, 4 * bar + 0.2);
    }

    [Fact]
    public void DetectsAHeldRingingFinalChord()
    {
        var (ring, _) = Make("ring", 124, 21, ring: 4.0);
        var (plain, _) = Make("plain", 124, 21);
        var a = ring.Analysis!;
        _out.WriteLine($"ring-out beat {a.RingOutBeat} at {a.BeatTime(a.RingOutBeat):0.000}s, rings {a.RingOutSeconds:0.0}s");
        Assert.True(a.HasRingOut);
        double expected = 0.1 + 32 * 4 * 60 / 124.0;
        Assert.InRange(a.BeatTime(a.RingOutBeat), expected - 0.015, expected + 0.015);
        Assert.InRange(a.RingOutSeconds, 2.5, 4.5);
        Assert.False(plain.Analysis!.HasRingOut);
    }

    [Fact]
    public void CatchTheOneDropsTheNextSongOnTheNextDownbeat()
    {
        var (a, ca) = Make("a", 124, 21, marker: 2000, ring: 4.0);
        var (b, cb) = Make("b", 126, 16, marker: 3000, leadIn: 0.3);
        var clips = new Dictionary<string, AudioClip> { [a.Path] = ca, [b.Path] = cb };
        var e = new MixEngine(new MixSettings(), 3) { OfflineMode = true, Decoder = (p, _) => clips[p] };
        var audio = new List<float>();
        var log = Run(e, new List<Track> { a, b }, 400, audio);
        foreach (var l in log) _out.WriteLine(l);
        Assert.Contains(log, l => l.Contains("Catch the one"));

        // last 2 kHz marker of A = the final hit; first 3 kHz marker of B must come exactly 4 beats (at 126 BPM) later
        var x = audio.ToArray();
        var a2k = Onsets(x, 2000);
        var b3k = Onsets(x, 3000);
        double hit = a2k.Last();
        double firstB = b3k.First(t => t > hit - 0.5);
        double gap = firstB - hit, want = 4 * 60 / 126.0;
        _out.WriteLine($"final hit at {hit:0.000}s, next song's first beat at {firstB:0.000}s: gap {gap * 1000:0.0} ms (4 beats = {want * 1000:0.0} ms)");
        Assert.InRange(gap, want - 0.012, want + 0.012);
    }

    [Fact]
    public void SmartShufflePlaysEverySongOnceWithSmoothSteps()
    {
        var keys = new[] { (124.0, 21), (126.0, 9), (125.0, 16), (127.0, 0), (124.0, 2), (126.0, 14) }; // 8A 11B 9A 8B 10A? mixed
        var made = keys.Select((k, i) => Make($"s{i}", k.Item1, k.Item2, form: new[] { ("intro", 4), ("verse", 8), ("outro", 4) })).ToList();
        var clips = made.ToDictionary(m => m.t.Path, m => m.c);
        var e = new MixEngine(new MixSettings { SmartShuffle = true }, 5) { OfflineMode = true, Decoder = (p, _) => clips[p] };
        var log = Run(e, made.Select(m => m.t).ToList(), 3000);
        var played = log.Where(l => l.StartsWith("Now playing")).ToList();
        foreach (var l in log.Where(l => l.StartsWith("Now playing") || l.StartsWith("Smart"))) _out.WriteLine(l);
        Assert.Equal(6, played.Count);
        Assert.Equal(6, played.Distinct().Count());
        Assert.Contains(log, l => l.StartsWith("End of the set"));
    }

    [Fact]
    public void LoopSetBlendsBackIntoTheFirstSong()
    {
        var made = new[] { Make("l0", 124, 21), Make("l1", 125, 16) };
        var clips = made.ToDictionary(m => m.t.Path, m => m.c);
        var e = new MixEngine(new MixSettings { LoopSet = true }, 5) { OfflineMode = true, Decoder = (p, _) => clips[p] };
        var log = Run(e, made.Select(m => m.t).ToList(), 2000, stop: l => l.Count(x => x.StartsWith("Now playing")) >= 4);
        var played = log.Where(l => l.StartsWith("Now playing")).Select(l => l.Contains("\"l0\"") ? "l0" : "l1").ToList();
        _out.WriteLine(string.Join(" -> ", played));
        Assert.Equal(new[] { "l0", "l1", "l0", "l1" }, played);
        Assert.DoesNotContain(log, l => l.StartsWith("End of the set"));
    }

    private static List<double> Onsets(float[] x, double hz)
    {
        const int sr = 44100;
        var f = new[] { Biquad.HighPass(sr, hz * 0.9, 4), Biquad.HighPass(sr, hz * 0.9, 4), Biquad.LowPass(sr, hz * 1.1, 4), Biquad.LowPass(sr, hz * 1.1, 4) };
        var env = new float[x.Length]; float e = 0;
        for (int i = 0; i < x.Length; i++) { float v = x[i]; foreach (var b in f) v = b.Process(v); e = Math.Max(Math.Abs(v), e * 0.995f); env[i] = e; }
        float max = env.Max();
        var r = new List<double>(); int last = -100000;
        for (int i = 1; i < env.Length; i++)
            if (env[i] > 0.4f * max && env[i - 1] <= 0.4f * max && i - last > sr / 5) { r.Add((double)i / sr); last = i; }
        return r;
    }
}

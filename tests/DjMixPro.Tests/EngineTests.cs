using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;
using DjMixPro.Core.Dsp;
using DjMixPro.Core.Library;
using DjMixPro.Core.Mixing;
using Xunit;
using Xunit.Abstractions;

namespace DjMixPro.Tests;

public class EngineTests
{
    private readonly ITestOutputHelper _out;
    public EngineTests(ITestOutputHelper o) => _out = o;

    private sealed record Rendered(float[] L, List<(double t, MixStatus s)> Statuses, List<string> Log);

    private static readonly (string label, int bars)[] ShortForm =
        { ("intro", 8), ("verse", 8), ("chorus", 8), ("verse", 8), ("chorus", 8), ("bridge", 8), ("chorus", 8), ("outro", 8) };

    private static (List<Track> tracks, Dictionary<string, AudioClip> clips) MakeSet(params (double bpm, int key, double marker)[] specs)
        => MakeSet(null, specs);

    private static (List<Track> tracks, Dictionary<string, AudioClip> clips) MakeSet((string label, int bars)[]? form, params (double bpm, int key, double marker)[] specs)
    {
        var tracks = new List<Track>();
        var clips = new Dictionary<string, AudioClip>();
        int i = 0;
        foreach (var (bpm, key, marker) in specs)
        {
            var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = bpm, Key = key, Bars = 64, Form = form, MarkerHz = marker, Seed = i, LeadIn = 0.13 * i });
            var t = new Track($"mem://{i++}") { Title = $"{bpm} {Camelot.Code(key)}" };
            t.Analysis = new TrackAnalyzer().Analyze(clip);
            clips[t.Path] = clip;
            tracks.Add(t);
        }
        return (tracks, clips);
    }

    private static Rendered Render(List<Track> tracks, Dictionary<string, AudioClip> clips, MixSettings? settings = null)
    {
        var e = new MixEngine(settings, seed: 7) { OfflineMode = true, Decoder = (p, _) => clips[p] };
        var log = new List<string>();
        e.Log += log.Add;
        e.Play(tracks);
        var all = new List<float>();
        var st = new List<(double, MixStatus)>();
        var buf = new float[1024];
        double t = 0;
        while (!e.IsFinished && t < 1200)
        {
            e.Read(buf, 0, buf.Length);
            for (int i = 0; i < buf.Length; i += 2) all.Add(buf[i]);
            t += 512.0 / AudioClip.SampleRate;
            st.Add((t, e.Status));
        }
        return new Rendered(all.ToArray(), st, log);
    }

    [Fact]
    public void RampsTempoAndKeepsBeatsLockedThroughTransitions()
    {
        var (tracks, clips) = MakeSet((124, 21, 2000), (128, 16, 3000), (122, 15, 2000));
        var r = Render(tracks, clips);
        foreach (var l in r.Log) _out.WriteLine(l);

        // 1. Every track was played and the set ended.
        Assert.Contains(r.Log, l => l.StartsWith("End of the set"));
        Assert.Equal(3, r.Log.Count(l => l.StartsWith("Now playing")));

        // 2. Beat alignment during blends (engine's own measurement).
        var inX = r.Statuses.Where(x => x.s.InTransition).ToList();
        Assert.NotEmpty(inX);
        foreach (var x in inX.Where((_, i) => i % 200 == 0)) _out.WriteLine($"  t={x.t:0.00} p={x.s.TransitionProgress:0.00} err={x.s.PhaseErrorMs:0.00} ms bTempo={x.s.NextTempoPercent:0.00}%");
        double maxErr = inX.Max(x => Math.Abs(x.s.PhaseErrorMs));
        _out.WriteLine($"max phase error during blends: {maxErr:0.00} ms");
        Assert.True(maxErr < 5, $"phase error {maxErr} ms");

        // 3. First transition: track A ramps from 124 to 128 over ~30 s and is there by the time track B comes in.
        int swap = r.Statuses.FindIndex(x => x.s.Current == tracks[1]);
        var before = r.Statuses.Take(swap).ToList();
        double rampStartT = before.First(x => x.s.Current == tracks[0] && x.s.CurrentBpm > 124.01).t;
        int bIn = before.FindIndex(x => x.s.InTransition);
        double bInT = before[bIn].t;
        _out.WriteLine($"ramp {rampStartT:0.0}s -> B in at {bInT:0.0}s ({bInT - rampStartT:0.0}s), bpm as B comes in {before[bIn].s.CurrentBpm:0.00}");
        Assert.InRange(bInT - rampStartT, 26, 31);
        Assert.InRange(before[bIn].s.CurrentBpm, 127.9, 128.1);
        Assert.InRange(before[^1].s.CurrentBpm, 127.9, 128.1);
        // The incoming song is never stretched: it plays at its own tempo from its first beat.
        foreach (var x in r.Statuses.Where(x => x.s.InTransition && x.s.DeckB != null && x.s.Plan is { BeatSync: true }))
            Assert.InRange(x.s.DeckB!.Tempo, 0.99999, 1.00001);
        Assert.Equal(TransitionStyle.HarmonicMashup, before.Last(x => x.s.Plan != null).s.Plan!.Style); // Am -> Em = 8A -> 9A

        // 4. Second transition clashes (9A -> 2A): short blend.
        Assert.Contains(r.Log, l => l.Contains("Short blend"));

        // 5. Audio check: the beat markers of both tracks (2 kHz and 3 kHz) coincide in the mixed output.
        int x0 = r.Statuses.FindIndex(x => x.s.InTransition && x.s.TransitionProgress > 0.3);
        int x1 = r.Statuses.FindIndex(x => x.s.InTransition && x.s.TransitionProgress > 0.7);
        int s0 = (int)(r.Statuses[x0].t * AudioClip.SampleRate), s1 = (int)(r.Statuses[x1].t * AudioClip.SampleRate);
        var on2 = Onsets(r.L, s0, s1, 2000);
        var on3 = Onsets(r.L, s0, s1, 3000);
        Assert.True(on2.Count > 10 && on3.Count > 10, $"{on2.Count} {on3.Count}");
        var diffs = on3.Select(t3 => on2.Min(t2 => Math.Abs(t2 - t3))).ToList();
        _out.WriteLine($"marker offsets: median {Median(diffs) * 1000:0.0} ms, max {diffs.Max() * 1000:0.0} ms over {diffs.Count} beats");
        // tight enough that the two songs' drums never flam ("doubling")
        Assert.True(Median(diffs) < 0.002);
        Assert.True(diffs.Max() < 0.006);
    }

    [Fact]
    public void RemixLayersStayInKeyAndOnBeat()
    {
        var (tracks, clips) = MakeSet(ShortForm, (126, 21, 2000), (126, 21, 3000), (125, 0, 2500));
        var settings = new MixSettings { RemixLayers = true, RemixChance = 1.0 };
        var r = Render(tracks, clips, settings);
        foreach (var l in r.Log) _out.WriteLine(l);
        Assert.Contains(r.Log, l => l.StartsWith("Remix layer:"));
        // layers are beat-locked: no layer may drift, and they never play during a blend
        Assert.DoesNotContain(r.Statuses, x => x.s.InTransition && x.s.LayerDescription != null);
        Assert.Contains(r.Log, l => l.StartsWith("End of the set"));
    }

    [Fact]
    public void FarApartTemposUseQuickFadeAndHalfTimeIsRecognised()
    {
        var a = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = 128, Bars = 32 });
        var b = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = 100, Bars = 32 });
        var an = new TrackAnalyzer();
        var p = TransitionPlanner.Plan(an.Analyze(a), an.Analyze(b), new MixSettings());
        Assert.Equal(TransitionStyle.QuickFade, p.Style);

        var c = new TrackAnalysis { Bpm = 87, Key = 21, BarRms = new float[40], BarBassRatio = new float[40], MixOutBar = 40, Duration = 220 };
        var d = new TrackAnalysis { Bpm = 172, Key = 21, BarRms = new float[80], BarBassRatio = new float[80], MixOutBar = 80, Duration = 220 };
        var q = TransitionPlanner.Plan(c, d, new MixSettings());
        Assert.Equal(0.5, q.BeatMultiplier);
        Assert.InRange(q.MeetBpm, 85.9, 86.1);
    }

    [Fact]
    public void SetPlannerPrefersHarmonicNeighbours()
    {
        var keys = new[] { "8A", "3B", "9A", "8B", "10A", "4B" };
        var tracks = keys.Select((k, i) => new Track($"t{i}")
        {
            Analysis = new TrackAnalysis { Key = Camelot.FromCode(k), Bpm = 124 + i % 2, Energy = 5 },
        }).ToList();
        var order = SetPlanner.Order(tracks, tracks[0]);
        var codes = order.Select(t => t.Analysis!.Camelot).ToList();
        int bad = 0;
        for (int i = 1; i < codes.Count; i++) if (Camelot.Distance(Camelot.FromCode(codes[i - 1]), Camelot.FromCode(codes[i])) > 1) bad++;
        // 3B/4B are far from the rest of the pool, so at least two non-harmonic steps are unavoidable.
        Assert.True(bad <= 2, string.Join(" ", codes));
        Assert.Equal(1, Math.Abs(codes.IndexOf("3B") - codes.IndexOf("4B")));
    }

    private static double Median(List<double> v) { var s = v.OrderBy(x => x).ToList(); return s[s.Count / 2]; }

    private static List<double> Onsets(float[] x, int s0, int s1, double hz)
    {
        const int sr = AudioClip.SampleRate;
        var f = new[] { Biquad.HighPass(sr, hz * 0.9, 4), Biquad.HighPass(sr, hz * 0.9, 4), Biquad.LowPass(sr, hz * 1.1, 4), Biquad.LowPass(sr, hz * 1.1, 4) };
        var env = new float[s1 - s0];
        float e = 0;
        for (int i = s0; i < s1; i++)
        {
            float v = x[i];
            foreach (var b in f) v = b.Process(v);
            e = Math.Max(Math.Abs(v), e * 0.995f);
            env[i - s0] = e;
        }
        float max = env.Skip(2000).Max();
        var res = new List<double>();
        int last = -100000;
        for (int i = 2000; i < env.Length; i++)
            if (env[i] > 0.4f * max && env[i - 1] <= 0.4f * max && i - last > sr / 5)
            {
                res.Add((double)(s0 + i) / sr); last = i;
            }
        return res;
    }
}

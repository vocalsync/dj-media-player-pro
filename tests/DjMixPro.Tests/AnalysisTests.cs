using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;
using DjMixPro.Core.Mixing;
using Xunit;
using Xunit.Abstractions;

namespace DjMixPro.Tests;

public class AnalysisTests
{
    private readonly ITestOutputHelper _out;
    public AnalysisTests(ITestOutputHelper o) => _out = o;

    [Theory]
    [InlineData(120.0, 21, 0.0)]
    [InlineData(128.0, 0, 0.37)]
    [InlineData(124.0, 18, 1.1)]   // F# minor
    [InlineData(140.0, 7, 0.2)]    // G major
    [InlineData(174.0, 16, 0.05)]  // E minor
    [InlineData(96.0, 15, 0.5)]    // Eb minor
    public void DetectsTempoBeatsDownbeatsAndKey(double bpm, int key, double leadIn)
    {
        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = bpm, Key = key, Bars = 48, LeadIn = leadIn });
        var a = new TrackAnalyzer().Analyze(clip);
        double beat = 60 / bpm;
        double phaseErr = ((a.FirstBeat - leadIn) % beat + beat * 1.5) % beat - beat / 2;
        double downbeatTime = a.BarTime(0);
        double barErr = ((downbeatTime - leadIn) % (4 * beat) + 4 * beat * 1.5) % (4 * beat) - 2 * beat;
        _out.WriteLine($"bpm {a.Bpm} (want {bpm}) phase err {phaseErr * 1000:0.0} ms, bar err {barErr * 1000:0} ms, key {a.KeyName} {a.Camelot} (want {Camelot.KeyName(key)}), energy {a.Energy}, alt {a.HalfTimeRatio}, bars {a.MixInBar}-{a.MixOutBar}/{a.BarCount}");
        Assert.InRange(a.Bpm, bpm - 0.05, bpm + 0.05);
        Assert.InRange(Math.Abs(phaseErr), 0, 0.012);
        Assert.InRange(Math.Abs(barErr), 0, 0.02);
        Assert.Equal(Camelot.KeyName(key), a.KeyName);
    }

    [Theory]
    [InlineData(82.0, 0.0)]
    [InlineData(90.0, 0.31)]
    [InlineData(74.0, 0.6)]
    public void HipHopTempoIsNotDoubled(double bpm, double leadIn)
    {
        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = bpm, Key = 21, Bars = 32, LeadIn = leadIn, HipHop = true });
        var a = new TrackAnalyzer().Analyze(clip);
        double beat = 60 / bpm;
        double phaseErr = ((a.FirstBeat - leadIn) % beat + beat * 1.5) % beat - beat / 2;
        double barErr = ((a.BarTime(0) - leadIn) % (4 * beat) + 4 * beat * 1.5) % (4 * beat) - 2 * beat;
        _out.WriteLine($"bpm {a.Bpm} (want {bpm}) half-time ratio {a.HalfTimeRatio} phase err {phaseErr * 1000:0.0} ms bar err {barErr * 1000:0} ms");
        Assert.InRange(a.Bpm, bpm - 0.05, bpm + 0.05);
        Assert.InRange(Math.Abs(phaseErr), 0, 0.012);
        Assert.InRange(Math.Abs(barErr), 0, 0.02);
    }

    [Fact]
    public void ForcedBpmHalvesOrDoublesByHand()
    {
        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = 128, Bars = 24 });
        var half = new TrackAnalyzer(new AnalyzerSettings { ForcedBpm = 64 }).Analyze(clip);
        Assert.InRange(half.Bpm, 63.95, 64.05);
        var dbl = new TrackAnalyzer(new AnalyzerSettings { ForcedBpm = 256 }).Analyze(clip);
        Assert.InRange(dbl.Bpm, 255.95, 256.05);
    }

    [Fact]
    public void HalfAndDoubleTimeAreMixedWithoutRamping()
    {
        var a = new TrackAnalysis { Bpm = 82, Key = 21, Duration = 200 };
        var b = new TrackAnalysis { Bpm = 164, Key = 21, Duration = 200 };
        var p = TransitionPlanner.Plan(a, b, new MixSettings());
        Assert.Equal(0.5, p.BeatMultiplier);
        Assert.InRange(p.MeetBpm, 81.99, 82.01);
        Assert.NotEqual(TransitionStyle.QuickFade, p.Style);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ShortBlendsStayShort(int bars)
    {
        var an = new TrackAnalyzer();
        var a = an.Analyze(DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = 124, Key = 21, Form = DemoTrackGenerator.PopForm }));
        var b = an.Analyze(DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = 125, Key = 16, Form = DemoTrackGenerator.PopForm, Seed = 2 }));
        var p = TransitionPlanner.Plan(a, b, new MixSettings { BlendBars = bars, HarmonicBlendBars = bars, ClashBlendBars = bars });
        _out.WriteLine(p.Description);
        Assert.Equal(bars, p.Bars);
        Assert.InRange(p.XfadeEndA - p.XfadeStartA, bars * 4 * a.BeatPeriod - 0.01, bars * 4 * a.BeatPeriod + 0.01);
        Assert.InRange(p.MasterBpmAt(p.XfadeStartA), 124.99, 125.01); // ramp done before B comes in
    }

    [Fact]
    public void CamelotWheel()
    {
        Assert.Equal("8B", Camelot.Code(0));   // C
        Assert.Equal("8A", Camelot.Code(21));  // Am
        Assert.Equal("11B", Camelot.Code(9));  // A
        Assert.Equal("1A", Camelot.Code(20));  // Abm
        Assert.Equal("4A", Camelot.Code(17));  // Fm
        Assert.Equal(0, Camelot.Distance(21, 21));
        Assert.Equal(1, Camelot.Distance(21, 0));   // relative
        Assert.Equal(1, Camelot.Distance(21, 16));  // 8A -> 9A
        Assert.Equal(1, Camelot.Distance(Camelot.FromCode("12A"), Camelot.FromCode("1A")));
        Assert.True(Camelot.Distance(21, 15) >= 3);  // Am vs Ebm
        for (int k = 0; k < 24; k++) Assert.Equal(k, Camelot.FromCode(Camelot.Code(k)));
    }
}

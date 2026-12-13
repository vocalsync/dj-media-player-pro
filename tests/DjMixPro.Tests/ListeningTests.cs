using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;
using DjMixPro.Core.Library;
using DjMixPro.Core.PlayAlong;
using Xunit;
using Xunit.Abstractions;

namespace DjMixPro.Tests;

/// <summary>The play-along listens to the song first (groove, holds, stops, melody) and plays with it.</summary>
public class ListeningTests
{
    private readonly ITestOutputHelper _out;
    public ListeningTests(ITestOutputHelper o) => _out = o;

    private static readonly int[] Holds = { 23, 47, 95 };
    private const int Stop = 71;

    private static (AudioClip clip, TrackAnalysis a) Song()
    {
        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options
        {
            Bpm = 120, Key = 21, Form = DemoTrackGenerator.PopForm, HoldBars = Holds, StopBars = new[] { Stop }, LeadLevel = 0.12,
        });
        return (clip, new TrackAnalyzer().Analyze(clip));
    }

    [Fact]
    public void HearsTheGrooveTheHoldsTheStopsAndTheMelody()
    {
        var (_, a) = Song();
        foreach (var m in a.Measures.Where(m => m.Index % 8 == 0 || Holds.Contains(m.Index) || m.Index == Stop))
            _out.WriteLine($"{m.Index,3} {m.Section,-10} {m.Feel}  {string.Join(",", m.Melody.Select(x => x < 0 ? "." : x.ToString()))}");
        _out.WriteLine($"groove {string.Join(" ", a.Groove.Select(g => g.ToString("0.00")))}  swing {a.Swing}  melody {a.HasMelody}");

        // held chords: the band hits the one and lets it ring for beats 2-4
        foreach (int b in Holds)
        {
            Assert.False(SongListener.IsHoldOrStop(a, b, 0));
            for (int beat = 1; beat < 4; beat++) Assert.True(SongListener.IsHold(a, b, beat), $"bar {b} beat {beat}");
        }
        // a stop: silence after the downbeat
        for (int beat = 1; beat < 4; beat++) Assert.True(SongListener.IsHoldOrStop(a, Stop, beat), $"stop bar beat {beat}");
        // ordinary bars are neither
        int quiet = Enumerable.Range(8, 14).Sum(b => Enumerable.Range(0, 4).Count(beat => SongListener.IsHoldOrStop(a, b, beat)));
        Assert.Equal(0, quiet);

        // groove: kick on the beat and off-beat hat/bass are the accents, the 16ths in between are not
        Assert.True(a.Groove[0] > 0.7 && a.Groove[2] > 0.7 && a.Groove[1] < 0.3 && a.Groove[3] < 0.3);
        Assert.True(a.Swing < 0.2);

        // the melody (the chorus lead) is heard in the choruses, hardly anywhere else
        Assert.True(a.HasMelody);
        int inChorus = a.Measures.Where(m => m.Section == "chorus").Sum(m => m.Melody.Count(n => n >= 0));
        int elsewhere = a.Measures.Where(m => m.Section != "chorus").Sum(m => m.Melody.Count(n => n >= 0));
        _out.WriteLine($"melody notes: {inChorus} in choruses, {elsewhere} elsewhere");
        Assert.True(inChorus > 3 * Math.Max(1, elsewhere));
    }

    [Fact]
    public void LaysOutOnHoldsLeadsIntoTheOneAndAnswersTheMelody()
    {
        var sf2 = new[] { Environment.GetEnvironmentVariable("DJMIX_TEST_SF2"), "/usr/share/sounds/sf2/TimGM6mb.sf2" }
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
        if (sf2 == null) { _out.WriteLine("No SF2 available - skipped"); return; }

        var (clip, a) = Song();
        var track = new Track("mem://song") { Analysis = a };
        var e = new MixEngine(new DjMixPro.Core.Mixing.MixSettings(), 1) { OfflineMode = true, Decoder = (_, _) => clip };
        e.PlayAlong.LoadSoundFont(sf2);
        e.PlayAlong.Enabled = true;
        e.PlayAlong.Humanize = 0;
        e.PlayAlong.Improvise = 0.3;
        e.PlayAlong.Intensity = 0.8;
        var notes = new List<(int ch, int note, int bar, int step)>();
        double stepSec = a.BeatPeriod / 4;
        e.PlayAlong.NotePlayed += (ch, n, v, t) =>
        {
            double k = Math.Round((t / (double)AudioClip.SampleRate - a.BarTime(0)) / stepSec);
            notes.Add((ch, n, (int)Math.Floor(k / 16), (int)(((long)k % 16 + 16) % 16)));
        };
        e.Play(new[] { track });
        var buf = new float[2048];
        while (!e.IsFinished) e.Read(buf, 0, buf.Length);
        _out.WriteLine($"{notes.Count} notes");

        // 1. nothing new starts while the band holds or stops, except the pickup into the one (last beat, steps 12-15)
        var during = notes.Where(n => n.ch != 0 && SongListener.IsHoldOrStop(a, n.bar, n.step / 4)).ToList();
        foreach (var n in during.Where(n => n.step < 12)) _out.WriteLine($"  ch{n.ch} note {n.note} in a hold, bar {n.bar} step {n.step}");
        Assert.DoesNotContain(during, n => n.step < 12);
        // the harmony doesn't re-strike its chord in a hold
        Assert.DoesNotContain(notes, n => n.ch == 0 && SongListener.IsHold(a, n.bar, n.step / 4));

        // 2. pickups: the lead plays into the one after each hold (where the band comes back in) and lands on it
        foreach (int b in Holds.Where(b => b + 1 < a.Measures.Count))
        {
            var pickup = notes.Where(n => n.ch == 2 && n.bar == b && n.step >= 12).ToList();
            var landing = notes.Where(n => n.ch == 2 && n.bar == b + 1 && n.step == 0).ToList();
            _out.WriteLine($"bar {b}: pickup {string.Join(" ", pickup.Select(p => p.note))} -> {string.Join(" ", landing.Select(p => p.note))}");
            Assert.True(pickup.Count >= 2, $"pickup into bar {b + 1}");
            Assert.Single(landing);
            var chord = Chord.Parse(a.Measures[b + 1].BeatChords[0]);
            if (chord != null) Assert.Contains(landing[0].note % 12, chord.Value.Tones);
        }

        // 3. call and response: the lead doesn't start notes while the melody sings (pickups and landings aside)
        var overMelody = notes.Where(n => n.ch == 2 && SongListener.MelodyNear(a, n.bar, n.step, 3, 3)
            && !(n.step >= 12 && SongListener.IsHoldOrStop(a, n.bar, 3)) && !(n.step == 0 && SongListener.IsHoldOrStop(a, n.bar - 1, 3))).ToList();
        _out.WriteLine($"lead notes over the melody: {overMelody.Count} of {notes.Count(n => n.ch == 2)}");
        Assert.Empty(overMelody);
        Assert.True(notes.Count(n => n.ch == 2) > 20);
    }
}

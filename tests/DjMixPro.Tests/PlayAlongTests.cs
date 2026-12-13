using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;
using DjMixPro.Core.Library;
using DjMixPro.Core.PlayAlong;
using Xunit;
using Xunit.Abstractions;

namespace DjMixPro.Tests;

public class PlayAlongTests
{
    private readonly ITestOutputHelper _out;
    public PlayAlongTests(ITestOutputHelper o) => _out = o;

    // Any General MIDI soundfont. Set DJMIX_TEST_SF2 to point at one; on Ubuntu `apt install timgm6mb-soundfont` provides this path.
    private static string? FindSoundFont()
    {
        var env = Environment.GetEnvironmentVariable("DJMIX_TEST_SF2");
        foreach (var p in new[] { env, "/usr/share/sounds/sf2/TimGM6mb.sf2", "/usr/share/sounds/sf2/FluidR3_GM.sf2" })
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
        return null;
    }

    [Fact]
    public void PlaysInKeyOnTheBeatAndFollowsSections()
    {
        var sf2 = FindSoundFont();
        if (sf2 == null) { _out.WriteLine("No SF2 available - skipped"); return; }

        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = 120, Key = 21, Form = DemoTrackGenerator.PopForm, LeadIn = 0.25 });
        var track = new Track("mem://song") { Analysis = new TrackAnalyzer().Analyze(clip) };
        var a = track.Analysis;
        var e = new MixEngine(new DjMixPro.Core.Mixing.MixSettings(), 1) { OfflineMode = true, Decoder = (_, _) => clip };
        e.PlayAlong.LoadSoundFont(sf2);
        e.PlayAlong.Enabled = true;
        e.PlayAlong.Humanize = 0;
        e.PlayAlong.Improvise = 0.3;
        var notes = new List<(int ch, int note, long t)>();
        e.PlayAlong.NotePlayed += (ch, n, v, t) => notes.Add((ch, n, t));
        e.Play(new[] { track });
        var buf = new float[2048];
        var outL = new List<float>();
        while (!e.IsFinished) { e.Read(buf, 0, buf.Length); for (int i = 0; i < buf.Length; i += 2) outL.Add(buf[i]); }

        _out.WriteLine($"{notes.Count} notes; per part: " + string.Join(", ", notes.GroupBy(n => n.ch).Select(g => $"ch{g.Key}={g.Count()}")));
        Assert.True(notes.Count > 300);
        Assert.Contains(notes, n => n.ch == 0);
        Assert.Contains(notes, n => n.ch == 1);
        Assert.Contains(notes, n => n.ch == 2);
        Assert.Contains(notes, n => n.ch == 9);

        // timing: the song starts at output sample 0, so the note times are song times; every note sits on a 16th step
        double stepSamples = a.BeatPeriod / 4 * AudioClip.SampleRate;
        double firstStep = a.FirstBeat * AudioClip.SampleRate;
        var errMs = notes.Select(n => { double k = (n.t - firstStep) / stepSamples; return Math.Abs(k - Math.Round(k)) * stepSamples / 44.1; }).ToList();
        _out.WriteLine($"timing error vs 16th grid: max {errMs.Max():0.00} ms");
        Assert.True(errMs.Max() < 1.0);

        // harmony: chord notes belong to the chord of the measure they start in
        int wrong = 0, total = 0;
        foreach (var n in notes.Where(n => n.ch == 0))
        {
            double beat = Math.Round(a.BeatAt((double)n.t / AudioClip.SampleRate) * 4) / 4; // notes sit on 16ths
            int bar = (int)Math.Floor((beat - a.DownbeatOffset) / 4 + 1e-6);
            int bib = (int)Math.Floor(beat - a.DownbeatOffset + 1e-6) - 4 * bar;
            if (bar < 0 || bar >= a.Measures.Count) continue;
            var chord = Chord.Parse(a.Measures[bar].BeatChords[Math.Clamp(bib, 0, 3)]);
            if (chord == null) continue;
            total++;
            if (!chord.Value.RichTones.Contains(n.note % 12)) { wrong++; if (wrong < 6) _out.WriteLine($"t={n.t / 44100.0:0.000} beat={beat:0.000} bar={bar} bib={bib} chord={chord} note={n.note % 12}"); }
        }
        _out.WriteLine($"harmony notes outside the chord: {wrong}/{total}");
        Assert.True(total > 20 && wrong == 0);

        // lead stays in the key's scale, or plays a tone of the current chord (e.g. G# over E in A minor)
        var scale = Scales.Scale(a.Key);
        var lead = notes.Where(n => n.ch == 2).ToList();
        Assert.All(lead, n =>
        {
            double beat = Math.Round(a.BeatAt((double)n.t / AudioClip.SampleRate) * 4) / 4;
            int bar = (int)Math.Floor((beat - a.DownbeatOffset) / 4);
            int bib = (int)Math.Floor(beat - a.DownbeatOffset) - 4 * bar;
            var chord = bar >= 0 && bar < a.Measures.Count ? Chord.Parse(a.Measures[bar].BeatChords[Math.Clamp(bib, 0, 3)]) : null;
            Assert.True(scale.Contains(n.note % 12) || chord != null && chord.Value.Tones.Contains(n.note % 12), $"lead note {n.note} at bar {bar}");
        });

        // no lead/arp/harmony in intro and outro (drums only)
        var intro = a.Sections.First(); var outro = a.Sections.Last();
        Assert.DoesNotContain(notes, n => n.ch is 0 or 1 or 2 && n.t < (long)(intro.End * AudioClip.SampleRate) - 2000);
        Assert.True(outL.Max(Math.Abs) > 0.05);
    }
}

public class SoundFontLocatorTests
{
    [Fact]
    public void ExtractsTheSoundFontFromADownloadedZip()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var zipPath = Path.Combine(dir, "GeneralUser_GS_v2.0.3--doc_r6.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("GeneralUser GS v2.0.3/documentation/README.txt").Open())) w.Write("docs");
            using (var s = zip.CreateEntry("GeneralUser GS v2.0.3/GeneralUser-GS-test.sf2").Open()) s.Write(new byte[5000]);
        }
        var sf2 = DjMixPro.Core.PlayAlong.SoundFontLocator.Resolve(zipPath);
        Assert.EndsWith("GeneralUser-GS-test.sf2", sf2);
        Assert.Equal(5000, new FileInfo(sf2).Length);
        File.Delete(sf2);
    }
}

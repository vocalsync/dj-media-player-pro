using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace DjMixPro.Tests;

public class StructureTests
{
    private readonly ITestOutputHelper _out;
    public StructureTests(ITestOutputHelper o) => _out = o;

    [Theory]
    [InlineData(122.0, 21)]
    [InlineData(100.0, 7)]
    public void FindsSongSectionsAndChords(double bpm, int key)
    {
        var form = DemoTrackGenerator.PopForm;
        var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = bpm, Key = key, Form = form, LeadIn = 0.2 });
        var a = new TrackAnalyzer().Analyze(clip);

        var truth = form.SelectMany(f => Enumerable.Repeat(f.label, f.bars)).ToList();
        foreach (var s in a.Sections) _out.WriteLine($"{s.Label,-11} {s.Group}  bars {s.StartMeasure + 1,3}-{s.EndMeasure,3}  ({s.Measures} measures)  {s.Start:0.0}s-{s.End:0.0}s");
        _out.WriteLine("chords: " + string.Join(" ", a.Measures.Take(40).Select(m => m.Chord)));

        int n = Math.Min(truth.Count, a.Measures.Count);
        int correct = Enumerable.Range(0, n).Count(i => a.Measures[i].Section == truth[i]);
        double acc = (double)correct / n;
        _out.WriteLine($"section accuracy {acc:P0} over {n} bars");
        Assert.Equal(truth.Count, a.Measures.Count);
        Assert.True(acc >= 0.8, $"accuracy {acc:P0}");
        Assert.Equal("intro", a.Sections[0].Label);
        Assert.Equal("outro", a.Sections[^1].Label);
        Assert.Equal(3, a.Sections.Count(s => s.Label == "chorus"));

        // JSON round trip of the per-measure song map
        var json = JsonSerializer.Serialize(a);
        var back = JsonSerializer.Deserialize<TrackAnalysis>(json)!;
        Assert.Equal(a.Measures.Count, back.Measures.Count);
        Assert.Equal(a.Sections.Count, back.Sections.Count);
    }
}

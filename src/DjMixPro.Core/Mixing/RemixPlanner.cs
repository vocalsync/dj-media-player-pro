using DjMixPro.Core.Analysis;
using DjMixPro.Core.Library;

namespace DjMixPro.Core.Mixing;

/// <summary>A loop taken from another track and layered over the playing track.</summary>
public sealed class RemixLayerPlan
{
    public required Track Source { get; init; }
    /// <summary>First bar of the loop in the source track.</summary>
    public int LoopBar { get; init; }
    public int LoopBars { get; init; } = 8;
    /// <summary>How many times the loop plays.</summary>
    public int Repeats { get; init; } = 2;
    public double BeatMultiplier { get; init; } = 1;
    public int TotalBars => LoopBars * Repeats;
    public string Description { get; init; } = "";
}

public static class RemixPlanner
{
    /// <summary>
    /// Picks a track in a compatible key and close tempo, and the 8-bar section of it that is most
    /// melodic (lots of energy, little bass) so it sits on top of the current track without the basslines
    /// or chords fighting.
    /// </summary>
    public static RemixLayerPlan? Choose(Track current, IEnumerable<Track> pool, MixSettings s, Random rng, ISet<string>? exclude = null)
    {
        var a = current.Analysis;
        if (a == null) return null;
        var candidates = new List<(Track t, double score, double mult)>();
        foreach (var t in pool)
        {
            var b = t.Analysis;
            if (b == null || t == current || (exclude?.Contains(t.Path) ?? false)) continue;
            int kd = Camelot.Distance(a.Key, b.Key);
            if (kd > 1) continue; // only same key, relative key or adjacent on the wheel
            double mult = 1, bpm = b.Bpm;
            foreach (var m in new[] { 0.5, 2.0 })
                if (Math.Abs(Math.Log(b.Bpm * m / a.Bpm)) < Math.Abs(Math.Log(bpm / a.Bpm))) { mult = m; bpm = b.Bpm * m; }
            double r = bpm / a.Bpm;
            if (Math.Abs(r - 1) > s.MaxTempoChange * 1.5) continue;
            if (b.BarCount < 24) continue;
            double score = (kd == 0 ? 2 : 1) - Math.Abs(r - 1) * 10 + rng.NextDouble();
            candidates.Add((t, score, mult));
        }
        if (candidates.Count == 0) return null;
        var pick = candidates.OrderByDescending(c => c.score).First();
        var pa = pick.t.Analysis!;

        const int loopBars = 8;
        int bestBar = -1; double best = double.MinValue;
        double median = pa.BarRms.OrderBy(v => v).ElementAt(pa.BarRms.Length / 2);
        for (int bar = Math.Max(pa.MixInBar, 0); bar + loopBars <= pa.MixOutBar; bar += 4)
        {
            double e = 0, bass = 0;
            for (int k = bar; k < bar + loopBars; k++) { e += pa.BarRms[k]; bass += pa.BarBassRatio[k]; }
            e /= loopBars; bass /= loopBars;
            if (e < 0.5 * median) continue; // skip breakdown silence
            double score = e / (median + 1e-9) * (1 - bass) + (bar % 8 == 0 ? 0.1 : 0);
            var sec = pa.SectionAt(bar);
            if (sec != null)
            {
                if (sec.Label == SectionLabels.Chorus) score += 0.5;          // hooks make the best layers
                if (sec.StartMeasure == bar) score += 0.2;                    // start where the section starts
                if (sec.Label is SectionLabels.Intro or SectionLabels.Outro) score -= 0.5;
            }
            if (score > best) { best = score; bestBar = bar; }
        }
        if (bestBar < 0) return null;

        return new RemixLayerPlan
        {
            Source = pick.t,
            LoopBar = bestBar,
            LoopBars = loopBars,
            Repeats = 2,
            BeatMultiplier = pick.mult,
            Description = $"Remix layer: {(pa.SectionAt(bestBar)?.Label ?? "loop")} (bars {bestBar + 1}-{bestBar + loopBars}) of \"{pick.t.Display}\" ({pa.Camelot}, {pa.Bpm:0.#} BPM) over \"{current.Display}\" ({a.Camelot})",
        };
    }
}

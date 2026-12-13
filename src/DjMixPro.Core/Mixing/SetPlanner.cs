using DjMixPro.Core.Analysis;
using DjMixPro.Core.Library;

namespace DjMixPro.Core.Mixing;

/// <summary>
/// Orders a pool of tracks the way a DJ builds a set: neighbours on the Camelot wheel,
/// small tempo steps, and an energy curve that builds up instead of jumping around.
/// </summary>
public static class SetPlanner
{
    /// <summary>Cost of playing <paramref name="b"/> right after <paramref name="a"/> (lower is better).</summary>
    public static double Cost(TrackAnalysis a, TrackAnalysis b)
    {
        double key = Camelot.Distance(a.Key, b.Key) switch { 0 => 0, 1 => 0.5, 2 => 2, 3 => 4, _ => 6 };
        double r = b.Bpm / a.Bpm;
        foreach (var m in new[] { 0.5, 2.0 })
            if (Math.Abs(Math.Log(r * m)) < Math.Abs(Math.Log(r))) r *= m;
        double tempo = Math.Abs(r - 1) * 100 / 2.0; // 2% tempo step = 1 point
        double energy = b.Energy - a.Energy;
        double energyCost = energy >= 0 ? energy * 0.3 : -energy * 0.8; // prefer building up
        return key + tempo + energyCost;
    }

    /// <summary>Greedy nearest-neighbour ordering followed by 2-opt improvement.</summary>
    public static List<Track> Order(IReadOnlyList<Track> tracks, Track? first = null)
    {
        var pool = tracks.Where(t => t.Analysis != null).ToList();
        var rest = tracks.Where(t => t.Analysis == null).ToList();
        if (pool.Count <= 2) return pool.Concat(rest).ToList();

        var start = first ?? pool.OrderBy(t => t.Analysis!.Energy).ThenBy(t => t.Analysis!.Bpm).First();
        var order = new List<Track> { start };
        var left = new HashSet<Track>(pool); left.Remove(start);
        while (left.Count > 0)
        {
            var cur = order[^1].Analysis!;
            var next = left.OrderBy(t => Cost(cur, t.Analysis!)).First();
            order.Add(next); left.Remove(next);
        }

        // 2-opt on the open path (keep the first track fixed)
        bool improved = true; int guard = 0;
        while (improved && guard++ < 50)
        {
            improved = false;
            for (int i = 1; i < order.Count - 1; i++)
                for (int j = i + 1; j < order.Count; j++)
                {
                    double before = PathCost(order, i - 1, j + 1);
                    order.Reverse(i, j - i + 1);
                    double after = PathCost(order, i - 1, j + 1);
                    if (after + 1e-9 < before) improved = true;
                    else order.Reverse(i, j - i + 1);
                }
        }
        return order.Concat(rest).ToList();
    }

    private static double PathCost(List<Track> o, int from, int to)
    {
        double c = 0;
        for (int k = Math.Max(0, from); k < Math.Min(o.Count, to + 1) - 1; k++) c += Cost(o[k].Analysis!, o[k + 1].Analysis!);
        return c;
    }
}

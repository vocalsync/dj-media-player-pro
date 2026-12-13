using DjMixPro.Core.Mixing;

namespace DjMixPro.Core.PlayAlong;

/// <summary>A triad chord: root pitch class and quality.</summary>
public readonly record struct Chord(int Root, bool Minor)
{
    private static readonly string[] Names = { "C", "Db", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B" };

    public static Chord? Parse(string? s)
    {
        if (string.IsNullOrEmpty(s) || s == "N") return null;
        bool minor = s.EndsWith('m');
        var root = minor ? s[..^1] : s;
        int pc = Array.IndexOf(Names, root);
        if (pc < 0)
        {
            pc = root switch { "C#" => 1, "D#" => 3, "Gb" => 6, "G#" => 8, "A#" => 10, _ => -1 };
            if (pc < 0) return null;
        }
        return new Chord(pc, minor);
    }

    public static Chord TonicOf(int key) => new(Camelot.Tonic(Math.Max(0, key)), Camelot.IsMinor(Math.Max(0, key)));

    /// <summary>Pitch classes of root, third and fifth.</summary>
    public int[] Tones => new[] { Root, (Root + (Minor ? 3 : 4)) % 12, (Root + 7) % 12 };

    /// <summary>Tones plus a colour note (7th) that fits the key.</summary>
    public int[] RichTones => new[] { Root, (Root + (Minor ? 3 : 4)) % 12, (Root + 7) % 12, (Root + (Minor ? 10 : 11)) % 12 };

    public override string ToString() => Names[Root] + (Minor ? "m" : "");
}

public static class Scales
{
    private static readonly int[] MajorSteps = { 0, 2, 4, 5, 7, 9, 11 };
    private static readonly int[] MinorSteps = { 0, 2, 3, 5, 7, 8, 10 };
    private static readonly int[] MajorPenta = { 0, 2, 4, 7, 9 };
    private static readonly int[] MinorPenta = { 0, 3, 5, 7, 10 };

    public static int[] Scale(int key) => Pcs(key, Camelot.IsMinor(key) ? MinorSteps : MajorSteps);
    public static int[] Pentatonic(int key) => Pcs(key, Camelot.IsMinor(key) ? MinorPenta : MajorPenta);

    private static int[] Pcs(int key, int[] steps)
    {
        int t = Camelot.Tonic(Math.Max(0, key));
        return steps.Select(s => (t + s) % 12).ToArray();
    }

    /// <summary>All MIDI notes in [lo, hi] whose pitch class is in <paramref name="pcs"/>.</summary>
    public static List<int> NotesIn(IEnumerable<int> pcs, int lo, int hi)
    {
        var set = new HashSet<int>(pcs);
        var r = new List<int>();
        for (int n = lo; n <= hi; n++) if (set.Contains(n % 12)) r.Add(n);
        return r;
    }

    /// <summary>Voice-leads a chord: the voicing in [lo, hi] closest to the previous one.</summary>
    public static int[] Voice(int[] pcs, int[]? previous, int lo, int hi)
    {
        var options = new List<int[]>();
        // every inversion, rooted in each octave of the range
        for (int baseNote = lo; baseNote <= hi; baseNote++)
        {
            if (!pcs.Contains(baseNote % 12)) continue;
            var v = new List<int> { baseNote };
            foreach (var pc in pcs)
            {
                if (pc == baseNote % 12) continue;
                int n = baseNote + ((pc - baseNote % 12 + 12) % 12);
                v.Add(n);
            }
            if (v.Max() <= hi) options.Add(v.OrderBy(x => x).ToArray());
        }
        if (options.Count == 0) return pcs.Select(p => lo + ((p - lo % 12 + 12) % 12)).ToArray();
        if (previous == null || previous.Length == 0)
            return options.OrderBy(o => Math.Abs(o.Average() - (lo + hi) / 2.0)).First();
        double prevAvg = previous.Average();
        return options.OrderBy(o => o.Sum(n => previous.Min(p => Math.Abs(p - n))) + 0.5 * Math.Abs(o.Average() - prevAvg)).First();
    }
}

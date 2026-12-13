using DjMixPro.Core.Mixing;

namespace DjMixPro.Core.Analysis;

/// <summary>One measure (bar) of a song, as stored in the per-song JSON.</summary>
public sealed class Measure
{
    public int Index { get; set; }
    /// <summary>Start time in seconds.</summary>
    public double Start { get; set; }
    public double Duration { get; set; }
    /// <summary>Local tempo of this measure.</summary>
    public double Bpm { get; set; }
    /// <summary>Section label (intro, verse, pre-chorus, chorus, bridge, breakdown, outro).</summary>
    public string Section { get; set; } = "";
    /// <summary>Main chord of the measure ("Am", "F", "N" = no clear chord).</summary>
    public string Chord { get; set; } = "N";
    /// <summary>Chord on each beat of the measure.</summary>
    public string[] BeatChords { get; set; } = Array.Empty<string>();
    /// <summary>Loudness 0..1 relative to the loudest measure of the song.</summary>
    public double Energy { get; set; }
    /// <summary>Share of energy below ~200 Hz (kick and bass).</summary>
    public double Bass { get; set; }
    /// <summary>
    /// What the band does on each 16th step: X = hit (drums + new notes), n = new notes, x = drum accent,
    /// - = held (sound continues, nothing new), . = silent (a stop).
    /// </summary>
    public string Feel { get; set; } = "";
    /// <summary>MIDI note of the melody starting on each 16th step (-1 = none).</summary>
    public int[] Melody { get; set; } = Array.Empty<int>();
}

/// <summary>A labelled section of the song.</summary>
public sealed class Section
{
    public string Label { get; set; } = "";
    /// <summary>Sections that sound alike share a group letter (A, B, C...).</summary>
    public string Group { get; set; } = "";
    public int StartMeasure { get; set; }
    public int Measures { get; set; }
    public double Start { get; set; }
    public double End { get; set; }
    public int EndMeasure => StartMeasure + Measures;
    public override string ToString() => $"{Label} ({Group}) bars {StartMeasure + 1}-{EndMeasure}";
}

public static class SectionLabels
{
    public const string Intro = "intro", Verse = "verse", PreChorus = "pre-chorus", Chorus = "chorus",
        Bridge = "bridge", Breakdown = "breakdown", Outro = "outro";
}

/// <summary>
/// Finds chords per beat and splits the song into sections from a bar-by-bar self-similarity analysis
/// (harmony + timbre + loudness), then names them with the rules a DJ or producer would use:
/// the loud, most repeated part is the chorus, the repeated part before it the verse, a short distinct
/// lead-in to the chorus the pre-chorus, a one-off part late in the song the bridge, quiet bass-less
/// parts in the middle are breakdowns, and the quiet ends are intro and outro.
/// </summary>
public static class StructureAnalyzer
{
    /// <summary>Average bar-to-bar similarity above which two segments count as the same part.</summary>
    public static double GroupThreshold { get; set; } = 0.6;

    private static readonly string[] Pitch = { "C", "Db", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B" };

    public static void Analyze(TrackAnalysis a, IReadOnlyList<double[]> chromaFrames, double chromaFrameSec, double chromaOffsetSec,
        float[][] timbreFrames, double timbreFps)
    {
        int bars = a.BarCount;
        var measures = new List<Measure>(bars);
        if (bars == 0) { a.Measures = measures; a.Sections = new(); return; }

        double maxRms = Math.Max(1e-9, a.BarRms.Max());
        var barChroma = new double[bars][];
        var barTimbre = new double[bars][];
        for (int b = 0; b < bars; b++)
        {
            double t0 = a.BarTime(b), t1 = a.BarTime(b + 1);
            var beatChords = new string[4];
            var sum = new double[12];
            for (int q = 0; q < 4; q++)
            {
                double s = a.BeatTime(a.DownbeatOffset + 4 * b + q), e = s + a.BeatPeriod;
                var c = Mean(chromaFrames, (s - chromaOffsetSec) / chromaFrameSec, (e - chromaOffsetSec) / chromaFrameSec);
                beatChords[q] = ChordName(c);
                for (int p = 0; p < 12; p++) sum[p] += c[p];
            }
            barChroma[b] = Normalize(sum);
            barTimbre[b] = Normalize(MeanF(timbreFrames, t0 * timbreFps, t1 * timbreFps));

            measures.Add(new Measure
            {
                Index = b,
                Start = Math.Round(t0, 4),
                Duration = Math.Round(t1 - t0, 4),
                Bpm = a.Bpm,
                Chord = ChordName(sum),
                BeatChords = beatChords,
                Energy = Math.Round(a.BarRms[b] / maxRms, 3),
                Bass = Math.Round(a.BarBassRatio[b], 3),
            });
        }

        var sections = Segment(a, barChroma, barTimbre, measures);
        foreach (var s in sections)
            for (int b = s.StartMeasure; b < s.EndMeasure; b++) measures[b].Section = s.Label;
        a.Measures = measures;
        a.Sections = sections;
    }

    // ---------------------------------------------------------------- chords

    private static readonly double[][] ChordTemplates = BuildTemplates();

    private static double[][] BuildTemplates()
    {
        var t = new double[24][];
        for (int r = 0; r < 12; r++)
        {
            t[r] = new double[12]; t[r][r] = 1; t[r][(r + 4) % 12] = 0.9; t[r][(r + 7) % 12] = 0.8;
            t[12 + r] = new double[12]; t[12 + r][r] = 1; t[12 + r][(r + 3) % 12] = 0.9; t[12 + r][(r + 7) % 12] = 0.8;
        }
        return t;
    }

    public static string ChordName(double[] chroma)
    {
        double tot = chroma.Sum();
        if (tot <= 1e-9) return "N";
        double best = double.MinValue; int bi = 0;
        for (int k = 0; k < 24; k++)
        {
            double s = Cos(chroma, ChordTemplates[k]);
            if (s > best) { best = s; bi = k; }
        }
        if (best < 0.55) return "N";
        return Pitch[bi % 12] + (bi >= 12 ? "m" : "");
    }

    // ---------------------------------------------------------------- segmentation

    private static List<Section> Segment(TrackAnalysis a, double[][] chroma, double[][] timbre, List<Measure> m)
    {
        int n = chroma.Length;
        var feat = new double[n][];
        for (int b = 0; b < n; b++)
        {
            var f = new double[chroma[b].Length + timbre[b].Length + 2];
            chroma[b].CopyTo(f, 0);
            timbre[b].CopyTo(f, 12);
            f[^2] = m[b].Energy * 2;
            f[^1] = m[b].Bass * 2;
            feat[b] = f;
        }
        // Standardise every feature across the song so cosine similarity measures real differences.
        int dims = feat[0].Length;
        for (int d = 0; d < dims; d++)
        {
            double mean = 0, sq = 0;
            for (int b = 0; b < n; b++) mean += feat[b][d];
            mean /= n;
            for (int b = 0; b < n; b++) sq += (feat[b][d] - mean) * (feat[b][d] - mean);
            double sd = Math.Sqrt(sq / n) + 1e-9;
            for (int b = 0; b < n; b++) feat[b][d] = (feat[b][d] - mean) / sd;
        }

        // Novelty along the diagonal of the self-similarity matrix (checkerboard kernel, 4 bars each side).
        const int K = 4;
        var nov = new double[n + 1];
        for (int b = 1; b < n; b++)
        {
            double within = 0, across = 0; int cw = 0, ca = 0;
            for (int i = Math.Max(0, b - K); i < b; i++)
                for (int j = b; j < Math.Min(n, b + K); j++) { across += Cos(feat[i], feat[j]); ca++; }
            for (int i = Math.Max(0, b - K); i < b; i++)
                for (int j = Math.Max(0, b - K); j < b; j++) if (i != j) { within += Cos(feat[i], feat[j]); cw++; }
            for (int i = b; i < Math.Min(n, b + K); i++)
                for (int j = b; j < Math.Min(n, b + K); j++) if (i != j) { within += Cos(feat[i], feat[j]); cw++; }
            double w = cw > 0 ? within / cw : 1, x = ca > 0 ? across / ca : 1;
            double energyJump = Math.Abs(Avg(m, b - 2, b) - Avg(m, b, b + 2));
            nov[b] = (w - x) + energyJump;
            int rel = b - a.MixInBar;
            if (rel % 8 == 0) nov[b] *= 1.5;        // phrases start every 8 bars...
            else if (rel % 4 == 0) nov[b] *= 1.2;   // ...or at least every 4
            else nov[b] *= 0.6;
        }

        // Pick boundaries: local maxima above an adaptive threshold, at least 4 bars apart.
        var cand = Enumerable.Range(1, n - 1).Where(b => nov[b] > 0).OrderByDescending(b => nov[b]).ToList();
        double thr = cand.Count > 0 ? Median(cand.Select(b => nov[b]).ToList()) * 1.2 : 0;
        var bounds = new List<int> { 0, n };
        if (a.MixInBar > 0 && a.MixInBar < n) bounds.Add(a.MixInBar);
        foreach (var b in cand)
        {
            if (nov[b] < thr) break;
            if (bounds.All(x => Math.Abs(x - b) >= 4)) bounds.Add(b);
        }
        bounds = bounds.Distinct().OrderBy(x => x).ToList();

        var segs = new List<Section>();
        for (int i = 0; i + 1 < bounds.Count; i++)
            segs.Add(new Section { StartMeasure = bounds[i], Measures = bounds[i + 1] - bounds[i] });

        // Group similar segments (repetition) by comparing their bars in order.
        var groupOf = new int[segs.Count];
        int groups = 0;
        for (int i = 0; i < segs.Count; i++)
        {
            groupOf[i] = -1;
            for (int j = 0; j < i && groupOf[i] < 0; j++)
                if (SegmentSimilarity(feat, segs[i], segs[j]) > GroupThreshold) groupOf[i] = groupOf[j];
            if (groupOf[i] < 0) groupOf[i] = groups++;
        }
        for (int i = 0; i < segs.Count; i++) segs[i].Group = ((char)('A' + Math.Min(25, groupOf[i]))).ToString();

        Label(segs, groupOf, m);

        // Merge neighbours that ended up with the same label and group.
        var merged = new List<Section>();
        foreach (var s in segs)
        {
            if (merged.Count > 0 && merged[^1].Label == s.Label && merged[^1].Group == s.Group)
                merged[^1].Measures += s.Measures;
            else merged.Add(s);
        }
        foreach (var s in merged)
        {
            s.Start = Math.Round(a.BarTime(s.StartMeasure), 4);
            s.End = Math.Round(Math.Min(a.Duration, a.BarTime(s.EndMeasure)), 4);
        }
        return merged;
    }

    private static void Label(List<Section> segs, int[] groupOf, List<Measure> m)
    {
        int n = segs.Count;
        var energy = segs.Select(s => Avg(m, s.StartMeasure, s.EndMeasure)).ToArray();
        var bass = segs.Select(s => m.Skip(s.StartMeasure).Take(s.Measures).Average(x => x.Bass)).ToArray();
        double songEnergy = m.Average(x => x.Energy);
        var count = new Dictionary<int, int>();
        foreach (var g in groupOf) count[g] = count.GetValueOrDefault(g) + 1;
        int totalBars = m.Count;

        // Intro / outro: quiet or one-off segments at the ends.
        bool[] fixedLabel = new bool[n];
        if (n >= 3)
        {
            // a group that only ever appears at the very start and/or end (e.g. the same drum loop) is intro/outro material
            bool OnlyAtEnds(int g) => Enumerable.Range(0, n).Where(i => groupOf[i] == g).All(i => i == 0 || i == n - 1);
            if (energy[0] < 0.85 * songEnergy || OnlyAtEnds(groupOf[0]) && segs[0].Measures <= 32)
            { segs[0].Label = SectionLabels.Intro; fixedLabel[0] = true; }
            if (energy[n - 1] < 0.85 * songEnergy || OnlyAtEnds(groupOf[n - 1]) && segs[n - 1].Measures <= 32)
            { segs[n - 1].Label = SectionLabels.Outro; fixedLabel[n - 1] = true; }
        }

        // Chorus: the loudest group, favouring groups that repeat.
        var middleGroups = Enumerable.Range(0, n).Where(i => !fixedLabel[i]).Select(i => groupOf[i]).Distinct().ToList();
        int chorusGroup = -1; double bestScore = double.MinValue;
        foreach (var g in middleGroups)
        {
            var idx = Enumerable.Range(0, n).Where(i => groupOf[i] == g && !fixedLabel[i]).ToList();
            double e = idx.Average(i => energy[i]);
            double score = e * (count[g] >= 2 ? 1.25 : 1.0);
            if (score > bestScore) { bestScore = score; chorusGroup = g; }
        }

        for (int i = 0; i < n; i++)
        {
            if (fixedLabel[i]) continue;
            var s = segs[i];
            double pos = (s.StartMeasure + s.Measures / 2.0) / totalBars;
            if (groupOf[i] == chorusGroup) s.Label = SectionLabels.Chorus;
            else if (energy[i] < 0.6 * songEnergy && bass[i] < 0.5 * bass.Average()) s.Label = SectionLabels.Breakdown;
            else if (count[groupOf[i]] == 1 && pos > 0.55) s.Label = SectionLabels.Bridge;
            else s.Label = SectionLabels.Verse;
        }
        // Pre-chorus: a short non-chorus segment directly before a chorus that differs from the verse before it.
        for (int i = 1; i < n; i++)
        {
            var s = segs[i];
            if (segs[i].Label == SectionLabels.Verse && i + 1 < n && segs[i + 1].Label == SectionLabels.Chorus
                && s.Measures <= 8 && segs[i - 1].Label == SectionLabels.Verse && groupOf[i - 1] != groupOf[i])
                s.Label = SectionLabels.PreChorus;
        }
        if (n == 1) segs[0].Label = SectionLabels.Verse;
    }

    private static double SegmentSimilarity(double[][] f, Section x, Section y)
    {
        int len = Math.Min(x.Measures, y.Measures);
        if (Math.Max(x.Measures, y.Measures) > 2 * len) return 0;
        double s = 0;
        for (int k = 0; k < len; k++) s += Cos(f[x.StartMeasure + k], f[y.StartMeasure + k]);
        return s / len;
    }

    // ---------------------------------------------------------------- helpers

    private static double Avg(List<Measure> m, int from, int to)
    {
        from = Math.Max(0, from); to = Math.Min(m.Count, to);
        if (to <= from) return 0;
        double s = 0; for (int i = from; i < to; i++) s += m[i].Energy; return s / (to - from);
    }

    private static double Median(List<double> v) { v.Sort(); return v[v.Count / 2]; }

    private static double[] Mean(IReadOnlyList<double[]> frames, double f0, double f1)
    {
        var r = new double[12];
        int a = Math.Max(0, (int)Math.Floor(f0)), b = Math.Min(frames.Count, (int)Math.Ceiling(f1));
        for (int i = a; i < b; i++) for (int p = 0; p < 12; p++) r[p] += frames[i][p];
        return r;
    }

    private static double[] MeanF(float[][] frames, double f0, double f1)
    {
        int dim = frames.Length > 0 ? frames[0].Length : 0;
        var r = new double[dim];
        int a = Math.Max(0, (int)f0), b = Math.Min(frames.Length, (int)f1);
        for (int i = a; i < b; i++) for (int p = 0; p < dim; p++) r[p] += Math.Log(1 + frames[i][p]);
        return r;
    }

    private static double[] Normalize(double[] v)
    {
        double n = Math.Sqrt(v.Sum(x => x * x));
        return n > 0 ? v.Select(x => x / n).ToArray() : v;
    }

    private static double Cos(double[] a, double[] b)
    {
        double ab = 0, aa = 0, bb = 0;
        for (int i = 0; i < a.Length; i++) { ab += a[i] * b[i]; aa += a[i] * a[i]; bb += b[i] * b[i]; }
        return aa > 0 && bb > 0 ? ab / Math.Sqrt(aa * bb) : 0;
    }
}

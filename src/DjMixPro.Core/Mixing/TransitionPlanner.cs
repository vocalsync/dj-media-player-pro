using DjMixPro.Core.Analysis;


namespace DjMixPro.Core.Mixing;

public sealed class MixSettings
{
    /// <summary>Length of the tempo ramp at the end of each track, in seconds (the "last 30 seconds").</summary>
    public double RampSeconds { get; set; } = 30;
    /// <summary>Crossfade length in bars for keys that are not related on the Camelot wheel.</summary>
    public int BlendBars { get; set; } = 8;
    /// <summary>Crossfade length in bars when the two tracks are in compatible keys (long harmonic blend).</summary>
    public int HarmonicBlendBars { get; set; } = 16;
    /// <summary>Crossfade length in bars when the keys clash. Kept short so the chords barely overlap.</summary>
    public int ClashBlendBars { get; set; } = 4;
    /// <summary>
    /// Largest tempo change the outgoing song makes to meet the next one, as a fraction (0.12 = +/-12%).
    /// The incoming song always starts at its own tempo; songs further apart get a quick fade instead.
    /// </summary>
    public double MaxTempoChange { get; set; } = 0.12;
    /// <summary>Layer loops from other tracks in compatible keys on top of the current track.</summary>
    public bool RemixLayers { get; set; } = false;
    /// <summary>Chance (0..1) of starting a remix layer at each eligible phrase.</summary>
    public double RemixChance { get; set; } = 0.5;
    /// <summary>After the last track, blend back into the first one (or start a new smart-shuffle round).</summary>
    public bool LoopSet { get; set; }
    /// <summary>Pick each next track live: the unplayed track with the smoothest transition from the current one.</summary>
    public bool SmartShuffle { get; set; }
    /// <summary>Order the queue by key, tempo and energy instead of playing it as listed.</summary>
    public bool HarmonicOrder { get; set; } = true;
}

public enum TransitionStyle
{
    /// <summary>Beat-matched EQ blend (bass swap in the middle).</summary>
    BeatMatchedBlend,
    /// <summary>Long beat-matched blend between tracks in compatible keys: a live mashup.</summary>
    HarmonicMashup,
    /// <summary>Beat-matched but short, with the incoming melody held back, because the keys clash.</summary>
    ShortBlend,
    /// <summary>Tempos too far apart to beat-match: short filtered fade on the downbeat.</summary>
    QuickFade,
    /// <summary>
    /// The outgoing song ends on a held, ringing chord: keep counting its beats through the ring-out and drop the
    /// next song so its first downbeat lands on the next "one".
    /// </summary>
    CatchTheOne,
}

public sealed class TransitionPlan
{
    public TransitionStyle Style { get; init; }
    /// <summary>Source time in track A where the tempo ramp begins.</summary>
    public double RampStartA { get; set; }
    /// <summary>Source time in track A where track B comes in.</summary>
    public double XfadeStartA { get; set; }
    /// <summary>Source time in track A where track A is gone.</summary>
    public double XfadeEndA { get; set; }
    /// <summary>Source time in track A where the tempo ramp is complete (defaults to <see cref="XfadeEndA"/>).</summary>
    public double? RampEndA { get; set; }
    /// <summary>Source time in track B that lines up with <see cref="XfadeStartA"/> (a downbeat).</summary>
    public double StartB { get; set; }
    public double BpmA { get; init; }
    /// <summary>B's BPM expressed on A's beat scale (B's BPM x 0.5, 1 or 2).</summary>
    public double BpmB { get; init; }
    /// <summary>B's beat multiplier: 2 means one B beat spans two A beats (half-time), 0.5 the opposite.</summary>
    public double BeatMultiplier { get; init; } = 1;
    /// <summary>BPM the master clock reaches at the end of the ramp.</summary>
    public double MeetBpm { get; init; }
    public bool BeatSync => Style != TransitionStyle.QuickFade;
    public int Bars { get; init; }
    public int KeyDistance { get; init; }
    public string Description { get; init; } = "";

    /// <summary>Master BPM while A is playing, as a function of A's source position.</summary>
    public double MasterBpmAt(double posA)
    {
        if (!BeatSync) return BpmA;
        double len = (RampEndA ?? XfadeEndA) - RampStartA;
        double t = len <= 0 ? 1 : Math.Clamp((posA - RampStartA) / len, 0, 1);
        t = t * t * (3 - 2 * t); // smoothstep: no sudden tempo jumps
        return BpmA + (MeetBpm - BpmA) * t;
    }

    /// <summary>0..1 progress through the crossfade.</summary>
    public double Progress(double posA) =>
        Math.Clamp((posA - XfadeStartA) / Math.Max(1e-6, XfadeEndA - XfadeStartA), 0, 1);
}

public static class TransitionPlanner
{
    /// <summary>
    /// Plans the transition from <paramref name="a"/> to <paramref name="b"/>.
    /// <paramref name="earliestA"/> is the earliest A position the crossfade may start (e.g. the current play position).
    /// <paramref name="forceBars"/> forces a crossfade length (used by "Mix now").
    /// </summary>
    public static TransitionPlan Plan(TrackAnalysis a, TrackAnalysis b, MixSettings s, double earliestA = 0, int? forceBars = null)
    {
        // Half / double time: compare on whichever scale is closest (e.g. 87 BPM hip-hop vs 174 DnB).
        double mult = 1, bpmB = b.Bpm;
        foreach (var m in new[] { 0.5, 2.0 })
            if (Math.Abs(Math.Log(b.Bpm * m / a.Bpm)) < Math.Abs(Math.Log(bpmB / a.Bpm))) { mult = m; bpmB = b.Bpm * m; }

        double ratio = bpmB / a.Bpm;
        double max = s.MaxTempoChange;
        int keyDist = Camelot.Distance(a.Key, b.Key);

        // The outgoing song does all the tempo work: it ramps to the next song's own tempo before the
        // next song comes in, so the next song always starts (and stays) at its original speed.
        TransitionStyle style;
        double meet;
        if (Math.Abs(ratio - 1) <= max)
        {
            meet = bpmB;
            style = keyDist <= 1 ? TransitionStyle.HarmonicMashup : keyDist >= 3 ? TransitionStyle.ShortBlend : TransitionStyle.BeatMatchedBlend;
        }
        else
        {
            meet = a.Bpm;
            style = TransitionStyle.QuickFade;
        }

        // "Catch the one": the song ends on a ringing chord, so count through it and land B on the next downbeat.
        if (!forceBars.HasValue && style != TransitionStyle.QuickFade && a.HasRingOut)
        {
            double hit = a.BeatTime(a.RingOutBeat);
            double catchAt = a.BeatTime(a.RingOutBeat + 4);
            if (hit > earliestA + 1)
            {
                bool compatible = keyDist <= 1;
                double xEndC = a.BeatTime(a.RingOutBeat + (compatible ? 12 : 6));
                var endChord = a.Measures.Count > 0 ? a.Measures[^1].Chord : "";
                return new TransitionPlan
                {
                    Style = TransitionStyle.CatchTheOne,
                    RampStartA = Math.Max(Math.Max(earliestA, a.BarTime(a.MixInBar)), catchAt - s.RampSeconds),
                    RampEndA = catchAt,
                    XfadeStartA = catchAt,
                    XfadeEndA = xEndC,
                    StartB = b.BarTime(b.MixInBar),
                    BpmA = a.Bpm,
                    BpmB = bpmB,
                    BeatMultiplier = mult,
                    MeetBpm = meet,
                    Bars = 1,
                    KeyDistance = keyDist,
                    Description = $"Catch the one: this song ends on a held chord ringing {a.RingOutSeconds:0.0}s; counting 2-3-4 through it " +
                                  $"(tempo {a.Bpm:0.#} -> {meet:0.#} BPM), the next song drops on the following downbeat. " +
                                  (compatible ? $"Keys fit ({a.Camelot} -> {b.Camelot}), so the chord rings on under it." : $"Keys clash ({a.Camelot} -> {b.Camelot}), so the ring is cut quickly."),
                };
            }
        }

        int bars = forceBars ?? style switch
        {
            TransitionStyle.HarmonicMashup => s.HarmonicBlendBars,
            TransitionStyle.ShortBlend => s.ClashBlendBars,
            TransitionStyle.QuickFade => 2,
            _ => s.BlendBars,
        };

        // Make sure B's intro is long enough to carry the blend.
        int bAvail = Math.Max(1, b.BarCount - b.MixInBar);
        bars = Math.Clamp(bars, 1, Math.Max(1, Math.Min(bars, bAvail / 2)));

        // End of the blend = where A's music ends (outro faded).
        int endBar = a.MixOutBar > 0 ? a.MixOutBar : a.BarCount;
        string structure = "";
        var outro = a.Sections.LastOrDefault(x => x.Label == SectionLabels.Outro);
        var intro = b.Sections.FirstOrDefault(x => x.Label == SectionLabels.Intro);
        if (!forceBars.HasValue && style != TransitionStyle.QuickFade && outro != null)
        {
            // Classic DJ blend: A's outro plays under B's intro, and B's first verse/drop lands as A ends.
            endBar = Math.Min(endBar, outro.EndMeasure);
            int len = s.BlendBars <= 2
                ? bars // a 1 or 2 bar blend was asked for: land it at the end of the outro, don't stretch it over the outro
                : Math.Clamp(outro.EndMeasure - outro.StartMeasure, 4, Math.Max(bars, 16));
            if (intro != null && intro.Measures >= 4) len = Math.Min(len, intro.Measures);
            if (style == TransitionStyle.ShortBlend) len = Math.Min(len, bars);
            bars = Math.Min(len, Math.Max(1, endBar - a.MixInBar));
            structure = style == TransitionStyle.ShortBlend
                ? " Short blend at the end of A's outro to keep the clashing keys apart."
                : intro != null && bars >= intro.Measures
                ? $" A's outro under B's {intro.Measures}-bar intro, so B's {b.SectionAt(intro.EndMeasure)?.Label ?? "main part"} lands as A ends."
                : " Blending over A's outro.";
        }
        int startBar = endBar - bars;
        int phrase = startBar - ((startBar % 8) + 8) % 8;
        if (structure.Length == 0 && phrase >= a.MixInBar && startBar - phrase <= 4) startBar = phrase;

        int earliestBar = (int)Math.Ceiling(Math.Max(0, (earliestA - a.BarTime(0)) / (4 * a.BeatPeriod)));
        if (forceBars.HasValue)
        {
            // "Mix now": start at the next bar line. If the tempo has to move, give the ramp one bar first
            // so the next song still comes in at its own tempo.
            bool needsRamp = style != TransitionStyle.QuickFade && Math.Abs(meet - a.Bpm) > 0.05;
            startBar = earliestBar + (needsRamp ? 1 : 0);
            if (startBar >= a.BarCount) startBar = Math.Max(0, a.BarCount - 1);
            bars = Math.Max(1, Math.Min(bars, a.BarCount - startBar));
        }
        else if (startBar < earliestBar)
        {
            startBar = earliestBar;
            bars = Math.Max(1, Math.Min(bars, a.BarCount - startBar));
        }
        startBar = Math.Max(startBar, 0);

        double xStart = a.BarTime(startBar);
        double xEnd = a.BarTime(startBar + bars);
        xEnd = Math.Min(xEnd, a.Duration);
        // The ramp ends where B comes in.
        double rampStart = Math.Max(Math.Max(earliestA, a.BarTime(a.MixInBar)), xStart - s.RampSeconds);
        if (style == TransitionStyle.QuickFade) rampStart = xStart;

        double startB = b.BarTime(b.MixInBar);

        string keyText = keyDist switch
        {
            0 => "same key",
            1 => "harmonic neighbours",
            2 => "two steps on the Camelot wheel",
            _ => "keys clash",
        };
        string desc = style switch
        {
            TransitionStyle.QuickFade => $"Quick fade ({a.Bpm:0.#} -> {b.Bpm:0.#} BPM is too far to beat-match), {keyText}",
            _ => $"{StyleName(style)} over {bars} bar{(bars == 1 ? "" : "s")}: tempo {a.Bpm:0.#} -> {meet:0.#} BPM over {xStart - rampStart:0}s before the next song comes in at its own tempo, " +
                 $"{a.Camelot} -> {b.Camelot} ({keyText}).{structure}",
        };

        return new TransitionPlan
        {
            Style = style,
            RampStartA = rampStart,
            RampEndA = xStart,
            XfadeStartA = xStart,
            XfadeEndA = xEnd,
            StartB = startB,
            BpmA = a.Bpm,
            BpmB = bpmB,
            BeatMultiplier = mult,
            MeetBpm = meet,
            Bars = bars,
            KeyDistance = keyDist,
            Description = desc,
        };
    }

    public static string StyleName(TransitionStyle s) => s switch
    {
        TransitionStyle.HarmonicMashup => "Harmonic mashup blend",
        TransitionStyle.ShortBlend => "Short blend",
        TransitionStyle.QuickFade => "Quick fade",
        TransitionStyle.CatchTheOne => "Catch the one",
        _ => "Beat-matched blend",
    };
}

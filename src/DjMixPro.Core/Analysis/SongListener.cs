using DjMixPro.Core.Dsp;

namespace DjMixPro.Core.Analysis;

/// <summary>
/// "Listens" to a song before the play-along joins in, the way a session player would on a first run-through:
/// where the drums accent (the groove), whether it swings, where the band holds a chord or stops dead,
/// and where the melody sings, note by note, at 16th-note resolution. The result goes into the song map:
/// <see cref="Measure.Feel"/> and <see cref="Measure.Melody"/> per bar, <see cref="TrackAnalysis.Groove"/>,
/// <see cref="TrackAnalysis.BassGroove"/> and <see cref="TrackAnalysis.Swing"/> for the whole song.
/// </summary>
public static class SongListener
{
    // Feel characters, one per 16th step.
    public const char Hit = 'X';      // drums and new notes together (a band hit)
    public const char Notes = 'n';    // new pitched notes without a drum accent
    public const char Drum = 'x';     // drum / rhythmic accent, harmony unchanged
    public const char Sustain = '-';  // sound continues, nothing new is played (a hold)
    public const char Silent = '.';   // the band stops

    public const int MelodyLow = 58, MelodyHigh = 91; // Bb3 .. G6

    private const int PN = 2048, PHop = 256;
    private const int PitchLo = 43, PitchHi = 96;

    /// <param name="x">Mono audio at <paramref name="sr"/> (22.05 kHz).</param>
    /// <param name="full">Full-band onset envelope (normalized), frames at <paramref name="fps"/>.</param>
    /// <param name="low">Low-band (kick / bass) onset envelope.</param>
    /// <param name="frameEnergy">Energy per onset frame.</param>
    /// <param name="frameTime">Maps an onset-frame index to seconds.</param>
    public static void Listen(TrackAnalysis a, float[] x, int sr, float[] full, float[] low, float[] frameEnergy,
        Func<double, double> frameTime, Func<double, double> timeToFrame)
    {
        int bars = a.Measures.Count;
        if (bars == 0) return;
        double stepSec = a.BeatPeriod / 4;

        // ---- pitched onsets (new notes) from a harmonic-salience spectrogram
        var (pFlux, pFps, pOffset) = PitchFlux(x, sr);
        int nPitch = PitchHi - PitchLo + 1;

        int steps = bars * 16;
        var accent = new double[steps];
        var lowAcc = new double[steps];
        var energy = new double[steps];
        var newNotes = new double[steps];
        var stepPitch = new double[steps][];

        for (int b = 0; b < bars; b++)
            for (int s = 0; s < 16; s++)
            {
                int i = b * 16 + s;
                double t = StepTime(a, b, s);
                double f0 = timeToFrame(t - 0.25 * stepSec), f1 = timeToFrame(t + 0.6 * stepSec);
                double fe0 = timeToFrame(t), fe1 = timeToFrame(t + stepSec);
                double acc = 0, la = 0, e = 0; int ne = 0;
                for (int f = (int)Math.Floor(f0); f <= (int)Math.Ceiling(f1); f++)
                    if (f >= 0 && f < full.Length) { acc = Math.Max(acc, full[f] + low[f]); la = Math.Max(la, low[f]); }
                for (int f = (int)Math.Floor(fe0); f < (int)Math.Ceiling(fe1); f++)
                    if (f >= 0 && f < frameEnergy.Length) { e += frameEnergy[f]; ne++; }
                accent[i] = acc; lowAcc[i] = la; energy[i] = ne > 0 ? e / ne : 0;

                var sp = new double[nPitch];
                int p0 = (int)Math.Floor((t - 0.15 * stepSec - pOffset) * pFps), p1 = (int)Math.Ceiling((t + 0.7 * stepSec - pOffset) * pFps);
                for (int f = Math.Max(0, p0); f <= p1 && f < pFlux.Length; f++)
                    for (int p = 0; p < nPitch; p++) sp[p] = Math.Max(sp[p], pFlux[f][p]);
                stepPitch[i] = sp;
            }

        // A note's onset belongs to the step where its rise is strongest (the window of the step before
        // already catches the very start of it): keep each pitch only on its peak step.
        var peaked = new double[steps][];
        for (int i = 0; i < steps; i++)
        {
            var sp = (double[])stepPitch[i].Clone();
            for (int p = 0; p < nPitch; p++)
                if ((i + 1 < steps && stepPitch[i + 1][p] > sp[p]) || (i > 0 && stepPitch[i - 1][p] >= sp[p])) sp[p] = 0;
            peaked[i] = sp;
            double sum = 0;
            for (int p = MelodyLow - PitchLo; p < nPitch; p++) sum += sp[p];
            newNotes[i] = sum;
        }
        stepPitch = peaked;

        double accRef = Percentile(accent, 0.75) + 1e-9;
        double noteRef = Percentile(newNotes, 0.75) + 1e-9;
        double eRef = Percentile(energy, 0.9) + 1e-12;
        double pitchRef = Percentile(stepPitch.Select(v => v.Max()).ToArray(), 0.9) + 1e-9;

        // ---- melody: the strongest new single note in the upper register (not a whole chord being struck)
        int melodyNotes = 0;
        for (int b = 0; b < bars; b++)
        {
            var feel = new char[16];
            var mel = new int[16];
            for (int s = 0; s < 16; s++)
            {
                int i = b * 16 + s;
                mel[s] = -1;
                bool silent = energy[i] < 0.002 * eRef;
                double A = accent[i] / accRef, N = newNotes[i] / noteRef;
                feel[s] = silent ? Silent : N > 1.2 ? (A > 1.0 ? Hit : Notes) : A > 0.6 ? Drum : Sustain;
                if (silent) continue;

                var sp = stepPitch[i];
                int best = -1; double bv = 0;
                for (int p = MelodyLow - PitchLo; p <= MelodyHigh - PitchLo && p < sp.Length; p++)
                    if (sp[p] > bv) { bv = sp[p]; best = p; }
                if (best < 0 || bv < 0.45 * pitchRef) continue;
                int pc = (best + PitchLo) % 12;
                // a melody note stands out: clearly stronger than any other new note that isn't its own overtone
                double second = 0;
                for (int p = MelodyLow - PitchLo; p < sp.Length; p++)
                {
                    int iv = p - best;
                    if (iv == 0 || iv is 12 or 19 or 24 or 28 or -12 or -19 or -24) continue;
                    second = Math.Max(second, sp[p]);
                }
                if (second > bv / 1.25) continue; // several notes at once: a chord, not a melody note
                mel[s] = best + PitchLo;
                melodyNotes++;
            }
            a.Measures[b].Feel = new string(feel);
            a.Measures[b].Melody = mel;
        }
        a.HasMelody = melodyNotes >= Math.Max(8, bars / 4);

        // ---- groove: average accent per 16th step over the bars where the band is playing
        var groove = new double[16];
        var bassGroove = new double[16];
        for (int b = 0; b < bars; b++)
        {
            if (a.Measures[b].Energy < 0.35) continue;
            for (int s = 0; s < 16; s++) { groove[s] += accent[b * 16 + s]; bassGroove[s] += lowAcc[b * 16 + s]; }
        }
        a.Groove = NormalizeMax(groove);
        a.BassGroove = NormalizeMax(bassGroove);
        a.Swing = MeasureSwing(a, full, frameTime, timeToFrame);
    }

    public static double StepTime(TrackAnalysis a, int bar, int step) =>
        a.BeatTime(a.DownbeatOffset + 4 * bar + step / 4) + (step % 4) * a.BeatPeriod / 4;

    /// <summary>How late the off-beat 8ths sit: 0 = straight, 1 = full triplet swing.</summary>
    private static double MeasureSwing(TrackAnalysis a, float[] full, Func<double, double> frameTime, Func<double, double> timeToFrame)
    {
        int beats = (int)((a.Duration - a.FirstBeat) / a.BeatPeriod) - 1;
        double wsum = 0, fsum = 0;
        for (int j = 0; j < beats; j++)
        {
            double t = a.BeatTime(j);
            int f0 = (int)Math.Ceiling(timeToFrame(t + 0.42 * a.BeatPeriod)), f1 = (int)Math.Floor(timeToFrame(t + 0.78 * a.BeatPeriod));
            int bf = -1; double bv = 0;
            for (int f = Math.Max(0, f0); f <= f1 && f < full.Length; f++) if (full[f] > bv) { bv = full[f]; bf = f; }
            if (bf < 0 || bv < 1) continue;
            double frac = (frameTime(bf) - t) / a.BeatPeriod;
            wsum += bv; fsum += bv * frac;
        }
        if (wsum <= 0) return 0;
        double mean = fsum / wsum;
        return Math.Round(Math.Clamp((mean - 0.52) / (2.0 / 3 - 0.52), 0, 1), 2);
    }

    /// <summary>Per-frame positive change in harmonic salience for each MIDI pitch (new notes starting).</summary>
    private static (double[][] flux, double fps, double offset) PitchFlux(float[] x, int sr)
    {
        int frames = Math.Max(1, (x.Length - PN) / PHop + 1);
        int nPitch = PitchHi - PitchLo + 1;
        var win = Fft.Hann(PN);
        var re = new float[PN];
        var im = new float[PN];
        var mag = new float[PN / 2];
        var tonal = new float[PN / 2];
        var sal = new double[frames][];
        // bins for each pitch and harmonic
        var bins = new int[nPitch][];
        for (int p = 0; p < nPitch; p++)
        {
            double f0 = 440 * Math.Pow(2, (p + PitchLo - 69) / 12.0);
            var list = new List<int>();
            for (int h = 1; h <= 5 && h * f0 < 5000; h++) list.Add((int)Math.Round(h * f0 * PN / sr));
            bins[p] = list.ToArray();
        }
        for (int f = 0; f < frames; f++)
        {
            int off = f * PHop;
            for (int i = 0; i < PN; i++) { int idx = off + i; re[i] = idx < x.Length ? x[idx] * win[i] : 0f; im[i] = 0f; }
            Fft.Forward(re, im);
            for (int k = 0; k < mag.Length; k++) mag[k] = MathF.Sqrt(re[k] * re[k] + im[k] * im[k]);
            // keep only spectral peaks that stand out from their neighbourhood: tones, not drum noise
            double run = 0;
            for (int k = 0; k < 17 && k < mag.Length; k++) run += mag[k];
            for (int k = 0; k < mag.Length; k++)
            {
                int lo = k - 8, hi = k + 8;
                if (k > 0) { if (hi < mag.Length) run += mag[hi]; if (lo - 1 >= 0) run -= mag[lo - 1]; }
                double mean = run / 17;
                bool peak = k > 0 && k < mag.Length - 1 && mag[k] >= mag[k - 1] && mag[k] >= mag[k + 1];
                tonal[k] = peak ? (float)Math.Max(0, mag[k] - mean) : 0f;
            }
            var s = new double[nPitch];
            for (int p = 0; p < nPitch; p++)
            {
                double v = 0, w = 1;
                foreach (int k in bins[p])
                {
                    float m = 0;
                    for (int d = -1; d <= 1; d++) { int kk = k + d; if (kk > 0 && kk < tonal.Length) m = Math.Max(m, tonal[kk]); }
                    v += w * m;
                    w *= 0.6;
                }
                s[p] = Math.Log(1 + 20 * v);
            }
            sal[f] = s;
        }
        // a note has to last: keep only what is still there over the next 4 frames (~46 ms),
        // so drum clicks and splatter don't read as notes
        var held = new double[frames][];
        for (int f = 0; f < frames; f++)
        {
            var h = (double[])sal[f].Clone();
            for (int q = f + 1; q < Math.Min(frames, f + 5); q++)
                for (int p = 0; p < nPitch; p++) h[p] = Math.Min(h[p], sal[q][p]);
            held[f] = h;
        }
        sal = held;
        var flux = new double[frames][];
        for (int f = 0; f < frames; f++)
        {
            var d = new double[nPitch];
            // compared with the strongest level over the last ~300 ms, so a held note that a drum hit
            // briefly masks does not count as a new note when it reappears
            if (f >= 1)
                for (int p = 0; p < nPitch; p++)
                {
                    double prev = 0;
                    for (int q = Math.Max(0, f - 26); q < f; q++) prev = Math.Max(prev, sal[q][p]);
                    d[p] = Math.Max(0, sal[f][p] - prev);
                }
            flux[f] = d;
        }
        // a note that starts at time t fills the window over the following frames; the flux peaks about
        // half a window after the start of the frame that first sees it
        double fps = (double)sr / PHop;
        double offset = PN * 0.7 / sr;
        return (flux, fps, offset);
    }

    private static double Percentile(double[] v, double q)
    {
        if (v.Length == 0) return 0;
        var c = (double[])v.Clone();
        Array.Sort(c);
        return c[Math.Clamp((int)(q * (c.Length - 1)), 0, c.Length - 1)];
    }

    private static double[] NormalizeMax(double[] v)
    {
        double m = v.Max();
        return v.Select(x => m > 0 ? Math.Round(x / m, 3) : 0).ToArray();
    }

    // ---------------------------------------------------------------- queries used by the play-along

    public static char FeelAt(TrackAnalysis a, int bar, int step)
    {
        if (bar < 0 || bar >= a.Measures.Count) return Sustain;
        var f = a.Measures[bar].Feel;
        return f.Length == 16 ? f[Math.Clamp(step, 0, 15)] : Drum;
    }

    /// <summary>Global 16th-step index → (bar, step).</summary>
    private static (int bar, int step) Split(int bar, int step)
    {
        int g = bar * 16 + step;
        return ((int)Math.Floor(g / 16.0), ((g % 16) + 16) % 16);
    }

    /// <summary>
    /// True when the band deliberately holds through this beat: the sound carries on but the rhythm section
    /// stops (no drum accents) and at most a single new note sounds over it (a singer may carry on).
    /// </summary>
    public static bool IsHold(TrackAnalysis a, int bar, int beat)
    {
        if (bar < 0 || bar >= a.Measures.Count || a.Measures[bar].Feel.Length != 16) return false;
        var f = a.Measures[bar].Feel;
        int sustain = 0, notes = 0;
        for (int s = beat * 4; s < beat * 4 + 4; s++)
        {
            if (f[s] is Hit or Drum) return false;
            if (f[s] == Notes) notes++;
            if (f[s] == Sustain) sustain++;
        }
        return sustain >= 2 && notes <= 1;
    }

    /// <summary>True when the band is silent for this beat.</summary>
    public static bool IsStop(TrackAnalysis a, int bar, int beat)
    {
        if (bar < 0 || bar >= a.Measures.Count || a.Measures[bar].Feel.Length != 16) return false;
        var f = a.Measures[bar].Feel;
        int silent = 0;
        for (int s = beat * 4; s < beat * 4 + 4; s++) if (f[s] == Silent) silent++;
        return silent >= 3;
    }

    /// <summary>True when the band holds or stops at this beat (parts should lay out or just sustain).</summary>
    public static bool IsHoldOrStop(TrackAnalysis a, int bar, int beat) => IsHold(a, bar, beat) || IsStop(a, bar, beat);

    /// <summary>The song's melody note starting at this step, or -1.</summary>
    public static int MelodyAt(TrackAnalysis a, int bar, int step)
    {
        var (b, s) = Split(bar, step);
        if (b < 0 || b >= a.Measures.Count) return -1;
        var m = a.Measures[b].Melody;
        return m.Length == 16 ? m[s] : -1;
    }

    /// <summary>True when the song's melody has a note within <paramref name="back"/> steps before or <paramref name="ahead"/> steps after.</summary>
    public static bool MelodyNear(TrackAnalysis a, int bar, int step, int back, int ahead)
    {
        for (int d = -back; d <= ahead; d++) if (MelodyAt(a, bar, step + d) >= 0) return true;
        return false;
    }

    /// <summary>The song's melody notes (step offset relative to (bar, step), note) in the window before it.</summary>
    public static List<(int offset, int note)> MelodyBefore(TrackAnalysis a, int bar, int step, int window)
    {
        var r = new List<(int, int)>();
        for (int d = -window; d < 0; d++)
        {
            int n = MelodyAt(a, bar, step + d);
            if (n >= 0) r.Add((d, n));
        }
        return r;
    }

    /// <summary>Length in steps of the gap in the melody starting here (up to <paramref name="max"/>).</summary>
    public static int MelodyGapAhead(TrackAnalysis a, int bar, int step, int max)
    {
        for (int d = 0; d < max; d++) if (MelodyAt(a, bar, step + d) >= 0) return d;
        return max;
    }
}

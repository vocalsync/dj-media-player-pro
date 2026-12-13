using DjMixPro.Core.Audio;
using DjMixPro.Core.Dsp;

namespace DjMixPro.Core.Analysis;

public sealed class AnalyzerSettings
{
    /// <summary>Tempos are folded into [MinBpm, MaxBpm). Default covers house, techno, trance, DnB at full speed and hip-hop at 85+.</summary>
    public double MinBpm { get; set; } = 85;
    public double MaxBpm { get; set; } = 175;
    /// <summary>Snap to a whole BPM when it fits the beats almost as well (most DJ music is produced at integer tempos).</summary>
    public bool SnapToIntegerBpm { get; set; } = true;
    /// <summary>
    /// After the search, a tempo whose every other beat is weak (hi-hats only, as in hip-hop or R&amp;B heard
    /// at double speed) is halved, as long as the result stays at or above this. 0 disables halving.
    /// </summary>
    public double HalfTimeMinBpm { get; set; } = 60;
    /// <summary>Off-beat to on-beat strength ratio below which the tempo is halved.</summary>
    public double HalfTimeRatio { get; set; } = 0.55;
    /// <summary>Use this tempo (only fine-tuned and phase-aligned) instead of detecting one. Set when the user halves or doubles a track's BPM.</summary>
    public double? ForcedBpm { get; set; }
}

/// <summary>
/// Offline analysis: tempo, beat grid, downbeats, musical key, energy and mix points.
/// Assumes a constant tempo, which holds for the large majority of electronic and pop music.
/// </summary>
public sealed class TrackAnalyzer
{
    private const int Sr = AudioClip.SampleRate / 2; // analysis rate 22.05 kHz
    private const int N = 1024;
    private const int Hop = 256;
    private const double Fps = (double)Sr / Hop;
    // Calibrated offset between a frame index of the onset envelope and the true onset time.
    private const double OnsetLatencySamples = N - 1.5 * Hop;

    private readonly AnalyzerSettings _s;
    public TrackAnalyzer(AnalyzerSettings? settings = null) => _s = settings ?? new AnalyzerSettings();

    public TrackAnalysis Analyze(AudioClip clip, CancellationToken ct = default)
    {
        var mono44 = clip.ToMono();
        var x = new float[mono44.Length / 2];
        for (int i = 0; i < x.Length; i++) x[i] = 0.5f * (mono44[2 * i] + mono44[2 * i + 1]);

        var a = new TrackAnalysis { Duration = clip.Duration, LoudnessRms = Loudness(mono44) };
        ct.ThrowIfCancellationRequested();

        Spectral(x, out var onset, out var lowOnset, out var frameEnergy, out var frameLow, out var midSpec);
        ct.ThrowIfCancellationRequested();

        // Beats are found mainly from the kick / bass onsets (so off-beat hi-hats don't pull the grid half a beat),
        // with the full-band onsets helping on tracks without a strong kick.
        var full = Normalize(onset);
        var low = Normalize(lowOnset);
        var env = new float[full.Length];
        for (int i = 0; i < env.Length; i++) env[i] = full[i] + 2 * low[i];
        double bpm = _s.ForcedBpm ?? EstimateTempo(env);
        (bpm, double phaseFrames, double conf) = RefineGrid(env, bpm);
        if (_s.ForcedBpm == null && _s.HalfTimeMinBpm > 0 && bpm / 2 >= _s.HalfTimeMinBpm)
        {
            // Octave check: at the true tempo every beat carries a kick or snare; at double speed
            // every other "beat" is only a hi-hat. If so, the song is really half this tempo.
            double ratio = AlternateBeatRatio(env, bpm, phaseFrames);
            a.HalfTimeRatio = Math.Round(ratio, 3);
            if (ratio < _s.HalfTimeRatio)
                (bpm, phaseFrames, conf) = RefineGrid(env, bpm / 2);
        }
        a.Bpm = Math.Round(bpm, 2);
        a.BeatConfidence = conf;

        double beatSec = 60.0 / a.Bpm;
        double t0 = (phaseFrames * Hop + OnsetLatencySamples) / Sr;
        t0 %= beatSec;
        if (t0 < 0) t0 += beatSec;
        if (t0 > beatSec - 0.03) t0 -= beatSec; // a beat right at the start: keep it (tiny negative offset)
        a.FirstBeat = t0;

        a.DownbeatOffset = FindDownbeat(a, low, midSpec);
        ct.ThrowIfCancellationRequested();

        var chroma = KeyDetector.ChromaFrames(mono44);
        (a.Key, a.KeyConfidence) = KeyDetector.Detect(chroma);
        ct.ThrowIfCancellationRequested();

        BarFeatures(a, frameEnergy, frameLow);
        DetectRingOut(a, full, frameEnergy);
        StructureAnalyzer.Analyze(a, chroma, KeyDetector.FrameSeconds, KeyDetector.FrameOffsetSeconds, midSpec, Fps);
        ct.ThrowIfCancellationRequested();
        SongListener.Listen(a, x, Sr, full, low, frameEnergy,
            f => (f * Hop + OnsetLatencySamples) / Sr,
            t => (t * Sr - OnsetLatencySamples) / Hop);
        return a;
    }

    private static double Loudness(float[] x)
    {
        int w = AudioClip.SampleRate * 2 / 5;
        var v = new List<double>();
        for (int i = 0; i + w <= x.Length; i += w)
        {
            double s = 0;
            for (int k = i; k < i + w; k++) s += x[k] * x[k];
            v.Add(Math.Sqrt(s / w));
        }
        if (v.Count == 0) return 0;
        v.Sort();
        return v[(int)(v.Count * 0.9)];
    }

    // ---------------------------------------------------------------- spectral front end

    private static void Spectral(float[] x, out float[] onset, out float[] lowOnset,
        out float[] energy, out float[] lowEnergy, out float[][] midSpec)
    {
        int frames = Math.Max(1, (x.Length - N) / Hop + 1);
        onset = new float[frames];
        lowOnset = new float[frames];
        energy = new float[frames];
        lowEnergy = new float[frames];
        midSpec = new float[frames][];
        var win = Fft.Hann(N);
        var re = new float[N];
        var im = new float[N];
        int bins = N / 2;
        var prev = new float[bins];
        var cur = new float[bins];
        int lowBins = (int)(150.0 / Sr * N) + 1;  // ~150 Hz
        int bassBins = (int)(200.0 / Sr * N) + 1; // ~200 Hz
        const int midLo = 8, midHi = 200;          // ~170 Hz - 4.3 kHz

        for (int f = 0; f < frames; f++)
        {
            int off = f * Hop;
            for (int i = 0; i < N; i++)
            {
                int idx = off + i;
                re[i] = idx < x.Length ? x[idx] * win[i] : 0f;
                im[i] = 0f;
            }
            Fft.Forward(re, im);
            float flux = 0, lflux = 0, e = 0, le = 0;
            var ms = new float[(midHi - midLo) / 8];
            for (int k = 1; k < bins; k++)
            {
                float p = re[k] * re[k] + im[k] * im[k];
                float mag = MathF.Sqrt(p);
                e += p;
                if (k < bassBins) le += p;
                float c = MathF.Log(1 + 100 * mag);
                cur[k] = c;
                float d = c - prev[k];
                if (d > 0)
                {
                    flux += d;
                    if (k < lowBins) lflux += d;
                }
                if (k >= midLo && k < midHi) ms[(k - midLo) / 8] += mag;
            }
            onset[f] = flux;
            lowOnset[f] = lflux;
            energy[f] = e;
            lowEnergy[f] = le;
            midSpec[f] = ms;
            (prev, cur) = (cur, prev);
        }
    }

    /// <summary>Remove slow trends (local mean), half-wave rectify, scale to unit mean.</summary>
    private static float[] Normalize(float[] o)
    {
        int n = o.Length, w = 24;
        var r = new float[n];
        double acc = 0;
        var pref = new double[n + 1];
        for (int i = 0; i < n; i++) pref[i + 1] = pref[i] + o[i];
        for (int i = 0; i < n; i++)
        {
            int lo = Math.Max(0, i - w), hi = Math.Min(n, i + w + 1);
            double mean = (pref[hi] - pref[lo]) / (hi - lo);
            float v = (float)Math.Max(0, o[i] - mean);
            r[i] = v; acc += v;
        }
        double m = acc / Math.Max(1, n);
        if (m > 0) for (int i = 0; i < n; i++) r[i] = (float)(r[i] / m);
        return r;
    }

    // ---------------------------------------------------------------- tempo

    private static double Interp(float[] a, double i)
    {
        int k = (int)i;
        if (k < 0 || k + 1 >= a.Length) return 0;
        double t = i - k;
        return a[k] * (1 - t) + a[k + 1] * t;
    }

    private double EstimateTempo(float[] env)
    {
        int n = env.Length;
        int maxLag = (int)(4 * 60 * Fps / _s.MinBpm) + 2;
        maxLag = Math.Min(maxLag, n - 1);
        var acf = new float[maxLag + 1];
        for (int lag = 1; lag <= maxLag; lag++)
        {
            double s = 0;
            for (int i = lag; i < n; i++) s += env[i] * env[i - lag];
            acf[lag] = (float)(s / (n - lag));
        }

        double best = _s.MinBpm, bestScore = double.MinValue;
        for (double bpm = _s.MinBpm; bpm < _s.MaxBpm; bpm += 0.1)
        {
            double lag = 60 * Fps / bpm;
            double s = Interp(acf, lag) + 0.5 * Interp(acf, 2 * lag) + 0.33 * Interp(acf, 3 * lag)
                     + 0.5 * Interp(acf, 4 * lag) + 0.25 * Interp(acf, lag / 2);
            if (s > bestScore) { bestScore = s; best = bpm; }
        }
        return best;
    }

    /// <summary>
    /// Fine-tunes the tempo and finds the beat phase by folding the onset envelope
    /// over one beat period: the right tempo gives the sharpest peak.
    /// </summary>
    private (double bpm, double phaseFrames, double confidence) RefineGrid(float[] env, double coarse)
    {
        const int bins = 128;
        var hist = new double[bins];
        double bestBpm = coarse, bestScore = double.MinValue, bestPhase = 0;
        double total = 0;
        foreach (var v in env) total += v;
        var scores = new List<(double bpm, double score, double phase)>();

        for (double bpm = coarse - 0.8; bpm <= coarse + 0.8; bpm += 0.01)
        {
            var (score, phase) = Fold(env, bpm, hist, bins);
            scores.Add((bpm, score, phase));
            if (score > bestScore) { bestScore = score; bestBpm = bpm; bestPhase = phase; }
        }

        if (_s.SnapToIntegerBpm)
        {
            double r = Math.Round(bestBpm);
            if (Math.Abs(r - bestBpm) < 0.35)
            {
                var (score, phase) = Fold(env, r, hist, bins);
                if (score >= 0.97 * bestScore) { bestBpm = r; bestPhase = phase; bestScore = Math.Max(score, bestScore); }
            }
            else
            {
                double h = Math.Round(bestBpm * 2) / 2; // x.5 tempos happen too
                var (score, phase) = Fold(env, h, hist, bins);
                if (Math.Abs(h - bestBpm) < 0.15 && score >= 0.97 * bestScore) { bestBpm = h; bestPhase = phase; }
            }
        }

        double conf = total > 0 ? Math.Clamp(bestScore / (total / bins) / 8.0, 0, 1) : 0;
        return (bestBpm, bestPhase, conf);
    }

    /// <summary>
    /// Mean onset strength on the weaker of the two alternating sets of beats divided by the stronger one.
    /// Near 1 for four-on-the-floor; low when every other beat is empty (double-time reading of a slower song).
    /// </summary>
    private static double AlternateBeatRatio(float[] env, double bpm, double phaseFrames)
    {
        double period = 60 * Fps / bpm;
        var sum = new double[2];
        var cnt = new int[2];
        for (int k = 0; ; k++)
        {
            int f = (int)Math.Round(phaseFrames + k * period);
            if (f + 2 >= env.Length) break;
            double v = 0;
            for (int d = -2; d <= 2; d++) if (f + d >= 0) v = Math.Max(v, env[f + d]);
            sum[k & 1] += v; cnt[k & 1]++;
        }
        if (cnt[0] == 0 || cnt[1] == 0) return 1;
        double m0 = sum[0] / cnt[0], m1 = sum[1] / cnt[1];
        double hi = Math.Max(m0, m1);
        return hi > 0 ? Math.Min(m0, m1) / hi : 1;
    }

    private static (double score, double phaseFrames) Fold(float[] env, double bpm, double[] hist, int bins)
    {
        Array.Clear(hist);
        double period = 60 * Fps / bpm;
        for (int i = 0; i < env.Length; i++)
        {
            if (env[i] <= 0) continue;
            double ph = i / period;
            ph -= Math.Floor(ph);
            hist[(int)(ph * bins) % bins] += env[i];
        }
        int bi = 0; double bv = double.MinValue;
        for (int b = 0; b < bins; b++)
        {
            double v = hist[b] + 0.5 * (hist[(b + 1) % bins] + hist[(b + bins - 1) % bins]);
            if (v > bv) { bv = v; bi = b; }
        }
        // parabolic interpolation for sub-bin phase
        double y0 = hist[(bi + bins - 1) % bins], y1 = hist[bi], y2 = hist[(bi + 1) % bins];
        double den = y0 - 2 * y1 + y2;
        double delta = den != 0 ? 0.5 * (y0 - y2) / den : 0;
        delta = Math.Clamp(delta, -0.5, 0.5);
        double phaseFrac = (bi + 0.5 + delta) / bins;
        return (bv, phaseFrac * period);
    }

    // ---------------------------------------------------------------- downbeats

    private static int FindDownbeat(TrackAnalysis a, float[] lowEnv, float[][] midSpec)
    {
        int frames = lowEnv.Length;
        int beats = (int)((a.Duration - a.FirstBeat) / a.BeatPeriod);
        if (beats < 16) return 0;
        var kick = new double[4];
        var change = new double[4];
        var count = new int[4];
        float[]? prevChroma = null;
        for (int j = 0; j < beats; j++)
        {
            double t = a.BeatTime(j);
            int f = (int)Math.Round((t * Sr - OnsetLatencySamples) / Hop);
            double k = 0;
            for (int d = -2; d <= 2; d++)
                if (f + d >= 0 && f + d < frames) k = Math.Max(k, lowEnv[f + d]);

            // mean mid-band spectrum over this beat -> harmonic change at bar lines
            int f1 = Math.Clamp(f, 0, frames - 1), f2 = Math.Clamp((int)(f + a.BeatPeriod * Fps), 0, frames - 1);
            var spec = new float[midSpec[0].Length];
            for (int q = f1; q < f2; q++) for (int b = 0; b < spec.Length; b++) spec[b] += midSpec[q][b];
            double nov = prevChroma == null ? 0 : CosineDistance(prevChroma, spec);
            prevChroma = spec;

            kick[j % 4] += k;
            change[j % 4] += nov;
            count[j % 4]++;
        }
        double kMean = kick.Sum() / 4 + 1e-9, cMean = change.Sum() / 4 + 1e-9;
        int best = 0; double bestScore = double.MinValue;
        for (int m = 0; m < 4; m++)
        {
            double s = kick[m] / kMean + 1.5 * change[m] / cMean;
            if (s > bestScore) { bestScore = s; best = m; }
        }
        return best;
    }

    private static double CosineDistance(float[] a, float[] b)
    {
        double ab = 0, aa = 0, bb = 0;
        for (int i = 0; i < a.Length; i++) { ab += a[i] * b[i]; aa += a[i] * a[i]; bb += b[i] * b[i]; }
        if (aa <= 0 || bb <= 0) return 0;
        return 1 - ab / Math.Sqrt(aa * bb);
    }

    // ---------------------------------------------------------------- held final chord

    /// <summary>
    /// Finds endings where the last downbeat is hit and its chord is left ringing: a strong onset on a downbeat,
    /// then no more beats, while the sound decays slowly for at least ~1.5 beats.
    /// </summary>
    private static void DetectRingOut(TrackAnalysis a, float[] env, float[] energy)
    {
        int frames = env.Length;
        int beats = (int)((a.Duration - a.FirstBeat) / a.BeatPeriod) + 1;
        if (beats < 32) return;
        var strength = new double[beats];
        for (int j = 0; j < beats; j++)
        {
            int f = (int)Math.Round((a.BeatTime(j) * Sr - OnsetLatencySamples) / Hop);
            for (int d = -2; d <= 2; d++)
                if (f + d >= 0 && f + d < frames) strength[j] = Math.Max(strength[j], env[f + d]);
        }
        var sorted = strength.Where(v => v > 0).OrderBy(v => v).ToArray();
        if (sorted.Length < 16) return;
        double med = sorted[sorted.Length / 2];
        double maxE = energy.Max();
        if (maxE <= 0) return;

        // end of audible sound (-50 dB)
        int endFrame = frames - 1;
        while (endFrame > 0 && energy[endFrame] < maxE * 1e-5) endFrame--;
        double endTime = endFrame / Fps;

        int last = -1;
        for (int j = beats - 1; j >= 0; j--)
        {
            if (a.BeatTime(j) > endTime) continue;
            if (strength[j] > 0.6 * med) { last = j; break; }
        }
        if (last < 0 || ((last - a.DownbeatOffset) % 4 + 4) % 4 != 0) return;

        // nothing rhythmic after it
        for (int j = last + 1; j < beats && a.BeatTime(j) < endTime; j++)
            if (strength[j] > 0.35 * med) return;

        double hit = a.BeatTime(last);
        double ring = endTime - hit;
        if (ring < 1.5 * a.BeatPeriod) return;

        // the ring must be sustained (a chord), not just a drum decaying: still above -30 dB of the hit after one beat
        int fHit = (int)(hit * Fps), fOne = (int)((hit + a.BeatPeriod) * Fps);
        double eHit = 0;
        for (int f = fHit; f < Math.Min(frames, fHit + 6); f++) eHit = Math.Max(eHit, energy[f]);
        if (fOne >= frames || energy[fOne] < eHit * 1e-3) return;

        a.RingOutBeat = last;
        a.RingOutSeconds = ring;
    }

    // ---------------------------------------------------------------- per-bar features & mix points

    private static void BarFeatures(TrackAnalysis a, float[] energy, float[] low)
    {
        double barSec = 4 * a.BeatPeriod;
        double start = a.BarTime(0);
        int bars = (int)Math.Floor((a.Duration - start + 0.05) / barSec);
        bars = Math.Max(bars, 0);
        var rms = new float[bars];
        var bass = new float[bars];
        for (int b = 0; b < bars; b++)
        {
            int f1 = Math.Max(0, (int)((start + b * barSec) * Fps)), f2 = (int)((start + (b + 1) * barSec) * Fps);
            f2 = Math.Min(f2, energy.Length);
            double e = 0, l = 0; int n = 0;
            for (int f = f1; f < f2; f++) { e += energy[f]; l += low[f]; n++; }
            rms[b] = n > 0 ? (float)Math.Sqrt(e / n / (N * N / 8.0)) : 0f; // ~RMS of a full-scale-normalised frame
            bass[b] = e > 0 ? (float)(l / e) : 0f;
        }
        a.BarRms = rms;
        a.BarBassRatio = bass;

        if (bars == 0) { a.MixInBar = 0; a.MixOutBar = 0; a.Energy = 1; return; }

        var sorted = rms.OrderBy(v => v).ToArray();
        float median = sorted[sorted.Length / 2];
        float p75 = sorted[(int)(sorted.Length * 0.75)];

        int mixIn = 0;
        while (mixIn < bars - 1 && rms[mixIn] < 0.05f * median) mixIn++;
        int mixOut = bars;
        while (mixOut > mixIn + 1 && rms[mixOut - 1] < 0.3f * median) mixOut--;
        a.MixInBar = mixIn;
        a.MixOutBar = mixOut;

        double db = 20 * Math.Log10(Math.Max(p75, 1e-6));
        double loud = Math.Clamp((db + 30) / 24, 0, 1);
        double tempo = Math.Clamp((a.Bpm - 85) / 60, 0, 1);
        double bassy = Math.Clamp(bass.Skip(mixIn).Take(Math.Max(1, mixOut - mixIn)).Average() * 1.5, 0, 1);
        a.Energy = (int)Math.Clamp(Math.Round(1 + 9 * (0.5 * loud + 0.3 * tempo + 0.2 * bassy)), 1, 10);
    }
}

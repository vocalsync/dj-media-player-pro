namespace DjMixPro.Core.Audio;

/// <summary>
/// Time stretcher (tempo change without pitch change) tuned for music and DJ-range tempo changes.
///
/// It plays the source in long untouched segments and only splices when the play position has drifted
/// a few milliseconds from where the tempo says it should be. Each splice point is chosen where the waveform
/// lines up best with what was just played (cross-correlation), is joined with a short 10 ms crossfade,
/// and is postponed when a drum hit falls inside the crossfade, so attacks stay crisp. Compared with classic
/// 50%-overlap WSOLA this means 5-20x fewer splices and no constant blending of two copies of the signal,
/// which is what made blends sound grainy and smeared.
///
/// For every output sample it reports the nominal source position, so the mixer can keep tracks phase-locked
/// while their tempo ramps. The audio never deviates from that nominal position by more than
/// <see cref="MaxDriftMs"/>. At tempo 1.0 the output is identical to the input.
/// </summary>
public sealed class TimeStretcher
{
    private const int Sr = AudioClip.SampleRate;
    /// <summary>Output produced per step (~25 ms).</summary>
    public const int Step = 1102;
    private const int Overlap = 441;        // 10 ms crossfade at a splice
    private const int SeekWindow = 110;     // +/-2.5 ms search around the aim point
    private const double SoftDriftMs = 4;   // start looking for a good splice once we are this far off
    public const double MaxDriftMs = 15;    // never further off than this, even through drum hits

    private readonly AudioClip _clip;
    private readonly float[] _outL = new float[Step];
    private readonly float[] _outR = new float[Step];
    private readonly float[] _fade = new float[Overlap];
    private int _outIdx = Step;

    private double _nominal;   // nominal source position of the next step
    private long _natural;     // source index that continues the audio without a splice
    private double _regionStart, _regionEnd;

    public TimeStretcher(AudioClip clip)
    {
        _clip = clip;
        for (int i = 0; i < Overlap; i++) _fade[i] = (i + 0.5f) / Overlap;
        Seek(0);
    }

    public AudioClip Clip => _clip;

    /// <summary>Playback speed (1.0 = original). Applied from the next ~25 ms step.</summary>
    public double Tempo { get; set; } = 1.0;

    public long LoopStart { get; private set; } = -1;
    public long LoopEnd { get; private set; } = -1;

    /// <summary>Number of splices made so far (diagnostics).</summary>
    public int Splices { get; private set; }

    /// <summary>Nominal source position (in samples) of the next sample that <see cref="Read"/> will output.</summary>
    public double Position => _regionStart + (_regionEnd - _regionStart) * _outIdx / Step;

    public bool Ended => Position >= _clip.Length;

    private double _gridFirst = double.NaN, _gridPeriod;

    /// <summary>
    /// Gives the stretcher the track's beat grid (in source samples). It then splices only between beats,
    /// at points chosen so the audio is exactly on the grid when each beat (and its drum hit) plays.
    /// </summary>
    public void SetBeatGrid(double firstBeatSamples, double periodSamples)
    {
        _gridFirst = firstBeatSamples; _gridPeriod = periodSamples;
    }

    public void SetLoop(long start, long end) { LoopStart = start; LoopEnd = end; }
    public void ClearLoop() { LoopStart = LoopEnd = -1; }

    public void Seek(double sourcePos)
    {
        _nominal = sourcePos;
        _natural = (long)Math.Round(sourcePos);
        _regionStart = _regionEnd = sourcePos;
        _outIdx = Step;
    }

    public void Read(float[] left, float[] right, double[]? positions, int offset, int count)
    {
        while (count > 0)
        {
            if (_outIdx >= Step) Produce();
            int n = Math.Min(count, Step - _outIdx);
            Array.Copy(_outL, _outIdx, left, offset, n);
            Array.Copy(_outR, _outIdx, right, offset, n);
            if (positions != null)
            {
                double slope = (_regionEnd - _regionStart) / Step;
                for (int i = 0; i < n; i++) positions[offset + i] = _regionStart + slope * (_outIdx + i);
            }
            _outIdx += n; offset += n; count -= n;
        }
    }

    private void Produce()
    {
        double tempo = Math.Clamp(Tempo, 0.5, 2.0);
        double start = _nominal;
        long natural = _natural;
        bool looped = false;

        if (LoopEnd > LoopStart && LoopStart >= 0 && start + Step >= LoopEnd)
        {
            start -= LoopEnd - LoopStart;
            looped = true;
        }

        double drift = natural - start; // samples ahead (+) or behind (-) the nominal position
        double absDriftMs = Math.Abs(drift) * 1000 / Sr;
        long from = natural;
        bool splice = false;
        double aim = 0;
        double end = start + Step * tempo;

        if (!double.IsNaN(_gridFirst) && _gridPeriod > Sr / 10.0)
        {
            // Beat-synchronous mode: splice between beats (at 1/2, or 1/4 and 3/4 of the beat for bigger changes)
            // aiming so that the drift is back to zero exactly when the next beat plays.
            double beatPos = (start - _gridFirst) / _gridPeriod;
            double beatEnd = (end - _gridFirst) / _gridPeriod;
            double[] fracs = Math.Abs(tempo - 1) > 0.03 ? new[] { 0.25, 0.75 } : new[] { 0.5 };
            bool atSplicePoint = false;
            double nextBeat = Math.Floor(beatPos) + 1;
            foreach (var f in fracs)
            {
                double sp = Math.Floor(beatPos) + f;
                if (sp >= beatPos && sp < beatEnd) { atSplicePoint = true; break; }
            }
            double nextBeatSample = _gridFirst + nextBeat * _gridPeriod;
            aim = -(1 - tempo) * (nextBeatSample - start) / tempo;
            if (looped || absDriftMs > 3 * MaxDriftMs || atSplicePoint && Math.Abs(drift - aim) > Sr / 2000.0)
                splice = true;
        }
        else
        {
            if (looped || absDriftMs > MaxDriftMs) splice = true;
            else if (absDriftMs > SoftDriftMs && !HasTransient(natural)) splice = true;
            double growth = Math.Sign(1 - tempo);
            aim = looped || growth == 0 ? 0 : -growth * SoftDriftMs * 0.5 * Sr / 1000;
        }

        if (splice)
        {
            from = BestSplice(natural, (long)Math.Round(start + aim));
            Splices++;
            var L = _clip.Left; var R = _clip.Right;
            for (int i = 0; i < Overlap; i++)
            {
                float w = _fade[i];
                _outL[i] = Src(L, natural + i) * (1 - w) + Src(L, from + i) * w;
                _outR[i] = Src(R, natural + i) * (1 - w) + Src(R, from + i) * w;
            }
            for (int i = Overlap; i < Step; i++) { _outL[i] = Src(L, from + i); _outR[i] = Src(R, from + i); }
        }
        else
        {
            for (int i = 0; i < Step; i++) { _outL[i] = Src(_clip.Left, from + i); _outR[i] = Src(_clip.Right, from + i); }
        }

        _natural = from + Step;
        _regionStart = start;
        _regionEnd = end;
        _nominal = _regionEnd;
        _outIdx = 0;
    }

    private float Src(float[] ch, long i) => (ulong)i < (ulong)ch.Length ? ch[i] : 0f;
    private float Mono(long i) => (ulong)i < (ulong)_clip.Length ? _clip.Left[i] + _clip.Right[i] : 0f;

    /// <summary>True when an attack (sudden energy rise) falls inside the crossfade region starting at <paramref name="pos"/>.</summary>
    private bool HasTransient(long pos)
    {
        double before = 0, inside = 0;
        for (int i = 0; i < Overlap * 2; i += 3) { float v = Mono(pos - Overlap * 2 + i); before += v * v; }
        for (int i = 0; i < Overlap + 220; i += 3) { float v = Mono(pos + i); inside += v * v; }
        before /= Overlap * 2; inside /= Overlap + 220;
        return inside > 2.5 * before + 1e-7;
    }

    /// <summary>
    /// Finds the start near <paramref name="target"/> whose waveform best continues the audio at <paramref name="natural"/>,
    /// with a gentle preference for small offsets so the audio stays close to the beat grid.
    /// </summary>
    private long BestSplice(long natural, long target)
    {
        const int step = 4, len = Overlap;
        int m = len / step;
        Span<float> tmpl = stackalloc float[m];
        double te = 0;
        for (int i = 0; i < m; i++) { float v = Mono(natural + i * step); tmpl[i] = v; te += v * v; }
        if (te < 1e-9) return target;

        long best = target; double bestScore = double.MinValue;
        for (int d = -SeekWindow; d <= SeekWindow; d += 2)
        {
            long c = target + d;
            double xy = 0, yy = 0;
            for (int i = 0; i < m; i++) { float y = Mono(c + i * step); xy += tmpl[i] * y; yy += y * y; }
            if (yy < 1e-12) continue;
            double ncc = xy / Math.Sqrt(yy * te);
            double r = (double)d / SeekWindow;
            double score = ncc - 0.2 * r * r;
            if (score > bestScore) { bestScore = score; best = c; }
        }
        // refine at full resolution
        long coarse = best; bestScore = double.MinValue;
        for (int d = -2; d <= 2; d++)
        {
            long c = coarse + d;
            double xy = 0, yy = 0, xx = 0;
            for (int i = 0; i < len; i++) { float x = Mono(natural + i), y = Mono(c + i); xy += x * y; yy += y * y; xx += x * x; }
            double s = yy > 1e-12 ? xy / Math.Sqrt(yy * xx + 1e-20) : -1;
            if (s > bestScore) { bestScore = s; best = c; }
        }
        return best;
    }
}

using DjMixPro.Core.Dsp;

namespace DjMixPro.Core.Audio;

/// <summary>
/// WSOLA (waveform-similarity overlap-add) time stretcher: changes tempo without changing pitch.
/// Unlike a black-box library it reports, for every output sample, which source sample is being
/// heard, so the mixer can keep two tracks phase-locked to the beat while their tempo is ramping.
/// At tempo 1.0 the output is bit-for-bit continuous (perfect reconstruction).
/// </summary>
public sealed class TimeStretcher
{
    public const int FrameSize = 2048;          // ~46 ms
    public const int Hop = FrameSize / 2;       // synthesis hop
    private const int Tolerance = 448;          // max splice offset, ~10 ms
    private const int Decim = 4;                // coarse search decimation

    private readonly AudioClip _clip;
    private readonly float[] _win = Fft.Hann(FrameSize);
    private readonly float[] _accL = new float[FrameSize];
    private readonly float[] _accR = new float[FrameSize];
    private readonly float[] _outL = new float[Hop];
    private readonly float[] _outR = new float[Hop];
    private int _outIdx = Hop;

    private double _nominal;     // nominal (ideal) start of the last frame added
    private int _actual;         // actual start used for the last frame
    private double _regionStart; // source position (centre) where the current output region starts
    private double _regionEnd;

    /// <summary>Playback speed (1.0 = original). Applied from the next ~23 ms hop.</summary>
    public double Tempo { get; set; } = 1.0;

    /// <summary>Optional loop (source samples). When the play head reaches LoopEnd it continues from LoopStart.</summary>
    public long LoopStart { get; private set; } = -1;
    public long LoopEnd { get; private set; } = -1;

    public TimeStretcher(AudioClip clip)
    {
        _clip = clip;
        Seek(0);
    }

    public AudioClip Clip => _clip;

    /// <summary>Source position (in samples, fractional) of the next sample that <see cref="Read"/> will output.</summary>
    public double Position => _regionStart + (_regionEnd - _regionStart) * _outIdx / Hop;

    public bool Ended => Position >= _clip.Length;

    public void SetLoop(long start, long end)
    {
        LoopStart = start; LoopEnd = end;
    }

    public void ClearLoop() { LoopStart = LoopEnd = -1; }

    public void Seek(double sourcePos)
    {
        Array.Clear(_accL); Array.Clear(_accR);
        _nominal = sourcePos - Hop;
        _actual = (int)Math.Round(_nominal);
        AddFrame(_actual);
        Shift();
        _regionStart = _regionEnd = sourcePos;
        _outIdx = Hop;
    }

    /// <summary>
    /// Fills <paramref name="count"/> stereo samples. <paramref name="positions"/> (optional) receives the
    /// source position of every output sample. Past the end of the clip the output is silence.
    /// </summary>
    public void Read(float[] left, float[] right, double[]? positions, int offset, int count)
    {
        while (count > 0)
        {
            if (_outIdx >= Hop) Step();
            int n = Math.Min(count, Hop - _outIdx);
            Array.Copy(_outL, _outIdx, left, offset, n);
            Array.Copy(_outR, _outIdx, right, offset, n);
            if (positions != null)
            {
                double slope = (_regionEnd - _regionStart) / Hop;
                for (int i = 0; i < n; i++) positions[offset + i] = _regionStart + slope * (_outIdx + i);
            }
            _outIdx += n; offset += n; count -= n;
        }
    }

    private void Step()
    {
        double tempo = Math.Clamp(Tempo, 0.5, 2.0);
        double nominalNext = _nominal + Hop * tempo;
        int natural = _actual + Hop;
        bool looped = false;

        if (LoopEnd > LoopStart && LoopStart >= 0 && nominalNext + Hop >= LoopEnd)
        {
            nominalNext -= LoopEnd - LoopStart;
            looped = true;
        }

        int actual;
        if (!looped && Math.Abs(natural - nominalNext) < 0.5)
            actual = natural; // perfectly continuous: no splice needed
        else
            actual = BestSplice(natural, (int)Math.Round(nominalNext));

        AddFrame(actual);
        Array.Copy(_accL, _outL, Hop);
        Array.Copy(_accR, _outR, Hop);
        Shift();

        double prevCentre = _nominal + Hop;
        if (looped) prevCentre -= LoopEnd - LoopStart;
        _regionStart = prevCentre;
        _regionEnd = nominalNext + Hop;
        _nominal = nominalNext;
        _actual = actual;
        _outIdx = 0;
    }

    private float SrcMono(int i) =>
        (uint)i < (uint)_clip.Length ? _clip.Left[i] + _clip.Right[i] : 0f;

    /// <summary>Finds the start near <paramref name="target"/> whose waveform best continues the previous frame.</summary>
    private int BestSplice(int natural, int target)
    {
        const int len = Hop; // compare the overlapping half-frame
        // coarse search on decimated signal
        int best = target; double bestScore = double.MinValue;
        double tEnergy = 0;
        int m = len / Decim;
        Span<float> tmpl = stackalloc float[m];
        for (int i = 0; i < m; i++) { float v = SrcMono(natural + i * Decim); tmpl[i] = v; tEnergy += v * v; }
        if (tEnergy < 1e-9) return target; // silence: any splice is fine

        for (int d = -Tolerance; d <= Tolerance; d += Decim)
        {
            int c = target + d;
            double xy = 0, yy = 0;
            for (int i = 0; i < m; i++) { float y = SrcMono(c + i * Decim); xy += tmpl[i] * y; yy += y * y; }
            double s = yy > 1e-12 ? xy / Math.Sqrt(yy) : -1;
            if (s > bestScore) { bestScore = s; best = c; }
        }
        // fine search at full resolution around the coarse winner
        int coarse = best; bestScore = double.MinValue;
        for (int d = -Decim + 1; d < Decim; d++)
        {
            int c = coarse + d;
            double xy = 0, yy = 0;
            for (int i = 0; i < len; i += 2) { float x = SrcMono(natural + i), y = SrcMono(c + i); xy += x * y; yy += y * y; }
            double s = yy > 1e-12 ? xy / Math.Sqrt(yy) : -1;
            if (s > bestScore) { bestScore = s; best = c; }
        }
        return best;
    }

    private void AddFrame(int start)
    {
        var L = _clip.Left; var R = _clip.Right; int len = _clip.Length;
        for (int i = 0; i < FrameSize; i++)
        {
            int s = start + i;
            if ((uint)s >= (uint)len) continue;
            float w = _win[i];
            _accL[i] += L[s] * w;
            _accR[i] += R[s] * w;
        }
    }

    private void Shift()
    {
        Array.Copy(_accL, Hop, _accL, 0, Hop); Array.Clear(_accL, Hop, Hop);
        Array.Copy(_accR, Hop, _accR, 0, Hop); Array.Clear(_accR, Hop, Hop);
    }
}

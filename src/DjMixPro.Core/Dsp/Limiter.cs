namespace DjMixPro.Core.Dsp;

/// <summary>
/// Transparent stereo look-ahead peak limiter: the gain starts coming down a few milliseconds
/// before a peak arrives and recovers slowly afterwards, so loud overlaps are tamed without the
/// crackle of instant gain jumps or clipping.
/// </summary>
public sealed class LookaheadLimiter
{
    private readonly int _look;
    private readonly float[] _dl, _dr, _need;
    private int _pos;
    private float _gain = 1;
    private readonly float _attack, _release;
    public float Ceiling { get; set; } = 0.95f;

    public LookaheadLimiter(int sampleRate, double lookaheadMs = 3, double releaseMs = 180)
    {
        _look = Math.Max(1, (int)(sampleRate * lookaheadMs / 1000));
        _dl = new float[_look]; _dr = new float[_look]; _need = new float[_look];
        _attack = (float)(1 - Math.Exp(-1.0 / (_look / 4.0)));
        _release = (float)(1 - Math.Exp(-1.0 / (sampleRate * releaseMs / 1000)));
        for (int i = 0; i < _look; i++) _need[i] = 1;
    }

    /// <summary>Current gain reduction (1 = none).</summary>
    public float Gain => _gain;

    public void Process(ref float l, ref float r)
    {
        float peak = Math.Max(Math.Abs(l), Math.Abs(r));
        float need = peak > Ceiling ? Ceiling / peak : 1f;

        // write incoming sample into the delay line, read the delayed one
        int i = _pos;
        float outL = _dl[i], outR = _dr[i];
        _dl[i] = l; _dr[i] = r; _need[i] = need;
        _pos = (_pos + 1) % _look;

        // minimum required gain over the look-ahead window
        float target = 1f;
        for (int k = 0; k < _look; k++) if (_need[k] < target) target = _need[k];

        _gain += (target - _gain) * (target < _gain ? _attack : _release);
        float g = Math.Min(_gain, target < 1 ? _gain : 1);
        l = outL * g; r = outR * g;
        // safety: never exceed the ceiling
        if (l > Ceiling) l = Ceiling; else if (l < -Ceiling) l = -Ceiling;
        if (r > Ceiling) r = Ceiling; else if (r < -Ceiling) r = -Ceiling;
    }
}

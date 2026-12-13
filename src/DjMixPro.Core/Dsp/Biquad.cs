namespace DjMixPro.Core.Dsp;

/// <summary>RBJ-cookbook biquad filter (transposed direct form II).</summary>
public sealed class Biquad
{
    private double _b0, _b1, _b2, _a1, _a2, _z1, _z2;

    public static Biquad LowPass(double sr, double f, double q = 0.7071) => new Biquad().SetLowPass(sr, f, q);
    public static Biquad HighPass(double sr, double f, double q = 0.7071) => new Biquad().SetHighPass(sr, f, q);

    public Biquad SetLowPass(double sr, double f, double q = 0.7071)
    {
        double w = 2 * Math.PI * f / sr, cs = Math.Cos(w), alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha;
        _b0 = (1 - cs) / 2 / a0; _b1 = (1 - cs) / a0; _b2 = _b0;
        _a1 = -2 * cs / a0; _a2 = (1 - alpha) / a0;
        return this;
    }

    public Biquad SetHighPass(double sr, double f, double q = 0.7071)
    {
        double w = 2 * Math.PI * f / sr, cs = Math.Cos(w), alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha;
        _b0 = (1 + cs) / 2 / a0; _b1 = -(1 + cs) / a0; _b2 = _b0;
        _a1 = -2 * cs / a0; _a2 = (1 - alpha) / a0;
        return this;
    }

    public float Process(float x)
    {
        double y = _b0 * x + _z1;
        _z1 = _b1 * x - _a1 * y + _z2;
        _z2 = _b2 * x - _a2 * y;
        return (float)y;
    }

    public void Reset() { _z1 = _z2 = 0; }
}

/// <summary>
/// DJ-mixer style 3-band EQ (low / mid / high) built from 4th-order Linkwitz-Riley
/// crossovers so the bands sum back to (an all-pass version of) the input.
/// </summary>
public sealed class ThreeBandEq
{
    private readonly Biquad _lp1, _lp2, _hp1, _hp2;
    private readonly Biquad _lpHi1, _lpHi2, _hpHi1, _hpHi2;
    private float _gLow = 1, _gMid = 1, _gHigh = 1;
    public float LowGain = 1, MidGain = 1, HighGain = 1;
    private const float Smooth = 0.0015f;

    public ThreeBandEq(double sr, double lowXover = 220, double highXover = 2800)
    {
        _lp1 = Biquad.LowPass(sr, lowXover); _lp2 = Biquad.LowPass(sr, lowXover);
        _hp1 = Biquad.HighPass(sr, lowXover); _hp2 = Biquad.HighPass(sr, lowXover);
        _lpHi1 = Biquad.LowPass(sr, highXover); _lpHi2 = Biquad.LowPass(sr, highXover);
        _hpHi1 = Biquad.HighPass(sr, highXover); _hpHi2 = Biquad.HighPass(sr, highXover);
    }

    public bool IsFlat => LowGain == 1 && MidGain == 1 && HighGain == 1 && _gLow == 1 && _gMid == 1 && _gHigh == 1;

    public float Process(float x)
    {
        _gLow += (LowGain - _gLow) * Smooth;
        _gMid += (MidGain - _gMid) * Smooth;
        _gHigh += (HighGain - _gHigh) * Smooth;
        if (Math.Abs(_gLow - LowGain) < 1e-4f) _gLow = LowGain;
        if (Math.Abs(_gMid - MidGain) < 1e-4f) _gMid = MidGain;
        if (Math.Abs(_gHigh - HighGain) < 1e-4f) _gHigh = HighGain;

        float low = _lp2.Process(_lp1.Process(x));
        float rest = _hp2.Process(_hp1.Process(x));
        float mid = _lpHi2.Process(_lpHi1.Process(rest));
        float high = _hpHi2.Process(_hpHi1.Process(rest));
        return low * _gLow + mid * _gMid + high * _gHigh;
    }
}

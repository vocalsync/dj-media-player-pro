using DjMixPro.Core.Analysis;
using DjMixPro.Core.Dsp;
using DjMixPro.Core.Library;

namespace DjMixPro.Core.Audio;

/// <summary>A virtual turntable: time-stretched playback with a channel fader and a 3-band EQ.</summary>
public sealed class Deck
{
    private readonly TimeStretcher _ts;
    private readonly ThreeBandEq _eqL = new(AudioClip.SampleRate), _eqR = new(AudioClip.SampleRate);
    private float _gain;

    public Deck(Track track, AudioClip clip)
    {
        Track = track;
        Clip = clip;
        _ts = new TimeStretcher(clip);
        Trim = (float)(track.Analysis?.AutoGain ?? 1.0);
        if (track.Analysis is { Bpm: > 0 } a)
            _ts.SetBeatGrid(a.FirstBeat * AudioClip.SampleRate, a.BeatPeriod * AudioClip.SampleRate);
    }

    /// <summary>Per-track gain trim (auto-gain from the analysed loudness).</summary>
    public float Trim { get; set; } = 1f;

    public Track Track { get; }
    public TrackAnalysis Analysis => Track.Analysis!;
    public AudioClip Clip { get; }
    public TimeStretcher Stretcher => _ts;

    /// <summary>Channel fader target 0..1 (smoothed per sample).</summary>
    public float Volume { get; set; } = 1f;
    public float EqLow { get => _eqL.LowGain; set { _eqL.LowGain = _eqR.LowGain = value; } }
    public float EqMid { get => _eqL.MidGain; set { _eqL.MidGain = _eqR.MidGain = value; } }
    public float EqHigh { get => _eqL.HighGain; set { _eqL.HighGain = _eqR.HighGain = value; } }

    public double Tempo { get => _ts.Tempo; set => _ts.Tempo = value; }
    public double PositionSeconds => _ts.Position / AudioClip.SampleRate;
    public bool Ended => _ts.Ended;

    /// <summary>Playing BPM = analysed BPM x tempo.</summary>
    public double CurrentBpm => Analysis.Bpm * Tempo;

    public void Seek(double seconds) => _ts.Seek(seconds * AudioClip.SampleRate);
    public float CurrentGain => _gain;
    public void SetGainImmediate(float g) { _gain = g; Volume = g; }

    /// <summary>Renders <paramref name="count"/> samples and ADDS them into the mix buffers.</summary>
    public void MixInto(float[] mixL, float[] mixR, float[] tmpL, float[] tmpR, double[]? positions, int offset, int count)
    {
        _ts.Read(tmpL, tmpR, positions, 0, count);
        float target = Volume;
        for (int i = 0; i < count; i++)
        {
            _gain += (target - _gain) * 0.002f;
            float l = tmpL[i], r = tmpR[i];
            l = _eqL.Process(l);
            r = _eqR.Process(r);
            float g = _gain * Trim;
            mixL[offset + i] += l * g;
            mixR[offset + i] += r * g;
        }
    }
}

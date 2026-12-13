using DjMixPro.Core.Mixing;

namespace DjMixPro.Core.Analysis;

/// <summary>Everything the auto-DJ knows about a track. Times are in seconds of the original audio.</summary>
public sealed class TrackAnalysis
{
    public const int CurrentVersion = 8;
    public int Version { get; set; } = CurrentVersion;
    /// <summary>The music file this song map describes.</summary>
    public string? SourceFile { get; set; }

    public double Duration { get; set; }
    public double Bpm { get; set; }
    /// <summary>Time of the first beat at or after 0 s.</summary>
    public double FirstBeat { get; set; }
    /// <summary>Index (0-3) of the first beat that is a bar downbeat.</summary>
    public int DownbeatOffset { get; set; }
    public double BeatConfidence { get; set; }
    /// <summary>Weaker-to-stronger ratio of alternating beats at the double-time reading (low = half-time song).</summary>
    public double HalfTimeRatio { get; set; } = 1;
    /// <summary>True when the user set this tempo by hand (halved or doubled).</summary>
    public bool BpmOverridden { get; set; }
    /// <summary>The song's groove: average accent on each 16th step of a bar (0..1, loudest = 1).</summary>
    public double[] Groove { get; set; } = Array.Empty<double>();
    /// <summary>Accent of kick and bass on each 16th step (0..1).</summary>
    public double[] BassGroove { get; set; } = Array.Empty<double>();
    /// <summary>0 = straight 8ths, 1 = full triplet swing.</summary>
    public double Swing { get; set; }
    /// <summary>True when a lead melody (voice or instrument) was heard.</summary>
    public bool HasMelody { get; set; }

    public int Key { get; set; } = -1;
    public double KeyConfidence { get; set; }

    /// <summary>RMS level of the loud parts of the track (90th percentile of 400 ms windows), linear full scale.</summary>
    public double LoudnessRms { get; set; }

    /// <summary>Auto-gain that brings the track to a common loudness, like the gain knob a DJ sets per track.</summary>
    public double AutoGain => LoudnessRms > 1e-6 ? Math.Clamp(TargetLoudnessRms / LoudnessRms, 0.25, 2.0) : 1.0;
    public const double TargetLoudnessRms = 0.16; // about -16 dBFS RMS

    /// <summary>
    /// When the song ends on a final hit whose chord is held and rings out: the beat index (on this track's grid)
    /// of that last downbeat; otherwise -1.
    /// </summary>
    public double RingOutBeat { get; set; } = -1;
    /// <summary>How long the final chord rings, in seconds.</summary>
    public double RingOutSeconds { get; set; }
    public bool HasRingOut => RingOutBeat >= 0;

    /// <summary>1 (chill) to 10 (peak time).</summary>
    public int Energy { get; set; }
    /// <summary>RMS level of each bar (linear).</summary>
    public float[] BarRms { get; set; } = Array.Empty<float>();
    /// <summary>Share of each bar's energy below ~200 Hz (kick and bass).</summary>
    public float[] BarBassRatio { get; set; } = Array.Empty<float>();
    /// <summary>Bar index where the music starts (skipping leading silence).</summary>
    public int MixInBar { get; set; }
    /// <summary>Bar index (exclusive) where the music has faded or the outro ends.</summary>
    public int MixOutBar { get; set; }

    /// <summary>Every measure of the song: timing, tempo, chords per beat, energy and section.</summary>
    public List<Measure> Measures { get; set; } = new();
    /// <summary>Song sections (intro, verse, pre-chorus, chorus, bridge, breakdown, outro) with their lengths in measures.</summary>
    public List<Section> Sections { get; set; } = new();

    public Section? SectionAt(int bar) => Sections.FirstOrDefault(s => bar >= s.StartMeasure && bar < s.EndMeasure);

    public double BeatPeriod => 60.0 / Bpm;
    public string Camelot => Mixing.Camelot.Code(Key);
    public string KeyName => Mixing.Camelot.KeyName(Key);
    public double BeatTime(double beatIndex) => FirstBeat + beatIndex * BeatPeriod;
    public double BarTime(int bar) => BeatTime(DownbeatOffset + 4 * bar);
    public int BarCount => BarRms.Length;

    /// <summary>Fractional beat index at a given time.</summary>
    public double BeatAt(double time) => (time - FirstBeat) / BeatPeriod;
}

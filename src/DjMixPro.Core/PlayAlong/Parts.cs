using DjMixPro.Core.Analysis;

namespace DjMixPro.Core.PlayAlong;

/// <summary>Musical situation at one 16th-note step of the playing track, read from its song map.</summary>
public sealed class MusicContext
{
    public required TrackAnalysis Song { get; init; }
    /// <summary>Stable number for the song (so repeated sections get the same melody).</summary>
    public int SongSeed { get; init; }
    public int Bar { get; init; }
    public int StepInBar { get; init; }
    public int BeatInBar => StepInBar / 4;
    public Section? Section { get; init; }
    public string Label => Section?.Label ?? "";
    public int BarInSection => Section == null ? Bar : Bar - Section.StartMeasure;
    public int SectionLength => Section?.Measures ?? 0;
    public bool IsSectionStart => Section != null && Bar == Section.StartMeasure && StepInBar == 0;
    public bool IsLastBarOfSection => Section != null && Bar == Section.EndMeasure - 1;
    public string NextLabel { get; init; } = "";
    public Chord? Chord { get; init; }
    public Chord? PreviousChord { get; init; }
    public int Key { get; init; }
    public double Energy { get; init; }
    public double Bpm { get; init; }
    /// <summary>0..1 how freely parts may vary what they play.</summary>
    public double Improvise { get; init; }
    /// <summary>0..1 overall density and loudness.</summary>
    public double Intensity { get; init; }

    public Chord? ChordAt(int bar, int beat)
    {
        if (bar < 0 || bar >= Song.Measures.Count) return null;
        var m = Song.Measures[bar];
        return PlayAlong.Chord.Parse(m.BeatChords.Length == 4 ? m.BeatChords[Math.Clamp(beat, 0, 3)] : m.Chord);
    }
}

/// <summary>A note to start now. Duration in 16th steps; 0 = hold until the part releases it.</summary>
public readonly record struct NoteEvent(int Channel, int Note, int Velocity, double DurationSteps, bool Off = false);

/// <summary>One accompanying instrument.</summary>
public abstract class Part
{
    protected Part(string name, int channel, int program, int bank = 0)
    {
        Name = name; Channel = channel; Program = program; Bank = bank;
    }

    public string Name { get; }
    public int Channel { get; }
    public int Program { get; set; }
    public int Bank { get; set; }
    public bool Enabled { get; set; } = true;
    public float Volume { get; set; } = 0.6f;
    public string Description { get; protected init; } = "";
    public bool IsDrums => Channel == 9;

    public abstract void Step(MusicContext c, List<NoteEvent> output, Random rng);
    public virtual void Reset() { }

    protected static int Vel(double v) => (int)Math.Clamp(Math.Round(v), 1, 127);
}

/// <summary>Sustained chords, voice-led smoothly from one chord to the next.</summary>
public sealed class HarmonyPart : Part
{
    private int[] _held = Array.Empty<int>();
    private Chord? _heldChord;

    public HarmonyPart() : base("Harmony", 0, 89) { Description = "Sustained chords that follow the song's harmony, voice-led"; Volume = 0.75f; }

    public override void Reset() { _held = Array.Empty<int>(); _heldChord = null; }

    public override void Step(MusicContext c, List<NoteEvent> o, Random rng)
    {
        // Intros and outros are where tracks get blended: keep out of the way unless asked to play hard.
        bool quiet = c.Label is "intro" or "outro" && c.Intensity < 0.85;
        if (c.StepInBar % 4 != 0) return;
        var chord = c.Chord;
        if (chord == null || quiet)
        {
            if (c.StepInBar == 0) Release(o);
            return;
        }
        if (_heldChord == chord && !(c.IsSectionStart)) return;

        Release(o);
        var pcs = c.Label is "chorus" or "breakdown" ? chord.Value.RichTones : chord.Value.Tones;
        var voicing = Scales.Voice(pcs, _held.Length > 0 ? _held : null, 52, 74).ToList();
        if (c.Label == "chorus") voicing.Add(voicing.Max() + 12 > 86 ? voicing.Max() : voicing.Max() + 12);
        double vel = (45 + 45 * c.Energy) * (0.6 + 0.4 * c.Intensity);
        foreach (var n in voicing) o.Add(new NoteEvent(Channel, n, Vel(vel), 0));
        _held = voicing.ToArray();
        _heldChord = chord;
    }

    private void Release(List<NoteEvent> o)
    {
        foreach (var n in _held) o.Add(new NoteEvent(Channel, n, 0, 0, Off: true));
        _held = Array.Empty<int>();
        _heldChord = null;
    }
}

/// <summary>Broken chords and arpeggios whose rhythm and range follow the section.</summary>
public sealed class ArpeggioPart : Part
{
    public ArpeggioPart() : base("Keys / arpeggio", 1, 4) { Description = "Arpeggiated chord tones: 16ths in choruses, 8ths in verses"; Volume = 0.7f; }

    public override void Step(MusicContext c, List<NoteEvent> o, Random rng)
    {
        var chord = c.Chord;
        if (chord == null) return;
        int every = c.Label switch
        {
            "chorus" or "pre-chorus" => 1,
            "verse" or "bridge" => 2,
            "breakdown" => 4,
            _ => 0,
        };
        if (c.Intensity < 0.35 && every == 1) every = 2;
        if (every == 0 || c.StepInBar % every != 0) return;

        var notes = Scales.NotesIn(chord.Value.Tones, c.Label == "chorus" ? 64 : 57, c.Label == "chorus" ? 88 : 79);
        if (notes.Count == 0) return;
        int idx = c.StepInBar / every;
        int len = notes.Count;
        // up-down pattern; bridge goes down; pre-chorus climbs through the section
        int i = c.Label switch
        {
            "bridge" => len - 1 - idx % len,
            "pre-chorus" => Math.Min(len - 1, (idx + c.BarInSection * 2) % len),
            _ => PingPong(idx, len),
        };
        if (c.Improvise > 0.5 && rng.NextDouble() < (c.Improvise - 0.5) * 0.4) i = rng.Next(len);
        double accent = c.StepInBar % 4 == 0 ? 1.0 : 0.75;
        double vel = (40 + 50 * c.Energy) * accent * (0.6 + 0.4 * c.Intensity);
        if (c.Label == "pre-chorus") vel *= 0.7 + 0.3 * (c.BarInSection + 1.0) / Math.Max(1, c.SectionLength);
        o.Add(new NoteEvent(Channel, notes[i], Vel(vel), every * 0.9));
    }

    private static int PingPong(int i, int len)
    {
        if (len <= 1) return 0;
        int period = 2 * len - 2;
        int k = i % period;
        return k < len ? k : period - k;
    }
}

/// <summary>
/// Improvised lead melody. Phrases are composed two bars at a time, looking ahead at the coming chords:
/// chord tones on strong beats, scale steps in between, a contour that rises and falls. Repeated sections
/// get the same phrase (so it sounds composed), varied more as "improvise" goes up.
/// </summary>
public sealed class LeadPart : Part
{
    private readonly List<(int step, int note, int vel, double dur)> _phrase = new();
    private int _phraseBar = int.MinValue;
    private int _lastNote = 74;

    public LeadPart() : base("Lead / improvisation", 2, 73) { Description = "Improvised melody over the chords, in call-and-response phrases"; Volume = 0.8f; }

    private static readonly string[] Rhythms =
    {
        "x.x.x...x.xx....|x...x.x.x.......",
        "x..x..x.x.......|..x.x.x.x...x...",
        "x.......x.x.x...|x.x.x...x.......",
        "..x.x.x...x.x...|x...............",
        "x..x..x...x.x.x.|x.....x.........",
        "x.x.xx..x.......|x.x.x.x.x.......",
    };

    public override void Reset() { _phrase.Clear(); _phraseBar = int.MinValue; }

    public override void Step(MusicContext c, List<NoteEvent> o, Random rng)
    {
        bool active = c.Label switch
        {
            "verse" => c.BarInSection % 4 < 2,             // call... (the song answers)
            "bridge" or "breakdown" => true,
            "chorus" => c.Improvise > 0.6 && c.BarInSection % 4 >= 2,
            _ => false,
        };
        if (c.StepInBar == 0 && c.BarInSection % 2 == 0)
        {
            _phrase.Clear();
            _phraseBar = c.Bar;
            if (active && c.Chord != null) Compose(c);
        }
        if (_phraseBar == int.MinValue) return;
        int stepInPhrase = (c.Bar - _phraseBar) * 16 + c.StepInBar;
        foreach (var n in _phrase)
            if (n.step == stepInPhrase)
                o.Add(new NoteEvent(Channel, n.note, Vel(n.vel * (0.6 + 0.4 * c.Intensity)), n.dur));
    }

    private void Compose(MusicContext c)
    {
        var sec = c.Section;
        int seed = HashCode.Combine(c.SongSeed, sec?.Group ?? "", c.BarInSection / 2, c.Label);
        var fixedRng = new Random(seed);
        var liveRng = new Random();
        var rhythm = Rhythms[fixedRng.Next(Rhythms.Length)].Replace("|", "");
        var scale = Scales.Scale(c.Key);
        int lo = 64, hi = 86;
        int contour = fixedRng.Next(2) == 0 ? 1 : -1;
        int note = Math.Clamp(_lastNote, lo + 4, hi - 4);

        var onsets = Enumerable.Range(0, 32).Where(i => rhythm[i] == 'x').ToList();
        // improvisation: drop or add a few onsets
        if (c.Improvise > 0)
        {
            onsets = onsets.Where(_ => liveRng.NextDouble() > c.Improvise * 0.15).ToList();
            for (int k = 0; k < 2; k++)
                if (liveRng.NextDouble() < c.Improvise * 0.3) onsets.Add(liveRng.Next(16) * 2);
            onsets = onsets.Distinct().OrderBy(x => x).ToList();
        }

        for (int k = 0; k < onsets.Count; k++)
        {
            int st = onsets[k];
            int bar = c.Bar + st / 16, beat = (st % 16) / 4;
            var chord = c.ChordAt(bar, beat) ?? c.Chord!.Value;
            bool strong = st % 4 == 0;
            var pool = strong ? Scales.NotesIn(chord.Tones, lo, hi) : Scales.NotesIn(scale, lo, hi);
            if (pool.Count == 0) continue;
            var rngK = liveRng.NextDouble() < c.Improvise * 0.5 ? liveRng : fixedRng;
            int target = note + contour * (strong ? rngK.Next(1, 5) : rngK.Next(1, 3));
            note = pool.OrderBy(p => Math.Abs(p - target)).First();
            if (note >= hi - 2 || note <= lo + 2) contour = -contour;
            if (rngK.NextDouble() < 0.25) contour = -contour;
            int next = k + 1 < onsets.Count ? onsets[k + 1] : 32;
            double dur = Math.Min(6, Math.Max(1, next - st)) * 0.92;
            double vel = (strong ? 85 : 70) * (0.75 + 0.25 * c.Energy);
            _phrase.Add((st, note, (int)vel, dur));
        }
        // end the phrase on a chord tone
        if (_phrase.Count > 0)
        {
            var last = _phrase[^1];
            var endChord = c.ChordAt(c.Bar + last.step / 16, (last.step % 16) / 4) ?? c.Chord!.Value;
            var tones = Scales.NotesIn(endChord.Tones, lo, hi);
            if (tones.Count > 0) _phrase[^1] = (last.step, tones.OrderBy(t => Math.Abs(t - last.note)).First(), last.vel, Math.Max(last.dur, 4));
            _lastNote = _phrase[^1].note;
        }
    }
}

/// <summary>Bass line on the chord roots (off by default: most tracks already have a bass).</summary>
public sealed class BassPart : Part
{
    public BassPart() : base("Bass", 3, 38) { Description = "Off-beat bass on the chord roots"; Volume = 0.5f; Enabled = false; }

    public override void Step(MusicContext c, List<NoteEvent> o, Random rng)
    {
        if (c.Chord == null || c.Label is "intro" or "outro" or "breakdown") return;
        if (c.StepInBar % 4 != 2) return;
        int root = 36 + c.Chord.Value.Root;
        if (root > 45) root -= 12;
        bool octave = c.Label == "chorus" && c.StepInBar == 14;
        o.Add(new NoteEvent(Channel, octave ? root + 12 : root, Vel((70 + 30 * c.Energy) * (0.6 + 0.4 * c.Intensity)), 1.6));
    }
}

/// <summary>Percussion layer from the General MIDI drum kit: shakers, tambourine, crashes on new sections, tom fills.</summary>
public sealed class PercussionPart : Part
{
    private const int Shaker = 82, Tambourine = 54, Crash = 49, Clap = 39, RideBell = 53;
    private static readonly int[] Toms = { 50, 48, 47, 45 };

    public PercussionPart() : base("Percussion", 9, 0, 128) { Description = "Shaker, tambourine, crashes on new sections, tom fills into choruses"; Volume = 0.75f; }

    public override void Step(MusicContext c, List<NoteEvent> o, Random rng)
    {
        double k = 0.6 + 0.4 * c.Intensity;
        int s = c.StepInBar;
        string l = c.Label;
        if (l == "" ) return;

        // crash on the first beat of a chorus or after a breakdown/bridge
        if (c.IsSectionStart && l is "chorus" or "verse" && c.Bar > 0)
            o.Add(new NoteEvent(Channel, Crash, Vel(95 * k), 4));

        // fill into a chorus
        if (c.IsLastBarOfSection && c.NextLabel == "chorus" && s >= 12)
        {
            o.Add(new NoteEvent(Channel, Toms[s - 12], Vel((80 + 8 * (s - 12)) * k), 1));
            return;
        }

        switch (l)
        {
            case "chorus":
                o.Add(new NoteEvent(Channel, Shaker, Vel((s % 4 == 2 ? 70 : s % 2 == 0 ? 55 : 42) * k), 1));
                if (s == 4 || s == 12) o.Add(new NoteEvent(Channel, Tambourine, Vel(75 * k), 1));
                break;
            case "pre-chorus":
                o.Add(new NoteEvent(Channel, Shaker, Vel((40 + 40.0 * (c.BarInSection * 16 + s) / Math.Max(16, c.SectionLength * 16)) * k), 1));
                if (c.IsLastBarOfSection && s % 2 == 0 && s < 12) o.Add(new NoteEvent(Channel, Clap, Vel((50 + 3 * s) * k), 1));
                break;
            case "verse":
                if (s % 2 == 0) o.Add(new NoteEvent(Channel, Shaker, Vel((s % 4 == 2 ? 60 : 42) * k), 1));
                break;
            case "bridge":
                if (s % 4 == 0) o.Add(new NoteEvent(Channel, RideBell, Vel(55 * k), 2));
                break;
            case "intro":
            case "outro":
                if (c.Intensity > 0.5 && s % 4 == 2) o.Add(new NoteEvent(Channel, Shaker, Vel(40 * k), 1));
                break;
        }
    }
}

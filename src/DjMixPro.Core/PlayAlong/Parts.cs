using DjMixPro.Core.Analysis;
using DjMixPro.Core.Mixing;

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

    // ---- what the band is doing (from the song map's "listening" pass)

    /// <summary>What the band plays on this step (see <see cref="SongListener"/>).</summary>
    public char Feel => SongListener.FeelAt(Song, Bar, StepInBar);
    /// <summary>The band plays something new on this step (drums or notes).</summary>
    public bool BandAttack => Feel is SongListener.Hit or SongListener.Notes or SongListener.Drum;
    /// <summary>The band holds a chord through this beat (nothing new played).</summary>
    public bool IsHold => SongListener.IsHold(Song, Bar, BeatInBar);
    /// <summary>The band stops (silence) on this beat.</summary>
    public bool IsStop => SongListener.IsStop(Song, Bar, BeatInBar);
    /// <summary>Hold or stop on the beat <paramref name="beats"/> from this one.</summary>
    public bool QuietAt(int beats)
    {
        int g = BeatInBar + beats;
        int bar = Bar + (int)Math.Floor(g / 4.0), beat = ((g % 4) + 4) % 4;
        return SongListener.IsHoldOrStop(Song, bar, beat);
    }
    /// <summary>The song's accent on this 16th step, 0..1 (1 when unknown).</summary>
    public double Groove => Song.Groove.Length == 16 ? Song.Groove[StepInBar] : 1;
    public double GrooveAt(int step) => Song.Groove.Length == 16 ? Song.Groove[((step % 16) + 16) % 16] : 1;
    /// <summary>Kick / bass accent on this step, 0..1 (1 when unknown).</summary>
    public double BassGroove => Song.BassGroove.Length == 16 ? Song.BassGroove[StepInBar] : (StepInBar % 4 == 2 ? 1 : 0);
    /// <summary>The song's melody sings near here (a few steps back or ahead).</summary>
    public bool MelodyBusy => SongListener.MelodyNear(Song, Bar, StepInBar, 3, 3);
    /// <summary>
    /// True in the last beat of a bar whose last beat the band holds or rests, when the band comes back in
    /// on the next downbeat: the moment for a pickup / lead-in that lands on the one.
    /// </summary>
    public bool LeadInToOne => BeatInBar == 3 && QuietAt(0) && !QuietAt(1);
    /// <summary>Steps until the next downbeat (1..16).</summary>
    public int StepsToOne => 16 - StepInBar;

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
        // The band stops: so do we.
        if (c.IsStop) { Release(o); return; }
        // The band holds the chord: hold ours too (never re-strike or change it during a hold).
        if (c.IsHold) return;
        if (chord == null || quiet)
        {
            if (c.StepInBar == 0) Release(o);
            return;
        }
        if (_heldChord == chord && !c.IsSectionStart) return;
        // Change chords together with the band: wait for a beat where the band actually plays something.
        if (_heldChord != null && !c.BandAttack && !c.IsSectionStart) return;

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
        // Lay out while the band holds or stops, except for a short run that leads into the one.
        if (c.IsHold || c.IsStop)
        {
            if (c.LeadInToOne && c.StepInBar >= 13 && c.Intensity >= 0.4) LeadIn(c, o);
            return;
        }
        int every = c.Label switch
        {
            "chorus" or "pre-chorus" => 1,
            "verse" or "bridge" => 2,
            "breakdown" => 4,
            _ => 0,
        };
        if (c.Intensity < 0.35 && every == 1) every = 2;
        if (c.Energy < 0.5 && every is 1 or 2) every *= 2; // quiet passage: thin out
        if (every == 0 || c.StepInBar % every != 0) return;
        // Lock to the band's groove: play on the steps the song itself accents.
        double g = c.Groove;
        if (c.StepInBar % 4 != 0 && g < (every == 1 ? 0.2 : 0.35)) return;
        // Don't run into a stop.
        if (c.QuietAt(1) && c.StepInBar % 4 == 3) return;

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
        double accent = 0.65 + 0.35 * Math.Clamp(g, 0, 1);
        double vel = (40 + 50 * c.Energy) * accent * (0.6 + 0.4 * c.Intensity);
        if (c.Label == "pre-chorus") vel *= 0.7 + 0.3 * (c.BarInSection + 1.0) / Math.Max(1, c.SectionLength);
        if (c.MelodyBusy) vel *= 0.75; // leave room for the singer
        o.Add(new NoteEvent(Channel, notes[i], Vel(vel), every * 0.9));
    }

    /// <summary>Three rising 16ths into the chord the band comes back in on.</summary>
    private void LeadIn(MusicContext c, List<NoteEvent> o)
    {
        var next = c.ChordAt(c.Bar + 1, 0) ?? c.Chord!.Value;
        var tones = Scales.NotesIn(next.Tones, 60, 79);
        if (tones.Count == 0) return;
        int target = tones[tones.Count / 2];
        var scale = Scales.NotesIn(Scales.Scale(c.Key), 52, 84);
        int ti = scale.FindIndex(n => n >= target);
        if (ti < 0) return;
        int k = c.StepsToOne; // 3, 2, 1
        int n = scale[Math.Max(0, ti - k)];
        o.Add(new NoteEvent(Channel, n, Vel((55 + 10 * (4 - k)) * (0.6 + 0.4 * c.Intensity)), 0.9));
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
/// Lead melody that plays *with* the band. When the song has a singer or lead instrument it stays out of the
/// way while the melody sings and answers it in the gaps (call and response), reusing the rhythm and shape of
/// the phrase it just heard. Without a melody it improvises two-bar phrases over the chords, on the song's
/// own groove. It lays out while the band holds or stops, and plays a pickup that lands on the one when
/// the band comes back in.
/// </summary>
public sealed class LeadPart : Part
{
    private readonly List<(long step, int note, int vel, double dur)> _phrase = new();
    private long _phraseEnd = long.MinValue;
    private int _lastNote = 74;
    private int _landOn = -1;
    private const int Lo = 64, Hi = 86;

    public LeadPart() : base("Lead / improvisation", 2, 73) { Description = "Answers the song's melody in its gaps, with pickups into the one"; Volume = 0.8f; }

    private static readonly string[] Rhythms =
    {
        "x.x.x...x.xx....|x...x.x.x.......",
        "x..x..x.x.......|..x.x.x.x...x...",
        "x.......x.x.x...|x.x.x...x.......",
        "..x.x.x...x.x...|x...............",
        "x..x..x...x.x.x.|x.....x.........",
        "x.x.xx..x.......|x.x.x.x.x.......",
    };

    public override void Reset() { _phrase.Clear(); _phraseEnd = long.MinValue; _landOn = -1; }

    public override void Step(MusicContext c, List<NoteEvent> o, Random rng)
    {
        long now = (long)c.Bar * 16 + c.StepInBar;
        bool edges = c.Label is "intro" or "outro" && c.Intensity < 0.85;
        double dyn = 0.6 + 0.4 * c.Intensity;

        // Land the pickup on the one.
        if (_landOn >= 0 && c.StepInBar == 0)
        {
            if (!c.IsStop) o.Add(new NoteEvent(Channel, _landOn, Vel(92 * dyn), c.IsHold ? 8 : 5));
            _lastNote = _landOn;
            _landOn = -1;
            return;
        }

        // Pickup / lead-in: the band holds or rests through the last beat and comes back in on the one.
        if (c.LeadInToOne && !edges && c.Chord != null)
        {
            _phrase.Clear();
            if (c.StepInBar >= 12) PlayPickup(c, o, dyn);
            return;
        }

        if (c.IsHold || c.IsStop) { _phrase.Clear(); return; }

        if (c.Song.HasMelody)
        {
            // Never sing over the singer: drop whatever is left of our phrase when the melody comes back.
            if (c.MelodyBusy) { _phrase.Clear(); return; }
            if (!edges && now > _phraseEnd && c.StepInBar % 2 == 0 && c.Chord != null)
            {
                int gap = SongListener.MelodyGapAhead(c.Song, c.Bar, c.StepInBar, 16);
                var heard = SongListener.MelodyBefore(c.Song, c.Bar, c.StepInBar, 16);
                if (gap >= 6 && heard.Count > 0) Answer(c, now, gap, heard, rng);
            }
        }
        else if (c.StepInBar == 0 && c.BarInSection % 2 == 0)
        {
            _phrase.Clear();
            bool active = c.Label switch
            {
                "verse" => c.BarInSection % 4 < 2,             // call... (the song answers)
                "bridge" or "breakdown" => true,
                "chorus" => c.Improvise > 0.6 && c.BarInSection % 4 >= 2,
                _ => false,
            };
            if (active && c.Chord != null) Compose(c, now);
        }

        // whatever the mode, step aside wherever the song's melody is singing
        if (c.MelodyBusy) return;
        foreach (var n in _phrase)
            if (n.step == now)
                o.Add(new NoteEvent(Channel, n.note, Vel(n.vel * dyn), n.dur));
    }

    private void PlayPickup(MusicContext c, List<NoteEvent> o, double dyn)
    {
        var next = c.ChordAt(c.Bar + 1, 0) ?? c.Chord!.Value;
        var tones = Scales.NotesIn(next.Tones, Lo + 2, Hi - 2);
        if (tones.Count == 0) return;
        int target = tones.OrderBy(t => Math.Abs(t - _lastNote)).First();
        var scale = Scales.NotesIn(Scales.Scale(c.Key), Lo - 6, Hi);
        int ti = scale.FindIndex(n => n >= target);
        if (ti < 0) return;
        // a run of 16ths (or 8ths when playing gently) climbing into the target
        bool sixteenths = c.Intensity >= 0.5;
        if (!sixteenths && c.StepInBar % 2 == 1) return;
        int k = sixteenths ? c.StepsToOne : c.StepsToOne / 2;
        int note = scale[Math.Max(0, ti - k)];
        o.Add(new NoteEvent(Channel, note, Vel((60 + 8 * (4 - k)) * dyn), 0.9));
        _landOn = target;
    }

    /// <summary>Call and response: echo the shape and rhythm of the phrase the melody just sang.</summary>
    private void Answer(MusicContext c, long now, int gap, List<(int offset, int note)> heard, Random rng)
    {
        _phrase.Clear();
        int len = Math.Min(14, gap - 2);
        var motif = heard.Skip(Math.Max(0, heard.Count - 5)).ToList();
        var steps = new List<int>();
        if (motif.Count >= 2)
        {
            int o0 = motif[0].offset;
            foreach (var m in motif) { int st = m.offset - o0; if (st < len) steps.Add(st); }
        }
        if (steps.Count < 2)
        {
            steps.Clear();
            for (int st = 0; st < len && steps.Count < 4; st += 2)
                if (c.GrooveAt(c.StepInBar + st) >= 0.4 || st == 0) steps.Add(st);
        }
        // shape: the melody's intervals, turned upside down now and then (a "response")
        var intervals = new List<int>();
        for (int i = 1; i < motif.Count; i++) intervals.Add(motif[i].note - motif[i - 1].note);
        bool invert = rng.NextDouble() < 0.3 + 0.4 * c.Improvise;
        var scale = Scales.NotesIn(Scales.Scale(c.Key), Lo, Hi);

        int start = motif.Count > 0 ? motif[^1].note : _lastNote;
        while (start < Lo) start += 12;
        while (start > Hi) start -= 12;
        int note = start;
        for (int i = 0; i < steps.Count; i++)
        {
            long at = now + steps[i];
            int bar = (int)(at / 16), stepIn = (int)(at % 16);
            if (SongListener.IsHoldOrStop(c.Song, bar, stepIn / 4)) break;
            var chord = c.ChordAt(bar, stepIn / 4) ?? c.Chord!.Value;
            int iv = i == 0 ? 0 : i - 1 < intervals.Count ? intervals[i - 1] : (rng.Next(2) == 0 ? -2 : 2);
            if (invert) iv = -iv;
            int target = note + iv;
            bool strong = stepIn % 4 == 0 || i == steps.Count - 1;
            var pool = strong ? Scales.NotesIn(chord.Tones, Lo, Hi) : scale;
            if (pool.Count == 0) continue;
            note = pool.OrderBy(p => Math.Abs(p - target)).First();
            int next = i + 1 < steps.Count ? steps[i + 1] : len;
            double dur = Math.Clamp(next - steps[i], 1, 6) * 0.92;
            if (i == steps.Count - 1) dur = Math.Max(dur, Math.Min(4, len - steps[i]));
            double vel = (i == 0 ? 82 : 74) * (0.75 + 0.25 * c.Energy);
            _phrase.Add((at, note, (int)vel, dur));
        }
        if (_phrase.Count > 0) { _lastNote = _phrase[^1].note; _phraseEnd = _phrase[^1].step + 2; }
        else _phraseEnd = now + 4;
    }

    /// <summary>A two-bar improvised phrase over the coming chords, on the song's own groove.</summary>
    private void Compose(MusicContext c, long now)
    {
        var sec = c.Section;
        int seed = HashCode.Combine(c.SongSeed, sec?.Group ?? "", c.BarInSection / 2, c.Label);
        var fixedRng = new Random(seed);
        var liveRng = new Random();
        // the rhythm that sits best on the song's accents
        var rhythm = Rhythms
            .Select(r => r.Replace("|", ""))
            .OrderByDescending(r => Enumerable.Range(0, 32).Where(i => r[i] == 'x').Sum(i => c.GrooveAt(i)) / r.Count(ch => ch == 'x') + fixedRng.NextDouble() * 0.15)
            .First();
        var scale = Scales.Scale(c.Key);
        int contour = fixedRng.Next(2) == 0 ? 1 : -1;
        int note = Math.Clamp(_lastNote, Lo + 4, Hi - 4);

        var onsets = Enumerable.Range(0, 32).Where(i => rhythm[i] == 'x').ToList();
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
            if (SongListener.IsHoldOrStop(c.Song, bar, beat)) continue;
            var chord = c.ChordAt(bar, beat) ?? c.Chord!.Value;
            bool strong = st % 4 == 0;
            var pool = strong ? Scales.NotesIn(chord.Tones, Lo, Hi) : Scales.NotesIn(scale, Lo, Hi);
            if (pool.Count == 0) continue;
            var rngK = liveRng.NextDouble() < c.Improvise * 0.5 ? liveRng : fixedRng;
            int target = note + contour * (strong ? rngK.Next(1, 5) : rngK.Next(1, 3));
            note = pool.OrderBy(p => Math.Abs(p - target)).First();
            if (note >= Hi - 2 || note <= Lo + 2) contour = -contour;
            if (rngK.NextDouble() < 0.25) contour = -contour;
            int next = k + 1 < onsets.Count ? onsets[k + 1] : 32;
            double dur = Math.Min(6, Math.Max(1, next - st)) * 0.92;
            double vel = (strong ? 85 : 70) * (0.75 + 0.25 * c.Energy);
            _phrase.Add((now + st, note, (int)vel, dur));
        }
        if (_phrase.Count > 0)
        {
            var last = _phrase[^1];
            int lb = (int)(last.step / 16), ls = (int)(last.step % 16);
            var endChord = c.ChordAt(lb, ls / 4) ?? c.Chord!.Value;
            var tones = Scales.NotesIn(endChord.Tones, Lo, Hi);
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
        if (c.IsHold || c.IsStop) return;
        // play with the song's kick and bass pattern
        if (c.BassGroove < 0.5 || c.StepInBar % 2 == 1) return;
        int root = 36 + c.Chord.Value.Root;
        if (root > 45) root -= 12;
        bool octave = c.Label == "chorus" && c.StepInBar == 14;
        int len = 2;
        while (len < 4 && c.StepInBar + len < 16 && c.Song.BassGroove.Length == 16 && c.Song.BassGroove[c.StepInBar + len] < 0.5) len += 2;
        o.Add(new NoteEvent(Channel, octave ? root + 12 : root, Vel((70 + 30 * c.Energy * c.BassGroove) * (0.6 + 0.4 * c.Intensity)), len * 0.8));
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

        // The band holds or stops: lay out, but fill into the one when it comes back in.
        if (c.IsHold || c.IsStop)
        {
            if (c.LeadInToOne && s >= 12 && c.Intensity >= 0.4)
                o.Add(new NoteEvent(Channel, Toms[s - 12], Vel((78 + 8 * (s - 12)) * k), 1));
            return;
        }
        // The band comes back in after a hold or stop: crash with it.
        if (s == 0 && c.QuietAt(-1) && c.BandAttack)
        {
            o.Add(new NoteEvent(Channel, Crash, Vel(100 * k), 4));
            return;
        }

        // crash on the first beat of a chorus or after a breakdown/bridge
        if (c.IsSectionStart && l is "chorus" or "verse" && c.Bar > 0)
            o.Add(new NoteEvent(Channel, Crash, Vel(95 * k), 4));

        // fill into a chorus
        if (c.IsLastBarOfSection && c.NextLabel == "chorus" && s >= 12)
        {
            o.Add(new NoteEvent(Channel, Toms[s - 12], Vel((80 + 8 * (s - 12)) * k), 1));
            return;
        }

        // shaker / tambourine ride on the song's own accent pattern
        double g = c.Groove;
        switch (l)
        {
            case "chorus":
                if (g >= 0.15 || s % 2 == 0) o.Add(new NoteEvent(Channel, Shaker, Vel((38 + 40 * g) * k), 1));
                if (s == 4 || s == 12) o.Add(new NoteEvent(Channel, Tambourine, Vel(75 * k), 1));
                break;
            case "pre-chorus":
                if (g >= 0.15 || s % 2 == 0)
                    o.Add(new NoteEvent(Channel, Shaker, Vel((40 + 40.0 * (c.BarInSection * 16 + s) / Math.Max(16, c.SectionLength * 16)) * (0.7 + 0.3 * g) * k), 1));
                if (c.IsLastBarOfSection && s % 2 == 0 && s < 12) o.Add(new NoteEvent(Channel, Clap, Vel((50 + 3 * s) * k), 1));
                break;
            case "verse":
                if (s % 2 == 0 && g >= 0.3) o.Add(new NoteEvent(Channel, Shaker, Vel((36 + 30 * g) * k), 1));
                break;
            case "bridge":
                if (s % 4 == 0) o.Add(new NoteEvent(Channel, RideBell, Vel(55 * k), 2));
                break;
            case "intro":
            case "outro":
                if (c.Intensity > 0.5 && s % 4 == 2 && g >= 0.3) o.Add(new NoteEvent(Channel, Shaker, Vel(40 * k), 1));
                break;
        }
    }
}

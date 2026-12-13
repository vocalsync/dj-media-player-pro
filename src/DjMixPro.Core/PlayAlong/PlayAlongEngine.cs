using System.Collections.Concurrent;
using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;
using MeltySynth;

namespace DjMixPro.Core.PlayAlong;

/// <summary>
/// Plays along with the mix on instruments from a SoundFont (SF2): harmony, arpeggios, an improvised lead,
/// bass and percussion. It reads the chords, sections and beat grid of whatever track is leading the mix
/// and schedules every note sample-accurately on that track's beats, so it follows tempo ramps exactly.
/// </summary>
public sealed class PlayAlongEngine
{
    private const int Sr = AudioClip.SampleRate;
    private readonly ConcurrentQueue<Action> _commands = new();
    private Synthesizer? _synth;
    private readonly float[] _l = new float[4096], _r = new float[4096];
    private readonly List<(int offset, NoteEvent ev)> _events = new();
    private readonly List<(long due, int ch, int note)> _offs = new();
    private readonly List<NoteEvent> _scratch = new();
    private readonly int[] _activeCount = new int[128];
    private readonly Random _rng = new();
    private long _clock;
    private string? _songKey;
    private Chord? _prevChord;
    private bool _sounding;

    public PlayAlongEngine()
    {
        Parts = new List<Part> { new HarmonyPart(), new ArpeggioPart(), new LeadPart(), new BassPart(), new PercussionPart() };
    }

    public IReadOnlyList<Part> Parts { get; }

    /// <summary>Raised on the audio thread for every note started: channel, note, velocity, sample time of the play-along clock.</summary>
    public event Action<int, int, int, long>? NotePlayed;

    /// <summary>Samples rendered so far (the play-along clock).</summary>
    public long Clock => _clock;
    public bool Enabled { get; set; }
    /// <summary>Output level of the play-along in the mix (0..1).</summary>
    public float Level { get; set; } = 0.7f;
    /// <summary>Extra gain from the music / play-along balance (0..1), smoothed while rendering.</summary>
    public float OutputGain { get; set; } = 1f;
    private float _outGain = 1f;
    public double Improvise { get; set; } = 0.35;
    public double Intensity { get; set; } = 0.7;
    /// <summary>0..1: random velocity and timing variation, like a human player.</summary>
    public double Humanize { get; set; } = 0.5;

    public SoundFont? SoundFont { get; private set; }
    public string? SoundFontName { get; private set; }
    public bool HasSoundFont => SoundFont != null;

    /// <summary>Notes currently sounding on melodic instruments (for the keyboard display).</summary>
    public bool IsNoteActive(int note) => note is >= 0 and < 128 && Volatile.Read(ref _activeCount[note]) > 0;

    /// <summary>Loads an SF2 file (call from any thread; parsing a big soundfont takes a moment).</summary>
    public void LoadSoundFont(string path)
    {
        var sf = new SoundFont(path);
        var settings = new SynthesizerSettings(Sr) { EnableReverbAndChorus = true, MaximumPolyphony = 96 };
        var synth = new Synthesizer(sf, settings) { MasterVolume = 1.0f };
        SoundFont = sf;
        SoundFontName = Path.GetFileNameWithoutExtension(path);
        _commands.Enqueue(() =>
        {
            _synth = synth;
            Array.Clear(_activeCount);
            _offs.Clear();
            ApplyAllPrograms();
        });
    }

    /// <summary>Instruments available in the loaded soundfont as (bank, program, name).</summary>
    public IReadOnlyList<(int bank, int program, string name)> Presets =>
        SoundFont?.Presets.Select(p => (p.BankNumber, p.PatchNumber, p.Name)).OrderBy(p => p.BankNumber).ThenBy(p => p.PatchNumber).ToList()
        ?? new List<(int, int, string)>();

    /// <summary>Changes a part's instrument (thread-safe).</summary>
    public void SetProgram(Part part, int bank, int program) => _commands.Enqueue(() =>
    {
        part.Bank = bank; part.Program = program;
        ApplyProgram(part);
    });

    public void SetVolume(Part part, float volume) => _commands.Enqueue(() =>
    {
        part.Volume = volume;
        _synth?.ProcessMidiMessage(part.Channel, 0xB0, 7, (int)(Math.Clamp(volume, 0, 1) * 127));
    });

    public void SetEnabled(Part part, bool on) => _commands.Enqueue(() =>
    {
        part.Enabled = on;
        if (!on) Silence(part.Channel);
    });

    /// <summary>Plays a note right away (keyboard preview / testing).</summary>
    public void Preview(Part part, int note) => _commands.Enqueue(() =>
    {
        if (_synth == null) return;
        _events.Add((0, new NoteEvent(part.Channel, note, 100, 8)));
    });

    private void ApplyAllPrograms()
    {
        foreach (var p in Parts) ApplyProgram(p);
    }

    private void ApplyProgram(Part p)
    {
        if (_synth == null) return;
        if (!p.IsDrums)
        {
            _synth.ProcessMidiMessage(p.Channel, 0xB0, 0, p.Bank); // bank select
            _synth.ProcessMidiMessage(p.Channel, 0xC0, p.Program, 0);
        }
        _synth.ProcessMidiMessage(p.Channel, 0xB0, 7, (int)(Math.Clamp(p.Volume, 0, 1) * 127));
        _synth.ProcessMidiMessage(p.Channel, 0xB0, 91, p.IsDrums ? 30 : 60); // reverb send
        _synth.ProcessMidiMessage(p.Channel, 0xB0, 93, p.Channel == 0 ? 40 : 15); // chorus send
    }

    private void Silence(int channel)
    {
        _synth?.ProcessMidiMessage(channel, 0xB0, 123, 0); // all notes off
        for (int i = _offs.Count - 1; i >= 0; i--)
            if (_offs[i].ch == channel) { Untrack(_offs[i].ch, _offs[i].note); _offs.RemoveAt(i); }
    }

    /// <summary>
    /// Renders <paramref name="n"/> samples and adds them to the mix. <paramref name="song"/> is the track leading
    /// the mix; <paramref name="beatStart"/>/<paramref name="beatEnd"/> its fractional beat position at the start and
    /// end of this block (from its own beat grid).
    /// </summary>
    public void Render(float[] mixL, float[] mixR, int n, TrackAnalysis? song, string? songId, double beatStart, double beatEnd, double bpm)
    {
        while (_commands.TryDequeue(out var c)) c();
        var synth = _synth;
        if (synth == null) { _clock += n; return; }

        bool play = Enabled && song != null && song.Measures.Count > 0 && beatEnd > beatStart && beatEnd - beatStart < 2;
        if (!play)
        {
            if (_sounding) { for (int ch = 0; ch < 16; ch++) Silence(ch); Array.Clear(_activeCount); _sounding = false; foreach (var p in Parts) p.Reset(); }
        }
        else
        {
            if (songId != _songKey) { _songKey = songId; _prevChord = null; foreach (var p in Parts) p.Reset(); }
            ScheduleSteps(song!, songId, beatStart, beatEnd, bpm, n);
            _sounding = true;
        }

        // note-offs due in this block
        for (int i = _offs.Count - 1; i >= 0; i--)
        {
            var (due, ch, note) = _offs[i];
            if (due < _clock + n)
            {
                _events.Add(((int)Math.Max(0, due - _clock), new NoteEvent(ch, note, 0, 0, Off: true)));
                _offs.RemoveAt(i);
            }
        }
        _events.Sort((a, b) => a.offset.CompareTo(b.offset));

        // render in segments between events
        int pos = 0, e = 0;
        double stepSamples = bpm > 0 ? 60.0 / bpm / 4 * Sr : Sr / 8.0;
        while (pos < n)
        {
            while (e < _events.Count && _events[e].offset <= pos) Fire(synth, _events[e++].ev, stepSamples, _clock + pos);
            int next = e < _events.Count ? Math.Min(n, _events[e].offset) : n;
            int len = next - pos;
            if (len > 0)
            {
                synth.Render(_l.AsSpan(0, len), _r.AsSpan(0, len));
                float g0 = _outGain, g1 = _outGain + (Math.Clamp(OutputGain, 0f, 1f) - _outGain) * len / n;
                _outGain = g1;
                for (int i = 0; i < len; i++)
                {
                    float lv = Level * (g0 + (g1 - g0) * i / len);
                    mixL[pos + i] += _l[i] * lv; mixR[pos + i] += _r[i] * lv;
                }
                pos = next;
            }
        }
        while (e < _events.Count) Fire(synth, _events[e++].ev, stepSamples, _clock + n);
        _events.Clear();
        _clock += n;
    }

    private void ScheduleSteps(TrackAnalysis song, string? songId, double beatStart, double beatEnd, double bpm, int n)
    {
        // swing: off-beat 8ths (and the 16ths around them) sit late, like the band's
        double sw = Math.Clamp(song.Swing, 0, 1);
        long k0 = (long)Math.Floor(beatStart * 4), k1 = (long)Math.Floor(beatEnd * 4);
        for (long k = k0; k <= k1; k++)
        {
            int sub = (int)(((k % 4) + 4) % 4);
            double beat = k / 4.0 + sw * (sub == 2 ? 1.0 / 6 : sub == 0 ? 0 : 1.0 / 12);
            if (beat <= beatStart || beat > beatEnd) continue;
            int offset = (int)Math.Clamp((beat - beatStart) / (beatEnd - beatStart) * n, 0, n - 1);
            long rel = k - 4L * song.DownbeatOffset;
            int bar = (int)Math.Floor(rel / 16.0);
            int stepInBar = (int)(((rel % 16) + 16) % 16);
            if (bar < 0 || bar >= song.Measures.Count) continue;

            var m = song.Measures[bar];
            var sec = song.SectionAt(bar);
            var chord = Chord.Parse(m.BeatChords.Length == 4 ? m.BeatChords[stepInBar / 4] : m.Chord);
            var nextSec = sec == null ? null : song.Sections.FirstOrDefault(s => s.StartMeasure == sec.EndMeasure);
            var ctx = new MusicContext
            {
                Song = song,
                SongSeed = songId?.GetHashCode() ?? 0,
                Bar = bar,
                StepInBar = stepInBar,
                Section = sec,
                NextLabel = nextSec?.Label ?? "",
                Chord = chord,
                PreviousChord = _prevChord,
                Key = song.Key,
                Energy = m.Energy,
                Bpm = bpm,
                Improvise = Improvise,
                Intensity = Intensity,
            };
            if (stepInBar % 4 == 0) _prevChord = chord;

            foreach (var part in Parts)
            {
                if (!part.Enabled) continue;
                _scratch.Clear();
                part.Step(ctx, _scratch, _rng);
                foreach (var ev in _scratch)
                {
                    int jitter = ev.Off || Humanize <= 0 ? 0 : (int)(_rng.NextDouble() * Humanize * 0.004 * Sr);
                    int vel = ev.Off ? 0 : Math.Clamp(ev.Velocity + (int)((_rng.NextDouble() - 0.5) * 16 * Humanize), 1, 127);
                    _events.Add((Math.Min(n - 1, offset + jitter), ev with { Velocity = vel }));
                }
            }
        }
    }

    private void Fire(Synthesizer synth, NoteEvent ev, double stepSamples, long now)
    {
        if (ev.Off || ev.Velocity == 0)
        {
            synth.NoteOff(ev.Channel, ev.Note);
            Untrack(ev.Channel, ev.Note);
            return;
        }
        synth.NoteOn(ev.Channel, ev.Note, ev.Velocity);
        NotePlayed?.Invoke(ev.Channel, ev.Note, ev.Velocity, now);
        if (ev.Channel != 9) Interlocked.Increment(ref _activeCount[ev.Note]);
        if (ev.DurationSteps > 0) _offs.Add((now + (long)(ev.DurationSteps * stepSamples), ev.Channel, ev.Note));
    }

    private void Untrack(int ch, int note)
    {
        if (ch == 9 || note < 0 || note > 127) return;
        if (_activeCount[note] > 0) Interlocked.Decrement(ref _activeCount[note]);
    }
}

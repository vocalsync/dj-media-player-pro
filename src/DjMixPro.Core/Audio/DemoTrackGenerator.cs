using DjMixPro.Core.Mixing;

namespace DjMixPro.Core.Audio;

/// <summary>
/// Synthesises simple dance tracks with a known tempo, key and bar structure.
/// Used by the tests and by the command line "demo" command, so the mixer can be tried without a music library.
/// </summary>
public static class DemoTrackGenerator
{
    public sealed record Options
    {
        public double Bpm { get; init; } = 128;
        /// <summary>Key index (0-11 major, 12-23 minor), see <see cref="Camelot"/>.</summary>
        public int Key { get; init; } = 21; // A minor
        public int Bars { get; init; } = 64;
        public double LeadIn { get; init; } = 0.0;
        /// <summary>Frequency of a short tone burst on every beat (0 = none). Lets tests find each track's beats inside a mix.</summary>
        public double MarkerHz { get; init; } = 0;
        public int Seed { get; init; } = 1;
        public int IntroBars { get; init; } = 8;
        public int OutroBars { get; init; } = 8;
        /// <summary>
        /// Optional song form, e.g. ("intro", 8), ("verse", 16), ("chorus", 16)... Overrides Bars/IntroBars/OutroBars.
        /// Each section label gets its own arrangement so structure analysis can be tested.
        /// </summary>
        public (string label, int bars)[]? Form { get; init; }
        /// <summary>End with one final hit on a downbeat whose chord rings out for this many seconds (0 = no ring-out).</summary>
        public double RingOutSeconds { get; init; }
        /// <summary>
        /// Hip-hop / backbeat groove instead of four-on-the-floor: kick on 1 and 3 plus a soft kick on the "and" of 2,
        /// snare on 2 and 4, straight 8th-note hats, bass on the kicks. Used to test half/double tempo detection.
        /// </summary>
        public bool HipHop { get; init; }
        /// <summary>Bars where the band hits the chord on the one and holds it for the rest of the bar (no drums).</summary>
        public int[] HoldBars { get; init; } = Array.Empty<int>();
        /// <summary>Bars where the band stops dead (silence).</summary>
        public int[] StopBars { get; init; } = Array.Empty<int>();
        /// <summary>Level of the chorus lead melody.</summary>
        public double LeadLevel { get; init; } = 0.07;
    }

    public static readonly (string label, int bars)[] PopForm =
    {
        ("intro", 8), ("verse", 16), ("pre-chorus", 8), ("chorus", 16), ("verse", 16), ("pre-chorus", 8),
        ("chorus", 16), ("bridge", 8), ("chorus", 16), ("outro", 8),
    };

    public static AudioClip Generate(Options o)
    {
        const int sr = AudioClip.SampleRate;
        double beat = 60.0 / o.Bpm;
        var barLabels = new List<string>();
        if (o.Form != null) foreach (var (l, n) in o.Form) for (int k = 0; k < n; k++) barLabels.Add(l);
        else for (int b = 0; b < o.Bars; b++) barLabels.Add(b < o.IntroBars ? "intro" : b >= o.Bars - o.OutroBars ? "outro" : "main");
        int beats = barLabels.Count * 4;
        double dur = o.LeadIn + beats * beat + 1.0 + o.RingOutSeconds;
        int len = (int)(dur * sr);
        var L = new float[len];
        var R = new float[len];
        var rng = new Random(o.Seed);

        bool minor = Camelot.IsMinor(o.Key);
        int tonic = Camelot.Tonic(o.Key);
        // chord roots as semitone offsets from the tonic, chord quality minor?
        (int root, bool min)[] prog = minor
            ? new[] { (0, true), (8, false), (5, true), (7, false) }    // i VI iv V (harmonic minor)
            : new[] { (0, false), (7, false), (9, true), (5, false) };   // I V vi IV
        (int root, bool min)[] chorusProg = minor
            ? new[] { (8, false), (10, false), (0, true), (0, true) }   // VI VII i i
            : new[] { (5, false), (0, false), (7, false), (0, false) }; // IV I V I
        (int root, bool min)[] preProg = minor
            ? new[] { (5, true), (5, true), (7, false), (7, false) }    // iv iv V V
            : new[] { (2, true), (2, true), (7, false), (7, false) };   // ii ii V V
        (int root, bool min)[] bridgeProg = minor
            ? new[] { (3, false), (10, false), (5, true), (7, false) }  // III VII iv V
            : new[] { (9, true), (4, true), (5, false), (7, false) };   // vi iii IV V

        for (int bi = 0; bi < beats; bi++)
        {
            int bar = bi / 4, inBar = bi % 4;
            double t0 = o.LeadIn + bi * beat;
            int s0 = (int)Math.Round(t0 * sr);
            string label = barLabels[bar];
            bool drumsOnly = label is "intro" or "outro";
            bool chorus = label == "chorus";
            bool noKick = label == "breakdown";
            if (o.StopBars.Contains(bar)) continue;
            bool hold = o.HoldBars.Contains(bar);
            bool held = hold && inBar > 0; // the band lets the chord ring: no drums, bass or lead

            // kick
            float kAmp = noKick || held ? 0f : (inBar == 0 ? 0.9f : 0.7f) * (chorus ? 1.1f : label == "verse" ? 0.8f : 1f);
            if (o.HipHop && inBar % 2 == 1 && !held)
            {
                // snare on the backbeat: body tone + noise burst
                float sPrev = 0;
                for (int i = 0; i < (int)(0.18 * sr) && s0 + i < len; i++)
                {
                    double t = (double)i / sr;
                    float n = (float)(rng.NextDouble() * 2 - 1);
                    float hp = n - 0.6f * sPrev; sPrev = n;
                    float v = 0.35f * (float)(Math.Exp(-t * 22) * (0.7 * hp + 0.6 * Math.Sin(2 * Math.PI * 190 * t)));
                    L[s0 + i] += v; R[s0 + i] += v;
                }
                kAmp = 0f;
            }
            if (o.HipHop && inBar == 1 && !noKick)
            {
                // ghost kick on the "and" of 2
                int g0 = (int)((t0 + beat / 2) * sr);
                double gph = 0;
                for (int i = 0; i < (int)(0.25 * sr) && g0 + i < len; i++)
                {
                    double t = (double)i / sr;
                    gph += 2 * Math.PI * (45 + 110 * Math.Exp(-t * 30)) / sr;
                    float v = 0.35f * (float)(Math.Sin(gph) * Math.Exp(-t * 12));
                    L[g0 + i] += v; R[g0 + i] += v;
                }
            }
            double ph = 0;
            for (int i = 0; i < (int)(0.35 * sr) && s0 + i < len; i++)
            {
                double t = (double)i / sr;
                double f = 45 + 110 * Math.Exp(-t * 30);
                ph += 2 * Math.PI * f / sr;
                float v = kAmp * (float)(Math.Sin(ph) * Math.Exp(-t * 9));
                L[s0 + i] += v; R[s0 + i] += v;
            }
            // beat marker
            if (o.MarkerHz > 0)
                for (int i = 0; i < (int)(0.03 * sr) && s0 + i < len; i++)
                {
                    double t = (double)i / sr;
                    float v = 0.12f * (float)(Math.Sin(2 * Math.PI * o.MarkerHz * t) * Math.Exp(-t * 60));
                    L[s0 + i] += v; R[s0 + i] += v;
                }
            // off-beat hat (hip-hop: straight 8ths, on and off the beat)
            int h0 = (int)((t0 + beat / 2) * sr);
            foreach (int hs in held ? Array.Empty<int>() : o.HipHop ? new[] { s0, h0 } : new[] { h0 })
            {
                float prev = 0;
                for (int i = 0; i < (int)(0.05 * sr) && hs + i < len; i++)
                {
                    float n = (float)(rng.NextDouble() * 2 - 1);
                    float hp = n - prev; prev = n;
                    float v = 0.12f * hp * (float)Math.Exp(-(double)i / sr * 70);
                    L[hs + i] += v; R[hs + i] += v * 0.8f;
                }
            }

            if (drumsOnly) continue;

            var p = label switch { "chorus" => chorusProg, "pre-chorus" => preProg, "bridge" => bridgeProg, _ => prog };
            var (rootOff, chordMinor) = p[bar % 4];
            int chordRoot = tonic + rootOff;
            // chorus: bright lead an octave up playing the chord tones as arpeggio
            if (chorus && !held)
            {
                int[] arp = { 0, chordMinor ? 3 : 4, 7, 12 };
                double lf = MidiHz(72 + ((chordRoot % 12) + 12) % 12 + arp[inBar]);
                for (int i = 0; i < (int)(beat * sr) && s0 + i < len; i++)
                {
                    double t = (double)i / sr;
                    double env = Math.Min(1, t * 100) * Math.Exp(-t * 3);
                    float v = (float)o.LeadLevel * (float)(env * (Math.Sin(2 * Math.PI * lf * t) + 0.5 * Math.Sin(4 * Math.PI * lf * t) + 0.3 * Math.Sin(6 * Math.PI * lf * t)));
                    L[s0 + i] += v * 0.9f; R[s0 + i] += v;
                }
            }
            if (label == "breakdown") goto chords;
            if (o.HipHop && inBar % 2 == 1) goto chords;
            if (held) goto chords;
            // bass on the off-beats (root, octave 2); hip-hop: on the kicks
            if (o.HipHop) h0 = s0;
            double bf = MidiHz(36 + ((chordRoot % 12) + 12) % 12);
            for (int i = 0; i < (int)(beat / 2 * sr) && h0 + i < len; i++)
            {
                double t = (double)i / sr;
                double env = Math.Min(1, t * 200) * Math.Exp(-t * 4);
                float v = 0.22f * (float)(env * (Math.Sin(2 * Math.PI * bf * t) + 0.3 * Math.Sin(4 * Math.PI * bf * t)));
                L[h0 + i] += v; R[h0 + i] += v;
            }
            chords:
            // chord pad for the whole beat
            float padAmp = chorus ? 0.075f : label == "verse" ? 0.045f : 0.06f;
            int[] notes = { 0, chordMinor ? 3 : 4, 7 };
            for (int ni = 0; ni < 3; ni++)
            {
                double f = MidiHz(60 + ((chordRoot % 12) + 12) % 12 + notes[ni]);
                int sEnd = (int)((t0 + beat) * sr);
                for (int s = s0; s < sEnd && s < len; s++)
                {
                    double t = (double)s / sr;
                    double local = (double)(s - s0) / sr;
                    double barLocal = (s - (int)Math.Round((o.LeadIn + bar * 4 * beat) * sr)) / (double)sr;
                    double env = hold
                        ? (inBar == 0 ? Math.Min(1, local * 40) : 1) * Math.Exp(-(s - (int)Math.Round((o.LeadIn + bar * 4 * beat) * sr)) / (double)sr * 0.4)
                        : Math.Min(1, local * 40) * (0.8 + 0.2 * Math.Exp(-local * 6));
                    float v = padAmp * (float)(env * (Math.Sin(2 * Math.PI * f * t) + 0.4 * Math.Sin(4 * Math.PI * f * t) + 0.2 * Math.Sin(6 * Math.PI * f * t)));
                    L[s] += v * (ni == 1 ? 0.8f : 1f); R[s] += v * (ni == 2 ? 0.8f : 1f);
                }
            }
        }
        if (o.RingOutSeconds > 0)
        {
            // final hit on the next downbeat: kick + tonic chord, then the chord rings and fades
            double t0 = o.LeadIn + beats * beat;
            int s0 = (int)Math.Round(t0 * sr);
            double ph = 0;
            for (int i = 0; i < (int)(0.35 * sr) && s0 + i < len; i++)
            {
                double t = (double)i / sr;
                ph += 2 * Math.PI * (45 + 110 * Math.Exp(-t * 30)) / sr;
                float v = 0.9f * (float)(Math.Sin(ph) * Math.Exp(-t * 9));
                L[s0 + i] += v; R[s0 + i] += v;
            }
            if (o.MarkerHz > 0)
                for (int i = 0; i < (int)(0.03 * sr) && s0 + i < len; i++)
                {
                    double t = (double)i / sr;
                    float v = 0.12f * (float)(Math.Sin(2 * Math.PI * o.MarkerHz * t) * Math.Exp(-t * 60));
                    L[s0 + i] += v; R[s0 + i] += v;
                }
            int[] tones = minor ? new[] { 0, 3, 7, 12 } : new[] { 0, 4, 7, 12 };
            foreach (var tn in tones)
            {
                double f = MidiHz(60 + tonic + tn);
                for (int i = 0; i < (int)(o.RingOutSeconds * sr) && s0 + i < len; i++)
                {
                    double t = (double)i / sr;
                    double env = Math.Min(1, t * 200) * Math.Exp(-t * 4.5 / o.RingOutSeconds);
                    float v = 0.08f * (float)(env * (Math.Sin(2 * Math.PI * f * t) + 0.4 * Math.Sin(4 * Math.PI * f * t)));
                    L[s0 + i] += v; R[s0 + i] += v;
                }
            }
        }
        return new AudioClip(L, R);
    }

    private static double MidiHz(int midi) => 440 * Math.Pow(2, (midi - 69) / 12.0);
}

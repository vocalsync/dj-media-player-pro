using System.Collections.Concurrent;
using DjMixPro.Core.Analysis;
using DjMixPro.Core.Library;
using DjMixPro.Core.Mixing;
using NAudio.Wave;

namespace DjMixPro.Core.Audio;

public sealed record DeckStatus(Track Track, double Position, double Tempo, float Volume, float Low, float Mid, float High)
{
    public static DeckStatus? Of(Deck? d) => d == null ? null
        : new DeckStatus(d.Track, d.PositionSeconds, d.Tempo, d.CurrentGain, d.EqLow, d.EqMid, d.EqHigh);
}

/// <summary>What the UI shows. A copy is taken at the end of every audio block.</summary>
public sealed record MixStatus
{
    public Track? Current { get; init; }
    public Track? Next { get; init; }
    public double Position { get; init; }
    public double Duration { get; init; }
    public double CurrentBpm { get; init; }
    public double TempoPercent { get; init; }
    public double NextPosition { get; init; }
    public double NextTempoPercent { get; init; }
    public bool InTransition { get; init; }
    public double TransitionProgress { get; init; }
    public TransitionPlan? Plan { get; init; }
    public string? LayerDescription { get; init; }
    public int QueueIndex { get; init; }
    public bool Finished { get; init; }
    public double BeatPhase { get; init; }
    /// <summary>Beat alignment error of the incoming track during a blend, in milliseconds.</summary>
    public double PhaseErrorMs { get; init; }
    /// <summary>Mixer state per deck: current track, position, volume and EQ (A = playing, B = incoming, Layer = remix loop).</summary>
    public DeckStatus? DeckA { get; init; }
    public DeckStatus? DeckB { get; init; }
    public DeckStatus? Layer { get; init; }
}

/// <summary>
/// The auto-DJ. An <see cref="ISampleProvider"/> (44.1 kHz stereo float) that plays a queue of tracks,
/// ramps each track's tempo over its last seconds to the next track's BPM, drops the next track in on a
/// downbeat, keeps the two phase-locked, blends them with EQ swaps and optionally layers loops from
/// harmonically compatible tracks on top.
/// </summary>
public sealed class MixEngine : ISampleProvider
{
    private const int Sr = AudioClip.SampleRate;
    private const int Block = 512;

    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly Dictionary<string, Task<AudioClip>> _clips = new();
    private readonly ConcurrentDictionary<string, WaveformData> _waveforms = new();
    private readonly object _clipLock = new();
    private readonly TrackAnalyzer _analyzer = new();
    private readonly Random _rng;

    private readonly float[] _mixL = new float[Block], _mixR = new float[Block];
    private readonly float[] _tmpL = new float[Block], _tmpR = new float[Block];
    private readonly double[] _posA = new double[Block];
    private readonly Dsp.LookaheadLimiter _limiter = new(Sr);

    /// <summary>The SF2 play-along band.</summary>
    public PlayAlong.PlayAlongEngine PlayAlong { get; } = new();

    /// <summary>Master output level before the limiter (headroom for overlapping tracks).</summary>
    public float MasterGain { get; set; } = 0.9f;
    /// <summary>Level of the music (decks and remix layers) under the play-along, 0..1. Changes are smoothed.</summary>
    public float MusicLevel { get; set; } = 1f;
    private float _musicGain = 1f;

    /// <summary>
    /// Music vs. play-along balance, 0..1. At 0.5 both play at full level; towards 0 the play-along fades out,
    /// towards 1 the music fades out (play along on your own).
    /// </summary>
    public void SetBalance(double balance)
    {
        balance = Math.Clamp(balance, 0, 1);
        MusicLevel = (float)Math.Min(1, 2 * (1 - balance));
        PlayAlong.OutputGain = (float)Math.Min(1, 2 * balance);
    }

    private void ApplyMusicLevel(int n)
    {
        float target = PlayAlong.Enabled ? Math.Clamp(MusicLevel, 0f, 1f) : 1f; // with the play-along off the music is always full
        if (target == 1f && _musicGain == 1f) return;
        float step = (target - _musicGain) / n;
        for (int i = 0; i < n; i++)
        {
            _musicGain += step;
            _mixL[i] *= _musicGain;
            _mixR[i] *= _musicGain;
        }
        _musicGain = target;
    }

    private List<Track> _queue = new();
    private int _index = -1;
    private bool _pendingStart;
    private bool _finished = true;

    private Deck? _a, _b, _layer;
    private TransitionPlan? _plan;
    private bool _bStarted;
    private double _phaseErrorMs;
    private double _bAnchor;       // intended beat offset between B and A
    private double _postRampFrom = 1, _postRampStart, _postRampEnd;
    private bool _postRamp;
    private double _nudgeA;

    private RemixLayerPlan? _layerPlan;
    private double _layerStartBeatA, _layerAnchor;
    private int _layersThisTrack;
    private readonly List<Deck> _fading = new();
    private readonly HashSet<string> _failed = new();
    private readonly HashSet<string> _recentLayers = new();

    private MixStatus _status = new() { Finished = true };

    public MixEngine(MixSettings? settings = null, int? seed = null)
    {
        Settings = settings ?? new MixSettings();
        _rng = seed.HasValue ? new Random(seed.Value) : new Random();
    }

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Sr, 2);
    public MixSettings Settings { get; }

    /// <summary>Raised (on the audio thread) with a human readable description of each DJ decision.</summary>
    public event Action<string>? Log;
    /// <summary>Raised (on a worker thread) when a track had to be analysed on the fly.</summary>
    public event Action<Track>? TrackAnalyzed;

    /// <summary>Compute display waveforms when tracks load (for the advanced view).</summary>
    public bool ComputeWaveforms { get; set; }

    /// <summary>Display waveform of a loaded track, or null.</summary>
    public WaveformData? GetWaveform(Track t) => _waveforms.TryGetValue(t.Path, out var w) ? w : null;

    /// <summary>When true (offline rendering) the engine waits for tracks to load instead of playing on.</summary>
    public bool OfflineMode { get; set; }

    public MixStatus Status => Volatile.Read(ref _status);

    /// <summary>True while the track is audible on a deck or remix layer (its analysis must not be swapped then).</summary>
    public bool IsTrackInUse(Track t)
    {
        var a = _a; var b = _b; var layer = _layer;
        return a?.Track == t || (b?.Track == t && _bStarted) || layer?.Track == t;
    }

    /// <summary>Decoder used to load tracks. Replaceable for tests.</summary>
    public Func<string, CancellationToken, AudioClip> Decoder { get; set; } = AudioDecoder.Decode;

    // ------------------------------------------------------------------ commands (thread-safe)

    public void Play(IReadOnlyList<Track> queue, int startIndex = 0)
    {
        var copy = queue.ToList();
        _commands.Enqueue(() =>
        {
            ResetDecks();
            _queue = copy;
            _index = startIndex;
            _played.Clear(); _recent.Clear(); InvalidateNext();
            _pendingStart = true;
            _finished = false;
            Preload(CurrentTrack);
        });
    }

    /// <summary>Replaces the upcoming tracks without interrupting the current one.</summary>
    public void UpdateQueue(IReadOnlyList<Track> queue)
    {
        var copy = queue.ToList();
        _commands.Enqueue(() =>
        {
            var cur = CurrentTrack;
            _queue = copy;
            _index = cur == null ? 0 : Math.Max(0, copy.IndexOf(cur));
            InvalidateNext();
            if (!_bStarted) { _plan = null; _b = null; }
        });
    }

    /// <summary>Start the transition to the next track at the next bar (beat-matched, short).</summary>
    public void MixNow() => _commands.Enqueue(() =>
    {
        if (_a == null) { Emit("Mix now: nothing is playing yet."); return; }
        if (_bStarted) { Emit("Mix now: already mixing into the next song."); return; }
        var next = NextTrack;
        if (next == null) { Emit("Mix now: this is the last song in the set."); return; }
        if (next.Analysis == null || !TryGetClip(next, out _))
        {
            // try again as soon as it has loaded
            Emit($"Mix now: \"{next.Display}\" is still loading, mixing as soon as it's ready...");
            _mixNowPending = true;
            Preload(next);
            return;
        }
        MixNowInto(next);
    });

    private bool _mixNowPending;

    private void MixNowInto(Track next)
    {
        _mixNowPending = false;
        PlanTransition(next, _a!.PositionSeconds + 0.05, Math.Min(4, Math.Max(1, Settings.BlendBars)));
        if (_plan != null) Emit($"Mix now: \"{next.Display}\" comes in at {Fmt(_plan.XfadeStartA)}.");
    }

    /// <summary>Hard cut to the next track.</summary>
    public void Skip() => _commands.Enqueue(() =>
    {
        var next = NextIndex();
        ResetDecks();
        if (next < 0) { _finished = true; return; }
        _index = next;
        InvalidateNext();
        _pendingStart = true;
        Preload(CurrentTrack);
    });

    /// <summary>Call after changing <see cref="MixSettings.SmartShuffle"/> or <see cref="MixSettings.LoopSet"/> so the next pick is redone.</summary>
    public void ReconsiderNext() => _commands.Enqueue(() =>
    {
        InvalidateNext();
        if (!_bStarted) { _plan = null; _b = null; }
        Preload(NextTrack);
    });

    public void Stop() => _commands.Enqueue(() => { ResetDecks(); _finished = true; });

    private void ResetDecks()
    {
        _a = _b = _layer = null;
        _fading.Clear();
        _plan = null; _bStarted = false; _postRamp = false; _layerPlan = null; _mixNowPending = false;
        _pendingStart = false;
    }

    // ------------------------------------------------------------------ queue helpers

    private Track? CurrentTrack => _index >= 0 && _index < _queue.Count ? _queue[_index] : null;

    private int _nextCache = -2, _nextCacheFor = -1, _nextCacheSig;
    private readonly HashSet<string> _played = new();
    private readonly List<string> _recent = new();

    private int NextIndex()
    {
        int sig = HashCode.Combine(Settings.SmartShuffle, Settings.LoopSet, _queue.Count, _failed.Count);
        if (_nextCache != -2 && _nextCacheFor == _index && _nextCacheSig == sig) return _nextCache;
        _nextCache = Settings.SmartShuffle ? ChooseSmartNext() : SequentialNext();
        _nextCacheFor = _index; _nextCacheSig = sig;
        if (_nextCache >= 0 && Settings.SmartShuffle && CurrentTrack != null)
            Emit($"Smart shuffle picked \"{_queue[_nextCache].Display}\" as the smoothest next track.");
        return _nextCache;
    }

    private void InvalidateNext() => _nextCache = -2;

    private int SequentialNext()
    {
        for (int i = _index + 1; i < _queue.Count; i++)
            if (!_failed.Contains(_queue[i].Path)) return i;
        if (Settings.LoopSet)
            for (int i = 0; i < _queue.Count && i <= _index; i++)
                if (!_failed.Contains(_queue[i].Path)) return i;
        return -1;
    }

    /// <summary>
    /// Smart shuffle: of the tracks not played yet in this round, pick the one that makes the smoothest
    /// transition from the current track (Camelot key distance, tempo step, energy flow), with a little
    /// randomness so the same pool doesn't always play in the same order.
    /// </summary>
    private int ChooseSmartNext()
    {
        var cur = CurrentTrack;
        var candidates = Enumerable.Range(0, _queue.Count)
            .Where(i => i != _index && !_failed.Contains(_queue[i].Path)).ToList();
        var unplayed = candidates.Where(i => !_played.Contains(_queue[i].Path)).ToList();
        if (unplayed.Count == 0)
        {
            if (!Settings.LoopSet) return -1;
            // new round: everything except the last few songs is fair game again
            int keep = Math.Min(_recent.Count, Math.Max(0, Math.Min(4, candidates.Count - 1)));
            var recent = new HashSet<string>(_recent.Skip(_recent.Count - keep));
            unplayed = candidates.Where(i => !recent.Contains(_queue[i].Path)).ToList();
            if (unplayed.Count == 0) unplayed = candidates;
            if (unplayed.Count == 0) return Settings.LoopSet && cur != null ? _index : -1;
        }
        if (cur?.Analysis == null) return unplayed[_rng.Next(unplayed.Count)];
        return unplayed
            .Select(i => (i, cost: (_queue[i].Analysis is { } b ? SetPlanner.Cost(cur.Analysis, b) : 6) + _rng.NextDouble() * 0.6))
            .OrderBy(x => x.cost).First().i;
    }

    private void MarkPlayed(Track t)
    {
        if (Settings.SmartShuffle && _played.Count >= _queue.Count(q => !_failed.Contains(q.Path))) _played.Clear();
        if (!Settings.SmartShuffle && _index == 0) _played.Clear();
        _played.Add(t.Path);
        _recent.Add(t.Path);
        if (_recent.Count > 50) _recent.RemoveAt(0);
        InvalidateNext();
    }

    private Track? NextTrack => NextIndex() is var i && i >= 0 ? _queue[i] : null;

    // ------------------------------------------------------------------ loading

    private void Preload(Track? t)
    {
        if (t == null) return;
        lock (_clipLock)
        {
            if (_clips.ContainsKey(t.Path)) return;
            _clips[t.Path] = Task.Run(() =>
            {
                var clip = Decoder(t.Path, CancellationToken.None);
                if (ComputeWaveforms) _waveforms.TryAdd(t.Path, WaveformData.Compute(clip));
                if (t.Analysis == null)
                {
                    t.Analysis = _analyzer.Analyze(clip);
                    TrackAnalyzed?.Invoke(t);
                }
                return clip;
            });
        }
    }

    private bool TryGetClip(Track t, out AudioClip clip)
    {
        clip = null!;
        Task<AudioClip>? task;
        lock (_clipLock) _clips.TryGetValue(t.Path, out task);
        if (task == null)
        {
            Preload(t);
            if (!OfflineMode) return false;
            lock (_clipLock) task = _clips[t.Path];
        }
        if (OfflineMode) ((IAsyncResult)task).AsyncWaitHandle.WaitOne();
        if (!task.IsCompleted) return false;
        if (task.IsFaulted)
        {
            if (_failed.Add(t.Path))
                Emit($"Could not load \"{t.Display}\": {task.Exception?.GetBaseException().Message}");
            return false;
        }
        clip = task.Result;
        return true;
    }

    private void Evict()
    {
        var keep = new HashSet<string>();
        foreach (var d in new[] { _a, _b, _layer }) if (d != null) keep.Add(d.Track.Path);
        foreach (var d in _fading) keep.Add(d.Track.Path);
        if (CurrentTrack != null) keep.Add(CurrentTrack.Path);
        if (NextTrack != null) keep.Add(NextTrack.Path);
        if (_layerPlan != null) keep.Add(_layerPlan.Source.Path);
        lock (_clipLock)
            foreach (var k in _clips.Keys.Where(k => !keep.Contains(k)).ToList())
                if (_clips[k].IsCompleted) _clips.Remove(k);
        foreach (var k in _waveforms.Keys.Where(k => !keep.Contains(k)).ToList()) _waveforms.TryRemove(k, out _);
    }

    private void Emit(string msg) => Log?.Invoke(msg);

    // ------------------------------------------------------------------ audio

    public int Read(float[] buffer, int offset, int count)
    {
        while (_commands.TryDequeue(out var cmd)) cmd();

        int frames = count / 2;
        int done = 0;
        while (done < frames)
        {
            int n = Math.Min(Block, frames - done);
            ProcessBlock(n);
            for (int i = 0; i < n; i++)
            {
                float l = _mixL[i] * MasterGain, r = _mixR[i] * MasterGain;
                _limiter.Process(ref l, ref r);
                buffer[offset + 2 * (done + i)] = l;
                buffer[offset + 2 * (done + i) + 1] = r;
            }
            done += n;
        }
        UpdateStatus();
        return count;
    }

    private void ProcessBlock(int n)
    {
        Array.Clear(_mixL, 0, n);
        Array.Clear(_mixR, 0, n);

        foreach (var f in _fading.ToList())
        {
            f.Volume = 0;
            f.MixInto(_mixL, _mixR, _tmpL, _tmpR, null, 0, n);
            if (f.Ended || f.CurrentGain < 1e-4f) _fading.Remove(f);
        }

        if (_a == null)
        {
            if (_pendingStart) TryStartCurrent();
            if (_a == null) { ApplyMusicLevel(n); PlayAlong.Render(_mixL, _mixR, n, null, null, 0, 0, 0); return; }
        }

        var A = _a;
        var aA = A.Analysis;
        double posA = A.PositionSeconds;

        if (_mixNowPending && !_bStarted && NextTrack is { Analysis: not null } pending && TryGetClip(pending, out _)) MixNowInto(pending);
        if (_plan == null && !_bStarted) TryPlanNext(posA);
        if (Settings.RemixLayers && _layerPlan == null && _layer == null) ChooseLayer();

        // ---- tempo automation (master clock)
        double tempoA;
        if (_plan != null && posA >= _plan.RampStartA)
            tempoA = _plan.MasterBpmAt(posA) / aA.Bpm;
        else if (_postRamp)
        {
            double t = Math.Clamp((posA - _postRampStart) / Math.Max(1e-6, _postRampEnd - _postRampStart), 0, 1);
            t = t * t * (3 - 2 * t);
            tempoA = _postRampFrom + (1 - _postRampFrom) * t;
            if (t >= 1) _postRamp = false;
        }
        else tempoA = 1;
        double master = aA.Bpm * tempoA;
        // Phase lock: while both play, the outgoing song is nudged (at most 2%) to stay on the incoming
        // song's beat. The incoming song itself is never stretched.
        A.Tempo = _bStarted && _plan is { BeatSync: true } ? tempoA * (1 + _nudgeA) : tempoA;

        // ---- faders / EQ
        if (_plan != null && _bStarted && _b != null) ApplyBlend(A, _b, _plan, _plan.Progress(posA));
        else { A.Volume = 1; A.EqLow = A.EqMid = A.EqHigh = 1; }

        A.MixInto(_mixL, _mixR, _tmpL, _tmpR, _posA, 0, n);
        double posAEnd = A.PositionSeconds;

        // ---- incoming track
        double bStartPos = double.NaN, bEndPos = double.NaN;
        if (_plan != null && _b != null)
        {
            if (!_bStarted)
            {
                int i = Crossing(_posA, n, _plan.XfadeStartA);
                // past the end of A's audio we keep counting its beats (e.g. through a ring-out), so only
                // force the start if the planned downbeat is unreachable
                if (i < 0 && A.Ended && posAEnd > _plan.XfadeStartA + 0.05) i = 0;
                if (i >= 0) StartIncoming(_b, _plan, i, n, master);
            }
            else
            {
                _b.Tempo = IncomingTempo(_plan, master);
                if (_plan.BeatSync)
                {
                    double err = Wrap(_b.Analysis.BeatAt(_b.PositionSeconds) * _plan.BeatMultiplier - aA.BeatAt(posA) - _bAnchor);
                    _nudgeA = Math.Clamp(err * 30 / master, -0.02, 0.02);
                    _phaseErrorMs = err * 60000 / master;
                }
                bStartPos = _b.PositionSeconds;
                _b.MixInto(_mixL, _mixR, _tmpL, _tmpR, null, 0, n);
                bEndPos = _b.PositionSeconds;
            }
        }

        // ---- remix layer
        RunLayer(A, posA, posAEnd, master, n);

        // ---- SF2 play-along follows whichever track leads the mix
        ApplyMusicLevel(n);
        if (_bStarted && _b != null && _plan != null && !double.IsNaN(bStartPos)
            && (_plan.Progress(posAEnd) >= 0.5 || _plan.Style == TransitionStyle.CatchTheOne))
            PlayAlong.Render(_mixL, _mixR, n, _b.Analysis, _b.Track.Path, _b.Analysis.BeatAt(bStartPos), _b.Analysis.BeatAt(bEndPos), master);
        else
            PlayAlong.Render(_mixL, _mixR, n, aA, A.Track.Path, aA.BeatAt(posA), aA.BeatAt(posAEnd), master);

        // ---- end of transition / end of track
        if (_plan != null && _bStarted && (posAEnd >= _plan.XfadeEndA || A.Ended)) CompleteTransition();
        else if (A.Ended && !_bStarted && (_plan == null || _b == null || posAEnd > _plan.XfadeStartA + 1))
        {
            var nextIdx = NextIndex();
            if (nextIdx < 0)
            {
                Emit("End of the set.");
                ResetDecks();
                _finished = true;
            }
            else
            {
                Emit($"\"{A.Track.Display}\" ended before the next track was ready; starting it now.");
                ResetDecks();
                _index = nextIdx;
                _pendingStart = true;
            }
        }
    }

    private static double Wrap(double x) => x - Math.Round(x);

    private static int Crossing(double[] pos, int n, double seconds)
    {
        double s = seconds * Sr;
        for (int i = 0; i < n; i++) if (pos[i] >= s) return i;
        return -1;
    }

    private void TryStartCurrent()
    {
        var t = CurrentTrack;
        if (t == null) { _pendingStart = false; _finished = true; return; }
        if (_failed.Contains(t.Path))
        {
            int ni = NextIndex();
            if (ni < 0) { _pendingStart = false; _finished = true; return; }
            _index = ni; Preload(CurrentTrack); return;
        }
        if (!TryGetClip(t, out var clip) || t.Analysis == null) return;
        _a = new Deck(t, clip);
        MarkPlayed(t);
        _layersThisTrack = 0;
        _a.Seek(0);
        _a.SetGainImmediate(1);
        _pendingStart = false;
        Emit($"Now playing \"{t.Display}\" - {t.Analysis.Bpm:0.##} BPM, {t.Analysis.KeyName} ({t.Analysis.Camelot}), energy {t.Analysis.Energy}");
        Preload(NextTrack);
        Evict();
    }

    private void TryPlanNext(double posA)
    {
        var next = NextTrack;
        if (next == null) return;
        if (!TryGetClip(next, out _) || next.Analysis == null) return;
        PlanTransition(next, posA + 0.05, null);
    }

    private void PlanTransition(Track next, double earliest, int? forceBars)
    {
        if (_a == null || !TryGetClip(next, out var clip)) return;
        var plan = TransitionPlanner.Plan(_a.Analysis, next.Analysis!, Settings, earliest, forceBars);
        if (forceBars.HasValue) plan.RampStartA = Math.Max(earliest, plan.RampStartA);
        if (_postRamp) _postRampEnd = Math.Min(_postRampEnd, plan.RampStartA);
        _plan = plan;
        _b = new Deck(next, clip);
        _bStarted = false;
        Emit($"Next: \"{next.Display}\". {plan.Description}");
    }

    private void StartIncoming(Deck b, TransitionPlan plan, int at, int n, double master)
    {
        b.Seek(plan.StartB);
        if (plan.Style == TransitionStyle.CatchTheOne)
        {
            b.SetGainImmediate(1); // straight in on the one
        }
        else
        {
            b.SetGainImmediate(0);
            b.EqLow = 0;
            b.Volume = 0;
        }
        b.Tempo = IncomingTempo(plan, master);
        _nudgeA = 0;
        _bStarted = true;
        _bAnchor = b.Analysis.BeatAt(plan.StartB) * plan.BeatMultiplier - _a!.Analysis.BeatAt(plan.XfadeStartA);
        if (_layer != null) { _fading.Add(_layer); _layer = null; }
        Emit($"Dropping in \"{b.Track.Display}\" on the downbeat at {Fmt(plan.XfadeStartA)}.");
        b.MixInto(_mixL, _mixR, _tmpL, _tmpR, null, at, n - at);
    }

    /// <summary>
    /// The incoming song plays at its own tempo: the outgoing song has already ramped to it. Only if a
    /// "Mix now" leaves too little time to finish the ramp does it follow the master clock for a moment.
    /// </summary>
    private static double IncomingTempo(TransitionPlan plan, double master)
    {
        if (!plan.BeatSync) return 1;
        double t = master / plan.BpmB;
        return Math.Abs(t - 1) < 1e-4 ? 1 : t;
    }

    private static void ApplyBlend(Deck a, Deck b, TransitionPlan plan, double p)
    {
        const double HalfPi = Math.PI / 2;
        switch (plan.Style)
        {
            case TransitionStyle.QuickFade:
                a.Volume = (float)Math.Cos(HalfPi * p);
                b.Volume = (float)Math.Sin(HalfPi * p);
                a.EqLow = (float)(1 - p); b.EqLow = (float)p;
                a.EqMid = a.EqHigh = b.EqMid = b.EqHigh = 1;
                break;
            case TransitionStyle.CatchTheOne:
                // B is in at full level; A's held chord rings on (keys fit) or is cut (keys clash)
                b.Volume = 1; b.EqLow = b.EqMid = b.EqHigh = 1;
                a.Volume = (float)Math.Cos(HalfPi * p);
                a.EqLow = 0;
                a.EqMid = plan.KeyDistance <= 1 ? 1 : (float)(1 - p);
                a.EqHigh = 1;
                break;
            case TransitionStyle.HarmonicMashup:
                // Long overlap: both tracks fully audible in the middle, bass swapped half way.
                // both audible in the middle, each a little lower so the sum doesn't get louder
                b.Volume = (float)(Math.Sin(HalfPi * Math.Min(1, p / 0.35)) * (p < 0.65 ? 0.85 : 0.85 + 0.15 * (p - 0.65) / 0.35));
                a.Volume = (float)(Math.Cos(HalfPi * Math.Max(0, (p - 0.65) / 0.35)) * (p > 0.35 ? 0.85 : 1 - 0.15 * p / 0.35));
                b.EqLow = p < 0.5 ? 0 : 1; a.EqLow = p < 0.5 ? 1 : 0;
                b.EqHigh = (float)Math.Min(1, 0.6 + p); a.EqHigh = 1;
                a.EqMid = b.EqMid = 1;
                break;
            case TransitionStyle.ShortBlend:
                // Keys clash: keep only one track's melody audible at a time.
                b.Volume = (float)Math.Sin(HalfPi * Math.Min(1, 2 * p));
                a.Volume = (float)Math.Cos(HalfPi * Math.Max(0, 2 * p - 1));
                b.EqLow = p < 0.5 ? 0 : 1; a.EqLow = p < 0.5 ? 1 : 0;
                b.EqMid = p < 0.5 ? 0.15f : 1; a.EqMid = p < 0.5 ? 1 : 0.15f;
                a.EqHigh = b.EqHigh = 1;
                break;
            default:
                b.Volume = (float)Math.Sin(HalfPi * Math.Min(1, 2 * p));
                a.Volume = (float)Math.Cos(HalfPi * Math.Max(0, 2 * p - 1));
                b.EqLow = p < 0.5 ? 0 : 1; a.EqLow = p < 0.5 ? 1 : 0;
                a.EqMid = b.EqMid = a.EqHigh = b.EqHigh = 1;
                break;
        }
    }

    private void CompleteTransition()
    {
        var b = _b!; var plan = _plan!;
        var old = _a!;
        old.Volume = 0;
        _fading.Add(old);
        b.Volume = 1; b.EqLow = b.EqMid = b.EqHigh = 1;

        double tempoB = b.Tempo;
        if (Math.Abs(tempoB - 1) > 0.001)
        {
            _postRamp = true;
            _postRampFrom = tempoB;
            _postRampStart = b.PositionSeconds;
            _postRampEnd = _postRampStart + Settings.RampSeconds;
            Emit($"Easing \"{b.Track.Display}\" back to its own {b.Analysis.Bpm:0.#} BPM over {Settings.RampSeconds:0}s.");
        }
        else _postRamp = false;

        _a = b; _b = null; _plan = null; _bStarted = false;
        _index = _queue.IndexOf(b.Track);
        MarkPlayed(b.Track);
        if (_layer != null) { _fading.Add(_layer); _layer = null; }
        _layerPlan = null;
        _layersThisTrack = 0;
        Emit($"Now playing \"{b.Track.Display}\" - {b.Analysis.Bpm:0.##} BPM, {b.Analysis.KeyName} ({b.Analysis.Camelot})");
        Preload(NextTrack);
        Evict();
    }

    // ------------------------------------------------------------------ remix layers

    private void ChooseLayer()
    {
        if (_a == null) return;
        var exclude = new HashSet<string>(_recentLayers) { _a.Track.Path };
        if (NextTrack != null) exclude.Add(NextTrack.Path);
        _layerPlan = RemixPlanner.Choose(_a.Track, _queue, Settings, _rng, exclude)
                     ?? RemixPlanner.Choose(_a.Track, _queue, Settings, _rng, new HashSet<string> { _a.Track.Path });
        if (_layerPlan == null)
        {
            // nothing compatible: remember so we don't search every block
            _layerPlan = new RemixLayerPlan { Source = _a.Track, LoopBar = -1 };
            return;
        }
        Preload(_layerPlan.Source);
    }

    private void RunLayer(Deck A, double posA, double posAEnd, double master, int n)
    {
        var aA = A.Analysis;
        if (_layer != null)
        {
            var lp = _layerPlan!;
            var la = _layer.Analysis;
            double beatsIn = aA.BeatAt(posA) - _layerStartBeatA;
            double totalBeats = lp.TotalBars * 4 * lp.BeatMultiplier;
            double env = Math.Min(1, Math.Min(beatsIn / 8, (totalBeats - beatsIn) / 8));
            _layer.Volume = (float)(0.7 * Math.Max(0, env));
            double err = Wrap(la.BeatAt(_layer.PositionSeconds) * lp.BeatMultiplier - aA.BeatAt(posA) - _layerAnchor);
            double nudge = Math.Clamp(-err * 30 / master, -0.02, 0.02);
            _layer.Tempo = master / (la.Bpm * lp.BeatMultiplier) * (1 + nudge);
            _layer.MixInto(_mixL, _mixR, _tmpL, _tmpR, null, 0, n);
            if (beatsIn >= totalBeats)
            {
                Emit($"Remix layer from \"{_layer.Track.Display}\" finished.");
                _fading.Add(_layer); _layer = null; _layerPlan = null;
            }
            return;
        }

        var plan = _layerPlan;
        if (!Settings.RemixLayers || plan == null || plan.LoopBar < 0 || _bStarted) return;
        if (!TryGetClip(plan.Source, out var clip) || plan.Source.Analysis == null) return;

        // Trigger on phrase boundaries (every 8 bars) of the playing track.
        double bar0 = (aA.BeatAt(posA) - aA.DownbeatOffset) / 4, bar1 = (aA.BeatAt(posAEnd) - aA.DownbeatOffset) / 4;
        int barAt = (int)Math.Floor(bar1);
        if (Math.Floor(bar0) == barAt) return;
        if (_layersThisTrack >= 2 || barAt < aA.MixInBar + 8) return;
        if (aA.Sections.Count > 0)
        {
            // Layer over the start of a verse, bridge or breakdown: leaves the track's own chorus/hook alone.
            var sec = aA.SectionAt(barAt);
            if (sec == null || sec.StartMeasure != barAt ||
                sec.Label is not (SectionLabels.Verse or SectionLabels.Bridge or SectionLabels.Breakdown)) return;
        }
        else if (barAt % 16 != 0) return;
        int layerBarsOnA = (int)Math.Ceiling(plan.TotalBars * plan.BeatMultiplier);
        int limitBar = _plan != null
            ? (int)Math.Floor((aA.BeatAt(_plan.RampStartA) - aA.DownbeatOffset) / 4) - 2
            : aA.MixOutBar - 16;
        if (barAt + layerBarsOnA > limitBar) return;
        if (_rng.NextDouble() > Settings.RemixChance) return;

        int i = Crossing(_posA, n, aA.BarTime(barAt));
        if (i < 0) return;

        var la2 = plan.Source.Analysis;
        var deck = new Deck(plan.Source, clip);
        double loopStart = la2.BarTime(plan.LoopBar), loopEnd = la2.BarTime(plan.LoopBar + plan.LoopBars);
        deck.Seek(loopStart);
        deck.Stretcher.SetLoop((long)(loopStart * Sr), (long)(loopEnd * Sr));
        deck.SetGainImmediate(0);
        deck.EqLow = 0; deck.EqMid = 1; deck.EqHigh = 0.9f;
        deck.Tempo = master / (la2.Bpm * plan.BeatMultiplier);
        _layer = deck;
        _layerStartBeatA = aA.BeatAt(aA.BarTime(barAt));
        _layerAnchor = la2.BeatAt(loopStart) * plan.BeatMultiplier - _layerStartBeatA;
        _recentLayers.Add(plan.Source.Path);
        _layersThisTrack++;
        if (_recentLayers.Count > Math.Max(1, _queue.Count / 2)) _recentLayers.Clear();
        Emit(plan.Description);
        deck.MixInto(_mixL, _mixR, _tmpL, _tmpR, null, i, n - i);
    }

    // ------------------------------------------------------------------ status

    private void UpdateStatus()
    {
        var a = _a;
        var s = new MixStatus
        {
            Current = a?.Track,
            Next = _b?.Track ?? NextTrack,
            Position = a?.PositionSeconds ?? 0,
            Duration = a?.Clip.Duration ?? 0,
            CurrentBpm = a != null ? a.Analysis.Bpm * a.Tempo : 0,
            TempoPercent = a != null ? (a.Tempo - 1) * 100 : 0,
            NextPosition = _bStarted && _b != null ? _b.PositionSeconds : 0,
            NextTempoPercent = _b != null ? (_b.Tempo - 1) * 100 : 0,
            InTransition = _bStarted,
            TransitionProgress = _plan != null && a != null ? _plan.Progress(a.PositionSeconds) : 0,
            Plan = _plan,
            LayerDescription = _layer != null ? _layerPlan?.Description : null,
            QueueIndex = _index,
            Finished = _finished && a == null,
            BeatPhase = a != null ? a.Analysis.BeatAt(a.PositionSeconds) : 0,
            PhaseErrorMs = _bStarted ? _phaseErrorMs : 0,
            DeckA = DeckStatus.Of(a),
            DeckB = _bStarted ? DeckStatus.Of(_b) : null,
            Layer = DeckStatus.Of(_layer),
        };
        Volatile.Write(ref _status, s);
    }

    public bool IsFinished => _finished && _a == null && !_pendingStart && _commands.IsEmpty;

    private static string Fmt(double s) => TimeSpan.FromSeconds(s).ToString(@"m\:ss\.f");
}

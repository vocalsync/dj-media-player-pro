using System.IO;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DjMixPro.Core.Audio;
using DjMixPro.Core.Library;
using DjMixPro.Core.Mixing;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DjMixPro.App;

public sealed class TrackRow : INotifyPropertyChanged
{
    public TrackRow(Track t) => Track = t;
    public Track Track { get; }
    private int _number;
    private string _state = "";
    private bool _isPlaying;

    public int Number { get => _number; set { _number = value; Changed(); } }
    public string Title => Track.Title;
    public string Artist => Track.Artist;
    public string Bpm => Track.Analysis is { } a ? a.Bpm.ToString("0.0") : "";
    public string Key => Track.Analysis?.KeyName ?? "";
    public string Camelot => Track.Analysis?.Camelot ?? "";
    public string Energy => Track.Analysis?.Energy.ToString() ?? "";
    public string Length => Track.Analysis is { } a ? TimeSpan.FromSeconds(a.Duration).ToString(@"m\:ss") : "";
    public string State { get => _state; set { _state = value; Changed(); } }
    public bool IsPlaying { get => _isPlaying; set { if (_isPlaying != value) { _isPlaying = value; Changed(); } } }

    public void Refresh()
    {
        foreach (var p in new[] { nameof(Bpm), nameof(Key), nameof(Camelot), nameof(Energy), nameof(Length) }) Changed(p);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TrackRow> _rows = new();
    private readonly ObservableCollection<string> _log = new();
    private readonly ConcurrentQueue<string> _pendingLog = new();
    private readonly MusicLibrary _library = new();
    private readonly MixSettings _settings = new();
    private readonly MixEngine _engine;
    private readonly DispatcherTimer _timer;
    private IWavePlayer? _output;
    private CancellationTokenSource? _analysisCts;
    private bool _loaded;

    public MainWindow()
    {
        InitializeComponent();
        TrackGrid.ItemsSource = _rows;
        LogList.ItemsSource = _log;

        _engine = new MixEngine(_settings) { ComputeWaveforms = true };
        WaveB.Accent = Color.FromRgb(0xFF, 0x9F, 0x1C);
        WaveL.Accent = Color.FromRgb(0xC7, 0x7D, 0xFF);
        _engine.Log += msg => _pendingLog.Enqueue($"{DateTime.Now:HH:mm:ss}  {msg}");
        _engine.TrackAnalyzed += t => _library.Save(t.Path, t.Analysis!);

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += (_, _) => UpdateUi();
        _timer.Start();
        _loaded = true;
        ApplySettings();
        Closed += (_, _) => { _output?.Stop(); _output?.Dispose(); _analysisCts?.Cancel(); };
    }

    // ------------------------------------------------------------------ library

    private async void OnAddFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose a folder with WAV, MP3 or FLAC files", Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        await AddPaths(dlg.FolderNames);
    }

    private async void OnAddFiles(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = "Music (*.wav;*.mp3;*.flac)|*.wav;*.mp3;*.flac" };
        if (dlg.ShowDialog(this) != true) return;
        await AddPaths(dlg.FileNames);
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) await AddPaths(paths);
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _analysisCts?.Cancel();
        _engine.Stop();
        _rows.Clear();
    }

    private async Task AddPaths(IEnumerable<string> paths)
    {
        var files = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p)) files.AddRange(MusicLibrary.FindFiles(p));
            else if (File.Exists(p) && AudioDecoder.IsSupported(p)) files.Add(p);
        }
        var known = new HashSet<string>(_rows.Select(r => r.Track.Path), StringComparer.OrdinalIgnoreCase);
        files = files.Where(f => known.Add(f)).ToList();
        if (files.Count == 0) { StatusText.Text = "No new WAV / MP3 / FLAC files found."; return; }

        StatusText.Text = $"Reading {files.Count} files…";
        var tracks = await Task.Run(() => files.Select(_library.Load).ToList());
        foreach (var t in tracks)
            _rows.Add(new TrackRow(t) { State = t.Analysis != null ? "Ready" : "Queued" });
        Renumber();
        await AnalyzeMissing();
    }

    private async Task AnalyzeMissing()
    {
        var todo = _rows.Where(r => r.Track.Analysis == null).ToList();
        if (todo.Count == 0) { StatusText.Text = $"{_rows.Count} tracks ready."; return; }
        _analysisCts?.Cancel();
        _analysisCts = new CancellationTokenSource();
        var byTrack = todo.ToDictionary(r => r.Track);
        foreach (var r in todo) r.State = "Analysing…";
        var progress = new Progress<(int done, int total, Track track, Exception? error)>(p =>
        {
            if (byTrack.TryGetValue(p.track, out var row))
            {
                row.State = p.error == null ? "Ready" : "Error";
                row.Refresh();
                if (p.error != null) _log.Insert(0, $"Could not analyse {p.track.Display}: {p.error.Message}");
            }
            StatusText.Text = $"Analysing tempo, beats and key… {p.done}/{p.total}";
        });
        try
        {
            await _library.AnalyzeAsync(todo.Select(r => r.Track).ToList(), progress, _analysisCts.Token);
            StatusText.Text = $"{_rows.Count} tracks ready.";
        }
        catch (OperationCanceledException) { StatusText.Text = "Analysis cancelled."; }
    }

    private void OnOrder(object sender, RoutedEventArgs e)
    {
        var first = TrackGrid.SelectedItem is TrackRow r ? r.Track : null;
        var ordered = SetPlanner.Order(_rows.Select(x => x.Track).ToList(), first);
        var map = _rows.ToDictionary(x => x.Track);
        _rows.Clear();
        foreach (var t in ordered) _rows.Add(map[t]);
        Renumber();
        _engine.UpdateQueue(_rows.Select(x => x.Track).ToList());
        StatusText.Text = "Ordered by Camelot key, tempo and energy.";
    }

    private void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete) return;
        foreach (var r in TrackGrid.SelectedItems.Cast<TrackRow>().ToList()) _rows.Remove(r);
        Renumber();
        _engine.UpdateQueue(_rows.Select(x => x.Track).ToList());
    }

    private void Renumber()
    {
        for (int i = 0; i < _rows.Count; i++) _rows[i].Number = i + 1;
    }

    // ------------------------------------------------------------------ transport

    private void OnPlay(object sender, RoutedEventArgs e) => StartAt(TrackGrid.SelectedItem is TrackRow r ? _rows.IndexOf(r) : 0);

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TrackGrid.SelectedItem is TrackRow r) StartAt(_rows.IndexOf(r));
    }

    private void StartAt(int index)
    {
        if (_rows.Count == 0) { StatusText.Text = "Add some music first."; return; }
        EnsureOutput();
        _engine.Play(_rows.Select(r => r.Track).ToList(), Math.Max(0, index));
        _output!.Play();
    }

    private void OnMixNow(object sender, RoutedEventArgs e) => _engine.MixNow();
    private void OnSkip(object sender, RoutedEventArgs e) => _engine.Skip();
    private void OnStop(object sender, RoutedEventArgs e) => _engine.Stop();

    private void EnsureOutput()
    {
        if (_output != null) return;
        try
        {
            var wasapi = new WasapiOut(AudioClientShareMode.Shared, true, 120);
            wasapi.Init(_engine);
            _output = wasapi;
        }
        catch
        {
            var wo = new WaveOutEvent { DesiredLatency = 150, NumberOfBuffers = 3 };
            wo.Init(_engine);
            _output = wo;
        }
    }

    // ------------------------------------------------------------------ settings

    private void OnSettingsChanged(object sender, RoutedEventArgs e) => ApplySettings();

    private void ApplySettings()
    {
        if (!_loaded) return;
        _settings.RampSeconds = RampSlider.Value;
        _settings.MaxTempoChange = TempoSlider.Value / 100;
        _settings.RemixLayers = RemixCheck.IsChecked == true;
        _settings.BlendBars = BlendCombo.SelectedIndex switch { 0 => 4, 2 => 16, 3 => 32, _ => 8 };
        _settings.HarmonicBlendBars = Math.Max(_settings.BlendBars, _settings.BlendBars * 2);
        _settings.ClashBlendBars = Math.Min(4, _settings.BlendBars);
        RampText.Text = $"{RampSlider.Value:0} s";
        TempoText.Text = $"±{TempoSlider.Value:0}%";
    }

    // ------------------------------------------------------------------ advanced view

    private void OnAdvancedToggled(object sender, RoutedEventArgs e)
    {
        bool adv = AdvancedToggle.IsChecked == true;
        AdvancedPanel.Visibility = adv ? Visibility.Visible : Visibility.Collapsed;
        SimpleDecks.Visibility = adv ? Visibility.Collapsed : Visibility.Visible;
        if (adv) CompositionTarget.Rendering += OnRenderFrame;
        else CompositionTarget.Rendering -= OnRenderFrame;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        var s = _engine.Status;
        Show(WaveA, s.DeckA);
        Show(WaveL, s.Layer);
        if (s.DeckB != null) Show(WaveB, s.DeckB);
        else if (s.Next?.Analysis != null)
        {
            // cue the next track at its mix-in point
            WaveB.Analysis = s.Next.Analysis;
            WaveB.Waveform = _engine.GetWaveform(s.Next);
            WaveB.Position = s.Plan?.StartB ?? s.Next.Analysis.BarTime(s.Next.Analysis.MixInBar);
            WaveB.Level = 0.3;
            WaveB.InvalidateVisual();
        }
        else Show(WaveB, null);

        AdvATitle.Text = s.DeckA?.Track.Display ?? "—";
        AdvAInfo.Text = s.DeckA is { } da ? Info(da) : "";
        AdvBTitle.Text = (s.DeckB?.Track ?? s.Next)?.Display ?? "—";
        AdvBInfo.Text = s.DeckB is { } db ? Info(db) : s.Next?.Analysis is { } na ? $"{na.Bpm:0.0} BPM  {na.Camelot}  cued" : "";
        AdvLTitle.Text = s.LayerDescription ?? "(no remix layer playing)";

        MasterBpm.Text = s.DeckA != null ? $"{s.CurrentBpm:0.00}" : "—";
        PhaseText.Text = s.InTransition ? $"master BPM · beat sync {s.PhaseErrorMs:+0.0;-0.0} ms" : "master BPM";
        Strip(s.DeckA, FaderA, EqAHi, EqAMid, EqALow);
        Strip(s.DeckB, FaderB, EqBHi, EqBMid, EqBLow);
        Strip(s.Layer, FaderL, EqLHi, EqLMid, EqLLow);

        if (s.DeckA?.Track.Analysis is { } a)
        {
            int bar = (int)Math.Floor((a.BeatAt(s.DeckA.Position) - a.DownbeatOffset) / 4);
            int beat = (int)Math.Floor(a.BeatAt(s.DeckA.Position) - a.DownbeatOffset) - bar * 4;
            ChordText.Text = bar >= 0 && bar < a.Measures.Count && beat is >= 0 and < 4 && a.Measures[bar].BeatChords.Length == 4
                ? $"chord {a.Measures[bar].BeatChords[beat]}" : "";
        }
        else ChordText.Text = "";
    }

    private void Show(WaveformView v, DeckStatus? d)
    {
        v.Analysis = d?.Track.Analysis;
        v.Waveform = d != null ? _engine.GetWaveform(d.Track) : null;
        v.Position = d?.Position ?? 0;
        v.Level = d?.Volume ?? 0;
        v.InvalidateVisual();
    }

    private static string Info(DeckStatus d)
    {
        var a = d.Track.Analysis!;
        int bar = (int)Math.Floor((a.BeatAt(d.Position) - a.DownbeatOffset) / 4);
        var sec = a.SectionAt(bar);
        string tempo = Math.Abs(d.Tempo - 1) < 0.0005 ? "" : $" ({(d.Tempo - 1) * 100:+0.0;-0.0}%)";
        return $"{a.Bpm * d.Tempo:0.0} BPM{tempo}  {a.Camelot}  {(sec != null ? sec.Label + "  " : "")}-{Fmt(a.Duration - d.Position)}";
    }

    private static void Strip(DeckStatus? d, ProgressBar fader, ProgressBar hi, ProgressBar mid, ProgressBar low)
    {
        fader.Value = d?.Volume ?? 0;
        hi.Value = d?.High ?? 0; mid.Value = d?.Mid ?? 0; low.Value = d?.Low ?? 0;
    }

    // ------------------------------------------------------------------ display

    private static readonly Brush DotOff = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47));
    private static readonly Brush DotOn = new SolidColorBrush(Color.FromRgb(0x2E, 0xC4, 0xB6));
    private static readonly Brush DotDown = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x1C));

    private void UpdateUi()
    {
        bool added = false;
        while (_pendingLog.TryDequeue(out var msg)) { _log.Insert(0, msg); added = true; }
        if (added) while (_log.Count > 300) _log.RemoveAt(_log.Count - 1);

        var s = _engine.Status;
        var cur = s.Current;
        foreach (var r in _rows) r.IsPlaying = r.Track == cur;

        if (cur?.Analysis is { } a)
        {
            NowTitle.Text = cur.Display;
            NowBpm.Text = s.CurrentBpm.ToString("0.0");
            NowTempo.Text = Math.Abs(s.TempoPercent) < 0.05 ? "" : $"{s.TempoPercent:+0.0;-0.0}%  (orig {a.Bpm:0.0})";
            NowKey.Text = $"{a.Camelot}  {a.KeyName}";
            NowProgress.Value = s.Duration > 0 ? s.Position / s.Duration : 0;
            NowTime.Text = $"{Fmt(s.Position)} / {Fmt(s.Duration)}";
            int bar = (int)Math.Floor((s.BeatPhase - a.DownbeatOffset) / 4);
            var sec = a.SectionAt(bar);
            var meas = bar >= 0 && bar < a.Measures.Count ? a.Measures[bar] : null;
            NowSection.Text = sec == null ? "" :
                $"{char.ToUpper(sec.Label[0]) + sec.Label[1..]}  ·  bar {bar - sec.StartMeasure + 1} of {sec.Measures}  ·  chord {meas?.Chord ?? "-"}";
            int beat = (int)Math.Floor(s.BeatPhase - a.DownbeatOffset);
            int inBar = ((beat % 4) + 4) % 4;
            double frac = s.BeatPhase - Math.Floor(s.BeatPhase);
            for (int i = 0; i < 4; i++)
                ((Ellipse)BeatDots.Children[i]).Fill = i == inBar && frac < 0.5 ? (i == 0 ? DotDown : DotOn) : DotOff;
        }
        else
        {
            NowTitle.Text = s.Finished ? "—" : "Loading…";
            NowSection.Text = "";
            NowBpm.Text = "0.0"; NowTempo.Text = ""; NowKey.Text = "—"; NowProgress.Value = 0; NowTime.Text = "";
        }
        LayerText.Text = s.LayerDescription ?? "";

        if (s.Next?.Analysis is { } n)
        {
            NextTitle.Text = s.Next.Display;
            NextBpm.Text = $"{n.Bpm:0.0} BPM";
            NextTempo.Text = s.InTransition && Math.Abs(s.NextTempoPercent) >= 0.05 ? $"{s.NextTempoPercent:+0.0;-0.0}%" : "";
            NextKey.Text = $"{n.Camelot}  {n.KeyName}";
        }
        else
        {
            NextTitle.Text = s.Next?.Display ?? "—";
            NextBpm.Text = ""; NextTempo.Text = ""; NextKey.Text = "—";
        }

        if (s.Plan is { } p)
        {
            PlanText.Text = p.Description;
            BlendProgress.Value = s.TransitionProgress;
            BlendText.Text = s.InTransition
                ? $"Blending… {s.TransitionProgress:P0}"
                : s.Position < p.RampStartA
                    ? $"Tempo ramp starts in {Fmt(p.RampStartA - s.Position)}, blend in {Fmt(p.XfadeStartA - s.Position)}"
                    : $"Ramping tempo… blend in {Fmt(Math.Max(0, p.XfadeStartA - s.Position))}";
        }
        else { PlanText.Text = ""; BlendProgress.Value = 0; BlendText.Text = ""; }
    }

    private static string Fmt(double sec) => TimeSpan.FromSeconds(Math.Max(0, sec)).ToString(@"m\:ss");
}

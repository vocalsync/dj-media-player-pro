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
using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;
using DjMixPro.Core.Library;
using DjMixPro.Core.Mixing;
using DjMixPro.Core.PlayAlong;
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
    public string Bpm => Track.Analysis is { } a ? a.Bpm.ToString("0.0") + (a.BpmOverridden ? " *" : "") : "";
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
    private readonly AppSettings _app = AppSettings.Load();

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
        _settings.SmartShuffle = _app.SmartShuffle;
        _settings.LoopSet = _app.LoopSet;
        ShuffleCheck.IsChecked = _app.SmartShuffle;
        LoopCheck.IsChecked = _app.LoopSet;
        _loaded = true;
        ApplySettings();
        InitPlayAlong();
        Closed += (_, _) => { SavePlayAlong(); _output?.Stop(); _output?.Dispose(); _analysisCts?.Cancel(); };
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

    // ------------------------------------------------------------------ tempo override (right-click menu)

    private List<TrackRow> SelectedEditableRows() =>
        TrackGrid.SelectedItems.Cast<TrackRow>().Where(r => r.Track.Analysis != null && !_engine.IsTrackInUse(r.Track)).ToList();

    private void OnTrackMenuOpened(object sender, RoutedEventArgs e)
    {
        bool any = SelectedEditableRows().Count > 0;
        MenuHalfBpm.IsEnabled = MenuDoubleBpm.IsEnabled = any;
        MenuRedetectBpm.IsEnabled = any && SelectedEditableRows().Any(r => r.Track.Analysis!.BpmOverridden);
    }

    private void OnHalfBpm(object sender, RoutedEventArgs e) => _ = SetTempoAsync(bpm => bpm / 2);
    private void OnDoubleBpm(object sender, RoutedEventArgs e) => _ = SetTempoAsync(bpm => bpm * 2);
    private void OnRedetectBpm(object sender, RoutedEventArgs e) => _ = SetTempoAsync(null);

    /// <summary>Re-analyzes the selected tracks at a new tempo (or detects it again) and saves their song maps.</summary>
    private async Task SetTempoAsync(Func<double, double>? change)
    {
        var rows = SelectedEditableRows();
        if (rows.Count == 0)
        {
            StatusText.Text = "Pick one or more analyzed tracks that aren't playing right now.";
            return;
        }
        foreach (var r in rows)
        {
            var old = r.Track.Analysis!;
            r.State = "Analyzing";
            try
            {
                var path = r.Track.Path;
                var a = await Task.Run(() =>
                {
                    if (change != null) return _library.AnalyzeWithBpm(path, change(old.Bpm));
                    var fresh = new TrackAnalyzer().Analyze(AudioDecoder.Decode(path));
                    _library.Save(path, fresh);
                    return fresh;
                });
                r.Track.Analysis = a;
                r.State = "Ready";
                r.Refresh();
                AddLog($"{r.Title}: tempo {old.Bpm:0.0} → {a.Bpm:0.0} BPM{(a.BpmOverridden ? " (set by hand)" : "")}.");
            }
            catch (Exception ex)
            {
                r.State = "Error";
                AddLog($"{r.Title}: couldn't change the tempo ({ex.Message}).");
            }
        }
        _engine.UpdateQueue(_rows.Select(x => x.Track).ToList());
        _engine.ReconsiderNext();
    }

    private void AddLog(string msg) => _pendingLog.Enqueue($"{DateTime.Now:HH:mm:ss}  {msg}");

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

    private void OnMixNow(object sender, RoutedEventArgs e)
    {
        _engine.MixNow();
        StatusText.Text = "Mix now: the next song comes in at the next bar line (see the log for the exact time).";
    }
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

    private void OnSetModeChanged(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _settings.SmartShuffle = ShuffleCheck.IsChecked == true;
        _settings.LoopSet = LoopCheck.IsChecked == true;
        _app.SmartShuffle = _settings.SmartShuffle;
        _app.LoopSet = _settings.LoopSet;
        _app.Save();
        _engine.ReconsiderNext();
    }

    private void ApplySettings()
    {
        if (!_loaded) return;
        _settings.RampSeconds = RampSlider.Value;
        _settings.MaxTempoChange = TempoSlider.Value / 100;
        _settings.RemixLayers = RemixCheck.IsChecked == true;
        _settings.BlendBars = BlendCombo.SelectedIndex switch { 0 => 1, 1 => 2, 2 => 4, 4 => 16, 5 => 32, _ => 8 };
        // short blends are a deliberate choice: keep them short even when the keys fit
        _settings.HarmonicBlendBars = _settings.BlendBars <= 2 ? _settings.BlendBars : _settings.BlendBars * 2;
        _settings.ClashBlendBars = Math.Min(4, _settings.BlendBars);
        RampText.Text = $"{RampSlider.Value:0} s";
        TempoText.Text = $"±{TempoSlider.Value:0}%";
    }

    // ------------------------------------------------------------------ SF2 play-along

    private bool _paInit;

    private void InitPlayAlong()
    {
        var pa = _engine.PlayAlong;
        pa.Level = _app.PlayAlongLevel; pa.Improvise = _app.Improvise; pa.Intensity = _app.Intensity; pa.Humanize = _app.Humanize;
        foreach (var part in pa.Parts)
            if (_app.Parts.TryGetValue(part.Name, out var pref))
            {
                part.Enabled = pref.Enabled; part.Bank = pref.Bank; part.Program = pref.Program; part.Volume = pref.Volume;
            }
        PaLevel.Value = pa.Level; PaImprovise.Value = pa.Improvise; PaIntensity.Value = pa.Intensity; PaHumanize.Value = pa.Humanize;
        PaBalance.Value = _app.Balance;
        _engine.SetBalance(_app.Balance);
        UpdateBalanceText();
        Keyboard.IsActive = pa.IsNoteActive;
        _paInit = true;
        PlayAlongCheck.IsChecked = _app.PlayAlongEnabled;
        BuildPartsPanel();

        var path = _app.SoundFontPath != null && File.Exists(_app.SoundFontPath) ? _app.SoundFontPath : SoundFontLocator.FindGeneralUser();
        if (path != null) _ = LoadSoundFontAsync(path, quiet: true);
    }

    private async void OnChooseSoundFont(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "SoundFont (*.sf2, or a .zip containing one)|*.sf2;*.zip", Title = "Choose a General MIDI soundfont" };
        if (dlg.ShowDialog(this) != true) return;
        await LoadSoundFontAsync(dlg.FileName, quiet: false);
    }

    private async Task LoadSoundFontAsync(string path, bool quiet)
    {
        SoundFontText.Text = "loading…";
        try
        {
            var sf2 = await Task.Run(() =>
            {
                var resolved = SoundFontLocator.Resolve(path);
                _engine.PlayAlong.LoadSoundFont(resolved);
                return resolved;
            });
            _app.SoundFontPath = sf2;
            _app.Save();
            SoundFontText.Text = _engine.PlayAlong.SoundFontName ?? System.IO.Path.GetFileName(sf2);
            SoundFontInfo.Text = $"{_engine.PlayAlong.SoundFontName}  ·  {_engine.PlayAlong.Presets.Count} instruments";
            BuildPartsPanel();
            _log.Insert(0, $"{DateTime.Now:HH:mm:ss}  Soundfont loaded: {System.IO.Path.GetFileName(sf2)}");
        }
        catch (Exception ex)
        {
            SoundFontText.Text = "no soundfont";
            if (!quiet) MessageBox.Show(this, ex.Message, "Could not load soundfont", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private sealed record PresetItem(int Bank, int Program, string Name)
    {
        public override string ToString() => Bank == 0 ? $"{Program + 1:000} {Name}" : $"{Bank}:{Program + 1:000} {Name}";
    }

    private void BuildPartsPanel()
    {
        var pa = _engine.PlayAlong;
        PartsPanel.Children.Clear();
        var presets = pa.Presets.Select(p => new PresetItem(p.bank, p.program, p.name)).ToList();
        foreach (var part in pa.Parts)
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var cb = new CheckBox { IsChecked = part.Enabled, Margin = new Thickness(0, 0, 6, 0), ToolTip = part.Description };
            cb.Checked += (_, _) => { pa.SetEnabled(part, true); SavePlayAlong(); };
            cb.Unchecked += (_, _) => { pa.SetEnabled(part, false); SavePlayAlong(); };
            var name = new TextBlock { Text = part.Name, Width = 150, VerticalAlignment = VerticalAlignment.Center, ToolTip = part.Description };
            var vol = new Slider { Width = 110, Minimum = 0, Maximum = 1, Value = part.Volume, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Volume" };
            vol.ValueChanged += (_, ev) => { pa.SetVolume(part, (float)ev.NewValue); SavePlayAlong(); };
            var combo = new ComboBox { MinWidth = 220, VerticalAlignment = VerticalAlignment.Center };
            var list = presets.Where(p => part.IsDrums ? p.Bank == 128 : p.Bank < 128).ToList();
            combo.ItemsSource = list;
            combo.SelectedItem = list.FirstOrDefault(p => p.Bank == part.Bank && p.Program == part.Program)
                                 ?? list.FirstOrDefault(p => p.Program == part.Program);
            combo.IsEnabled = list.Count > 0;
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is PresetItem p) { pa.SetProgram(part, p.Bank, p.Program); SavePlayAlong(); }
            };
            DockPanel.SetDock(cb, Dock.Left); DockPanel.SetDock(name, Dock.Left); DockPanel.SetDock(vol, Dock.Right);
            row.Children.Add(cb); row.Children.Add(name); row.Children.Add(vol); row.Children.Add(combo);
            PartsPanel.Children.Add(row);
        }
        if (presets.Count == 0)
            PartsPanel.Children.Add(new TextBlock
            {
                Text = "Choose a soundfont (Soundfont… in the toolbar). An .sf2 file or the GeneralUser GS .zip both work.",
                Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            });
    }

    private void OnPlayAlongToggled(object sender, RoutedEventArgs e)
    {
        if (!_paInit) return;
        _engine.PlayAlong.Enabled = PlayAlongCheck.IsChecked == true;
        if (_engine.PlayAlong.Enabled && !_engine.PlayAlong.HasSoundFont) OnChooseSoundFont(sender, e);
        SavePlayAlong();
    }

    private void OnPlayAlongSlider(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_paInit) return;
        var pa = _engine.PlayAlong;
        pa.Level = (float)PaLevel.Value; pa.Improvise = PaImprovise.Value; pa.Intensity = PaIntensity.Value; pa.Humanize = PaHumanize.Value;
        SavePlayAlong();
    }

    private void OnBalanceChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_paInit) return;
        _engine.SetBalance(PaBalance.Value);
        _app.Balance = PaBalance.Value;
        UpdateBalanceText();
        SavePlayAlong();
    }

    private void OnBalanceReset(object sender, MouseButtonEventArgs e) => PaBalance.Value = 0.5;

    private void UpdateBalanceText()
    {
        double b = PaBalance.Value;
        int music = (int)Math.Round(100 * Math.Min(1, 2 * (1 - b)));
        int band = (int)Math.Round(100 * Math.Min(1, 2 * b));
        BalanceText.Text = $"Music {music}%  ·  Play-along {band}%";
    }

    private void SavePlayAlong()
    {
        if (!_paInit) return;
        var pa = _engine.PlayAlong;
        _app.PlayAlongEnabled = pa.Enabled;
        _app.PlayAlongLevel = pa.Level; _app.Improvise = pa.Improvise; _app.Intensity = pa.Intensity; _app.Humanize = pa.Humanize;
        foreach (var p in pa.Parts)
            _app.Parts[p.Name] = new AppSettings.PartPreference { Enabled = p.Enabled, Bank = p.Bank, Program = p.Program, Volume = p.Volume };
        _app.Save();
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
        Keyboard.InvalidateVisual();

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

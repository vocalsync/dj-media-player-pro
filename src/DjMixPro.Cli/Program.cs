using DjMixPro.Core.Audio;
using DjMixPro.Core.Library;
using DjMixPro.Core.Mixing;
using NAudio.Wave;

// djmix analyze <folder>
// djmix render <folder> <out.wav> [--remix] [--as-listed] [--ramp 30] [--max-tempo 8] [--playalong file.sf2]
// djmix demo <folder>            (writes a few synthetic tracks to try the mixer with)

if (args.Length < 2) { Usage(); return 1; }
var cmd = args[0].ToLowerInvariant();
var folder = args[1];

switch (cmd)
{
    case "demo":
    {
        Directory.CreateDirectory(folder);
        var specs = new (double bpm, string key)[] { (122, "8A"), (124, "9A"), (126, "9B"), (128, "10A"), (125, "8A"), (130, "3B") };
        int i = 1;
        foreach (var (bpm, key) in specs)
        {
            var clip = DemoTrackGenerator.Generate(new DemoTrackGenerator.Options { Bpm = bpm, Key = Camelot.FromCode(key), Form = DemoTrackGenerator.PopForm, Seed = i });
            var path = Path.Combine(folder, $"demo{i++:00}_{bpm}bpm_{key}.wav");
            clip.SaveWav(path);
            Console.WriteLine($"wrote {path}");
        }
        return 0;
    }
    case "analyze":
    case "render":
    {
        var lib = new MusicLibrary();
        var tracks = MusicLibrary.FindFiles(folder).Select(lib.Load).ToList();
        if (tracks.Count == 0) { Console.Error.WriteLine("No WAV/MP3/FLAC files found."); return 1; }
        await lib.AnalyzeAsync(tracks, new Progress<(int done, int total, Track track, Exception? error)>(p =>
            Console.Error.WriteLine(p.error == null ? $"[{p.done}/{p.total}] {p.track.Display}" : $"[{p.done}/{p.total}] FAILED {p.track.Display}: {p.error.Message}")));
        tracks = tracks.Where(t => t.Analysis != null).ToList();
        Console.WriteLine($"{"Track",-50} {"BPM",7} {"Key",5} {"Camelot",7} {"Energy",6} {"Length",7}");
        foreach (var t in tracks)
        {
            var a = t.Analysis!;
            Console.WriteLine($"{Trunc(t.Display, 50),-50} {a.Bpm,7:0.00} {a.KeyName,5} {a.Camelot,7} {a.Energy,6} {TimeSpan.FromSeconds(a.Duration):m\\:ss}");
        }
        if (cmd == "analyze")
        {
            foreach (var t in tracks)
            {
                Console.WriteLine();
                Console.WriteLine($"{t.Display}: " + string.Join(" | ", t.Analysis!.Sections.Select(s => $"{s.Label} x{s.Measures}")));
                Console.WriteLine($"  song map: {lib.SongMapPath(t.Path)}");
            }
            return 0;
        }

        var settings = new MixSettings
        {
            RemixLayers = args.Contains("--remix"),
            SmartShuffle = args.Contains("--shuffle"),
            HarmonicOrder = !args.Contains("--as-listed"),
        };
        var ramp = Opt("--ramp"); if (ramp != null) settings.RampSeconds = double.Parse(ramp);
        var maxT = Opt("--max-tempo"); if (maxT != null) settings.MaxTempoChange = double.Parse(maxT) / 100;
        var order = settings.HarmonicOrder ? SetPlanner.Order(tracks) : tracks;
        Console.WriteLine();
        Console.WriteLine("Set order: " + string.Join("  ->  ", order.Select(t => $"{t.Title} [{t.Analysis!.Camelot} {t.Analysis.Bpm:0.#}]")));

        var engine = new MixEngine(settings) { OfflineMode = true };
        var sf2 = Opt("--playalong");
        if (sf2 != null)
        {
            engine.PlayAlong.LoadSoundFont(sf2);
            engine.PlayAlong.Enabled = true;
            var imp = Opt("--improvise"); if (imp != null) engine.PlayAlong.Improvise = double.Parse(imp);
            if (args.Contains("--bass")) engine.PlayAlong.Parts.First(p => p.Name == "Bass").Enabled = true;
            Console.WriteLine($"Play-along: {Path.GetFileName(sf2)} - " + string.Join(", ", engine.PlayAlong.Parts.Where(p => p.Enabled).Select(p => p.Name)));
        }
        double now = 0;
        engine.Log += m => Console.WriteLine($"[{TimeSpan.FromSeconds(now):mm\\:ss}] {m}");
        engine.Play(order);
        var outPath = args[2];
        using var w = new WaveFileWriter(outPath, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        var buf = new float[8192];
        while (!engine.IsFinished)
        {
            engine.Read(buf, 0, buf.Length);
            w.WriteSamples(buf, 0, buf.Length);
            now += buf.Length / 2 / 44100.0;
        }
        Console.WriteLine($"Rendered {TimeSpan.FromSeconds(now):h\\:mm\\:ss} to {outPath}");
        return 0;
    }
    default:
        Usage();
        return 1;
}

string? Opt(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
static void Usage() => Console.Error.WriteLine("""
usage:
  djmix analyze <folder>
  djmix render  <folder> <out.wav> [--remix] [--shuffle] [--as-listed] [--ramp 30] [--max-tempo 8] [--playalong <file.sf2> [--improvise 0.35] [--bass]]
  djmix demo    <folder>
""");

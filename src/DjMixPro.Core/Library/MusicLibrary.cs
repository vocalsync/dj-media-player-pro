using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;

namespace DjMixPro.Core.Library;

/// <summary>Finds music files, reads their tags, and analyses them (with an on-disk cache).</summary>
public sealed class MusicLibrary
{
    private readonly string _cacheDir;
    private readonly TrackAnalyzer _analyzer;

    public MusicLibrary(string? cacheDir = null, AnalyzerSettings? settings = null)
    {
        _cacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DjMixPro", "analysis");
        Directory.CreateDirectory(_cacheDir);
        _analyzer = new TrackAnalyzer(settings);
    }

    public static IEnumerable<string> FindFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*.*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                 .Where(AudioDecoder.IsSupported)
                 .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

    public Track Load(string path)
    {
        var t = new Track(path);
        try
        {
            using var f = TagLib.File.Create(path);
            if (!string.IsNullOrWhiteSpace(f.Tag.Title)) t.Title = f.Tag.Title.Trim();
            var artist = f.Tag.FirstPerformer ?? f.Tag.FirstAlbumArtist;
            if (!string.IsNullOrWhiteSpace(artist)) t.Artist = artist.Trim();
        }
        catch
        {
            // no/broken tags: keep the file name
        }
        t.Analysis = TryLoadCached(path);
        return t;
    }

    /// <summary>Analyses tracks that have no analysis yet, in parallel. Reports (done, total, track).</summary>
    public async Task AnalyzeAsync(IReadOnlyList<Track> tracks, IProgress<(int done, int total, Track track, Exception? error)>? progress = null,
        CancellationToken ct = default)
    {
        var todo = tracks.Where(t => t.Analysis == null).ToList();
        int done = 0;
        var opts = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
        await Parallel.ForEachAsync(todo, opts, (t, token) =>
        {
            Exception? err = null;
            try { t.Analysis = Analyze(t.Path, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { err = ex; }
            progress?.Report((Interlocked.Increment(ref done), todo.Count, t, err));
            return ValueTask.CompletedTask;
        });
    }

    public TrackAnalysis Analyze(string path, CancellationToken ct = default)
    {
        var cached = TryLoadCached(path);
        if (cached != null) return cached;
        // A tempo the user halved or doubled by hand survives re-analysis after an app update.
        var old = TryLoadCached(path, anyVersion: true);
        if (old is { BpmOverridden: true }) return AnalyzeWithBpm(path, old.Bpm, ct);
        var clip = AudioDecoder.Decode(path, ct);
        var a = _analyzer.Analyze(clip, ct);
        Save(path, a);
        return a;
    }

    /// <summary>Re-analyzes a file at a tempo the user chose (e.g. half or double the detected one) and saves it.</summary>
    public TrackAnalysis AnalyzeWithBpm(string path, double bpm, CancellationToken ct = default)
    {
        var clip = AudioDecoder.Decode(path, ct);
        var a = new TrackAnalyzer(new AnalyzerSettings { ForcedBpm = bpm }).Analyze(clip, ct);
        a.BpmOverridden = true;
        Save(path, a);
        return a;
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Saves the song map: one readable JSON file per song with tempo, key, every measure (chords per beat,
    /// energy, section) and the section list. Stored in the analysis folder, named after the song.
    /// </summary>
    public void Save(string path, TrackAnalysis a)
    {
        a.SourceFile = path;
        try { File.WriteAllText(CachePath(path), JsonSerializer.Serialize(a, JsonOptions)); } catch { /* cache is best effort */ }
    }

    /// <summary>Path of the song-map JSON for a music file.</summary>
    public string SongMapPath(string musicFile) => CachePath(musicFile);
    public string Folder => _cacheDir;

    public TrackAnalysis? TryLoadCached(string path, bool anyVersion = false)
    {
        try
        {
            var p = CachePath(path);
            if (!File.Exists(p)) return null;
            var a = JsonSerializer.Deserialize<TrackAnalysis>(File.ReadAllText(p), JsonOptions);
            return anyVersion || a?.Version == TrackAnalysis.CurrentVersion ? a : null;
        }
        catch { return null; }
    }

    private string CachePath(string path)
    {
        var fi = new FileInfo(path);
        var key = $"{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..10].ToLowerInvariant();
        var name = string.Concat(Path.GetFileNameWithoutExtension(path).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (name.Length > 80) name = name[..80];
        return Path.Combine(_cacheDir, $"{name}.{hash}.json");
    }
}

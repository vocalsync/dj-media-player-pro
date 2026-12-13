using System.IO.Compression;

namespace DjMixPro.Core.PlayAlong;

/// <summary>Finds and unpacks soundfonts: accepts an .sf2 file or a .zip that contains one (e.g. the GeneralUser GS download).</summary>
public static class SoundFontLocator
{
    public static string StoreFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DjMixPro", "soundfonts");

    /// <summary>Returns a path to an .sf2 file: the file itself, or the largest .sf2 extracted from a zip.</summary>
    public static string Resolve(string path)
    {
        if (path.EndsWith(".sf2", StringComparison.OrdinalIgnoreCase)) return path;
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Choose an .sf2 soundfont or a .zip that contains one.");

        using var zip = ZipFile.OpenRead(path);
        var entry = zip.Entries.Where(e => e.FullName.EndsWith(".sf2", StringComparison.OrdinalIgnoreCase))
                               .OrderByDescending(e => e.Length).FirstOrDefault()
                    ?? throw new InvalidDataException("That zip file doesn't contain an .sf2 soundfont.");
        Directory.CreateDirectory(StoreFolder);
        var target = Path.Combine(StoreFolder, Path.GetFileName(entry.FullName));
        if (!File.Exists(target) || new FileInfo(target).Length != entry.Length) entry.ExtractToFile(target, overwrite: true);
        return target;
    }

    /// <summary>Looks for a GeneralUser GS soundfont (or zip) in the usual places: the app's store and the Downloads folder.</summary>
    public static string? FindGeneralUser()
    {
        var dirs = new List<string> { StoreFolder };
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home)) { dirs.Add(Path.Combine(home, "Downloads")); dirs.Add(Path.Combine(home, "Music")); dirs.Add(Path.Combine(home, "Documents")); }
        foreach (var d in dirs.Where(Directory.Exists))
        {
            var sf2 = Directory.EnumerateFiles(d, "GeneralUser*.sf2", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (sf2 != null) return sf2;
        }
        foreach (var d in dirs.Where(Directory.Exists))
        {
            var zip = Directory.EnumerateFiles(d, "GeneralUser*.zip", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (zip != null) return zip;
            // an already unzipped download folder
            var sub = Directory.EnumerateDirectories(d, "GeneralUser*", SearchOption.TopDirectoryOnly).FirstOrDefault();
            var inner = sub == null ? null : Directory.EnumerateFiles(sub, "*.sf2", SearchOption.AllDirectories).FirstOrDefault();
            if (inner != null) return inner;
        }
        return null;
    }
}

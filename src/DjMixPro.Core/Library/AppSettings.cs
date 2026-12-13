using System.Text.Json;

namespace DjMixPro.Core.Library;

/// <summary>User preferences saved between sessions (%LocalAppData%\DjMixPro\settings.json).</summary>
public sealed class AppSettings
{
    public string? SoundFontPath { get; set; }
    public bool PlayAlongEnabled { get; set; }
    public bool SmartShuffle { get; set; }
    public bool LoopSet { get; set; }
    public float PlayAlongLevel { get; set; } = 0.7f;
    /// <summary>Music vs. play-along balance: 0 = music only, 0.5 = both full, 1 = play-along only.</summary>
    public double Balance { get; set; } = 0.5;
    public double Improvise { get; set; } = 0.35;
    public double Intensity { get; set; } = 0.7;
    public double Humanize { get; set; } = 0.5;
    public Dictionary<string, PartPreference> Parts { get; set; } = new();
    public List<string> LibraryFolders { get; set; } = new();

    public sealed class PartPreference
    {
        public bool Enabled { get; set; }
        public int Bank { get; set; }
        public int Program { get; set; }
        public float Volume { get; set; }
    }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DjMixPro", "settings.json");

    public static AppSettings Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new() : new(); }
        catch { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* best effort */ }
    }
}

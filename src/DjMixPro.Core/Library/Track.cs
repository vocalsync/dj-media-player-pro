using DjMixPro.Core.Analysis;

namespace DjMixPro.Core.Library;

public sealed class Track
{
    public Track(string path) { Path = path; Title = System.IO.Path.GetFileNameWithoutExtension(path); }

    public string Path { get; }
    public string Title { get; set; }
    public string Artist { get; set; } = "";
    public TrackAnalysis? Analysis { get; set; }

    public string Display => string.IsNullOrEmpty(Artist) ? Title : $"{Artist} - {Title}";
    public override string ToString() => Display;
}

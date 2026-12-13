using System.Globalization;
using System.Windows;
using System.Windows.Media;
using DjMixPro.Core.Analysis;
using DjMixPro.Core.Audio;

namespace DjMixPro.App;

/// <summary>
/// Scrolling three-band waveform of one deck: low frequencies in warm orange, mids in teal, highs in white,
/// with the beat grid, bar numbers, the song's sections and a whole-track overview underneath.
/// </summary>
public sealed class WaveformView : FrameworkElement
{
    public WaveformData? Waveform { get; set; }
    public TrackAnalysis? Analysis { get; set; }
    /// <summary>Play position in seconds of the track.</summary>
    public double Position { get; set; }
    /// <summary>0..1, dims the waveform when the deck's fader is down.</summary>
    public double Level { get; set; } = 1;
    public double SecondsVisible { get; set; } = 12;
    public Color Accent { get; set; } = Color.FromRgb(0x2E, 0xC4, 0xB6);
    public bool Compact { get; set; }

    private static readonly Brush Bg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x16)));
    private static readonly Brush LowBrush = Freeze(new SolidColorBrush(Color.FromArgb(230, 0xFF, 0x7A, 0x1A)));
    private static readonly Brush MidBrush = Freeze(new SolidColorBrush(Color.FromArgb(200, 0x2E, 0xC4, 0xB6)));
    private static readonly Brush HighBrush = Freeze(new SolidColorBrush(Color.FromArgb(220, 0xF2, 0xF4, 0xF8)));
    private static readonly Pen BeatPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), 1));
    private static readonly Pen BarPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 1));
    private static readonly Brush TextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD2)));
    private static readonly Brush Shade = Freeze(new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)));
    private static readonly Typeface Face = new("Segoe UI");

    public static Color SectionColor(string label) => label switch
    {
        SectionLabels.Intro => Color.FromRgb(0x4A, 0x55, 0x68),
        SectionLabels.Verse => Color.FromRgb(0x2D, 0x6C, 0xDF),
        SectionLabels.PreChorus => Color.FromRgb(0x9B, 0x5D, 0xE5),
        SectionLabels.Chorus => Color.FromRgb(0xE8, 0x4A, 0x5F),
        SectionLabels.Bridge => Color.FromRgb(0xF1, 0xC4, 0x0F),
        SectionLabels.Breakdown => Color.FromRgb(0x16, 0xA0, 0x85),
        SectionLabels.Outro => Color.FromRgb(0x4A, 0x55, 0x68),
        _ => Color.FromRgb(0x55, 0x55, 0x55),
    };

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 10 || h < 10) return;
        dc.DrawRectangle(Bg, null, new Rect(0, 0, w, h));
        var wf = Waveform; var a = Analysis;
        if (wf == null || a == null) return;

        double stripH = Compact ? 0 : 14, overviewH = Compact ? 0 : 18;
        double top = stripH, bottom = h - overviewH;
        double mid = (top + bottom) / 2, half = (bottom - top) / 2 - 2;
        double pxPerSec = w / SecondsVisible;
        double t0 = Position - SecondsVisible / 2;
        double dim = 0.35 + 0.65 * Math.Clamp(Level, 0, 1);

        // sections strip (scrolling)
        if (!Compact)
            foreach (var s in a.Sections)
            {
                double x0 = (s.Start - t0) * pxPerSec, x1 = (s.End - t0) * pxPerSec;
                if (x1 < 0 || x0 > w) continue;
                var r = new Rect(Math.Max(0, x0), 0, Math.Min(w, x1) - Math.Max(0, x0), stripH - 2);
                dc.DrawRectangle(new SolidColorBrush(SectionColor(s.Label)), null, r);
                if (r.Width > 40) DrawText(dc, $"{s.Label} · {s.Measures}", Math.Max(2, x0 + 3), -1, 10, Brushes.White);
            }

        // waveform: three mirrored band shapes
        int cols = (int)Math.Ceiling(w);
        var lo = new double[cols]; var mi = new double[cols]; var hi = new double[cols];
        double colsPerPx = WaveformData.ColumnsPerSecond / pxPerSec;
        for (int x = 0; x < cols; x++)
        {
            double t = t0 + x / pxPerSec;
            int c0 = (int)(t * WaveformData.ColumnsPerSecond), c1 = Math.Max(c0 + 1, (int)((t * WaveformData.ColumnsPerSecond) + colsPerPx));
            float l = 0, m = 0, hh = 0;
            for (int c = Math.Max(0, c0); c < Math.Min(wf.Length, c1); c++)
            { l = Math.Max(l, wf.Low[c]); m = Math.Max(m, wf.Mid[c]); hh = Math.Max(hh, wf.High[c]); }
            lo[x] = l; mi[x] = m; hi[x] = hh;
        }
        dc.PushOpacity(dim);
        DrawBand(dc, lo, mid, half * 1.0, LowBrush);
        DrawBand(dc, mi, mid, half * 0.9, MidBrush);
        DrawBand(dc, hi, mid, half * 1.4, HighBrush);
        dc.Pop();

        // beat grid
        double firstBeat = Math.Ceiling(a.BeatAt(t0));
        for (double b = firstBeat; ; b++)
        {
            double bt = a.BeatTime(b);
            double x = (bt - t0) * pxPerSec;
            if (x > w) break;
            bool down = ((int)(b - a.DownbeatOffset) % 4 + 4) % 4 == 0;
            dc.DrawLine(down ? BarPen : BeatPen, new Point(x, top), new Point(x, bottom));
            int bar = (int)Math.Floor((b - a.DownbeatOffset) / 4);
            if (down && !Compact && bar % 4 == 0 && bar >= 0) DrawText(dc, (bar + 1).ToString(), x + 2, top, 9, TextBrush);
        }

        // play head
        var accent = new SolidColorBrush(Accent);
        dc.DrawRectangle(accent, null, new Rect(w / 2 - 1, top, 2, bottom - top));

        // overview of the whole track
        if (!Compact && a.Duration > 0)
        {
            double oy = h - overviewH + 2, oh = overviewH - 2;
            foreach (var s in a.Sections)
            {
                double x0 = s.Start / a.Duration * w, x1 = s.End / a.Duration * w;
                var c = SectionColor(s.Label);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(110, c.R, c.G, c.B)), null, new Rect(x0, oy, Math.Max(1, x1 - x0), oh));
            }
            int per = Math.Max(1, wf.Length / Math.Max(1, cols));
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(0, oy + oh), true, true);
                for (int x = 0; x < cols; x++)
                {
                    float v = 0;
                    for (int c = x * per; c < Math.Min(wf.Length, (x + 1) * per); c++) v = Math.Max(v, Math.Max(wf.Low[c], wf.Mid[c]));
                    ctx.LineTo(new Point(x, oy + oh - Math.Min(1, v * 1.4) * oh), false, false);
                }
                ctx.LineTo(new Point(w, oy + oh), false, false);
            }
            g.Freeze();
            dc.DrawGeometry(MidBrush, null, g);
            double px = Position / a.Duration * w;
            dc.DrawRectangle(Shade, null, new Rect(0, oy, Math.Clamp(px, 0, w), oh));
            dc.DrawRectangle(accent, null, new Rect(px - 1, oy, 2, oh));
        }
    }

    private void DrawBand(DrawingContext dc, double[] v, double mid, double scale, Brush b)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(0, mid), true, true);
            for (int x = 0; x < v.Length; x++) ctx.LineTo(new Point(x, mid - Math.Min(1, v[x]) * scale), false, false);
            for (int x = v.Length - 1; x >= 0; x--) ctx.LineTo(new Point(x, mid + Math.Min(1, v[x]) * scale), false, false);
        }
        g.Freeze();
        dc.DrawGeometry(b, null, g);
    }

    private void DrawText(DrawingContext dc, string s, double x, double y, double size, Brush b)
    {
        var ft = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, size, b,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(ft, new Point(x, y));
    }

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}

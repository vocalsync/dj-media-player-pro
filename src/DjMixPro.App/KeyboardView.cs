using System.Windows;
using System.Windows.Media;

namespace DjMixPro.App;

/// <summary>Piano keyboard that lights up the notes the play-along band is playing.</summary>
public sealed class KeyboardView : FrameworkElement
{
    public Func<int, bool>? IsActive { get; set; }
    public int LowNote { get; set; } = 36;   // C2
    public int HighNote { get; set; } = 96;  // C7

    private static readonly Brush White = Frozen(Color.FromRgb(0xE8, 0xEA, 0xED));
    private static readonly Brush Black = Frozen(Color.FromRgb(0x1A, 0x1C, 0x20));
    private static readonly Brush Lit = Frozen(Color.FromRgb(0xFF, 0x9F, 0x1C));
    private static readonly Brush LitBlack = Frozen(Color.FromRgb(0xE0, 0x7A, 0x00));
    private static readonly Pen Edge = new(Frozen(Color.FromRgb(0x55, 0x5A, 0x62)), 1);

    private static bool IsBlack(int n) => (n % 12) is 1 or 3 or 6 or 8 or 10;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        int whites = 0;
        for (int n = LowNote; n <= HighNote; n++) if (!IsBlack(n)) whites++;
        if (whites == 0 || w < 10) return;
        double kw = w / whites;
        int x = 0;
        var whiteX = new Dictionary<int, double>();
        for (int n = LowNote; n <= HighNote; n++)
        {
            if (IsBlack(n)) continue;
            whiteX[n] = x * kw;
            dc.DrawRectangle(IsActive?.Invoke(n) == true ? Lit : White, Edge, new Rect(x * kw, 0, kw, h));
            x++;
        }
        for (int n = LowNote + 1; n <= HighNote; n++)
        {
            if (!IsBlack(n) || !whiteX.TryGetValue(n - 1, out var left)) continue;
            dc.DrawRectangle(IsActive?.Invoke(n) == true ? LitBlack : Black, null, new Rect(left + kw * 0.65, 0, kw * 0.7, h * 0.6));
        }
    }

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

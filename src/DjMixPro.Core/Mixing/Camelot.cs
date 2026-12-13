namespace DjMixPro.Core.Mixing;

/// <summary>
/// Musical keys and the Camelot wheel. Key index 0-11 = major with tonic pitch class C..B,
/// 12-23 = minor with tonic pitch class C..B.
/// </summary>
public static class Camelot
{
    private static readonly string[] PitchNames = { "C", "Db", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B" };

    public static bool IsMinor(int key) => key >= 12;
    public static int Tonic(int key) => key % 12;

    public static string KeyName(int key) =>
        key < 0 ? "?" : PitchNames[Tonic(key)] + (IsMinor(key) ? "m" : "");

    /// <summary>Camelot number 1-12.</summary>
    public static int Number(int key)
    {
        int pc = Tonic(key);
        if (IsMinor(key)) pc = (pc + 3) % 12; // use the relative major
        return ((pc * 7) % 12 + 7) % 12 + 1;
    }

    public static string Code(int key) => key < 0 ? "?" : $"{Number(key)}{(IsMinor(key) ? 'A' : 'B')}";

    public static int FromCode(string code)
    {
        code = code.Trim().ToUpperInvariant();
        bool minor = code.EndsWith('A');
        int n = int.Parse(code[..^1]);
        for (int k = minor ? 12 : 0; k < (minor ? 24 : 12); k++)
            if (Number(k) == n) return k;
        throw new ArgumentException(code);
    }

    /// <summary>
    /// Harmonic distance between two keys as a DJ sees it:
    /// 0 same key, 1 adjacent on the wheel or relative major/minor (safe blends),
    /// 2 energy boost (+/-2) or diagonal move, 3+ increasingly clashing.
    /// </summary>
    public static int Distance(int a, int b)
    {
        if (a < 0 || b < 0) return 3;
        int na = Number(a), nb = Number(b);
        int d = Math.Abs(na - nb);
        d = Math.Min(d, 12 - d);
        bool sameMode = IsMinor(a) == IsMinor(b);
        if (sameMode) return d; // 0,1,2,...
        return d == 0 ? 1 : d + 1;
    }

    /// <summary>True when two tracks can be layered for long blends / mashups without chord clashes.</summary>
    public static bool IsHarmonic(int a, int b) => Distance(a, b) <= 1;
}

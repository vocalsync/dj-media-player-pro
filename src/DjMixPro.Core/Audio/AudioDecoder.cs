using NAudio.Wave;

namespace DjMixPro.Core.Audio;

/// <summary>
/// Decodes WAV / MP3 / FLAC into an <see cref="AudioClip"/>.
/// WAV is decoded with a portable reader. MP3 and FLAC use Windows Media Foundation,
/// which ships with Windows 10 and 11 (FLAC support was added in Windows 10).
/// </summary>
public static class AudioDecoder
{
    public static readonly string[] SupportedExtensions = { ".wav", ".mp3", ".flac" };

    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static AudioClip Decode(string path, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".wav")
        {
            try
            {
                using var wav = new WaveFileReader(path);
                return AudioClip.FromSampleProvider(wav.ToSampleProvider(), ct);
            }
            catch (FormatException) when (OperatingSystem.IsWindows())
            {
                // Unusual WAV encodings (e.g. ADPCM) - let Media Foundation try.
            }
        }

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException($"{ext} decoding needs Windows Media Foundation; only WAV is decoded on this OS.");

        using var mf = new MediaFoundationReader(path);
        return AudioClip.FromSampleProvider(mf.ToSampleProvider(), ct);
    }
}

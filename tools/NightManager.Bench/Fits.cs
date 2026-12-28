using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace NightManager.Bench;

/// <summary>A 16-bit FITS primary image as NINA writes it. Read only.</summary>
public static class Fits {
    public static Dictionary<string, string> ReadHeader(string path) {
        using var stream = File.OpenRead(path);
        return ReadHeader(stream, out _);
    }

    private static Dictionary<string, string> ReadHeader(Stream stream, out long dataOffset) {
        var header = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var block = new byte[2880];
        dataOffset = 0;
        while (true) {
            stream.ReadExactly(block);
            dataOffset += 2880;
            for (var i = 0; i < 36; i++) {
                var card = Encoding.ASCII.GetString(block, i * 80, 80);
                if (card.StartsWith("END", StringComparison.Ordinal) && card[3..].Trim().Length == 0) return header;
                if (card[8] != '=') continue;
                var value = card[10..];
                // A quoted string may hold a slash; otherwise the comment starts at the first slash.
                var trimmed = value.TrimStart();
                if (trimmed.StartsWith('\'')) {
                    var end = trimmed.IndexOf('\'', 1);
                    header[card[..8].Trim()] = (end > 0 ? trimmed[1..end] : trimmed[1..]).Trim();
                } else {
                    header[card[..8].Trim()] = value.Split('/')[0].Trim();
                }
            }
        }
    }

    /// <summary>Header and pixels (BITPIX 16 only; null pixels for anything else).</summary>
    public static (Dictionary<string, string> Header, ushort[]? Pixels, int Width, int Height) Read(string path) {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        var header = ReadHeader(stream, out _);
        int w = Int(header, "NAXIS1") ?? 0, h = Int(header, "NAXIS2") ?? 0;
        if (header.GetValueOrDefault("BITPIX") != "16" || w <= 0 || h <= 0) return (header, null, w, h);
        var bzero = (int)Math.Round(Number(header, "BZERO") ?? 0);
        var raw = new byte[(long)w * h * 2];
        stream.ReadExactly(raw);
        var pixels = new ushort[w * h];
        var span = raw.AsSpan();
        for (var i = 0; i < pixels.Length; i++) {
            pixels[i] = (ushort)Math.Clamp(BinaryPrimitives.ReadInt16BigEndian(span.Slice(2 * i, 2)) + bzero, 0, 65535);
        }
        return (header, pixels, w, h);
    }

    public static double? Number(IReadOnlyDictionary<string, string> header, string key) =>
        header.TryGetValue(key, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    public static int? Int(IReadOnlyDictionary<string, string> header, string key) => Number(header, key) is double v ? (int)Math.Round(v) : null;

    public static string? Text(IReadOnlyDictionary<string, string> header, string key) =>
        header.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    /// <summary>DATE-OBS as UTC (NINA writes UTC there).</summary>
    public static DateTimeOffset? DateObs(IReadOnlyDictionary<string, string> header) =>
        Text(header, "DATE-OBS") is { } text && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? new DateTimeOffset(t, TimeSpan.Zero) : null;

    /// <summary>"06 31 49" (hours or degrees, minutes, seconds) as a number.</summary>
    public static double? Sexagesimal(string? text) {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Trim().Split([' ', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !double.TryParse(parts[0].TrimStart('+'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var m)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return null;
        var sign = parts[0].StartsWith('-') ? -1 : 1;
        return sign * (Math.Abs(d) + m / 60 + s / 3600);
    }
}

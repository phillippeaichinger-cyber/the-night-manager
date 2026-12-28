using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NightManager.Core.Exposure;

/// <summary>What a saved image is, read from its header only (FITS cards, or XISF's FITSKeyword elements).</summary>
public sealed record ImageHeader {
    public string? ImageType { get; init; }
    public double? ExposureSeconds { get; init; }
    public int? Gain { get; init; }
    public int? Offset { get; init; }
    public int Bin { get; init; } = 1;
    public string? ReadoutMode { get; init; }
    public bool Bayered { get; init; }
    /// <summary>The camera's name (INSTRUME), when the header has one.</summary>
    public string? Camera { get; init; }
    /// <summary>Sensor temperature, °C (CCD-TEMP), when the header has one.</summary>
    public double? Temperature { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }

    /// <summary>A frame whose noise is the camera's read noise: bias, dark flat, or a dark short enough for no dark current.</summary>
    public bool IsReadNoiseFrame(double maxDarkSeconds = 10) => ImageType switch {
        "BIAS" or "DARKFLAT" or "FLATDARK" => true,
        "DARK" => ExposureSeconds is double s && s <= maxDarkSeconds,
        _ => false,
    };

    public string SettingKey => ExposureHistory.SettingKey(Gain, Offset, Bin, ReadoutMode);

    /// <summary>Sensor temperatures this close (°C) count as the same for a pair.</summary>
    public const double PairTemperatureBand = 5;

    /// <summary>
    /// Whether two frames can be differenced for read noise: the same camera, gain, offset, binning, readout mode, frame
    /// type and size, about the same (short) exposure, and sensor temperatures within 5 °C (so the fixed pattern, hot
    /// pixels and what little dark current there is are the same in both and cancel).
    /// </summary>
    public bool PairsWith(ImageHeader other) =>
        SettingKey == other.SettingKey && ImageType == other.ImageType && Width == other.Width && Height == other.Height
        && string.Equals(Camera ?? "", other.Camera ?? "", StringComparison.OrdinalIgnoreCase)
        && Math.Abs((ExposureSeconds ?? 0) - (other.ExposureSeconds ?? 0)) <= Math.Max(0.5, 0.1 * Math.Max(ExposureSeconds ?? 0, other.ExposureSeconds ?? 0))
        && (Temperature is double a && other.Temperature is double b ? Math.Abs(a - b) <= PairTemperatureBand : Temperature is null && other.Temperature is null);
}

/// <summary>
/// Reads the few header values that say which calibration frame a file is, without loading the pixels: a FITS file's
/// first header blocks, or the XML header at the start of an XISF file. Cheap enough to look at thousands of files.
/// </summary>
public static class CalibrationHeader {
    private const int MaxHeaderBytes = 128 * 1024;

    public static ImageHeader? Read(string path) {
        try {
            using var stream = File.OpenRead(path);
            var buffer = new byte[Math.Min(MaxHeaderBytes, (int)Math.Min(stream.Length, MaxHeaderBytes))];
            var read = stream.Read(buffer, 0, buffer.Length);
            return Parse(buffer.AsSpan(0, read));
        } catch (Exception) {
            return null;
        }
    }

    public static ImageHeader? Parse(ReadOnlySpan<byte> start) {
        if (start.Length >= 8 && Encoding.ASCII.GetString(start[..8]) == "XISF0100") {
            var xml = Encoding.UTF8.GetString(start[16..]);
            var keywords = XisfKeywords(xml);
            if (XisfImage.Match(xml) is { Success: true } image) {
                var geometry = image.Groups[1].Value.Split(':');
                if (geometry.Length >= 2) (keywords["NAXIS1"], keywords["NAXIS2"]) = (geometry[0], geometry[1]);
                if (image.Groups[2].Value.StartsWith("Float", StringComparison.OrdinalIgnoreCase)) keywords["BITPIX"] = "-32";
            }
            return FromKeywords(keywords);
        }
        if (start.Length >= 80 && Encoding.ASCII.GetString(start[..6]) == "SIMPLE") {
            return FromKeywords(FitsKeywords(start));
        }
        return null;
    }

    private static Dictionary<string, string> FitsKeywords(ReadOnlySpan<byte> start) {
        var cards = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var offset = 0; offset + 80 <= start.Length; offset += 80) {
            var card = Encoding.ASCII.GetString(start.Slice(offset, 80));
            if (card.StartsWith("END", StringComparison.Ordinal) && card[3..].Trim().Length == 0) break;
            if (card.Length > 10 && card[8] == '=') {
                cards[card[..8].Trim()] = card[10..].Split('/')[0].Trim().Trim('\'').Trim();
            }
        }
        return cards;
    }

    private static readonly Regex XisfKeyword = new("<FITSKeyword\\s+name=\"([^\"]+)\"\\s+value=\"([^\"]*)\"", RegexOptions.Compiled);

    /// <summary>The image's size and sample format, whichever order the attributes come in.</summary>
    private static readonly Regex XisfImage = new("<Image\\b(?=[^>]*\\bgeometry=\"([^\"]+)\")(?=[^>]*\\bsampleFormat=\"([^\"]+)\")", RegexOptions.Compiled);

    private static Dictionary<string, string> XisfKeywords(string xml) {
        var cards = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in XisfKeyword.Matches(xml)) {
            cards[m.Groups[1].Value] = System.Net.WebUtility.HtmlDecode(m.Groups[2].Value).Trim().Trim('\'').Trim();
        }
        return cards;
    }

    private static ImageHeader? FromKeywords(Dictionary<string, string> k) {
        if (k.Count == 0) return null;
        string? Get(params string[] names) => names.Select(n => k.TryGetValue(n, out var v) && v.Length > 0 ? v : null).FirstOrDefault(v => v is not null);
        double? Number(params string[] names) => Get(names) is { } v && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        var type = Get("IMAGETYP", "FRAME")?.ToUpperInvariant().Replace(" ", "").Replace("_", "").Replace("FRAME", "");
        type = type switch {
            "DARKFLAT" or "FLATDARK" => "DARKFLAT",
            "BIAS" or "OFFSET" or "ZERO" => "BIAS",
            "MASTERBIAS" or "MASTERDARK" or "MASTERFLAT" => "MASTER",
            _ => type,
        };
        // A stack is a master whatever its type says (some stackers keep "BIAS"): averaged, its noise is far below the
        // camera's read noise, so it must never stand in for it.
        if (Number("NCOMBINE", "STACKCNT") is double stacked && stacked > 1) type = "MASTER";
        // A camera saves whole numbers. Floating-point pixels are a stacker's output (PixInsight's integrations keep the
        // type "Bias" or "Dark" and write no frame count): never a single frame.
        if (Number("BITPIX") is < 0 && type is "BIAS" or "DARK" or "DARKFLAT" or "FLAT") type = "MASTER";
        var gain = Number("GAIN");
        var offset = Number("OFFSET");
        var bin = Number("XBINNING");
        return new ImageHeader {
            ImageType = type,
            ExposureSeconds = Number("EXPTIME", "EXPOSURE"),
            Gain = gain is double g ? (int)Math.Round(g) : null,
            Offset = offset is double o ? (int)Math.Round(o) : null,
            Bin = bin is double b && b >= 1 ? (int)b : 1,
            ReadoutMode = Get("READOUTM", "READMODE"),
            Bayered = Get("BAYERPAT") is { Length: > 0 },
            Camera = Get("INSTRUME"),
            Temperature = Number("CCD-TEMP", "CCDTEMP"),
            Width = Number("NAXIS1") is double w ? (int)w : null,
            Height = Number("NAXIS2") is double h ? (int)h : null,
        };
    }
}

using System.Globalization;

namespace NightManager.Core.Analysis.DualBand;

/// <summary>The four Bayer patterns: the colours of a 2×2 cell, top row then bottom row.</summary>
public enum BayerPattern {
    Rggb,
    Bggr,
    Grbg,
    Gbrg,
}

/// <summary>The order a frame's rows are stored in (FITS <c>ROWORDER</c>).</summary>
public enum RowOrder {
    /// <summary>The first stored row is the image's top (NINA, SharpCap; files without <c>ROWORDER</c>).</summary>
    TopDown,
    /// <summary>The first stored row is the image's bottom (the FITS convention).</summary>
    BottomUp,
}

/// <summary>
/// Where the colours are on a raw frame: the pattern at the image's top-left as displayed, how far it is shifted
/// (<c>XBAYROFF</c>/<c>YBAYROFF</c>, an odd X offset turns RGGB into GRBG), and the row order the frame is stored in.
/// A <c>BOTTOM-UP</c> frame is turned top-down before the pattern applies (as PixInsight reads FITS).
/// </summary>
public sealed record CfaLayout(BayerPattern Pattern, int XOffset = 0, int YOffset = 0, RowOrder RowOrder = RowOrder.TopDown) {
    /// <summary>The pattern's name, upper case ("RGGB").</summary>
    public static string Name(BayerPattern pattern) => pattern.ToString().ToUpperInvariant();

    public string PatternName => Name(Pattern);

    /// <summary>A pattern from its name ("RGGB", "'bggr'"); null for one this doesn't split (CMYG, LRGB, ...).</summary>
    public static BayerPattern? ParsePattern(string? text) => Clean(text)?.ToUpperInvariant() switch {
        "RGGB" => BayerPattern.Rggb,
        "BGGR" => BayerPattern.Bggr,
        "GRBG" => BayerPattern.Grbg,
        "GBRG" => BayerPattern.Gbrg,
        _ => null,
    };

    public static RowOrder? ParseRowOrder(string? text) => Clean(text)?.ToUpperInvariant().Replace('_', '-') switch {
        "TOP-DOWN" or "TOPDOWN" => RowOrder.TopDown,
        "BOTTOM-UP" or "BOTTOMUP" => RowOrder.BottomUp,
        _ => null,
    };

    /// <summary>
    /// From a header's <c>BAYERPAT</c>, <c>XBAYROFF</c>, <c>YBAYROFF</c> and <c>ROWORDER</c> (top-down when it doesn't
    /// say). Null without a pattern this knows.
    /// </summary>
    public static CfaLayout? FromHeader(IReadOnlyDictionary<string, string> header) {
        string? Get(string key) => header.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
        if (ParsePattern(Get("BAYERPAT")) is not { } pattern) {
            return null;
        }
        return new CfaLayout(pattern, Offset(Get("XBAYROFF") ?? Get("XBAYEROFF")), Offset(Get("YBAYROFF") ?? Get("YBAYEROFF")),
            ParseRowOrder(Get("ROWORDER")) ?? RowOrder.TopDown);
    }

    /// <summary>
    /// From the camera as NINA describes it: its sensor type's name (NINA's SensorType: "RGGB", "BGGR", ...; null for
    /// monochrome, "Color" without a pattern, CMYG and the like) and its Bayer offsets. NINA's pixel arrays are top-down.
    /// </summary>
    public static CfaLayout? FromCamera(string? sensorType, int xOffset, int yOffset) =>
        ParsePattern(sensorType) is { } pattern ? new CfaLayout(pattern, ((xOffset % 2) + 2) % 2, ((yOffset % 2) + 2) % 2) : null;

    /// <summary>The colour (0 red, 1 green, 2 blue) of the pixel at column <paramref name="x"/>, displayed row <paramref name="y"/>.</summary>
    public int ColourAtDisplay(int x, int y) => ColourOf(Pattern, x + XOffset, y + YOffset);

    /// <summary>The colour of the pixel at column <paramref name="x"/>, stored row <paramref name="y"/>, in a frame <paramref name="height"/> rows tall.</summary>
    public int ColourAtStored(int x, int y, int height) => RowOrder == RowOrder.TopDown ? ColourAtDisplay(x, y) : ColourAtDisplay(x, height - 1 - y);

    public static int ColourOf(BayerPattern pattern, int x, int y) {
        var letter = Name(pattern)[(y & 1) * 2 + (x & 1)];
        return letter switch { 'R' => 0, 'G' => 1, _ => 2 };
    }

    private static int Offset(string? text) =>
        double.TryParse(Clean(text), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (int)(((long)Math.Round(v) % 2 + 2) % 2) : 0;

    private static string? Clean(string? text) => text?.Trim().Trim('\'').Trim() is { Length: > 0 } t ? t : null;
}

namespace NightManager.Core.Analysis;

/// <summary>
/// A frame's brightness histogram as it travels with the frame report (<c>hist</c>, docs/HISTOGRAM.md): small enough to
/// ride on every frame (about 230 bytes), detailed where astro subs keep their pixels (near the background).
///
/// The level axis is logarithmic with a linear start: bin i covers levels from edge(i) to edge(i+1), where
/// edge(i) = <see cref="S"/> × ((1 + <see cref="Max"/> / S)^(i / bins) − 1). The counts are on a log scale too: each
/// byte of <see cref="C"/> (base64, one byte per bin) is 0 for an empty bin, else 1…255 for the bin's share of all
/// pixels, share = 10^(<see cref="Dec"/> × (byte / 255 − 1)), so 255 is every pixel and 1 is one in 10^Dec or fewer.
/// </summary>
public sealed record FrameHistogram {
    /// <summary>Method version.</summary>
    public int V { get; init; } = 1;
    /// <summary>The level axis: always "log1p" (see the type's summary).</summary>
    public string Scale { get; init; } = "log1p";
    /// <summary>Where the axis turns from linear to logarithmic, in the frame's ADU.</summary>
    public required double S { get; init; }
    /// <summary>Full scale of the frame's pixel values, ADU: 65535 when the data is 16-bit (or scaled to it), else 2^bits − 1.</summary>
    public required int Max { get; init; }
    /// <summary>Decades the count scale covers.</summary>
    public int Dec { get; init; } = FrameHistogramBuilder.Decades;
    /// <summary>The bins' counts, one byte each on the log scale, base64.</summary>
    public required string C { get; init; }
    /// <summary>Share of pixels at zero (clipped black), 0…1.</summary>
    public double Black { get; init; }
    /// <summary>Share of pixels at full scale or within half a percent of it (saturated), 0…1.</summary>
    public double Sat { get; init; }
    /// <summary>True on a colour (Bayer) sensor: red, green and blue pixels are counted together. Absent on mono.</summary>
    public bool? Osc { get; init; }
}

/// <summary>
/// Builds a <see cref="FrameHistogram"/> from a frame's raw pixels in one pass: every pixel is counted by its exact
/// value (a 65,536-entry table), then the table is folded into the bins. A colour (Bayer) frame is counted as it comes
/// off the sensor, all colours together.
/// </summary>
public static class FrameHistogramBuilder {
    public const int Bins = 128;
    public const int Decades = 6;
    /// <summary>Pixels at or above this share of full scale count as saturated (a 12-bit camera scaled to 16 bits tops out at 65520).</summary>
    internal const double SaturatedFrom = 0.995;

    /// <summary>
    /// The histogram of <paramref name="pixels"/>, or null for an empty frame. <paramref name="bitDepth"/> is the camera's
    /// (0 when unknown): the data may be in the camera's own range (a 12-bit camera: 0…4095) or scaled to 16 bits, so the
    /// full scale is read off the data: 2^bits − 1 when no pixel is above that, else 65535.
    /// </summary>
    public static FrameHistogram? Build(ushort[] pixels, int width, int height, int bitDepth = 16, bool bayered = false) {
        var n = (int)Math.Min((long)width * height, pixels.Length);
        if (n <= 0) {
            return null;
        }
        var levels = Count(pixels, n);

        var top = 65535;
        while (top > 0 && levels[top] == 0) {
            top--;
        }
        var native = (1 << Math.Clamp(bitDepth <= 0 ? 16 : bitDepth, 8, 16)) - 1;
        var max = top > native ? 65535 : native;
        var s = (max + 1) / 256.0;

        var bins = new long[Bins];
        var perLevel = Bins / Math.Log(1 + max / s);
        var saturatedFrom = (int)Math.Ceiling(max * SaturatedFrom);
        long saturated = 0;
        for (var level = 0; level <= top; level++) {
            var count = levels[level];
            if (count == 0) {
                continue;
            }
            bins[Math.Min(Bins - 1, (int)(Math.Log(1 + level / s) * perLevel))] += count;
            if (level >= saturatedFrom) {
                saturated += count;
            }
        }

        var bytes = new byte[Bins];
        for (var i = 0; i < Bins; i++) {
            bytes[i] = Quantise(bins[i] / (double)n);
        }
        return new FrameHistogram {
            S = s,
            Max = max,
            C = Convert.ToBase64String(bytes),
            Black = Share(levels[0], n),
            Sat = Share(saturated, n),
            Osc = bayered ? true : null,
        };
    }

    /// <summary>The lower edge of bin <paramref name="i"/> in ADU (edge(bins) is full scale).</summary>
    public static double Edge(int i, double s, int max, int bins = Bins) => s * (Math.Pow(1 + max / s, i / (double)bins) - 1);

    /// <summary>A bin's share of the pixels as its byte: 0 when empty, else 1…255 across <see cref="Decades"/> decades.</summary>
    internal static byte Quantise(double share) =>
        share <= 0 ? (byte)0 : (byte)Math.Clamp((int)Math.Round(255 * (1 + Math.Log10(share) / Decades)), 1, 255);

    /// <summary>The share a byte stands for (the middle of its step).</summary>
    public static double ShareOf(byte value) => value == 0 ? 0 : Math.Pow(10, Decades * (value / 255.0 - 1));

    private static double Share(long count, int n) => count == 0 ? 0 : Math.Max(1e-9, Math.Round(count / (double)n, 9));

    /// <summary>
    /// How many pixels have each value. Four tables taken in turn: neighbouring pixels of a sub mostly share a value,
    /// and adding to the same counter twice in a row makes the processor wait for the first add.
    /// </summary>
    private static int[] Count(ushort[] pixels, int n) {
        int[] a = new int[65536], b = new int[65536], c = new int[65536], d = new int[65536];
        var i = 0;
        for (; i + 4 <= n; i += 4) {
            a[pixels[i]]++;
            b[pixels[i + 1]]++;
            c[pixels[i + 2]]++;
            d[pixels[i + 3]]++;
        }
        for (; i < n; i++) {
            a[pixels[i]]++;
        }
        for (var v = 0; v < 65536; v++) {
            a[v] += b[v] + c[v] + d[v];
        }
        return a;
    }
}

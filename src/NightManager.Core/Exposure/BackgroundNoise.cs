namespace NightManager.Core.Exposure;

/// <summary>
/// The random noise in a frame's background, in the camera's own units (ADU). Measured from the difference between
/// neighbouring pixels of the same colour, so smooth light (nebulosity, gradients, vignetting) cancels out and only
/// pixel-to-pixel noise is left; a median of many small patches keeps stars out of it. Fast: a few hundred patches.
///
/// What a single frame can't tell apart from noise is the sensor's own pixel-to-pixel pattern: column offsets and each
/// pixel's fixed offset differ between neighbours just as noise does, so they are measured as noise in full (rows and
/// anything smooth cancel). In a light sub that pattern is a real part of the sub's pixel scatter; in a bias frame it
/// is not read noise. <see cref="PairNoise"/> measures read noise from two frames, where the pattern cancels.
///
/// Pixel values are whole numbers, and cameras with fewer than 16 bits save them in steps (12-bit: 16 ADU, 14-bit:
/// 4 ADU). A plain median of differences lands on a step, so the answer used to jump by half a step either way (5% at
/// 10 ADU on a 16-bit camera, a quarter on a 12-bit one at low gain). <see cref="Spread"/> reads the spread between
/// steps instead.
/// </summary>
public static class BackgroundNoise {
    internal const int Patch = 48;
    internal const int PatchesAcross = 16;
    internal const int PatchesDown = 12;

    /// <summary>Noise (1σ, ADU) and the median level (ADU), or null for a frame too small to measure.</summary>
    public static (double Noise, double Median)? Measure(ushort[] pixels, int width, int height, bool bayered) {
        // Colour sensors: one colour of the Bayer pattern (every other pixel both ways), so the pattern isn't "noise".
        var step = bayered ? 2 : 1;
        var planeWidth = width / step;
        var planeHeight = height / step;
        if (planeWidth < Patch * 2 || planeHeight < Patch * 2 || pixels.Length < width * height) {
            return null;
        }

        var noises = new List<double>(PatchesAcross * PatchesDown);
        var medians = new List<double>(PatchesAcross * PatchesDown);
        var diffs = new double[Patch * (Patch - 1)];
        var values = new double[Patch * Patch];
        for (var py = 0; py < PatchesDown; py++) {
            for (var px = 0; px < PatchesAcross; px++) {
                var x0 = (int)((planeWidth - Patch) * (px + 0.5) / PatchesAcross);
                var y0 = (int)((planeHeight - Patch) * (py + 0.5) / PatchesDown);
                int d = 0, v = 0;
                for (var y = 0; y < Patch; y++) {
                    var row = (y0 + y) * step * width;
                    for (var x = 0; x < Patch; x++) {
                        var value = pixels[row + (x0 + x) * step];
                        values[v++] = value;
                        if (x > 0) {
                            diffs[d++] = value - pixels[row + (x0 + x - 1) * step];
                        }
                    }
                }
                var median = Median(values, v);
                // Saturated patches (a bright star filling it) say nothing about the background.
                if (median >= 65000) {
                    continue;
                }
                medians.Add(median);
                // A difference of two pixels has √2 × the noise of one.
                noises.Add(Spread(diffs, d) / Math.Sqrt(2));
            }
        }
        if (noises.Count < 10) {
            return null;
        }
        return (Median(noises.ToArray(), noises.Count), Median(medians.ToArray(), medians.Count));
    }

    /// <summary>
    /// The patches of a frame that <see cref="PairNoise"/> compares (every pixel of each patch, about 0.9 MB whatever the
    /// frame's size), so the first frame of a pair needn't be kept whole while waiting for the second. Null for a frame
    /// too small to measure.
    /// </summary>
    public static FramePatches? Sample(ushort[] pixels, int width, int height) {
        if (width < Patch * 2 || height < Patch * 2 || pixels.Length < width * height) {
            return null;
        }
        var values = new ushort[PatchesAcross * PatchesDown * Patch * Patch];
        var v = 0;
        for (var py = 0; py < PatchesDown; py++) {
            for (var px = 0; px < PatchesAcross; px++) {
                var x0 = (int)((width - Patch) * (px + 0.5) / PatchesAcross);
                var y0 = (int)((height - Patch) * (py + 0.5) / PatchesDown);
                for (var y = 0; y < Patch; y++) {
                    Array.Copy(pixels, (y0 + y) * width + x0, values, v, Patch);
                    v += Patch;
                }
            }
        }
        return new FramePatches(width, height, values);
    }

    /// <summary>
    /// Read noise (1σ, ADU) from two frames taken with the same camera settings: the same pixel in both carries the same
    /// fixed pattern (column and row offsets, each pixel's own offset, hot pixels, amplifier glow), so their difference
    /// holds only what changed between them, the random noise of two reads: σ_read = σ(difference) / √2. A level shift
    /// between the frames cancels too (the spread is taken about each patch's own middle). Null when the frames don't
    /// match in size, are too alike to be two exposures, or too few patches are usable.
    /// </summary>
    public static double? PairNoise(FramePatches first, FramePatches second) {
        if (first.Width != second.Width || first.Height != second.Height || first.Values.Length != second.Values.Length) {
            return null;
        }
        const int perPatch = Patch * Patch;
        var noises = new List<double>(PatchesAcross * PatchesDown);
        var diffs = new double[perPatch];
        var levels = new double[perPatch];
        for (var p = 0; p < PatchesAcross * PatchesDown; p++) {
            var start = p * perPatch;
            for (var i = 0; i < perPatch; i++) {
                diffs[i] = first.Values[start + i] - second.Values[start + i];
                levels[i] = first.Values[start + i];
            }
            if (Median(levels, perPatch) >= 65000) {
                continue;
            }
            var spread = Spread(diffs, perPatch);
            if (spread > 0) {
                noises.Add(spread / Math.Sqrt(2));
            }
        }
        // Mostly identical patches: the same file twice, or frames with no noise in them (not a camera's).
        if (noises.Count < PatchesAcross * PatchesDown / 2) {
            return null;
        }
        return Median(noises.ToArray(), noises.Count);
    }

    /// <summary>Read noise from two whole frames (see <see cref="PairNoise(FramePatches, FramePatches)"/>).</summary>
    public static double? PairNoise(ushort[] first, ushort[] second, int width, int height) =>
        Sample(first, width, height) is { } a && Sample(second, width, height) is { } b ? PairNoise(a, b) : null;

    /// <summary>
    /// A robust 1σ of whole-number values, from the two quartiles (so stars and hot pixels in the tails don't count),
    /// made for values that come in steps (1 ADU for a 16-bit camera, 16 for a 12-bit one). Between two neighbouring
    /// values the share of the data below is known exactly, so the spread is read there rather than at a quartile that
    /// has to be guessed inside a step: with a share F_a below edge a (nearest a quarter) and F_b below edge b (nearest
    /// three quarters), a normal spread has σ = (b − a) / (z(F_b) − z(F_a)). For fine steps this is the interquartile
    /// range over 1.349, the same as 1.4826 × the median absolute deviation. Rounding to a step adds step²/12 of
    /// variance to what was saved; it is added back, so the result is the scatter of the values as saved.
    /// Reorders the array. 0 when there's nothing to measure.
    /// </summary>
    internal static double Spread(double[] values, int count) {
        if (count < 8) {
            return 0;
        }
        Array.Sort(values, 0, count);
        long step = 0;
        // The edges (halfway between neighbouring distinct values) whose share below is nearest ¼ and ¾.
        int lower = -1, upper = -1;
        for (var i = 1; i < count; i++) {
            if (values[i] == values[i - 1]) {
                continue;
            }
            if (step != 1) {
                step = Gcd(step, (long)Math.Round(values[i] - values[i - 1]));
            }
            if (lower < 0 || Math.Abs(i - 0.25 * count) < Math.Abs(lower - 0.25 * count)) lower = i;
            if (upper < 0 || Math.Abs(i - 0.75 * count) <= Math.Abs(upper - 0.75 * count)) upper = i;
        }
        if (lower < 0) {
            return 0;
        }
        if (lower == upper) {
            // Two values only (noise far below a step): no quartiles to speak of, so the plain scatter.
            double sum = 0, squares = 0;
            for (var i = 0; i < count; i++) {
                sum += values[i];
                squares += values[i] * values[i];
            }
            return Math.Sqrt(Math.Max(0, squares / count - sum / count * (sum / count)));
        }
        double a = (values[lower - 1] + values[lower]) / 2, b = (values[upper - 1] + values[upper]) / 2;
        var sigma = (b - a) / (NormalQuantile((double)upper / count) - NormalQuantile((double)lower / count));
        return Math.Sqrt(sigma * sigma + step * step / 12.0);
    }

    /// <summary>The standard normal's quantile function (P. J. Acklam's rational approximation, good to 1e-9).</summary>
    internal static double NormalQuantile(double p) {
        double[] a = [-3.969683028665376e+01, 2.209460984245205e+02, -2.759285104469687e+02, 1.383577518672690e+02, -3.066479806614716e+01, 2.506628277459239e+00];
        double[] b = [-5.447609879822406e+01, 1.615858368580409e+02, -1.556989798598866e+02, 6.680131188771972e+01, -1.328068155288572e+01];
        double[] c = [-7.784894002430293e-03, -3.223964580411365e-01, -2.400758277161838e+00, -2.549732539343734e+00, 4.374664141464968e+00, 2.938163982698783e+00];
        double[] d = [7.784695709041462e-03, 3.224671290700398e-01, 2.445134137142996e+00, 3.754408661907416e+00];
        const double low = 0.02425;
        if (p <= 0) return double.NegativeInfinity;
        if (p >= 1) return double.PositiveInfinity;
        if (p < low) {
            var q = Math.Sqrt(-2 * Math.Log(p));
            return (((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
        }
        if (p > 1 - low) {
            var q = Math.Sqrt(-2 * Math.Log(1 - p));
            return -(((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
        }
        var r = (p - 0.5) * (p - 0.5);
        return (((((a[0] * r + a[1]) * r + a[2]) * r + a[3]) * r + a[4]) * r + a[5]) * (p - 0.5) / (((((b[0] * r + b[1]) * r + b[2]) * r + b[3]) * r + b[4]) * r + 1);
    }

    private static long Gcd(long a, long b) {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0) {
            (a, b) = (b, a % b);
        }
        return a;
    }

    private static double Median(double[] values, int count) {
        Array.Sort(values, 0, count);
        return count % 2 == 1 ? values[count / 2] : (values[count / 2 - 1] + values[count / 2]) / 2;
    }
}

/// <summary>A frame's sampled patches for <see cref="BackgroundNoise.PairNoise(FramePatches, FramePatches)"/>.</summary>
public sealed record FramePatches(int Width, int Height, ushort[] Values);

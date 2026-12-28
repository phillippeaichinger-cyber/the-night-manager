using System.Numerics;
using NightManager.Core.Analysis.DualBand;

namespace NightManager.Core.Analysis;

/// <summary>One plane's target signal: ADU per 2×2-binned pixel, background-subtracted (docs/SNR-OUTLOOK.md §10.1).</summary>
public sealed record TargetSignalPlane(double Faint, double Bright, double Sigma, double Sky);

/// <summary>
/// A light frame's target signal. <see cref="Faint"/>, <see cref="Bright"/>, <see cref="Sigma"/> and <see cref="Sky"/> are
/// on the 2×2 mean (on a colour sensor the superpixel (R+G1+G2+B)/4). On a Bayer frame <see cref="Pattern"/> is the
/// pattern at the frame's pixel (0,0) with the camera's offsets applied, and R/G/B are each colour's own plane (one
/// pixel per 2×2 cell; G the mean of the two greens), ranked and measured on their own.
/// </summary>
public sealed record TargetSignalResult {
    public required double Faint { get; init; }
    public required double Bright { get; init; }
    public required double Sigma { get; init; }
    public required double Sky { get; init; }
    public string? Pattern { get; init; }
    public TargetSignalPlane? R { get; init; }
    public TargetSignalPlane? G { get; init; }
    public TargetSignalPlane? B { get; init; }
}

/// <summary>How the background is taken off before the blocks are ranked.</summary>
public enum TargetBackground {
    /// <summary>2nd-order 2-D polynomial (6 terms) fitted to the background blocks and subtracted.</summary>
    Quadratic,
    /// <summary>A plane (1, u, v): a gradient only, no vignetting.</summary>
    Plane,
    /// <summary>No flatten: the sky is one number for the frame.</summary>
    None,
}

/// <summary>
/// Single-frame target signal, "x16u" (split-half, 16×16 blocks, stars kept)
/// on a background-flattened 2×2 bin:
/// <list type="number">
/// <item>2×2 bin, mean of 4. Only blocks away from a 5 % edge on every side are used.</item>
/// <item>Flatten (default <see cref="TargetBackground.Quadratic"/>): block medians; a 2nd-order 2-D polynomial (6 terms)
/// fitted to the blocks at or below the 40th percentile, the pick redone 3× on the fit's residuals (a strong gradient's
/// far side is background too), then 3 rounds of 3σ clip and refit; the fit is subtracted from every pixel and its
/// median added back. That median is the sky.</item>
/// <item>Per block, the median of its even checkerboard half and of its odd half. Symmetric split: blocks ranked on
/// one half and measured on the other, both ways round, averaged; faint = mean of (measured − sky) over ranks 75–90 %,
/// bright over 95–99 %. Ranking and measuring on different pixels keeps noise from picking itself.</item>
/// <item>σ per binned pixel: neighbour differences |b[x] − b[x+1]| (every 3rd row and column, before flattening) in the
/// background blocks (level at or below the 40th percentile), median × 1.4826 / √2, interpolated within the value step:
/// the sky's noise only (the server adds the target's own shot noise from the signal).</item>
/// </list>
/// Pure .NET, no NINA types; single-threaded on mono; a Bayer frame's four planes run side by side. About 80 ms for a
/// 26 MP mono frame on the dev PC (TargetSignalTests.Timing_26MP), budget 150 ms.
/// </summary>
public static class TargetSignal {
    /// <summary>The background removal the plugin sends (chosen on real frames: docs/SNR-OUTLOOK.md §10.1 as built).</summary>
    public const TargetBackground DefaultBackground = TargetBackground.Quadratic;
    internal const int Block = 16;
    /// <summary>Smaller than this (after the 2×2 bin) on either side, nothing is reported.</summary>
    internal const int MinBinnedSide = 256;
    /// <summary>The flatten fits at most this many blocks (evenly strided); a 26 MP frame has ~25,000.</summary>
    private const int MaxFitBlocks = 6000;
    /// <summary>Background re-picks on the fit's residuals, then 3σ clip-and-refit rounds.</summary>
    private const int RePicks = 3, Clips = 3;

    /// <summary>
    /// Measures one raw frame (row-major, top-down). <paramref name="cfa"/>: the Bayer layout of an unbinned colour frame
    /// (adds per-colour planes); null for mono, or when the pattern isn't known. Null when the frame is too small or the
    /// fit fails.
    /// </summary>
    public static TargetSignalResult? Measure(ushort[] pixels, int width, int height, CfaLayout? cfa = null, TargetBackground background = DefaultBackground) =>
        MeasureAny(pixels, width, height, cfa, background);

    /// <inheritdoc cref="Measure(ushort[], int, int, CfaLayout?, TargetBackground)"/>
    public static TargetSignalResult? Measure(float[] pixels, int width, int height, CfaLayout? cfa = null, TargetBackground background = DefaultBackground) =>
        MeasureAny(pixels, width, height, cfa, background);

    private static TargetSignalResult? MeasureAny<T>(T[] pixels, int width, int height, CfaLayout? cfa, TargetBackground background) where T : unmanaged, INumberBase<T> {
        if (pixels is null || width < 2 * MinBinnedSide || height < 2 * MinBinnedSide || pixels.Length < (long)width * height) {
            return null;
        }
        int w = width / 2, h = height / 2;
        var integer = typeof(T) == typeof(ushort);
        var mean = Bin(pixels, width, w, h);
        TargetSignalPlane? r = null, g = null, b = null, m;
        if (cfa is not null) {
            // The superpixel and the three colours, side by side (~the time of one plane on an 8-core PC).
            var planes = ColourPlanes(pixels, width, w, h, cfa).Prepend(mean).ToArray();
            var results = new TargetSignalPlane?[4];
            // Value steps: the 2×2 mean, R, the greens' mean, B (integer frames only).
            double[] steps = integer ? [0.25, 1, 0.5, 1] : [0, 0, 0, 0];
            // At most half the PC's cores: NINA is saving this frame and the other analyses run alongside.
            Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) }, c => results[c] = MeasurePlane(planes[c], w, h, background, steps[c]));
            (m, r, g, b) = (results[0], results[1], results[2], results[3]);
        } else {
            m = MeasurePlane(mean, w, h, background, integer ? 0.25 : 0);
        }
        if (m is null) {
            return null;
        }
        var colour = cfa is not null && r is not null && g is not null && b is not null;
        return new TargetSignalResult {
            Faint = m.Faint, Bright = m.Bright, Sigma = m.Sigma, Sky = m.Sky,
            Pattern = cfa is null ? null : PatternAtOrigin(cfa),
            R = colour ? r : null, G = colour ? g : null, B = colour ? b : null,
        };
    }

    /// <summary>The pattern a reader with no offsets would use: the colours of the frame's cell at (0,0).</summary>
    internal static string PatternAtOrigin(CfaLayout cfa) {
        var letters = new char[4];
        for (var i = 0; i < 4; i++) letters[i] = "RGB"[cfa.ColourAtDisplay(i & 1, i >> 1)];
        return new string(letters);
    }

    private static float[] Bin<T>(T[] p, int width, int w, int h) where T : unmanaged, INumberBase<T> {
        var b = new float[w * h];
        for (var y = 0; y < h; y++) {
            int r0 = 2 * y * width, r1 = r0 + width, o = y * w;
            for (var x = 0; x < w; x++) {
                var i = 2 * x;
                var s = 0.25f * (float.CreateTruncating(p[r0 + i]) + float.CreateTruncating(p[r0 + i + 1]) + float.CreateTruncating(p[r1 + i]) + float.CreateTruncating(p[r1 + i + 1]));
                b[o + x] = float.IsFinite(s) ? s : 0; // a float frame's NaN would stall the selects
            }
        }
        return b;
    }

    /// <summary>R, G (mean of the two greens) and B planes, one value per 2×2 cell starting at (0,0).</summary>
    private static float[][] ColourPlanes<T>(T[] p, int width, int w, int h, CfaLayout cfa) where T : unmanaged, INumberBase<T> {
        // Which of the cell's four positions (0 top-left, 1 top-right, 2 bottom-left, 3 bottom-right) holds each colour.
        int red = -1, blue = -1, g1 = -1, g2 = -1;
        for (var i = 0; i < 4; i++) {
            switch (cfa.ColourAtDisplay(i & 1, i >> 1)) {
                case 0: red = i; break;
                case 2: blue = i; break;
                default: if (g1 < 0) g1 = i; else g2 = i; break;
            }
        }
        var planes = new[] { new float[w * h], new float[w * h], new float[w * h] };
        Span<int> offset = stackalloc int[4];
        offset[0] = 0; offset[1] = 1; offset[2] = width; offset[3] = width + 1;
        int or = offset[red], ob = offset[blue], og1 = offset[g1], og2 = offset[g2];
        for (var y = 0; y < h; y++) {
            int row = 2 * y * width, o = y * w;
            for (var x = 0; x < w; x++) {
                var i = row + 2 * x;
                planes[0][o + x] = float.CreateTruncating(p[i + or]);
                planes[1][o + x] = 0.5f * (float.CreateTruncating(p[i + og1]) + float.CreateTruncating(p[i + og2]));
                planes[2][o + x] = float.CreateTruncating(p[i + ob]);
            }
        }
        return planes;
    }

    /// <summary>Steps 2–4 on one binned plane (modified in place when flattened). Null when too small or the fit fails.</summary>
    /// <param name="step">The plane's value step (0.25 for a 2×2 mean of integers, 0.5 for two greens, 1 for one pixel; 0
    /// when not quantised): the noise median is interpolated within it.</param>
    internal static TargetSignalPlane? MeasurePlane(float[] b, int w, int h, TargetBackground background = DefaultBackground, double step = 0) {
        if (w < MinBinnedSide || h < MinBinnedSide || b.Length < w * h) {
            return null;
        }
        // The blocks away from a 5 % edge on every side (as the reference): vignetting, stacking edges, amp glow.
        int nbx = w / Block, nby = h / Block;
        int bx0 = w / 20 / Block, bx1 = Math.Min(nbx, (w - w / 20) / Block);
        int by0 = h / 20 / Block, by1 = Math.Min(nby, (h - h / 20) / Block);
        var blocks = new List<(int Bx, int By)>();
        for (var by = by0; by < by1; by++) {
            for (var bx = bx0; bx < bx1; bx++) blocks.Add((bx, by));
        }
        var n = blocks.Count;
        if (n < 200) return null;
        var scratch = new float[Block * Block];

        // σ per pixel from neighbouring pixels' differences (every 3rd row and column, as the reference's sigma_s),
        // taken now, before flattening, and kept per block: only the background blocks' count (step 4).
        var (diffs, diffBlock) = NeighbourDiffs(b, w, blocks);

        // 2. Flatten. Afterwards the background is at the fit's median everywhere: that is the sky.
        var fitSky = double.NaN;
        if (background != TargetBackground.None) {
            var terms = background == TargetBackground.Plane ? 3 : 6;
            var stride = Math.Max(1, (int)Math.Ceiling((double)n / MaxFitBlocks));
            var m = (n + stride - 1) / stride;
            var med = new double[m];
            var u = new double[m];
            var v = new double[m];
            for (var k = 0; k < m; k++) {
                var (bx, by) = blocks[k * stride];
                med[k] = BlockMedian(b, w, bx, by, scratch);
                (u[k], v[k]) = (Norm(bx * Block + Block / 2.0, w), Norm(by * Block + Block / 2.0, h));
            }
            var use = new bool[m];
            var p40 = Percentile(med, 0.40);
            for (var k = 0; k < m; k++) use[k] = med[k] <= p40;
            if (Fit(u, v, med, use, terms) is not { } coef) return null;
            // Re-pick the background on the residuals (a strong gradient's far side is background too), until it settles.
            var res = new double[m];
            for (var pass = 0; pass < RePicks; pass++) {
                for (var k = 0; k < m; k++) res[k] = med[k] - Poly(coef, u[k], v[k]);
                var r40 = Percentile(res, 0.40);
                for (var k = 0; k < m; k++) use[k] = res[k] <= r40;
                if (Fit(u, v, med, use, terms) is not { } next) return null;
                coef = next;
            }
            // Then a 3σ clip over every block (σ robust, from the chosen blocks' residuals) and refit, repeated: the lowest
            // 40 % sit below the true background by a fraction of σ, the clipped set doesn't.
            for (var pass = 0; pass < Clips; pass++) {
                for (var k = 0; k < m; k++) res[k] = med[k] - Poly(coef, u[k], v[k]);
                var chosen = res.Where((_, k) => use[k]).ToArray();
                var centre = Percentile(chosen, 0.5);
                var spread = 1.4826 * Percentile(chosen.Select(x => Math.Abs(x - centre)).ToArray(), 0.5);
                if (!(spread > 0)) break;
                for (var k = 0; k < m; k++) use[k] = Math.Abs(res[k] - centre) <= 3 * spread;
                if (Fit(u, v, med, use, terms) is not { } next) break;
                coef = next;
            }
            var fitValues = new double[m];
            for (var k = 0; k < m; k++) fitValues[k] = Poly(coef, u[k], v[k]);
            fitSky = Percentile(fitValues, 0.5);
            Subtract(b, w, h, coef, fitSky);
        }

        // 3. Per block: median of all its pixels, of the even checkerboard half and of the odd half.
        var all = new double[n];
        var even = new double[n];
        var odd = new double[n];
        var half = new float[Block * Block / 2];
        var half2 = new float[Block * Block / 2];
        for (var i = 0; i < n; i++) {
            var (bx, by) = blocks[i];
            int ne = 0, no = 0;
            for (var y = by * Block; y < by * Block + Block; y++) {
                var row = y * w;
                for (var x = bx * Block; x < bx * Block + Block; x++) {
                    var p = b[row + x];
                    if (((x + y) & 1) == 0) half[ne++] = p; else half2[no++] = p;
                }
            }
            even[i] = Median(half);
            odd[i] = Median(half2);
            // The block's level: the two halves' medians averaged (≈ its median, without a third select).
            all[i] = 0.5 * (even[i] + odd[i]);
        }
        // Sky: flattened, the fit's median (the 3σ-clipped background, unbiased); not flattened, the median of the block
        // levels at or below their 40th percentile (the reference's whole-frame background has no closer match here).
        var sky = background == TargetBackground.None ? Percentile(all, 0.5, upTo: Percentile(all, 0.40)) : fitSky;
        // Symmetric split: ranked on one half, measured on the other, both ways round, averaged.
        var byEven = Enumerable.Range(0, n).ToArray();
        Array.Sort(even.ToArray(), byEven);
        var byOdd = Enumerable.Range(0, n).ToArray();
        Array.Sort(odd.ToArray(), byOdd);
        double SetMean(int[] order, double[] measure, double from, double to) {
            int i0 = (int)(from * n), i1 = Math.Max(i0 + 1, (int)(to * n));
            double sum = 0;
            for (var i = i0; i < i1; i++) sum += measure[order[i]] - sky;
            return sum / (i1 - i0);
        }
        var faint = 0.5 * (SetMean(byEven, odd, 0.75, 0.90) + SetMean(byOdd, even, 0.75, 0.90));
        var bright = 0.5 * (SetMean(byEven, odd, 0.95, 0.99) + SetMean(byOdd, even, 0.95, 0.99));

        // 4. σ: the background blocks' (at or below the 40th percentile) neighbour differences, so it is the sky's noise
        //    alone (the target's own shot noise is added by the server from the signal); stars and gradients barely
        //    change from one pixel to the next.
        var bg40 = Percentile(all, 0.40);
        var isBg = new bool[n];
        for (var i = 0; i < n; i++) isBg[i] = all[i] <= bg40;
        var kept = 0;
        for (var i = 0; i < diffs.Length; i++) {
            if (isBg[diffBlock[i]]) diffs[kept++] = diffs[i];
        }
        var sigma = kept < 1000 ? double.NaN : DiffSigma(diffs.AsSpan(0, kept), step);

        if (!double.IsFinite(faint) || !double.IsFinite(bright) || !double.IsFinite(sky) || !double.IsFinite(sigma) || sigma <= 0) {
            return null;
        }
        return new TargetSignalPlane(faint, bright, sigma, sky);
    }

    /// <summary>|b[x] − b[x+1]| on every 3rd row and column inside the blocks, with the block (index into blocks) of each.</summary>
    private static (float[] Diffs, int[] Block) NeighbourDiffs(float[] b, int w, List<(int Bx, int By)> blocks) {
        var per = ((Block + 2) / 3) * ((Block - 1 + 2) / 3);
        var diffs = new float[blocks.Count * per];
        var owner = new int[diffs.Length];
        var n = 0;
        for (var i = 0; i < blocks.Count; i++) {
            var (bx, by) = blocks[i];
            for (var y = by * Block; y < by * Block + Block; y += 3) {
                var row = y * w;
                for (var x = bx * Block; x < bx * Block + Block - 1; x += 3) {
                    diffs[n] = Math.Abs(b[row + x] - b[row + x + 1]);
                    owner[n++] = i;
                }
            }
        }
        return (diffs[..n], owner[..n]);
    }

    /// <summary>
    /// 1σ per pixel from neighbour differences: their median × 1.4826 / √2, the median interpolated within the value
    /// step (a binned frame's differences come in quarter-ADU steps: a coarse median otherwise). Reorders the span.
    /// </summary>
    internal static double DiffSigma(Span<float> span, double step) {
        var n = span.Length;
        var zeros = 0;
        foreach (var d in span) if (d == 0) zeros++;
        // Half the neighbours identical: no noise to measure (a synthetic or saturated frame).
        if (zeros * 2 >= n) return double.NaN;
        double median = Select(span, n / 2);
        if (step > 0) {
            // Grouped median: the values within half a step of the median value are spread evenly over that step.
            float lo = (float)(median - step / 2), hi = (float)(median + step / 2);
            int below = 0, within = 0;
            foreach (var d in span) {
                if (d < lo) below++;
                else if (d <= hi) within++;
            }
            if (within > 0) {
                // Differences of 0 only fill the upper half of their step (|d| ≥ 0).
                var floor = Math.Max(0, median - step / 2);
                var width = median - step / 2 < 0 ? step / 2 : step;
                median = floor + width * Math.Clamp((n / 2.0 - below) / within, 0, 1);
            }
        }
        return 1.4826 * median / Math.Sqrt(2);
    }

    private static double Norm(double pos, int size) => (pos - size / 2.0) / (size / 2.0);

    private static double Poly(double[] c, double u, double v) => c[0] + c[1] * u + c[2] * v + c[3] * u * u + c[4] * u * v + c[5] * v * v;

    /// <summary>
    /// Least squares of the first <paramref name="terms"/> of 1, u, v, u², uv, v² (3: a plane, 6: the quadratic) on the
    /// chosen points; the other coefficients are 0. Null when too few or singular.
    /// </summary>
    private static double[]? Fit(double[] u, double[] v, double[] z, bool[] use, int terms) {
        var a = new double[terms, terms + 1];
        Span<double> t = stackalloc double[6];
        var count = 0;
        for (var k = 0; k < z.Length; k++) {
            if (!use[k]) continue;
            count++;
            t[0] = 1; t[1] = u[k]; t[2] = v[k]; t[3] = u[k] * u[k]; t[4] = u[k] * v[k]; t[5] = v[k] * v[k];
            for (var i = 0; i < terms; i++) {
                for (var j = 0; j < terms; j++) a[i, j] += t[i] * t[j];
                a[i, terms] += t[i] * z[k];
            }
        }
        if (count < 12) return null;
        for (var col = 0; col < terms; col++) {
            var pivot = col;
            for (var r = col + 1; r < terms; r++) if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col])) pivot = r;
            if (Math.Abs(a[pivot, col]) < 1e-12 * count) return null;
            for (var j = 0; j <= terms; j++) (a[col, j], a[pivot, j]) = (a[pivot, j], a[col, j]);
            for (var r = 0; r < terms; r++) {
                if (r == col) continue;
                var f = a[r, col] / a[col, col];
                for (var j = col; j <= terms; j++) a[r, j] -= f * a[col, j];
            }
        }
        var c = new double[6];
        for (var i = 0; i < terms; i++) c[i] = a[i, terms] / a[i, i];
        return c.All(double.IsFinite) ? c : null;
    }

    /// <summary>b −= fit − fitMedian, every pixel; the quadratic in x is evaluated per row.</summary>
    private static void Subtract(float[] b, int w, int h, double[] c, double fitMedian) {
        for (var y = 0; y < h; y++) {
            var vv = Norm(y + 0.5, h);
            // fit(u) = A + B·u + C·u² on this row.
            double a0 = c[0] + c[2] * vv + c[5] * vv * vv - fitMedian, a1 = c[1] + c[4] * vv, a2 = c[3];
            var row = y * w;
            for (var x = 0; x < w; x++) {
                var uu = (x + 0.5 - w / 2.0) / (w / 2.0);
                b[row + x] -= (float)(a0 + uu * (a1 + uu * a2));
            }
        }
    }

    private static double BlockMedian(float[] b, int w, int bx, int by, float[] scratch) {
        var i = 0;
        for (var y = by * Block; y < by * Block + Block; y++) {
            Array.Copy(b, y * w + bx * Block, scratch, i, Block);
            i += Block;
        }
        return Median(scratch);
    }

    /// <summary>Median of an even-length buffer (reordered): mean of the two middle values.</summary>
    private static double Median(float[] values) {
        var span = values.AsSpan();
        var k = span.Length / 2;
        var upper = Select(span, k);
        // After Select, everything left of k is ≤ upper: the lower middle is their maximum.
        var lower = span[0];
        for (var i = 1; i < k; i++) if (span[i] > lower) lower = span[i];
        return 0.5 * (lower + upper);
    }

    /// <summary>The k-th smallest (0-based), quickselect in place.</summary>
    internal static float Select(Span<float> a, int k) {
        int lo = 0, hi = a.Length - 1;
        while (hi > lo) {
            // Median of three as the pivot.
            var mid = lo + (hi - lo) / 2;
            if (a[mid] < a[lo]) (a[mid], a[lo]) = (a[lo], a[mid]);
            if (a[hi] < a[lo]) (a[hi], a[lo]) = (a[lo], a[hi]);
            if (a[hi] < a[mid]) (a[hi], a[mid]) = (a[mid], a[hi]);
            var pivot = a[mid];
            int i = lo, j = hi;
            while (i <= j) {
                while (a[i] < pivot) i++;
                while (a[j] > pivot) j--;
                if (i <= j) {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }
            if (k <= j) hi = j;
            else if (k >= i) lo = i;
            else return a[k];
        }
        return a[k];
    }

    /// <summary>Percentile q (0–1, nearest rank) of the values, optionally only those ≤ <paramref name="upTo"/>.</summary>
    private static double Percentile(double[] values, double q, double upTo = double.PositiveInfinity) {
        var sorted = (double.IsPositiveInfinity(upTo) ? values.ToArray() : values.Where(x => x <= upTo).ToArray());
        if (sorted.Length == 0) return double.NaN;
        Array.Sort(sorted);
        return sorted[Math.Clamp((int)(q * (sorted.Length - 1) + 0.5), 0, sorted.Length - 1)];
    }
}

using System.Globalization;
using NightManager.Core.Analysis.Optics;

namespace NightManager.Core.Analysis.DualBand;

/// <summary>One of the measured sub-images of a split colour frame.</summary>
public enum CfaChannel {
    /// <summary>Red pixels: Hα.</summary>
    R,
    /// <summary>Both green pixels averaged: most of [O III].</summary>
    G,
    /// <summary>Blue pixels: the rest of [O III].</summary>
    B,
    /// <summary>Both greens and the blue averaged: [O III] at its best signal-to-noise without knowing the filter.</summary>
    Oiii,
}

/// <summary>
/// A raw frame split by pixel colour, every plane half size (one value per 2×2 cell), top row first. A plane that was
/// not asked for (<see cref="DualBandAnalyzer.Split"/>'s <c>planes</c>) is empty.
/// </summary>
public sealed class CfaSplit {
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required float[] R { get; init; }
    public required float[] G { get; init; }
    public required float[] B { get; init; }
    public required float[] Oiii { get; init; }

    public float[] Plane(CfaChannel c) => c switch {
        CfaChannel.R => R,
        CfaChannel.G => G,
        CfaChannel.B => B,
        _ => Oiii,
    };
}

/// <summary>One channel's measurements. Sizes in half-size pixels (two sensor pixels each).</summary>
public sealed record ChannelMeasure {
    public required CfaChannel Channel { get; init; }
    /// <summary>Sky level: sigma-clipped median (3σ, iterated).</summary>
    public required double Background { get; init; }
    /// <summary>Per-pixel noise from neighbouring pixels' differences.</summary>
    public required double Noise { get; init; }
    /// <summary>Mean absolute deviation from the median, over every pixel (stars and nebula included).</summary>
    public required double MeanDeviation { get; init; }
    /// <summary>(mean deviation / noise)², the form of PixInsight's SNRWeight: about 0.64 for pure noise.</summary>
    public required double SnrWeight { get; init; }
    /// <summary>Median signal-to-noise of the brightest stars: the channel's score.</summary>
    public double? StarSnr { get; init; }
    /// <summary>Stars found.</summary>
    public required int Stars { get; init; }
    public double? Hfr { get; init; }
    public double? Fwhm { get; init; }
    public double? Eccentricity { get; init; }
    /// <summary>Stars the size and shape medians come from.</summary>
    public int Measured { get; init; }
}

/// <summary>How far a channel's score can be trusted, and why not.</summary>
public sealed record ChannelTrust(bool Trusted, IReadOnlyList<string> Reasons);

/// <summary>When a channel is too weak to grade by. First guesses.</summary>
public sealed record TrustRules {
    public int MinStars { get; init; } = 20;
    public double MinStarSnr { get; init; } = 15;
    /// <summary>Below this the channel is essentially noise (pure noise reads 0.64).</summary>
    public double MinSnrWeight { get; init; } = 0.75;
}

/// <summary>A sub's per-channel measurements and its two scores.</summary>
public sealed record DualBandMeasurement {
    public required CfaLayout Layout { get; init; }
    /// <summary>Half-size image size.</summary>
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required IReadOnlyList<ChannelMeasure> Channels { get; init; }
    public required ChannelTrust HaTrust { get; init; }
    public required ChannelTrust OiiiTrust { get; init; }

    public ChannelMeasure? Channel(CfaChannel c) => Channels.FirstOrDefault(m => m.Channel == c);
    public ChannelMeasure Ha => Channel(CfaChannel.R)!;
    public ChannelMeasure Oiii => Channel(CfaChannel.Oiii)!;
    /// <summary>Hα score: the red channel's median star signal-to-noise.</summary>
    public double? HaScore => Ha.StarSnr;
    /// <summary>[O III] score: the combined green+blue channel's median star signal-to-noise.</summary>
    public double? OiiiScore => Oiii.StarSnr;
}

/// <summary>
/// Grading one-shot-colour subs taken through a dual-band filter (Hα + [O III]) channel by channel. Through such a
/// filter a Bayer sensor's red pixels see almost only Hα and its green and blue pixels almost only [O III], so the
/// raw mosaic is split by pixel colour without debayering: half-size R (Hα), G (the two greens averaged), B, and
/// OIII (both greens and the blue averaged). Each plane gets a robust sky level, its pixel noise (differences of
/// neighbours, with a median that sees between a 12/14-bit camera's steps), an SNR weight, and the plugin's own star
/// finder and shape measurement (<see cref="OpticsAnalyzer"/>) on the plane with its large-scale light taken off.
/// Pure .NET, no NINA types; measurement only, nothing here grades.
/// </summary>
public static class DualBandAnalyzer {
    /// <summary>Mesh size for <see cref="Flatten"/>, half-size pixels: big against stars, small against nebulae and gradients.</summary>
    public const int FlattenCell = 32;
    /// <summary>Stars whose signal-to-noise makes the score: the brightest this many (by peak).</summary>
    private const int ScoreStars = 50;
    /// <summary>Stars kept for measuring (all are counted).</summary>
    private const int MaxStars = 20_000;

    /// <summary>
    /// Splits a raw frame by pixel colour (no interpolation). An odd last row or column is dropped. <paramref name="planes"/>:
    /// the planes to fill (default all four); the others are left empty, saving their memory.
    /// </summary>
    public static CfaSplit Split(ushort[] pixels, int width, int height, CfaLayout layout, IReadOnlyCollection<CfaChannel>? planes = null) {
        int w = width / 2, h = height / 2, n = w * h;
        float[] Plane(CfaChannel c) => planes is null || planes.Contains(c) ? new float[n] : [];
        float[] r = Plane(CfaChannel.R), g = Plane(CfaChannel.G), b = Plane(CfaChannel.B), o = Plane(CfaChannel.Oiii);
        bool wantR = r.Length > 0, wantG = g.Length > 0, wantB = b.Length > 0, wantO = o.Length > 0;
        Span<float> sum = stackalloc float[3];
        Span<int> count = stackalloc int[3];
        for (var cy = 0; cy < h; cy++) {
            for (var cx = 0; cx < w; cx++) {
                sum.Clear();
                count.Clear();
                for (var k = 0; k < 4; k++) {
                    int x = 2 * cx + (k & 1), y = 2 * cy + (k >> 1);
                    var c = layout.ColourAtDisplay(x, y);
                    var stored = layout.RowOrder == RowOrder.TopDown ? y : height - 1 - y;
                    sum[c] += pixels[(long)stored * width + x];
                    count[c]++;
                }
                var i = cy * w + cx;
                if (wantR) r[i] = sum[0] / Math.Max(1, count[0]);
                if (wantG) g[i] = sum[1] / Math.Max(1, count[1]);
                if (wantB) b[i] = sum[2] / Math.Max(1, count[2]);
                if (wantO) o[i] = (sum[1] + sum[2]) / Math.Max(1, count[1] + count[2]);
            }
        }
        return new CfaSplit { Width = w, Height = h, R = r, G = g, B = b, Oiii = o };
    }

    /// <summary>
    /// Splits and measures a raw frame. <paramref name="channels"/>: which planes to measure (default Hα and [O III]
    /// only, what the grade needs; tests measure all four).
    /// </summary>
    public static DualBandMeasurement? Measure(ushort[] pixels, int width, int height, CfaLayout layout, TrustRules? rules = null,
        IReadOnlyList<CfaChannel>? channels = null, CancellationToken token = default) {
        if (pixels is null || width < 128 || height < 128 || pixels.Length < (long)width * height) {
            return null;
        }
        rules ??= new TrustRules();
        channels ??= [CfaChannel.R, CfaChannel.Oiii];
        // The grade always needs Hα (R) and [O III]; only those and the asked-for planes are filled.
        var planes = channels.Append(CfaChannel.R).Append(CfaChannel.Oiii).ToHashSet();
        var max = 0;
        for (var i = 0; i < pixels.Length; i++) if (pixels[i] > max) max = pixels[i];
        // As for whole frames: 97% of the next power of two above the brightest pixel.
        var full = (float)Math.Clamp((int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)max + 1), 256, 65_536);
        token.ThrowIfCancellationRequested();
        var split = Split(pixels, width, height, layout, planes);
        token.ThrowIfCancellationRequested();
        var measured = new List<ChannelMeasure>();
        foreach (var c in channels.Distinct()) {
            token.ThrowIfCancellationRequested();
            measured.Add(MeasurePlane(c, split.Plane(c), split.Width, split.Height, full * 0.97f, token));
        }
        if (!measured.Any(m => m.Channel == CfaChannel.R)) measured.Add(MeasurePlane(CfaChannel.R, split.R, split.Width, split.Height, full * 0.97f, token));
        if (!measured.Any(m => m.Channel == CfaChannel.Oiii)) measured.Add(MeasurePlane(CfaChannel.Oiii, split.Oiii, split.Width, split.Height, full * 0.97f, token));
        var result = new DualBandMeasurement {
            Layout = layout,
            Width = split.Width,
            Height = split.Height,
            Channels = measured,
            HaTrust = new ChannelTrust(true, []),
            OiiiTrust = new ChannelTrust(true, []),
        };
        return result with { HaTrust = Trust(result.Ha, rules), OiiiTrust = Trust(result.Oiii, rules) };
    }

    /// <summary>
    /// Measures one plane: sky, noise, stars and their size, shape and signal-to-noise. The sky level and the SNR
    /// weight's deviation come from the plane as it is (a nebula is signal); the noise from neighbours' differences;
    /// the stars from the plane flattened (<see cref="Flatten"/>), so stars on a nebula stand on flat sky.
    /// </summary>
    public static ChannelMeasure MeasurePlane(CfaChannel channel, float[] data, int width, int height, float saturation, CancellationToken token = default) {
        var (background, _) = ClippedBackground(data);
        var noise = DifferenceNoise(data, width, height);
        var step = Math.Max(1, data.Length / 500_000);
        var sample = Sample(data, step);
        var median = MedianOf(sample);
        double dev = 0;
        foreach (var v in sample) dev += Math.Abs(v - median);
        var meanDev = sample.Length == 0 ? 0 : dev / sample.Length;
        var snrWeight = noise > 0 ? Math.Pow(meanDev / noise, 2) : 0;

        token.ThrowIfCancellationRequested();
        var flat = Flatten(data, width, height, FlattenCell);
        var (flatSky, flatSigma) = ClippedBackground(flat);
        var (stars, found) = OpticsAnalyzer.PlaneStars(flat, width, height, saturation, MaxStars, token);

        // Size and shape as the plugin's whole-frame measurement (StarShape): stars on clear sky, round enough not to be
        // a trail or a blend, bright enough to size well; with plenty, the brighter half.
        var good = stars.Where(s => s.Glow < OpticsAnalyzer.GlowLimit && s.Eccentricity < 0.9 && s.Snr >= OpticsAnalyzer.MinSnr).ToList();
        if (good.Count >= 100) {
            var cut = Median(good.Select(s => s.Flux));
            good = good.Where(s => s.Flux >= cut).ToList();
        }
        var shaped = good.Count >= 5;

        return new ChannelMeasure {
            Channel = channel,
            Background = Math.Round(background, 2),
            Noise = Math.Round(noise, 3),
            MeanDeviation = Math.Round(meanDev, 3),
            SnrWeight = Math.Round(snrWeight, 4),
            StarSnr = StarSnr(flat, width, height, stars, flatSky, flatSigma) is { } snr ? Math.Round(snr, 1) : null,
            Stars = found,
            Hfr = shaped ? Math.Round(Median(good.Select(s => s.Hfr)), 3) : null,
            Fwhm = shaped ? Math.Round(Median(good.Select(s => s.Fwhm)), 3) : null,
            Eccentricity = shaped ? Math.Round(Median(good.Select(s => s.Eccentricity)), 3) : null,
            Measured = shaped ? good.Count : 0,
        };
    }

    /// <summary>
    /// Median signal-to-noise of the <see cref="ScoreStars"/> stars standing highest above the sky (peaks at least ten
    /// noise sigmas up): all the light in a circle 2.5 half-flux radii across (3 to 30 pixels),
    /// over the noise of that many pixels. Null with fewer than five such stars.
    /// </summary>
    internal static double? StarSnr(float[] flat, int width, int height, IReadOnlyList<OpticsAnalyzer.Star> stars, double sky, double sigma) {
        sigma = Math.Max(sigma, 1e-3);
        var ranked = stars.Where(s => s.Peak > 10 * sigma).OrderByDescending(s => s.Peak).Take(ScoreStars);
        var snrs = new List<double>();
        foreach (var s in ranked) {
            var r = Math.Clamp(2.5 * s.Hfr, 3, 30);
            int x0 = Math.Max(0, (int)Math.Floor(s.X - r)), x1 = Math.Min(width - 1, (int)Math.Ceiling(s.X + r));
            int y0 = Math.Max(0, (int)Math.Floor(s.Y - r)), y1 = Math.Min(height - 1, (int)Math.Ceiling(s.Y + r));
            double f = 0;
            var count = 0;
            for (var y = y0; y <= y1; y++) {
                for (var x = x0; x <= x1; x++) {
                    double dx = x - s.X, dy = y - s.Y;
                    if (dx * dx + dy * dy > r * r) continue;
                    f += flat[y * width + x] - sky;
                    count++;
                }
            }
            if (f > 0 && count > 0) snrs.Add(f / (sigma * Math.Sqrt(count)));
        }
        return snrs.Count >= 5 ? Median(snrs) : null;
    }

    /// <summary>Whether a channel's measurements are strong enough to grade by (reasons in plain words when not).</summary>
    public static ChannelTrust Trust(ChannelMeasure m, TrustRules rules) {
        var reasons = new List<string>();
        if (m.Stars < rules.MinStars) {
            reasons.Add(Invariant($"only {m.Stars} stars found (needs {rules.MinStars})"));
        }
        if (m.StarSnr is not double snr) {
            reasons.Add("too few clear stars to measure their shape");
        } else if (snr < rules.MinStarSnr) {
            reasons.Add(Invariant($"stars only {snr:0}× the noise (needs {rules.MinStarSnr:0})"));
        }
        if (m.SnrWeight < rules.MinSnrWeight) {
            reasons.Add(Invariant($"signal barely above the noise (SNR weight {m.SnrWeight:0.00}, pure noise is 0.64)"));
        }
        return new ChannelTrust(reasons.Count == 0, reasons);
    }

    /// <summary>Robust sky level and noise of a plane: the median and 1.4826 × MAD of a sample, clipped at 3σ until it settles.</summary>
    public static (double Median, double Sigma) ClippedBackground(float[] data) {
        if (data.Length == 0) {
            return (0, 0);
        }
        var sample = Sample(data, Math.Max(1, data.Length / 500_000));
        var length = sample.Length;
        double median = 0, sigma = 0;
        var dev = new float[length];
        for (var pass = 0; pass < 8; pass++) {
            var span = sample.AsSpan(0, length);
            var m = MedianStepped(span.ToArray());
            for (var i = 0; i < length; i++) dev[i] = (float)Math.Abs(span[i] - m);
            var s = 1.4826 * MedianStepped(dev.AsSpan(0, length).ToArray());
            (median, sigma) = (m, s);
            if (s <= 0) break;
            var kept = 0;
            for (var i = 0; i < length; i++) {
                if (Math.Abs(sample[i] - m) <= 3 * s) sample[kept++] = sample[i];
            }
            if (kept == length || kept < 16) break;
            length = kept;
        }
        return (median, sigma);
    }

    /// <summary>
    /// The median of values that come in steps (a 12- or 14-bit camera's numbers are multiples of 16 or 4; a split
    /// plane's averaged greens, of half that): where in its step the middle falls, not the step itself. A plain median
    /// can only be a whole step, so a noise of 25 on a 14-bit camera would read in jumps of 4 (about 17 %). The step is
    /// the gap from the median's value to the next one up; values equal to the median are taken as spread evenly over
    /// the step around it. Reorders <paramref name="v"/>.
    /// </summary>
    public static double MedianStepped(float[] v) {
        var n = v.Length;
        if (n < 3) {
            return MedianOf(v);
        }
        var m = MedianOf(v);
        int below = 0, at = 0;
        var above = float.PositiveInfinity;
        // Averaged planes' values (a third of a sum) come out a hair apart in floating point: equal within this.
        var eps = 1e-4f * Math.Max(Math.Abs(m), 1f);
        foreach (var x in v) {
            if (x < m - eps) below++;
            else if (x <= m + eps) at++;
            else if (x < above) above = x;
        }
        if (at < 2 || float.IsInfinity(above)) {
            return m;
        }
        double w = above - m;
        // Absolute values (differences): nothing below 0, so a median at 0 owns only the upper half of its step.
        var atZero = m == 0 && below == 0;
        var low = atZero ? 0 : m - w / 2;
        var width = atZero ? w / 2 : w;
        return low + Math.Clamp((n / 2.0 - below) / at, 0, 1) * width;
    }

    /// <summary>
    /// The plane with its large-scale light taken off (gradients, sky glow, broad nebula) and its overall sky level put
    /// back: a mesh of <paramref name="cell"/>-pixel boxes, each its sigma-clipped median, smoothed 3×3 by median and
    /// interpolated bilinearly. On the plane as it is, a star on Hα nebulosity reads several times its size.
    /// </summary>
    public static float[] Flatten(float[] data, int width, int height, int cell) {
        cell = Math.Max(8, cell);
        int mw = (width + cell - 1) / cell, mh = (height + cell - 1) / cell;
        if (mw < 2 || mh < 2) {
            return (float[])data.Clone();
        }
        var mesh = new float[mw * mh];
        var boxed = new List<float>(cell * cell);
        for (var my = 0; my < mh; my++) {
            for (var mx = 0; mx < mw; mx++) {
                boxed.Clear();
                for (var y = my * cell; y < Math.Min((my + 1) * cell, height); y++) {
                    for (var x = mx * cell; x < Math.Min((mx + 1) * cell, width); x++) boxed.Add(data[y * width + x]);
                }
                mesh[my * mw + mx] = (float)ClippedBackground(boxed.ToArray()).Median;
            }
        }
        var smooth = new float[mesh.Length];
        var around = new List<float>(9);
        for (var my = 0; my < mh; my++) {
            for (var mx = 0; mx < mw; mx++) {
                around.Clear();
                for (var y = Math.Max(0, my - 1); y <= Math.Min(mh - 1, my + 1); y++) {
                    for (var x = Math.Max(0, mx - 1); x <= Math.Min(mw - 1, mx + 1); x++) around.Add(mesh[y * mw + x]);
                }
                smooth[my * mw + mx] = MedianOf(around.ToArray());
            }
        }
        var level = MedianOf((float[])smooth.Clone());
        var output = new float[data.Length];
        for (var y = 0; y < height; y++) {
            // Box centres at (i + 0.5) × cell.
            var fy = Math.Clamp((y + 0.5f) / cell - 0.5f, 0, mh - 1);
            var y0 = (int)fy;
            var ty = fy - y0;
            var y1 = Math.Min(y0 + 1, mh - 1);
            for (var x = 0; x < width; x++) {
                var fx = Math.Clamp((x + 0.5f) / cell - 0.5f, 0, mw - 1);
                var x0 = (int)fx;
                var tx = fx - x0;
                var x1 = Math.Min(x0 + 1, mw - 1);
                var top = smooth[y0 * mw + x0] * (1 - tx) + smooth[y0 * mw + x1] * tx;
                var bottom = smooth[y1 * mw + x0] * (1 - tx) + smooth[y1 * mw + x1] * tx;
                output[y * width + x] = data[y * width + x] - (top * (1 - ty) + bottom * ty) + level;
            }
        }
        return output;
    }

    /// <summary>
    /// The per-pixel noise from neighbouring pixels' differences (1.4826 × their MAD / √2): blind to anything smoother
    /// than a pixel (gradients, nebulae), and to stars, which are few. Split planes aren't interpolated, so neighbours'
    /// noise is independent, as this assumes.
    /// </summary>
    public static double DifferenceNoise(float[] data, int width, int height) {
        if (width < 2 || height == 0) {
            return 0;
        }
        var step = Math.Max(1, (width - 1) * height / 500_000);
        var d = new float[((width - 1) * height + step - 1) / step];
        var k = 0;
        var j = 0;
        for (var y = 0; y < height; y++) {
            for (var x = 0; x < width - 1; x++, j++) {
                if (j % step != 0) continue;
                var i = y * width + x;
                d[k++] = Math.Abs(data[i + 1] - data[i]);
            }
        }
        return 1.4826 * MedianStepped(k == d.Length ? d : d[..k]) / Math.Sqrt(2);
    }

    private static float[] Sample(float[] data, int step) {
        if (step <= 1) return (float[])data.Clone();
        var sample = new float[(data.Length + step - 1) / step];
        for (int i = 0, k = 0; i < data.Length; i += step, k++) sample[k] = data[i];
        return sample;
    }

    /// <summary>The value at the middle (index n/2) of the sorted values. Reorders <paramref name="v"/>.</summary>
    private static float MedianOf(float[] v) {
        if (v.Length == 0) return 0;
        Array.Sort(v);
        return v[v.Length / 2];
    }

    private static double Median(IEnumerable<double> values) {
        var list = values.Where(double.IsFinite).Order().ToList();
        return list.Count == 0 ? 0 : list[list.Count / 2];
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

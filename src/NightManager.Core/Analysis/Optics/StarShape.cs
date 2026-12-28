using System.Diagnostics;

namespace NightManager.Core.Analysis.Optics;

/// <summary>A light frame's typical star: median FWHM and eccentricity of its good, unsaturated stars.</summary>
public sealed record StarShapeResult {
    /// <summary>Stars the medians come from.</summary>
    public required int Stars { get; init; }
    /// <summary>Median FWHM in pixels of the sub as saved.</summary>
    public required double Fwhm { get; init; }
    /// <summary>The same in arcseconds, when the image scale is known.</summary>
    public double? FwhmArcsec { get; init; }
    /// <summary>Median eccentricity (0 round, 0.5 visibly egg-shaped).</summary>
    public required double Eccentricity { get; init; }
    /// <summary>
    /// Median background-subtracted flux of the measured stars, ADU summed over each star's aperture (every good star,
    /// before the brighter-half cut the FWHM uses), for transparency. Null when not measured.
    /// </summary>
    public double? StarFlux { get; init; }
    /// <summary>Stars the patches held, saturated ones included (every star found, not only the good ones the medians use).</summary>
    public int Detected { get; init; }
    /// <summary>Stars with a saturated core in the patches (the detector's own level, 85 % of full scale): not measured, only counted.</summary>
    public int Saturated { get; init; }
    /// <summary>Unsaturated stars whose core would saturate in a sub twice as long, and in one four times as long (the first are among the second).</summary>
    public int Near2 { get; init; }
    public int Near4 { get; init; }
}

/// <summary>
/// FWHM and eccentricity for every light frame, whatever star detector NINA runs (NINA 3.2's fills neither). Uses the
/// optics check's star measurement, but on nine patches spread over the frame (a 3×3 grid, each at most
/// <see cref="Patch"/> pixels square) rather than every pixel: the whole field is sampled, and a 26 MP sub takes a
/// fraction of a second. Pure .NET, no NINA types.
/// </summary>
public static class StarShape {
    /// <summary>Largest patch side, pixels of the sub. Nine of these are under 4 MP however big the sensor.</summary>
    internal const int Patch = 640;
    /// <summary>Fewer stars than this and the medians mean little (clouds, a flat, a dark): nothing is reported.</summary>
    internal const int MinStars = 8;

    /// <summary>
    /// Measures one frame. <paramref name="scale"/>: arcseconds per pixel of the sub as saved, when known. Stops after
    /// <paramref name="budget"/> (default 2 s) with what the patches measured so far; null when too few stars.
    /// </summary>
    public static StarShapeResult? Measure(ushort[] pixels, int width, int height, int bitDepth = 16, bool bayered = false,
        double? scale = null, TimeSpan? budget = null, CancellationToken token = default) =>
        MeasureWithStars(pixels, width, height, bitDepth, bayered, scale, budget, token).Shape;

    /// <summary>
    /// <see cref="Measure"/>, and the stars it saw (positions in pixels of the sub), for the field brightness
    /// (<see cref="FieldFlux"/>): one detection pass serves both. The list is empty when the frame can't be measured.
    /// </summary>
    public static (StarShapeResult? Shape, IReadOnlyList<MeasuredStar> Stars) MeasureWithStars(ushort[] pixels, int width, int height, int bitDepth = 16,
        bool bayered = false, double? scale = null, TimeSpan? budget = null, CancellationToken token = default) {
        if (PatchStarsAndSaturated(pixels, width, height, bitDepth, bayered, budget, token) is not var (all, saturated)) {
            return (null, []);
        }
        var shape = Summarise(all, scale);
        return (shape is null ? null : shape with {
            Detected = all.Count + saturated, Saturated = saturated,
            Near2 = all.Count(s => s.Headroom <= 2), Near4 = all.Count(s => s.Headroom <= 4),
        }, FieldStars(all));
    }

    /// <summary>The stars a field's brightness can use: those measured in the fixed wide aperture, with that flux and its signal-to-noise.</summary>
    internal static List<MeasuredStar> FieldStars(IEnumerable<OpticsAnalyzer.Star> all) =>
        all.Where(s => s.WideFlux > 0).Select(s => new MeasuredStar(s.X, s.Y, s.WideFlux, s.Peak, s.WideSnr, s.Eccentricity, s.Glow)).ToList();

    /// <summary>The level the detector treats as saturated, in the units of the stars' peaks (a colour sensor is measured 2×2 summed).</summary>
    public static double Saturation(int bitDepth, bool bayered) => ((1 << Math.Clamp(bitDepth, 8, 16)) - 1) * (bayered ? 4 : 1) * 0.85;

    private static StarShapeResult? Summarise(List<OpticsAnalyzer.Star> all, double? scale) {

        // As the optics check: stars on clear sky, round enough not to be a trail or a blend, bright enough to size well;
        // with plenty, the brighter half (the faint end is full of a galaxy's knots and background galaxies).
        var good = all.Where(s => s.Glow < OpticsAnalyzer.GlowLimit && s.Eccentricity < 0.9 && s.Snr >= OpticsAnalyzer.MinSnr).ToList();
        var starFlux = MedianFlux(good.Select(s => s.ApertureFlux));
        if (good.Count >= 100) {
            var cut = Median(good.Select(s => s.Flux));
            good = good.Where(s => s.Flux >= cut).ToList();
        }
        if (good.Count < MinStars) {
            return null;
        }
        var fwhm = Median(good.Select(s => s.Fwhm));
        return new StarShapeResult {
            Stars = good.Count,
            Fwhm = Math.Round(fwhm, 2),
            FwhmArcsec = scale is > 0 ? Math.Round(fwhm * scale.Value, 2) : null,
            Eccentricity = Math.Round(Median(good.Select(s => s.Eccentricity)), 3),
            StarFlux = starFlux,
        };
    }

    /// <summary>
    /// Every star the nine patches hold, positions in pixels of the whole sub as saved (patch offset and measuring bin
    /// applied). Null when the frame can't be measured. The bench and the transparency figure read the same list.
    /// </summary>
    internal static List<OpticsAnalyzer.Star>? PatchStars(ushort[] pixels, int width, int height, int bitDepth = 16, bool bayered = false,
        TimeSpan? budget = null, CancellationToken token = default) =>
        PatchStarsAndSaturated(pixels, width, height, bitDepth, bayered, budget, token)?.Stars;

    /// <summary><see cref="PatchStars"/>, and how many stars in the same patches have a saturated core (<see cref="OpticsAnalyzer.SaturatedStars"/>).</summary>
    internal static (List<OpticsAnalyzer.Star> Stars, int Saturated)? PatchStarsAndSaturated(ushort[] pixels, int width, int height, int bitDepth = 16, bool bayered = false,
        TimeSpan? budget = null, CancellationToken token = default) {
        if (pixels is null || width < 64 || height < 64 || pixels.Length < (long)width * height) {
            return null;
        }
        var saturated = 0;
        var level = (int)(((1 << Math.Clamp(bitDepth, 8, 16)) - 1) * 0.85);
        var clock = Stopwatch.StartNew();
        var limit = budget ?? TimeSpan.FromSeconds(2);
        var all = new List<OpticsAnalyzer.Star>();
        foreach (var (x0, y0, pw, ph) in Patches(width, height)) {
            if (token.IsCancellationRequested || clock.Elapsed >= limit) break;
            var patch = pw == width && ph == height ? pixels : Crop(pixels, width, x0, y0, pw, ph);
            saturated += OpticsAnalyzer.SaturatedStars(patch, pw, ph, level);
            try {
                if (OpticsAnalyzer.Stars(patch, pw, ph, bitDepth, bayered, token, minStars: 1, cleanHotPixels: true) is var (stars, w, _)) {
                    var bin = Math.Max(1, pw / Math.Max(1, w));
                    foreach (var s in stars) {
                        s.X = x0 + s.X * bin;
                        s.Y = y0 + s.Y * bin;
                    }
                    all.AddRange(stars);
                }
            } catch (OperationCanceledException) {
                break;
            }
        }
        return (all, saturated);
    }

    /// <summary>The median of the stars' fluxes (ADU), rounded to 0.1; null when none is a positive, finite number.</summary>
    internal static double? MedianFlux(IEnumerable<double> fluxes) {
        var list = fluxes.Where(f => double.IsFinite(f) && f > 0).OrderBy(f => f).ToList();
        if (list.Count == 0) return null;
        var mid = list.Count / 2;
        var median = list.Count % 2 == 1 ? list[mid] : (list[mid - 1] + list[mid]) / 2;
        return Math.Round(median, 1);
    }

    /// <summary>
    /// The patches: one in the middle of each cell of a 3×3 split, or the whole frame when that's no bigger. Corners on
    /// even pixels so a colour sensor's Bayer pattern keeps its phase.
    /// </summary>
    internal static IEnumerable<(int X, int Y, int W, int H)> Patches(int width, int height) {
        int pw = Math.Min(Patch, width / 3) & ~1, ph = Math.Min(Patch, height / 3) & ~1;
        if ((long)width * height <= 9L * Patch * Patch || pw < 64 || ph < 64) {
            yield return (0, 0, width, height);
            yield break;
        }
        for (var gy = 0; gy < 3; gy++) {
            for (var gx = 0; gx < 3; gx++) {
                var x = Math.Clamp((2 * gx + 1) * width / 6 - pw / 2, 0, width - pw) & ~1;
                var y = Math.Clamp((2 * gy + 1) * height / 6 - ph / 2, 0, height - ph) & ~1;
                yield return (x, y, pw, ph);
            }
        }
    }

    private static ushort[] Crop(ushort[] pixels, int width, int x0, int y0, int pw, int ph) {
        var patch = new ushort[pw * ph];
        for (var y = 0; y < ph; y++) {
            Array.Copy(pixels, (long)(y0 + y) * width + x0, patch, (long)y * pw, pw);
        }
        return patch;
    }

    private static double Median(IEnumerable<double> values) {
        var list = values.Where(double.IsFinite).OrderBy(v => v).ToList();
        return list.Count == 0 ? 0 : list[list.Count / 2];
    }
}

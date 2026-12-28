using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NightManager.Core.Analysis;
using NightManager.Core.Analysis.Optics;
using NightManager.Core.Exposure;

namespace NightManager.Bench;

/// <summary>One star of the plugin's nine patches, for the star-flux study (positions in pixels of the sub).</summary>
public sealed record StarRow(double X, double Y, double WideFlux, double WideSnr, double Hfr, double Snr, double Glow, double Ecc, double Peak);

/// <summary>
/// What the plugin measures on a sub's own pixels, by the plugin's own code, plus the whole-frame statistics NINA hands
/// the plugin (recomputed here the way NINA defines them: every pixel).
/// </summary>
public sealed record FrameMeasurement {
    public int V { get; init; } = FrameMeasure.Version;
    public int Width { get; init; }
    public int Height { get; init; }
    // The plugin's own measurements.
    /// <summary><see cref="BackgroundNoise.Measure"/>: the sub's robust background noise (ADU), sent as bgNoise.</summary>
    public double? BgNoise { get; init; }
    public double? BgMedian { get; init; }
    /// <summary><see cref="StarShape.Measure"/>: FWHM (px), eccentricity, star flux, stars measured.</summary>
    public double? Fwhm { get; init; }
    public double? Eccentricity { get; init; }
    public double? StarFlux { get; init; }
    public int? ShapeStars { get; init; }
    /// <summary><see cref="TargetSignal.Measure"/> (only with --tgt).</summary>
    public double? TgtFaint { get; init; }
    public double? TgtBright { get; init; }
    public double? TgtSigma { get; init; }
    public double? TgtSky { get; init; }
    // NINA's whole-frame statistics, recomputed (exact: the same definition).
    public double Median { get; init; }
    public double Mean { get; init; }
    public double StdDev { get; init; }
    // Stand-ins for NINA's star detector where a night has no NINA numbers (said so in the report): the plugin's own
    // detector on the nine patches.
    /// <summary>Median HFR of the patches' good stars (px).</summary>
    public double? PatchHfr { get; init; }
    /// <summary>Every star the patches found.</summary>
    public int PatchStars { get; init; }
    public double Milliseconds { get; init; }
    /// <summary>The stars the field brightness uses (<see cref="StarShape.FieldStars"/>), brightest first (at most <see cref="FrameMeasure.KeptStars"/>).</summary>
    public List<double[]>? Stars { get; init; }

    public IEnumerable<StarRow> StarRows() => (Stars ?? []).Select(s => new StarRow(s[0], s[1], s[2], s[3], s[4], s[5], s[6], s[7], s[8]));
}

public static class FrameMeasure {
    /// <summary>Bump when a measurement changes, so cached results are measured again.</summary>
    public const int Version = 5;
    public const int KeptStars = 2400;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static string CacheRoot => Environment.GetEnvironmentVariable("NM_BENCH_CACHE") is { Length: > 0 } custom ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "nm-bench");

    /// <summary>The frame's measurements: from the cache when the file is unchanged, else measured and cached.</summary>
    public static FrameMeasurement? Measure(string path, bool bayered, bool tgt, bool useCache = true) {
        var info = new FileInfo(path);
        var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{Version}|{bayered}|{tgt}"))).ToLowerInvariant();
        var cached = Path.Combine(CacheRoot, "frames", key[..2], key + ".json");
        if (useCache && File.Exists(cached)) {
            try {
                if (JsonSerializer.Deserialize<FrameMeasurement>(File.ReadAllText(cached), Json) is { } hit && hit.V == Version) return hit;
            } catch (JsonException) {
                // Measured again below.
            }
        }
        var (_, pixels, width, height) = Fits.Read(path);
        if (pixels is null) return null;
        var measured = Measure(pixels, width, height, bayered, tgt);
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        File.WriteAllText(cached, JsonSerializer.Serialize(measured, Json));
        return measured;
    }

    /// <summary>Runs the plugin's per-frame measurements exactly as the plugin shell calls them.</summary>
    public static FrameMeasurement Measure(ushort[] pixels, int width, int height, bool bayered, bool tgt) {
        var clock = Stopwatch.StartNew();
        var (median, mean, stdDev) = WholeFrame(pixels);
        var noise = BackgroundNoise.Measure(pixels, width, height, bayered);
        // A generous budget: on the observatory PC the plugin stops at 2 s; the bench must give the same answer on a busy machine.
        var budget = TimeSpan.FromSeconds(60);
        var shape = StarShape.Measure(pixels, width, height, 16, bayered, null, budget);
        var all = StarShape.PatchStars(pixels, width, height, 16, bayered, budget) ?? [];
        var good = all.Where(s => s.Glow < OpticsAnalyzer.GlowLimit && s.Eccentricity < 0.9 && s.Snr >= OpticsAnalyzer.MinSnr).OrderByDescending(s => s.ApertureFlux).ToList();
        var hfrs = good.Select(s => s.Hfr).Order().ToList();
        var target = tgt ? TargetSignal.Measure(pixels, width, height) : null;
        return new FrameMeasurement {
            Width = width, Height = height,
            BgNoise = noise is { } n ? Math.Round(n.Noise, 2) : null,
            BgMedian = noise?.Median,
            Fwhm = shape?.Fwhm, Eccentricity = shape?.Eccentricity, StarFlux = shape?.StarFlux, ShapeStars = shape?.Stars,
            
            TgtFaint = target?.Faint, TgtBright = target?.Bright, TgtSigma = target?.Sigma, TgtSky = target?.Sky,
            Median = median, Mean = Math.Round(mean, 4), StdDev = Math.Round(stdDev, 4),
            PatchHfr = hfrs.Count >= StarShape.MinStars ? Math.Round(hfrs[hfrs.Count / 2], 4) : null,
            PatchStars = all.Count,
            Milliseconds = Math.Round(clock.Elapsed.TotalMilliseconds),
            Stars = all.Where(s => s.WideFlux > 0).OrderByDescending(s => s.WideFlux).Take(KeptStars).Select(s => new[] {
                Math.Round(s.X, 1), Math.Round(s.Y, 1), Math.Round(s.WideFlux, 0), Math.Round(s.WideSnr, 1), Math.Round(s.Hfr, 3),
                Math.Round(s.Snr, 1), Math.Round(s.Glow, 2), Math.Round(s.Eccentricity, 3), Math.Round(s.Peak, 0),
            }).ToList(),
        };
    }

    /// <summary>Median, mean and standard deviation of every pixel: what NINA's image statistics hold.</summary>
    public static (double Median, double Mean, double StdDev) WholeFrame(ushort[] pixels) {
        var histogram = new int[65536];
        double sum = 0, squares = 0;
        foreach (var p in pixels) {
            histogram[p]++;
            sum += p;
            squares += (double)p * p;
        }
        var mean = sum / pixels.Length;
        long seen = 0, half = pixels.Length / 2;
        var median = 0;
        for (var v = 0; v < histogram.Length; v++) {
            seen += histogram[v];
            if (seen > half) { median = v; break; }
        }
        return (median, mean, Math.Sqrt(Math.Max(0, squares / pixels.Length - mean * mean)));
    }
}

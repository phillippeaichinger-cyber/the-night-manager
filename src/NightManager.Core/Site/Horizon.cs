using System.Globalization;
using System.Text;

namespace NightManager.Core.Site;

/// <summary>
/// The observatory's local horizon (trees, roofs) as NINA's custom horizon file describes it: azimuth/altitude pairs,
/// one pair per line, <c>#</c> lines are comments, the gaps between azimuths interpolated (NINA's Options → General →
/// Astrometry docs). The app draws one with the phone at the pier and sends it as 360 altitudes, one per degree.
/// </summary>
public static class Horizon {
    public const int Steps = 360;
    public const double MaxAltitude = 90;

    /// <summary>The pairs in a horizon file (unreadable lines skipped), sorted by azimuth; null with fewer than two.</summary>
    public static IReadOnlyList<(double Az, double Alt)>? Parse(string text) {
        var points = new List<(double, double)>();
        foreach (var raw in text.Split('\n')) {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) {
                continue;
            }
            var parts = line.Split([' ', '\t', ',', ';'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2
                && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var az)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var alt)
                && double.IsFinite(az) && double.IsFinite(alt) && az >= 0 && az <= 360) {
                points.Add((az, Math.Clamp(alt, 0, MaxAltitude)));
            }
        }
        if (points.Count < 2) {
            return null;
        }
        points.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return points;
    }

    /// <summary>The altitude at each whole degree 0…359, interpolated in a straight line between points (wrapping round north).</summary>
    public static double[] Resample(IReadOnlyList<(double Az, double Alt)> points) {
        var result = new double[Steps];
        var sorted = points.OrderBy(p => p.Az).ToList();
        for (var i = 0; i < Steps; i++) {
            result[i] = Math.Round(At(sorted, i), 1);
        }
        return result;
    }

    private static double At(List<(double Az, double Alt)> sorted, double az) {
        // The neighbours either side, wrapping: the last point before az, the first at or after it.
        var after = sorted.FindIndex(p => p.Az >= az);
        var (a, b) = after switch {
            -1 => (sorted[^1], (sorted[0].Az + 360, sorted[0].Alt)),
            0 => ((sorted[^1].Az - 360, sorted[^1].Alt), sorted[0]),
            _ => (sorted[after - 1], sorted[after]),
        };
        if (b.Item1 - a.Item1 <= 1e-9) {
            return b.Item2;
        }
        var f = (az - a.Item1) / (b.Item1 - a.Item1);
        return a.Item2 + (b.Item2 - a.Item2) * f;
    }

    /// <summary>NINA's file: a header, then "az alt" for 0…360 (360 repeats north so the line closes).</summary>
    public static string Write(IReadOnlyList<double> altitudes, string? name = null) {
        if (altitudes.Count != Steps) {
            throw new ArgumentException($"A horizon needs {Steps} altitudes, one per degree.");
        }
        var b = new StringBuilder();
        b.Append("# Az Alt").Append('\n');
        if (!string.IsNullOrWhiteSpace(name)) {
            b.Append("# ").Append(name.Trim()).Append(" (drawn in Night Manager)").Append('\n');
        }
        for (var az = 0; az <= Steps; az++) {
            var alt = altitudes[az % Steps];
            b.Append(az.ToString(CultureInfo.InvariantCulture)).Append(' ')
             .Append(Math.Round(alt, 1).ToString("0.0", CultureInfo.InvariantCulture)).Append('\n');
        }
        return b.ToString();
    }

    /// <summary>
    /// The app's command: <c>a0</c>, <c>a1</c>… hold the 360 altitudes in tenths of a degree, comma-separated, split
    /// across the keys (each value ≤ 200 characters). Throws with a plain message when it doesn't add up.
    /// </summary>
    public static double[] Decode(IReadOnlyDictionary<string, string>? args) {
        if (args is null) {
            throw new InvalidOperationException("The horizon didn't arrive.");
        }
        var text = new StringBuilder();
        for (var i = 0; i < 12 && args.TryGetValue($"a{i}", out var part); i++) {
            if (text.Length > 0 && part.Length > 0) text.Append(',');
            text.Append(part);
        }
        var values = text.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (values.Length != Steps) {
            throw new InvalidOperationException($"The horizon arrived with {values.Length} of its {Steps} points: send it again.");
        }
        var result = new double[Steps];
        for (var i = 0; i < Steps; i++) {
            if (!int.TryParse(values[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tenths)) {
                throw new InvalidOperationException("The horizon arrived damaged: send it again.");
            }
            result[i] = Math.Clamp(tenths / 10.0, 0, MaxAltitude);
        }
        return result;
    }

    /// <summary>A file name from the drawing's name (Windows-safe, never empty).</summary>
    public static string FileName(string? name, string fallback) {
        var label = string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
        var safe = new string(label.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' or ':' ? '-' : c).ToArray()).Trim(' ', '.');
        if (safe.Length > 60) safe = safe[..60];
        return $"NightManager - {(safe.Length == 0 ? "horizon" : safe)}.hrz";
    }
}

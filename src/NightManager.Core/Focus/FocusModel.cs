namespace NightManager.Core.Focus;

/// <summary>
/// One autofocus result for the model: when, the focuser's temperature, where best focus was; and, when known, the
/// sine of the altitude the telescope pointed at (the pull of gravity along the tube) and how far the temperature
/// had run ahead of its own trailing average (<see cref="FocusModel.LagOf"/>: a tube that trails the air).
/// </summary>
public readonly record struct FocusSample(long At, double Temperature, double Position, double? SinAltitude = null, double? Lag = null);

/// <summary>
/// A starting value for a rig that has few runs of its own ("typical for your scope"): the slope other rigs of the
/// same kind show, and how many runs of this rig's own it should count as. A hook: nothing supplies one yet.
/// </summary>
public sealed record FocusPrior(double Slope, double Runs, string Source);

/// <summary>Best focus = <see cref="Intercept"/> + <see cref="Slope"/>·temperature (+ <see cref="Altitude"/>·sin altitude) (+ <see cref="Lag"/>·lag).</summary>
public sealed record FocusLine {
    public required double Slope { get; init; }
    public required double Intercept { get; init; }
    /// <summary>Steps per unit of sin(altitude); null when the term is not in the model.</summary>
    public double? Altitude { get; init; }
    /// <summary>Steps per °C the temperature runs ahead of its trailing average; null when the term is not in the model.</summary>
    public double? Lag { get; init; }
    /// <summary>RMS of the runs about the model, steps.</summary>
    public required double ErrorSteps { get; init; }
    public required int Runs { get; init; }
    /// <summary>Runs left out as far from the line (more than three errors on the first pass).</summary>
    public int Outliers { get; init; }
    public double? R2 { get; init; }
    /// <summary>The prior's name when one pulled the slope.</summary>
    public string? Prior { get; init; }

    public double At(double temperature, double? sinAltitude = null, double? lag = null) =>
        Intercept + Slope * temperature + (Altitude ?? 0) * (sinAltitude ?? 0) + (Lag ?? 0) * (lag ?? 0);
}

/// <summary>
/// The one model of best focus against temperature (docs/FOCUS-MODEL.md), for the focus coach on the PC and, through
/// what the coach sends, for the server and the apps. Least squares with one refit without the runs more than three
/// errors from the line. On the real records (three rigs, 409 runs) it predicts the runs of a night it was not fitted
/// to as well as the median of pairwise slopes the coach used before (the same at one site, 5 % worse at another:
/// docs/REPLAY-BENCH.md §9); it is the one kept because further terms can be fitted with it.
///
/// Altitude (the tube and focuser sag as the telescope tips over) is such a term, kept only where it earns its place
/// on nights it was not fitted to (<see cref="HeldOutError"/>, <see cref="Choose"/>): it cut the held-out error by
/// 5 to 15 % on the three rigs. Lag (the tube trails the air, so focus is behind the temperature while it falls
/// fast) was tried the same way and made the held-out error worse on all three, so <see cref="Choose"/> never uses it;
/// <see cref="LagOf"/> and the term stay for the bench.
/// </summary>
public static class FocusModel {
    /// <summary>A run this many errors off the first fit is left out of the second.</summary>
    public const double OutlierErrors = 3;
    /// <summary>The trailing average the lag is measured against: the tube follows the air with about this time constant.</summary>
    public static readonly TimeSpan LagTime = TimeSpan.FromMinutes(30);
    /// <summary>A further term must cut the held-out error by this share to be kept.</summary>
    public const double TermMustGain = 0.05;

    /// <summary>
    /// The critical focus zone, microns, full width: 4.88·λ·N² (λ in microns, N the focal ratio). Focus anywhere within
    /// half of it either side of best focus is as sharp as the optics allow.
    /// </summary>
    public static double CriticalFocusMicrons(double focalRatio, double wavelengthNm = 550) => 4.88 * wavelengthNm / 1000 * focalRatio * focalRatio;

    /// <summary>How far focus may be off either way before it shows, in focuser steps: half the critical focus zone over the travel of one step.</summary>
    public static double? ToleranceSteps(double? focalRatio, double? stepMicrons, double wavelengthNm = 550) =>
        focalRatio is > 0 && stepMicrons is > 0 ? CriticalFocusMicrons(focalRatio.Value, wavelengthNm) / 2 / stepMicrons.Value : null;

    /// <summary>
    /// How far the temperature has run ahead of its own trailing average (°C; negative while cooling): the trailing
    /// average is an exponential one over <see cref="LagTime"/> of the readings given (time in Unix seconds, oldest
    /// first, ending at or before <paramref name="at"/>). Null with less than ten minutes of readings.
    /// </summary>
    public static double? LagOf(IReadOnlyList<(long At, double Temperature)> readings, long at) {
        double? trailing = null;
        long last = 0, first = 0;
        var now = double.NaN;
        foreach (var (t, value) in readings) {
            if (t > at || !double.IsFinite(value)) continue;
            // A gap of two hours or more: the tube has caught up, start again.
            if (trailing is null || t - last > 7200) {
                trailing = value;
                first = t;
            } else {
                var k = 1 - Math.Exp(-(t - last) / LagTime.TotalSeconds);
                trailing += k * (value - trailing.Value);
            }
            last = t;
            now = value;
        }
        return trailing is double tr && at - first >= 600 && at - last <= 1800 ? now - tr : null;
    }

    /// <summary>The model over these runs; null with fewer than three, or no spread of temperature.</summary>
    public static FocusLine? Fit(IReadOnlyList<FocusSample> runs, bool altitude = false, bool lag = false, FocusPrior? prior = null) {
        var usable = runs.Where(r => double.IsFinite(r.Temperature) && double.IsFinite(r.Position)
            && (!altitude || r.SinAltitude is double s && double.IsFinite(s)) && (!lag || r.Lag is double l && double.IsFinite(l))).ToList();
        var terms = 2 + (altitude ? 1 : 0) + (lag ? 1 : 0);
        if (usable.Count < terms + 1 && prior is null || usable.Count < 2) return null;
        if (Solve(usable, altitude, lag, prior) is not { } first) return null;
        var error = Rms(usable, first);
        var kept = error > 0 ? usable.Where(r => Math.Abs(r.Position - first.At(r.Temperature, r.SinAltitude, r.Lag)) <= OutlierErrors * error).ToList() : usable;
        var line = kept.Count >= terms + 1 && kept.Count < usable.Count && Solve(kept, altitude, lag, prior) is { } second ? second : first;
        if (!ReferenceEquals(line, first)) usable = kept;
        var mean = usable.Average(r => r.Position);
        double sse = usable.Sum(r => Math.Pow(r.Position - line.At(r.Temperature, r.SinAltitude, r.Lag), 2)), sst = usable.Sum(r => Math.Pow(r.Position - mean, 2));
        return line with { ErrorSteps = Math.Sqrt(sse / usable.Count), Runs = usable.Count, Outliers = runs.Count - usable.Count, R2 = sst > 0 ? 1 - sse / sst : 0, Prior = prior?.Source };
    }

    private static double Rms(List<FocusSample> runs, FocusLine line) =>
        Math.Sqrt(runs.Average(r => Math.Pow(r.Position - line.At(r.Temperature, r.SinAltitude, r.Lag), 2)));

    /// <summary>Normal equations about the means. A prior pulls the temperature slope as that many runs spread 2 °C either side would.</summary>
    private static FocusLine? Solve(List<FocusSample> runs, bool altitude, bool lag, FocusPrior? prior) {
        var n = runs.Count;
        var names = new List<Func<FocusSample, double>> { r => r.Temperature };
        if (altitude) names.Add(r => r.SinAltitude!.Value);
        if (lag) names.Add(r => r.Lag!.Value);
        var k = names.Count;
        var means = names.Select(f => runs.Average(f)).ToArray();
        var my = runs.Average(r => r.Position);
        var a = new double[k, k + 1];
        foreach (var r in runs) {
            var x = names.Select((f, i) => f(r) - means[i]).ToArray();
            for (var i = 0; i < k; i++) {
                for (var j = 0; j < k; j++) a[i, j] += x[i] * x[j];
                a[i, k] += x[i] * (r.Position - my);
            }
        }
        if (prior is { Runs: > 0 } p && double.IsFinite(p.Slope)) {
            var weight = p.Runs * 4;
            a[0, 0] += weight;
            a[0, k] += weight * p.Slope;
        }
        if (a[0, 0] < 1e-6) return null;
        for (var i = 0; i < k; i++) {
            var pivot = a[i, i];
            // A term with no spread of its own (every run at one altitude) cannot be fitted.
            if (Math.Abs(pivot) < 1e-9) return null;
            for (var j = i; j <= k; j++) a[i, j] /= pivot;
            for (var r = 0; r < k; r++) {
                if (r == i) continue;
                var f = a[r, i];
                for (var j = i; j <= k; j++) a[r, j] -= f * a[i, j];
            }
        }
        var b = Enumerable.Range(0, k).Select(i => a[i, k]).ToArray();
        var intercept = my - b.Select((v, i) => v * means[i]).Sum();
        return new FocusLine {
            Slope = b[0], Intercept = intercept, Altitude = altitude ? b[1] : null, Lag = lag ? b[altitude ? 2 : 1] : null, ErrorSteps = 0, Runs = n,
        };
    }

    /// <summary>The night a run belongs to (noon to noon UTC: near enough for holding a night out).</summary>
    public static long NightOf(long unix) => (unix - 43200) / 86400;

    /// <summary>
    /// How well the model predicts runs of nights it was not fitted to: each night in turn is left out, the model is
    /// fitted to the rest and asked where that night's runs came to focus. The RMS of the misses, steps; null with
    /// fewer than three nights or when a fit cannot be made. Only runs that have every term asked for are used, so
    /// compare models on the same runs.
    /// </summary>
    public static double? HeldOutError(IReadOnlyList<FocusSample> runs, bool altitude = false, bool lag = false, Func<IReadOnlyList<FocusSample>, FocusLine?>? fit = null) {
        var nights = runs.GroupBy(r => NightOf(r.At)).ToList();
        if (nights.Count < 3) return null;
        double sum = 0;
        var count = 0;
        foreach (var night in nights) {
            var rest = runs.Where(r => NightOf(r.At) != night.Key).ToList();
            var line = fit is null ? Fit(rest, altitude, lag) : fit(rest);
            if (line is null) return null;
            foreach (var r in night) {
                sum += Math.Pow(r.Position - line.At(r.Temperature, r.SinAltitude, r.Lag), 2);
                count++;
            }
        }
        return count == 0 ? null : Math.Sqrt(sum / count);
    }

    /// <summary>Altitude is tried once this many runs carry it, over this many nights.</summary>
    public const int AltitudeRuns = 20;
    public const int AltitudeNights = 5;

    /// <summary>
    /// The model for these runs with only the terms that earn their place. Altitude is tried on the runs that carry it
    /// (at least <see cref="AltitudeRuns"/> over <see cref="AltitudeNights"/> nights) and kept when the held-out error
    /// falls by <see cref="TermMustGain"/> or more against the plain line on the same runs; the model is then fitted to
    /// those runs. Otherwise the plain line over every run.
    /// </summary>
    public static FocusLine? Choose(IReadOnlyList<FocusSample> runs, FocusPrior? prior = null) {
        var with = runs.Where(r => r.SinAltitude is double s && double.IsFinite(s)).ToList();
        if (with.Count >= AltitudeRuns && with.Select(r => NightOf(r.At)).Distinct().Count() >= AltitudeNights
            && HeldOutError(with) is double plain && HeldOutError(with, altitude: true) is double tipped && tipped <= plain * (1 - TermMustGain)
            && Fit(with, altitude: true, prior: prior) is { } line) {
            return line;
        }
        return Fit(runs, prior: prior);
    }

    /// <summary>The median of pairwise slopes (pairs at least 0.5 °C apart) and the median intercept: the coach's fit before this model, kept for the bench's before column.</summary>
    public static FocusLine? TheilSen(IReadOnlyList<FocusSample> runs) {
        var slopes = new List<double>();
        for (var i = 0; i < runs.Count; i++)
            for (var j = i + 1; j < runs.Count; j++)
                if (Math.Abs(runs[j].Temperature - runs[i].Temperature) >= 0.5)
                    slopes.Add((runs[j].Position - runs[i].Position) / (runs[j].Temperature - runs[i].Temperature));
        if (slopes.Count < 3) return null;
        var slope = Median(slopes);
        var intercept = Median(runs.Select(r => r.Position - slope * r.Temperature));
        var line = new FocusLine { Slope = slope, Intercept = intercept, ErrorSteps = 0, Runs = runs.Count };
        return line with { ErrorSteps = Math.Sqrt(runs.Average(r => Math.Pow(r.Position - line.At(r.Temperature), 2))) };
    }

    private static double Median(IEnumerable<double> values) {
        var list = values.Where(double.IsFinite).OrderBy(v => v).ToList();
        return list.Count == 0 ? double.NaN : list.Count % 2 == 1 ? list[list.Count / 2] : (list[list.Count / 2 - 1] + list[list.Count / 2]) / 2;
    }
}

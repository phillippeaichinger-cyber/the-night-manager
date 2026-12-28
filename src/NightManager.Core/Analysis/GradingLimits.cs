using System.Globalization;

namespace NightManager.Core.Analysis;

/// <summary>
/// The user's own hard limits for a setup (chosen in the app, <see cref="Contracts.CommandTypes.SetGradingLimits"/>):
/// a light sub over any of them is rejected, whatever the rest of the night looks like. Each is optional; with none set
/// (the default) grading is exactly as without them. Applied to new subs only.
/// </summary>
public sealed record GradingLimits {
    /// <summary>Largest guiding RMS (total, arcseconds).</summary>
    public double? GuidingMax { get; init; }
    /// <summary>Largest star FWHM (arcseconds).</summary>
    public double? FwhmMax { get; init; }
    /// <summary>Largest HFR (pixels).</summary>
    public double? HfrMax { get; init; }
    /// <summary>Largest star eccentricity (0 round, towards 1 a line).</summary>
    public double? EccentricityMax { get; init; }
    /// <summary>Fewest stars.</summary>
    public int? MinStars { get; init; }

    public bool IsEmpty => GuidingMax is null && FwhmMax is null && HfrMax is null && EccentricityMax is null && MinStars is null;

    // The command's argument names.
    public const string GuidingKey = "guidingMax";
    public const string FwhmKey = "fwhmMax";
    public const string HfrKey = "hfrMax";
    public const string EccentricityKey = "eccentricityMax";
    public const string StarsKey = "minStars";
    public static readonly IReadOnlyList<string> Keys = [GuidingKey, FwhmKey, HfrKey, EccentricityKey, StarsKey];

    /// <summary>
    /// Limits that survive a hand-edited or damaged settings file: anything out of range is dropped (that limit is off).
    /// </summary>
    public GradingLimits Normalized() => new() {
        GuidingMax = InRange(GuidingMax, 100),
        FwhmMax = InRange(FwhmMax, 100),
        HfrMax = InRange(HfrMax, 100),
        EccentricityMax = EccentricityMax is double e && double.IsFinite(e) && e > 0 && e < 1 ? e : null,
        MinStars = MinStars is >= 1 and <= 1_000_000 ? MinStars : null
    };

    private static double? InRange(double? value, double max) => value is double v && double.IsFinite(v) && v > 0 && v <= max ? v : null;

    /// <summary>
    /// The command's arguments as limits. The arguments are the whole set: a limit that is absent, empty, "off" or 0 is
    /// off. A value that is not a number, negative, or beyond anything a real sub could show (guiding or FWHM over
    /// 100", HFR over 100 px, eccentricity not between 0 and 1, stars not a whole number from 1 to 1,000,000), or an
    /// unknown name, refuses the whole command: <paramref name="error"/> says which, and nothing is stored.
    /// </summary>
    public static GradingLimits? Parse(IReadOnlyDictionary<string, string>? args, out string? error) {
        error = null;
        double? guiding = null, fwhm = null, hfr = null, eccentricity = null;
        int? stars = null;
        foreach (var (rawName, rawValue) in args ?? new Dictionary<string, string>()) {
            var name = rawName?.Trim() ?? string.Empty;
            if (!Keys.Contains(name, StringComparer.Ordinal)) {
                error = $"\"{name}\" is not a grading limit.";
                return null;
            }
            var text = rawValue?.Trim() ?? string.Empty;
            if (text.Length == 0 || text.Equals("off", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value < 0) {
                error = $"The limit {name} must be a number above zero.";
                return null;
            }
            if (value == 0) {
                continue;
            }
            switch (name) {
                case GuidingKey when value <= 100: guiding = value; break;
                case FwhmKey when value <= 100: fwhm = value; break;
                case HfrKey when value <= 100: hfr = value; break;
                case EccentricityKey when value < 1: eccentricity = value; break;
                case StarsKey when value <= 1_000_000 && value == Math.Floor(value): stars = (int)value; break;
                default:
                    error = name switch {
                        EccentricityKey => "The eccentricity limit must be between 0 and 1.",
                        StarsKey => "The fewest stars must be a whole number up to 1,000,000.",
                        _ => $"The limit {name} can be at most 100."
                    };
                    return null;
            }
        }
        return new GradingLimits { GuidingMax = guiding, FwhmMax = fwhm, HfrMax = hfr, EccentricityMax = eccentricity, MinStars = stars };
    }

    /// <summary>
    /// A stored limit exactly as it is, in plain digits: reading it back gives the same number, and a small limit is never
    /// rounded to "0" (which the apps show as off).
    /// </summary>
    public static string Exact(double value) {
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        if (!text.Contains('E')) {
            return text;
        }
        // "1.5E-07": the same shortest digits, written out without the exponent.
        var parts = text.Split('E');
        var digits = parts[0].Replace(".", string.Empty, StringComparison.Ordinal).TrimStart('-');
        var point = parts[0].TrimStart('-').IndexOf('.') is var at and >= 0 ? at : digits.Length;
        var shifted = point + int.Parse(parts[1], CultureInfo.InvariantCulture);
        var plain = shifted <= 0 ? "0." + new string('0', -shifted) + digits
            : shifted >= digits.Length ? digits + new string('0', shifted - digits.Length)
            : digits[..shifted] + "." + digits[shifted..];
        return (value < 0 ? "-" : string.Empty) + plain;
    }

    /// <summary>The limits as the command's arguments (only those set): what the app reads back.</summary>
    public IReadOnlyDictionary<string, string> ToArgs() {
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        void Put(string key, double? value) { if (value is double v) args[key] = Exact(v); }
        Put(GuidingKey, GuidingMax);
        Put(FwhmKey, FwhmMax);
        Put(HfrKey, HfrMax);
        Put(EccentricityKey, EccentricityMax);
        Put(StarsKey, MinStars);
        return args;
    }

    /// <summary>"guiding 1.00", FWHM 10.00"" for the command's answer; "none" when all are off.</summary>
    public string Describe() {
        var parts = new List<string>();
        string N(double v) => v >= 0.005 ? v.ToString("0.00", CultureInfo.InvariantCulture) : Exact(v);
        if (GuidingMax is double g) parts.Add($"guiding {N(g)}\"");
        if (FwhmMax is double f) parts.Add($"FWHM {N(f)}\"");
        if (HfrMax is double h) parts.Add($"HFR {N(h)} px");
        if (EccentricityMax is double e) parts.Add($"eccentricity {N(e)}");
        if (MinStars is int s) parts.Add($"at least {s.ToString(CultureInfo.InvariantCulture)} stars");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }
}

/// <summary>
/// When PHD2 reported the guide star lost (its StarLost events), kept for a few hours so a saved sub can be asked
/// whether it happened during its exposure. Thread-safe: the guider's event stream writes, the save worker reads.
/// </summary>
public sealed class StarLostLog {
    private static readonly TimeSpan Keep = TimeSpan.FromHours(3);
    private const int Max = 5000;
    private readonly object gate = new();
    private readonly List<DateTimeOffset> lost = [];

    public void Add(DateTimeOffset at) {
        lock (gate) {
            lost.Add(at);
            var floor = at - Keep;
            var drop = lost.FindIndex(t => t >= floor);
            if (drop > 0) lost.RemoveRange(0, drop);
            if (lost.Count > Max) lost.RemoveRange(0, lost.Count - Max);
        }
    }

    /// <summary>Whether the star was reported lost at any moment from <paramref name="from"/> to <paramref name="to"/> (both included).</summary>
    public bool During(DateTimeOffset from, DateTimeOffset to) {
        lock (gate) {
            return lost.Any(t => t >= from && t <= to);
        }
    }
}

/// <summary>How much of an exposure the plugin's own guide steps cover.</summary>
/// <summary>
/// Since when the plugin has been recording guide steps without a gap. The share of a sub its steps cover only means
/// something when recording was on for the whole exposure; with recording off (the user's switch) or turned on partway,
/// missing steps say nothing about the guiding. Thread-safe.
/// </summary>
public sealed class GuideRecording {
    private readonly object gate = new();
    private DateTimeOffset? since;

    /// <summary>Recording counts as on from <paramref name="start"/> until told otherwise.</summary>
    public GuideRecording(DateTimeOffset start) => since = start;

    /// <summary>Called with the switch's state whenever it is looked at (every guide step, every saved sub).</summary>
    public void Observe(bool on, DateTimeOffset now) {
        lock (gate) {
            if (!on) since = null;
            else since ??= now;
        }
    }

    /// <summary>True when recording is on and has been since <paramref name="from"/> or earlier.</summary>
    public bool Whole(DateTimeOffset from) {
        lock (gate) return since is { } started && started <= from;
    }
}

public static class GuidingCoverage {
    /// <summary>The exposure is cut into stretches this long; one with a guide step in it counts as covered.</summary>
    public static readonly TimeSpan Stretch = TimeSpan.FromSeconds(15);
    /// <summary>Below this share the guiding figure only describes part of the sub.</summary>
    public const double Partial = 0.5;

    /// <summary>
    /// The share (0–1) of <paramref name="from"/>…<paramref name="to"/> with guide steps: the exposure in 15 s stretches,
    /// those holding at least one step. Null for an exposure too short to judge (under two stretches) or a backwards one.
    /// </summary>
    public static double? Fraction(IEnumerable<DateTimeOffset> steps, DateTimeOffset from, DateTimeOffset to) {
        var length = to - from;
        if (length < Stretch + Stretch) {
            return null;
        }
        var count = (int)Math.Ceiling(length.TotalSeconds / Stretch.TotalSeconds);
        var covered = new bool[count];
        foreach (var at in steps) {
            if (at < from || at > to) continue;
            covered[Math.Min(count - 1, (int)((at - from).TotalSeconds / Stretch.TotalSeconds))] = true;
        }
        return covered.Count(c => c) / (double)count;
    }
}

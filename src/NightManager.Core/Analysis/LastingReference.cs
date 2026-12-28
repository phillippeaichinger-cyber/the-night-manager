using System.Globalization;
using NightManager.Core.Json;

namespace NightManager.Core.Analysis;

/// <summary>One night of a group's accepted subs, summed up: the night's key ("2026-10-16"), its value and how many subs.</summary>
public sealed record LastingNight {
    public required string Key { get; init; }
    public required double Value { get; init; }
    public required int Count { get; init; }
}

/// <summary>A group's nights (oldest first) and the accepted subs of the night still being imaged.</summary>
public sealed class LastingGroup {
    public List<LastingNight> Nights { get; set; } = [];
    public string? OpenKey { get; set; }
    public List<double> Open { get; set; } = [];
}

/// <summary>What the lasting reference says about one sub (null parts: no reference yet, or nothing to compare).</summary>
public sealed record LastingComparison {
    /// <summary>The sub's star size (altitude-corrected) over the rig's usual for the filter.</summary>
    public double? SizeRatio { get; init; }
    public double? SizeReference { get; init; }
    /// <summary>The sub's star size as compared: arcseconds when the image scale is known, else pixels; at the zenith.</summary>
    public double? Size { get; init; }
    public bool SizeInArcsec { get; init; }
    public int SizeNights { get; init; }
    /// <summary>The sub's star brightness (airmass-corrected) over the field's clear level.</summary>
    public double? BrightnessRatio { get; init; }
    /// <summary>Earlier nights behind the clear level (0: only tonight's own subs so far).</summary>
    public int BrightnessNights { get; init; }
    /// <summary>The rig's usual guiding RMS (arcseconds) and the nights behind it.</summary>
    public double? GuidingReference { get; init; }
    public int GuidingNights { get; init; }
    /// <summary>
    /// How much bigger this sub's guiding makes the stars than the rig's usual guiding would (1.20 = 20 % bigger), by
    /// star size² = seeing² + k·RMS². Null without a guiding reference, a guiding RMS or the image scale.
    /// </summary>
    public double? GuidingGrowth { get; init; }
    /// <summary>The star size (arcseconds) the growth is measured against: the rig's usual, else this sub's own with the excess taken out.</summary>
    public double? GuidingBase { get; init; }
}

/// <summary>
/// The rig's lasting reference, kept on the PC across nights (docs/REPLAY-BENCH.md, docs/STACK-VALUE.md): what this
/// rig's stars usually look like through each filter, and how bright each target field's stars are on a clear night.
/// The rolling comparison (<see cref="FrameGrader"/>) only knows the last few subs, is cleared by every autofocus and
/// learns from marginal subs, so it cannot see a night that starts badly, cloud that arrives during an autofocus, or a
/// slow decline. This can, because it is built from accepted subs of earlier nights only and moves slowly.
///
/// Star size: per filter and binning, the median of the nightly medians of accepted subs over the last
/// <see cref="SizeNights"/> nights (none older than <see cref="MaxAgeDays"/> days, so it follows the seasons), each sub's
/// HFR in arcseconds brought to the zenith by airmass^<see cref="SizeAirmassExponent"/>. It exists from
/// <see cref="MinSizeNights"/> nights.
///
/// Star brightness: per target field and reference star list (<see cref="Optics.FieldFlux"/>), each night's clear level
/// is the 80th percentile of its accepted subs' airmass-corrected brightness; the field's clear level is the 80th
/// percentile of the last <see cref="BrightnessNights"/> nights' levels (the highest while there are fewer than 5),
/// tonight's own among them once it has <see cref="MinOpenSubs"/> accepted subs. A run of hazy nights therefore does
/// not pull it down, and a new target has a level during its first night.
///
/// Guiding: for the rig as a whole (guiding does not depend on the filter), by the star-size rule exactly: each night's
/// median RMS of accepted subs, the median of the last <see cref="SizeNights"/> nights with <see cref="MinSizeSubs"/>
/// such subs, from <see cref="MinSizeNights"/> nights, none older than <see cref="MaxAgeDays"/> days, re-based the same
/// way after a lasting change. A sub's guiding is not judged by its RMS ratio (a mount that guides at 0.3″ may double
/// that and show nothing) but by what it does to the stars: √(1 + k·(RMS² − usual²)/size²), with k the rig's own
/// (<see cref="GuidingK"/>) when its fit is well determined, else the theory's (<see cref="GuidingSwellK"/>), and size the
/// rig's usual star size for the filter.
/// Not thread-safe: call under the grader's lock.
/// </summary>
public sealed class LastingReference {
    public const int CurrentVersion = 1;
    /// <summary>Star size grows with airmass by about this power: 0.6 for pure seeing; real subs of two rigs gave 0.0 (66 mm, 1.7″/px) to 0.2–0.4 (130 mm, 0.9″/px).</summary>
    public const double SizeAirmassExponent = 0.25;
    public const int SizeNights = 30;
    public const int MinSizeNights = 3;
    public const int RebaseNights = 5;
    /// <summary>A night counts towards the star-size reference with at least this many accepted subs of the filter.</summary>
    public const int MinSizeSubs = 8;
    public const int BrightnessNights = 20;
    /// <summary>A night's clear level needs this many accepted subs; so does tonight's own, before it is used.</summary>
    public const int MinBrightnessSubs = 3;
    public const int MinOpenSubs = 5;
    public const int MaxAgeDays = 120;
    /// <summary>Star size² gained per guiding RMS², both in arcseconds (HFR, total RMS): see <see cref="Exposure.GuidingSwell.TheoryK"/>.</summary>
    public const double GuidingSwellK = Exposure.GuidingSwell.TheoryK;
    /// <summary>The one group the guiding reference lives in.</summary>
    public const string GuidingKey = "rig";
    private const int MaxGroups = 400;

    public int Version { get; set; } = CurrentVersion;
    /// <summary>Per "filter|binning".</summary>
    public Dictionary<string, LastingGroup> StarSize { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per field key and reference list id.</summary>
    public Dictionary<string, LastingGroup> Brightness { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The rig's guiding RMS, arcseconds: one group (<see cref="GuidingKey"/>). Absent in files from before it.</summary>
    public Dictionary<string, LastingGroup> Guiding { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// This rig's own k in star size² = seeing² + k·RMS², when its fit is well determined
    /// (<see cref="Exposure.GuidingSwell"/>, set when the sub-length advice is worked out); null: the theory's.
    /// </summary>
    public double? GuidingK { get; set; }
    /// <summary>When the star-size history was last cleared (an optics change).</summary>
    public DateTimeOffset? ResetAt { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Dirty { get; private set; }

    /// <summary>Extinction per airmass (magnitudes) for the brightness correction: red and narrowband red less, blue more.</summary>
    public static double Extinction(string? filter) {
        var f = new string((filter ?? string.Empty).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (f is "h" or "s" or "r" or "s2" or "n2" || f.StartsWith("ha") || f.StartsWith("hydrogen") || f.StartsWith("sii") || f.StartsWith("red") || f.StartsWith("sul")) return 0.10;
        if (f is "b" || f.StartsWith("blue")) return 0.25;
        return 0.16;
    }

    /// <summary>A flux as it would be at the zenith: f·10^(0.4·k·(X − 1)).</summary>
    public static double AtZenith(double flux, double? airmass, string? filter) =>
        airmass is double x && x >= 1 && double.IsFinite(x) ? flux * Math.Pow(10, 0.4 * Extinction(filter) * (Math.Min(x, 5) - 1)) : flux;

    public static string SizeKey(FrameMetrics frame) => $"{(frame.Filter ?? string.Empty).Trim()}|{frame.Binning ?? string.Empty}";

    /// <summary>The sub's star size as the reference holds it: arcseconds when the scale is known (else pixels), at the zenith.</summary>
    public static double? SizeOf(FrameMetrics frame) {
        if (frame.Hfr is not double hfr || hfr <= 0) return null;
        var size = frame.Scale is > 0 ? hfr * frame.Scale.Value : hfr;
        return frame.Airmass is double x && x >= 1 && double.IsFinite(x) ? size / Math.Pow(Math.Min(x, 5), SizeAirmassExponent) : size;
    }

    public static double? BrightnessOf(FrameMetrics frame) =>
        frame.FieldFlux is double flux && flux > 0 && !string.IsNullOrEmpty(frame.FieldKey) ? AtZenith(flux, frame.Airmass, frame.Filter) : null;

    public static double? GuidingOf(FrameMetrics frame) => frame.GuidingRmsTotal is double rms && rms > 0 && double.IsFinite(rms) ? rms : null;

    /// <summary>This sub against the reference, as it stood before the sub.</summary>
    public LastingComparison Compare(FrameMetrics frame, string nightKey) {
        double? sizeRatio = null, sizeReference = null, brightnessRatio = null;
        int sizeNights = 0, brightnessNights = 0;
        var size = SizeOf(frame);
        if (size is double s && StarSize.TryGetValue(SizeKey(frame), out var sizes)) {
            var nights = Rebased(Usable(sizes, nightKey, SizeNights, MinSizeSubs, 0.5));
            if (nights.Count >= MinSizeNights) {
                sizeNights = nights.Count;
                sizeReference = Quantile(nights.Select(n => n.Value), 0.5);
                sizeRatio = s / sizeReference;
            }
        }
        if (BrightnessOf(frame) is double b && Brightness.TryGetValue(frame.FieldKey!, out var field)) {
            var nights = Usable(field, nightKey, BrightnessNights, MinBrightnessSubs, 0.8);
            brightnessNights = nights.Count;
            // The same rule as the server's clear-sky level (backend analysis/transparency.ts): the nights' levels, tonight's
            // own among them once it has enough subs; the highest while there are fewer than 5, then their 80th percentile.
            var levels = nights.Select(n => n.Value).ToList();
            if (field.OpenKey == nightKey && field.Open.Count >= MinOpenSubs) levels.Add(Quantile(field.Open, 0.8));
            double? level = levels.Count == 0 ? null : levels.Count < 5 ? levels.Max() : Quantile(levels, 0.8);
            if (level is > 0) brightnessRatio = b / level;
        }
        double? guidingReference = null, guidingGrowth = null, guidingBase = null;
        var guidingNights = 0;
        if (GuidingOf(frame) is double rms && Guiding.TryGetValue(GuidingKey, out var guiding)) {
            var nights = Rebased(Usable(guiding, nightKey, SizeNights, MinSizeSubs, 0.5));
            if (nights.Count >= MinSizeNights) {
                guidingNights = nights.Count;
                var usual = Quantile(nights.Select(n => n.Value), 0.5);
                guidingReference = usual;
                // Only with the image scale: star size and guiding must both be in arcseconds.
                if (frame.Scale is > 0 && size is double own) {
                    var excess = (GuidingK is > 0 and <= GuidingSwellK ? GuidingK.Value : GuidingSwellK) * (rms * rms - usual * usual);
                    // Against the rig's usual star size; without one, this sub's own with the excess taken out (never below half of it).
                    var against = sizeReference ?? Math.Sqrt(Math.Max(own * own - excess, 0.25 * own * own));
                    guidingBase = against;
                    guidingGrowth = excess <= 0 ? 1 : Math.Sqrt(1 + excess / (against * against));
                }
            }
        }
        return new LastingComparison {
            SizeRatio = sizeRatio, SizeReference = sizeReference, Size = size, SizeInArcsec = frame.Scale is > 0, SizeNights = sizeNights,
            BrightnessRatio = brightnessRatio, BrightnessNights = brightnessNights,
            GuidingReference = guidingReference, GuidingNights = guidingNights, GuidingGrowth = guidingGrowth, GuidingBase = guidingBase,
        };
    }

    /// <summary>Adds an accepted sub to its night. Marginal and rejected subs never reach the reference.</summary>
    public void Observe(FrameMetrics frame, string verdict, string nightKey) {
        if (verdict != Contracts.Verdicts.Accept || !FrameGrader.IsLight(frame.ImageType)) return;
        if (SizeOf(frame) is double size) Add(StarSize, SizeKey(frame), nightKey, size, MinSizeSubs, 0.5, SizeNights);
        if (BrightnessOf(frame) is double brightness) Add(Brightness, frame.FieldKey!, nightKey, brightness, MinBrightnessSubs, 0.8, BrightnessNights);
        if (GuidingOf(frame) is double rms) Add(Guiding, GuidingKey, nightKey, rms, MinSizeSubs, 0.5, SizeNights);
    }

    /// <summary>The rig's fitted k (null: not well determined, the theory's is used).</summary>
    public void SetGuidingK(double? k) {
        var rounded = k is double v && double.IsFinite(v) ? Math.Round(v, 3) : (double?)null;
        if (rounded == GuidingK) return;
        GuidingK = rounded;
        Dirty = true;
    }

    /// <summary>The mount or guider changed (the user said so): the guiding history no longer describes this rig.</summary>
    public void ResetGuiding() {
        Guiding.Clear();
        Dirty = true;
    }

    /// <summary>The optics changed (the user said so): the star-size history no longer describes this rig.</summary>
    public void ResetStarSize(DateTimeOffset now) {
        StarSize.Clear();
        ResetAt = now;
        Dirty = true;
    }

    private void Add(Dictionary<string, LastingGroup> groups, string key, string nightKey, double value, int minSubs, double quantile, int keep) {
        if (!groups.TryGetValue(key, out var group)) {
            if (groups.Count >= MaxGroups) {
                var oldest = groups.MinBy(g => g.Value.OpenKey ?? g.Value.Nights.LastOrDefault()?.Key ?? string.Empty).Key;
                groups.Remove(oldest);
            }
            groups[key] = group = new LastingGroup();
        }
        if (group.OpenKey != nightKey) {
            Close(group, minSubs, quantile, keep);
            group.OpenKey = nightKey;
        }
        if (group.Open.Count < 2000) group.Open.Add(Math.Round(value, 3));
        Dirty = true;
    }

    /// <summary>Folds the open night into the nights (when it has enough subs) and starts an empty one.</summary>
    private static void Close(LastingGroup group, int minSubs, double quantile, int keep) {
        if (group.OpenKey is { } key && group.Open.Count >= minSubs) {
            group.Nights.RemoveAll(n => n.Key == key);
            group.Nights.Add(new LastingNight { Key = key, Value = Math.Round(Quantile(group.Open, quantile), 3), Count = group.Open.Count });
            group.Nights.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            if (group.Nights.Count > keep) group.Nights.RemoveRange(0, group.Nights.Count - keep);
        }
        group.Open = [];
    }

    /// <summary>The group's nights before <paramref name="nightKey"/> that still count: recent enough, with enough subs.</summary>
    private static List<LastingNight> Usable(LastingGroup group, string nightKey, int keep, int minSubs, double quantile) {
        var earliest = DateTime.TryParseExact(nightKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var night)
            ? night.AddDays(-MaxAgeDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty;
        var nights = group.Nights.Where(n => string.CompareOrdinal(n.Key, nightKey) < 0 && string.CompareOrdinal(n.Key, earliest) >= 0 && n.Count >= minSubs).ToList();
        // A night left open (NINA closed before the next night began) counts once the next night has started.
        if (group.OpenKey is { } open && string.CompareOrdinal(open, nightKey) < 0 && string.CompareOrdinal(open, earliest) >= 0 && group.Open.Count >= minSubs
            && nights.All(n => n.Key != open)) {
            nights.Add(new LastingNight { Key = open, Value = Quantile(group.Open, quantile), Count = group.Open.Count });
        }
        return nights.Count > keep ? nights.GetRange(nights.Count - keep, keep) : nights;
    }

    /// <summary>
    /// After the optics change (a new corrector, collimation, a camera moved) the rig's usual is a different one. When the
    /// last <see cref="RebaseNights"/> nights all sit beyond the earlier nights' 10–90 % range on the same side, the earlier
    /// nights are left out: the reference is then those recent nights alone. Five nights of seeing all worse than nine in
    /// ten earlier nights would do the same, and are rare.
    /// </summary>
    internal static List<LastingNight> Rebased(List<LastingNight> nights) {
        if (nights.Count < RebaseNights + MinSizeNights) return nights;
        var earlier = nights.GetRange(0, nights.Count - RebaseNights);
        var recent = nights.GetRange(nights.Count - RebaseNights, RebaseNights);
        double low = Quantile(earlier.Select(n => n.Value), 0.1), high = Quantile(earlier.Select(n => n.Value), 0.9);
        return recent.All(n => n.Value > high) || recent.All(n => n.Value < low) ? recent : nights;
    }

    internal static double Quantile(IEnumerable<double> values, double q) {
        var sorted = values.Where(double.IsFinite).Order().ToArray();
        if (sorted.Length == 0) return double.NaN;
        var position = (sorted.Length - 1) * q;
        int low = (int)Math.Floor(position), high = (int)Math.Ceiling(position);
        return sorted[low] + (sorted[high] - sorted[low]) * (position - low);
    }

    public static LastingReference Load(string path) {
        try {
            if (File.Exists(path) && NmJson.Deserialize<LastingReference>(File.ReadAllText(path)) is { Version: CurrentVersion } loaded) {
                loaded.StarSize = new(loaded.StarSize ?? [], StringComparer.OrdinalIgnoreCase);
                loaded.Brightness = new(loaded.Brightness ?? [], StringComparer.OrdinalIgnoreCase);
                loaded.Guiding = new(loaded.Guiding ?? [], StringComparer.OrdinalIgnoreCase);
                return loaded;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
            // A lost file only means the reference builds up again.
        }
        return new LastingReference();
    }

    public void Save(string path) {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, NmJson.Serialize(this));
        File.Move(temporary, path, overwrite: true);
        Dirty = false;
    }
}

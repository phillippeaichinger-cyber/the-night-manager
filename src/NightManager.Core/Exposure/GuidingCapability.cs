namespace NightManager.Core.Exposure;

/// <summary>
/// One sub's guiding: when, how long, and its RMS (arcsec). <paramref name="Size"/>: the sub's star size (HFR in
/// arcseconds, at the zenith) when it was measured and the image scale is known, else 0. <paramref name="Group"/>: a
/// number that is the same for subs of one target and filter (star size is only compared within one night of one).
/// </summary>
public readonly record struct GuidingSample(long UnixSeconds, double Seconds, double Rms, double Size = 0, int Group = 0);

/// <summary>What actually happened at one sub length: how many subs, how many had guiding over the threshold, on how many nights.</summary>
public sealed record GuidingAtLength(double Seconds, int Subs, int Spoiled, int Nights) {
    public double Share => Subs == 0 ? 0 : Spoiled / (double)Subs;
}

/// <summary>
/// Where guiding starts to swell this rig's stars (docs/NIGHT-ANALYSIS.md §5): star size² = seeing² + k·RMS², both in
/// arcseconds, fitted over the rig's own subs.
///
/// Physics: a star's light is spread by the seeing and optics, then smeared by the guiding error, and the two add in
/// quadrature. For a round (Gaussian) star HFR = 1.1774 σ per axis, and a total RMS R shared evenly between the axes
/// is σ² = R²/2 per axis, so k = 1.1774²/2 = <see cref="TheoryK"/>. That is the most guiding alone can do. A real rig
/// usually shows less: the guider's RMS also holds the guide star's own seeing jitter and centroid noise, which the
/// main camera never sees as extra blur.
///
/// The fit: subs are compared only within one night of one target and filter (each such group has its own seeing),
/// by least squares of (size² − group mean) on (RMS² − group mean), with one pass that drops subs more than three
/// residuals out (a sub that lost focus). A fitted k above the theory is not believed: seeing and wind move the guide
/// star and swell the stars together, so it is capped at <see cref="TheoryK"/>. A fit that is not well determined
/// (fewer than <see cref="MinSubs"/> subs or <see cref="MinGroups"/> groups, or an error above
/// <see cref="MaxSigma"/>, the error being the larger of the fit's own and half the difference between the even
/// and the odd nights' fits) is not used either: the theory's k stands in, and <see cref="Fitted"/> says so.
/// </summary>
public sealed record GuidingSwell {
    /// <summary>1.1774² / 2: HFR² gained per (total RMS)² for a round star and guiding error shared between the axes.</summary>
    public const double TheoryK = 0.693;
    public const int MinSubs = 200;
    public const int MinGroups = 5;
    public const int MinGroupSubs = 8;
    public const double MaxSigma = 0.15;

    /// <summary>The k in use: the fitted one when it is well determined (never above the theory), else the theory's.</summary>
    public required double K { get; init; }
    /// <summary>The k the fit gave, before the cap (null: too little to fit at all).</summary>
    public double? FittedK { get; init; }
    public double? Sigma { get; init; }
    public bool Fitted { get; init; }
    public int Subs { get; init; }
    public int Groups { get; init; }
    /// <summary>The rig's star size with guiding taken out (HFR, arcseconds, zenith): the median of √(size² − k·RMS²).</summary>
    public required double Seeing { get; init; }

    /// <summary>How much bigger guiding of this RMS makes the stars than perfect guiding would (1.10 = 10 % bigger).</summary>
    public double Growth(double rms) => Seeing > 0 ? Math.Sqrt(1 + K * rms * rms / (Seeing * Seeing)) : 1;

    /// <summary>The guiding RMS at which stars are this much bigger (1.15 = 15 %) than perfect guiding would give.</summary>
    public double RmsFor(double growth) => K > 0 && growth > 1 ? Seeing * Math.Sqrt((growth * growth - 1) / K) : double.PositiveInfinity;

    /// <summary>Null when there are no subs with both a star size and guiding.</summary>
    public static GuidingSwell? Fit(IEnumerable<GuidingSample> samples) {
        var usable = samples.Where(s => s.Rms > 0 && s.Size > 0 && double.IsFinite(s.Rms) && double.IsFinite(s.Size)).ToList();
        if (usable.Count < MinGroupSubs) return null;
        var (fittedK, sigma, count, groups) = FitRows(usable);
        // The formal error assumes every sub is independent, which subs of one night are not: the two halves of the
        // record (even and odd nights) must also agree. Half their difference counts as the error when it is the larger.
        if (fittedK is not null) {
            var even = FitRows(usable.Where(s => (s.UnixSeconds - 43200) / 86400 % 2 == 0).ToList()).K;
            var odd = FitRows(usable.Where(s => (s.UnixSeconds - 43200) / 86400 % 2 != 0).ToList()).K;
            sigma = even is double e && odd is double o ? Math.Max(sigma ?? 0, Math.Abs(e - o) / 2) : double.PositiveInfinity;
        }
        var fitted = fittedK is not null && count >= MinSubs && groups >= MinGroups && sigma <= MaxSigma;
        var use = fitted ? Math.Clamp(fittedK!.Value, 0, TheoryK) : TheoryK;
        var seeing = Median(usable.Select(s => Math.Sqrt(Math.Max(s.Size * s.Size - use * s.Rms * s.Rms, 0.01 * s.Size * s.Size))));
        return new GuidingSwell {
            K = Math.Round(use, 3), FittedK = fittedK is double f ? Math.Round(f, 3) : null, Sigma = sigma is double g && double.IsFinite(g) ? Math.Round(g, 3) : null,
            Fitted = fitted, Subs = count, Groups = groups, Seeing = Math.Round(seeing, 3),
        };
    }

    /// <summary>The slope over these subs: within one night of one target and filter, one pass without the far-out subs.</summary>
    private static (double? K, double? Sigma, int Subs, int Groups) FitRows(List<GuidingSample> usable) {
        // A sub twice the group's usual size has lost focus and says nothing about guiding.
        var rows = new List<(double X, double Y)>();
        var groups = 0;
        foreach (var group in usable.GroupBy(s => (Night: (s.UnixSeconds - 43200) / 86400, s.Group))) {
            var list = group.ToList();
            if (list.Count < MinGroupSubs) continue;
            var typical = Median(list.Select(s => s.Size));
            list = list.Where(s => s.Size < 2 * typical).ToList();
            if (list.Count < MinGroupSubs) continue;
            double mx = list.Average(s => s.Rms * s.Rms), my = list.Average(s => s.Size * s.Size);
            rows.AddRange(list.Select(s => (s.Rms * s.Rms - mx, s.Size * s.Size - my)));
            groups++;
        }
        if (rows.Count < 20) return (null, null, rows.Count, groups);
        var (k, se) = Slope(rows);
        var limit = 3 * Math.Sqrt(rows.Average(r => (r.Y - k * r.X) * (r.Y - k * r.X)));
        var kept = rows.Where(r => Math.Abs(r.Y - k * r.X) <= limit).ToList();
        if (kept.Count >= 20 && kept.Count < rows.Count) (k, se) = Slope(kept);
        return double.IsFinite(k) && double.IsFinite(se) ? (k, se, rows.Count, groups) : (null, null, rows.Count, groups);
    }

    /// <summary>Least squares through the origin (the rows are already about their group means), and the slope's standard error.</summary>
    private static (double K, double Sigma) Slope(List<(double X, double Y)> rows) {
        double sxx = rows.Sum(r => r.X * r.X), sxy = rows.Sum(r => r.X * r.Y);
        if (!(sxx > 0)) return (double.NaN, double.NaN);
        var k = sxy / sxx;
        var residual = rows.Sum(r => (r.Y - k * r.X) * (r.Y - k * r.X)) / Math.Max(1, rows.Count - 1);
        return (k, Math.Sqrt(residual / sxx));
    }

    private static double Median(IEnumerable<double> values) {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count == 0 ? 0 : sorted[sorted.Count / 2];
    }
}

/// <summary>
/// What this mount's guiding has sustained over the year, and what it costs (docs/NIGHT-ANALYSIS.md §5).
///
/// A sub counts as spoiled by guiding when its RMS made the stars <see cref="SpoiledGrowth"/> bigger than perfect
/// guiding would have (the line at which the grader starts to mark stars as bigger), worked out from the rig's own
/// fit of star size against guiding (<see cref="GuidingSwell"/>). Without star sizes (no image scale, or an older
/// record) the earlier rule stands in: 1.5 × the median RMS, or the image scale when that is larger.
///
/// What a longer sub would do is read off the record, not assumed: consecutive subs of the usual length are joined
/// into blocks of two, three, four… (a sub twice as long has the mean of the two halves' RMS², which is exactly how a
/// brief excursion is diluted in a long sub), and each block is tested against the same threshold. So a brief spike
/// that spoils one short sub often does not spoil the long one, and a stretch of wind that spoils three in a row does.
/// For shorter subs than the record holds there is nothing to join; the loss is scaled by the same power of length
/// that the record shows between one and two sub lengths (0: no claim that shorter is safer).
/// </summary>
public sealed record GuidingCapability {
    /// <summary>Stars this much bigger than perfect guiding would give count as spoiled: the grader's own "bigger" line.</summary>
    public const double SpoiledGrowth = 1.15;

    public required double MedianRms { get; init; }
    public required int Subs { get; init; }
    public required int Nights { get; init; }
    /// <summary>"year" (this calendar year) or "12 months" (early in the year, when the year so far is too thin).</summary>
    public required string Period { get; init; }
    /// <summary>Spoiled subs per hour of exposure at the usual sub length (poor nights left out). Kept for older apps.</summary>
    public required double SpikesPerHour { get; init; }
    /// <summary>The RMS above which a sub counts as spoiled by guiding.</summary>
    public required double SpikeThreshold { get; init; }
    /// <summary>"stars": from the rig's fit of star size against guiding. "rule": 1.5 × median or the image scale.</summary>
    public string ThresholdFrom { get; init; } = "rule";
    /// <summary>Subs over the threshold, all nights counted.</summary>
    public int Spoiled { get; init; }
    /// <summary>Nights poor from start to finish (most subs over the threshold: wind, seeing, a slipping clutch). No sub length
    /// would have saved them, so they're left out of the comparison between lengths.</summary>
    public int BadNights { get; init; }
    /// <summary>The record at each sub length used often enough to say (at least <see cref="MinimumAtLength"/> subs), shortest first.</summary>
    public IReadOnlyList<GuidingAtLength> ByLength { get; init; } = [];
    /// <summary>The fit of star size against guiding, when the record has star sizes.</summary>
    public GuidingSwell? Swell { get; init; }
    /// <summary>How much bigger the usual guiding makes the stars than perfect guiding would (0.04 = 4 %); null without the fit.</summary>
    public double? StarGrowth { get; init; }
    /// <summary>The sub length the record mostly holds, seconds.</summary>
    public double TypicalSeconds { get; init; }
    /// <summary>Share of subs (so of imaging time) spoiled at the usual length and at 2, 3, 4, 6 and 8 times it, from the record.</summary>
    public IReadOnlyList<(double Seconds, double Loss, int Blocks)> LossByLength { get; init; } = [];
    /// <summary>How loss scales with length between one and two sub lengths: 0 the same, 1 in proportion. Null: not measurable.</summary>
    public double? Persistence { get; init; }

    public const int MinimumAtLength = 20;
    public const int MinimumBlocks = 20;
    public const int MinimumSubs = 40;

    /// <summary>The share (0–1) of subs of this length that guiding would spoil, from the record.</summary>
    public double LossAt(double seconds) {
        if (LossByLength.Count == 0 || !(seconds > 0)) return 0;
        var first = LossByLength[0];
        if (seconds <= first.Seconds) {
            return first.Loss * Math.Pow(seconds / first.Seconds, Persistence ?? 0);
        }
        for (var i = 1; i < LossByLength.Count; i++) {
            var (a, b) = (LossByLength[i - 1], LossByLength[i]);
            if (seconds <= b.Seconds) {
                var f = Math.Log(seconds / a.Seconds) / Math.Log(b.Seconds / a.Seconds);
                return a.Loss + (b.Loss - a.Loss) * f;
            }
        }
        // Beyond what the record can join: no better and no worse than the longest block measured.
        return LossByLength[^1].Loss;
    }

    /// <summary>
    /// The longest length the record can speak for (the largest block measured); beyond it <see cref="LossAt"/> only
    /// repeats the last figure.
    /// </summary>
    public double KnownTo => LossByLength.Count == 0 ? 0 : LossByLength[^1].Seconds;

    /// <summary>From the record: this calendar year, or the last 12 months while the year so far has too little.</summary>
    public static GuidingCapability? Assess(IEnumerable<GuidingSample> samples, double? imageScale, DateTimeOffset now) {
        var all = samples.Where(s => s.Rms > 0 && s.Seconds > 0 && double.IsFinite(s.Rms)).ToList();
        var yearStart = new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var year = all.Where(s => s.UnixSeconds >= yearStart && s.UnixSeconds <= now.ToUnixTimeSeconds()).ToList();
        var period = "year";
        if (year.Count < MinimumSubs * 5 || CountNights(year) < 5) {
            year = all.Where(s => s.UnixSeconds >= now.AddDays(-365).ToUnixTimeSeconds()).ToList();
            period = "12 months";
        }
        if (year.Count < MinimumSubs) {
            return null;
        }
        var sorted = year.Select(s => s.Rms).OrderBy(r => r).ToList();
        var median = sorted[sorted.Count / 2];
        var swell = GuidingSwell.Fit(year);
        var fromStars = swell is not null && double.IsFinite(swell.RmsFor(SpoiledGrowth));
        var threshold = fromStars ? swell!.RmsFor(SpoiledGrowth) : Math.Max(median * 1.5, imageScale ?? 0);
        var spoiled = year.Count(s => s.Rms > threshold);
        // Whole nights that were poor throughout aren't spikes: leave them out of the comparison.
        var bad = year.GroupBy(Night)
            .Where(n => n.Count() >= 5 && n.Count(s => s.Rms > threshold) > n.Count() / 2)
            .Select(n => n.Key)
            .ToHashSet();
        var good = year.Where(s => !bad.Contains(Night(s))).ToList();
        if (good.Count < MinimumSubs) good = year;
        // The length the record mostly holds, and what joining its subs says about longer ones.
        var typical = good.GroupBy(s => Math.Round(s.Seconds)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        var usual = good.Where(s => Math.Abs(s.Seconds - typical) <= 1).OrderBy(s => s.UnixSeconds).ToList();
        var losses = new List<(double Seconds, double Loss, int Blocks)>();
        foreach (var m in new[] { 1, 2, 3, 4, 6, 8 }) {
            var (blocks, over) = Blocks(usual, m, typical, threshold);
            if (blocks < MinimumBlocks) break;
            losses.Add((typical * m, over / (double)blocks, blocks));
        }
        double? persistence = losses.Count >= 2 && losses[0].Loss > 0 && losses[1].Loss > 0
            ? Math.Clamp(Math.Log2(losses[1].Loss / losses[0].Loss), 0, 1) : losses.Count >= 2 && losses[0].Loss > 0 ? 1 : null;
        var share = losses.Count > 0 ? Math.Min(losses[0].Loss, 0.999) : Math.Min(good.Count(s => s.Rms > threshold) / (double)good.Count, 0.999);
        var meanHours = (losses.Count > 0 ? typical : good.Average(s => s.Seconds)) / 3600;
        var perHour = meanHours > 0 ? -Math.Log(1 - share) / meanHours : 0;
        var byLength = year.GroupBy(s => Math.Round(s.Seconds))
            .Where(g => g.Count() >= MinimumAtLength)
            .OrderBy(g => g.Key)
            .Select(g => new GuidingAtLength(g.Key, g.Count(), g.Count(s => s.Rms > threshold), CountNights(g)))
            .ToList();
        return new GuidingCapability {
            MedianRms = Math.Round(median, 2), Subs = year.Count, Nights = CountNights(year), Period = period,
            SpikesPerHour = Math.Round(perHour, 3), SpikeThreshold = Math.Round(threshold, 2), ThresholdFrom = fromStars ? "stars" : "rule",
            Spoiled = spoiled, BadNights = bad.Count, ByLength = byLength,
            Swell = swell, StarGrowth = swell is null ? null : Math.Round(swell.Growth(median) - 1, 3),
            TypicalSeconds = typical, LossByLength = losses, Persistence = persistence is double p ? Math.Round(p, 2) : null,
        };
    }

    /// <summary>
    /// Joins consecutive subs (one after the other on the same night, no long gap) into blocks of <paramref name="m"/>:
    /// how many blocks, and how many whose joint RMS (the root of the mean square) is over the threshold.
    /// </summary>
    private static (int Blocks, int Over) Blocks(List<GuidingSample> usual, int m, double seconds, double threshold) {
        int blocks = 0, over = 0, run = 0;
        double sum = 0;
        // A dither, a filter change or a refocus between two subs still leaves them neighbours; a slew or a pause doesn't.
        var gap = seconds + Math.Max(180, seconds / 2);
        for (var i = 0; i < usual.Count; i++) {
            if (i > 0 && usual[i].UnixSeconds - usual[i - 1].UnixSeconds > gap) {
                run = 0;
                sum = 0;
            }
            sum += usual[i].Rms * usual[i].Rms;
            if (++run == m) {
                blocks++;
                if (Math.Sqrt(sum / m) > threshold) over++;
                run = 0;
                sum = 0;
            }
        }
        return (blocks, over);
    }

    /// <summary>Distinct nights (a night runs noon to noon UTC, near enough for counting).</summary>
    private static int CountNights(IEnumerable<GuidingSample> samples) => samples.Select(Night).Distinct().Count();

    private static long Night(GuidingSample s) => (s.UnixSeconds - 43200) / 86400;
}

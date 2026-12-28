using System.Globalization;
using NightManager.Core.Contracts;

namespace NightManager.Core.Analysis;

/// <summary>Host-independent description of one saved frame, filled by the NINA adapter.</summary>
public sealed record FrameMetrics {
    public required DateTimeOffset Timestamp { get; init; }
    public required string ImageType { get; init; }
    public string? Target { get; init; }
    public string? Filter { get; init; }
    public double? ExposureSeconds { get; init; }
    public string? Binning { get; init; }
    public double? Hfr { get; init; }
    public int? Stars { get; init; }
    public double? Median { get; init; }
    public double? GuidingRmsTotal { get; init; }
    // For the lasting reference (each optional: without them that check is simply skipped).
    /// <summary>The target's airmass at the sub (NINA's), to bring star size and brightness to the zenith.</summary>
    public double? Airmass { get; init; }
    /// <summary>Arcseconds per pixel of the sub as saved, when the optics are known.</summary>
    public double? Scale { get; init; }
    /// <summary>The field's reference stars' brightness in this sub (<see cref="Optics.FieldFlux"/>), ADU.</summary>
    public double? FieldFlux { get; init; }
    /// <summary>The field's key and its reference list's id: brightness is only compared within one.</summary>
    public string? FieldKey { get; init; }
    // For the absolute checks (each optional: without it that check is simply skipped).
    /// <summary>Median star FWHM in arcseconds, from the sub's own star measurement.</summary>
    public double? FwhmArcsec { get; init; }
    /// <summary>Median star eccentricity (0 round), and the stars it comes from.</summary>
    public double? Eccentricity { get; init; }
    public int? ShapeStars { get; init; }
    /// <summary>The guider reported its star lost at some moment of the exposure.</summary>
    public bool GuideStarLost { get; init; }
    /// <summary>The share (0–1) of the exposure the plugin's own guide steps cover; null when unknown or not guiding.</summary>
    public double? GuidingCoverage { get; init; }
}

public enum GradingSensitivity {
    Relaxed,
    Normal,
    Strict
}

public sealed record GradingThresholds {
    public double HfrMarginalRatio { get; init; } = 1.15;
    public double HfrRejectRatio { get; init; } = 1.35;
    /// <summary>HFR changes smaller than this (pixels) are treated as noise regardless of ratio.</summary>
    public double HfrMinimumDelta { get; init; } = 0.25;
    public double StarsMarginalRatio { get; init; } = 0.70;
    public double StarsRejectRatio { get; init; } = 0.45;
    public double GuidingMarginalRatio { get; init; } = 1.6;
    public double GuidingRejectRatio { get; init; } = 2.2;
    public double BackgroundMarginalRatio { get; init; } = 1.6;
    public int BaselineWindow { get; init; } = 15;
    public int WarmupFrames { get; init; } = 3;
    /// <summary>Dual-band channels: the channel's score (star signal-to-noise) against its baseline.</summary>
    public double ScoreMarginalRatio { get; init; } = 0.75;
    public double ScoreRejectRatio { get; init; } = 0.55;
    /// <summary>Dual-band channels: stars this elongated (and clearly more than usual) are trailed or blurred.</summary>
    public double EccentricityMarginal { get; init; } = 0.60;
    public double EccentricityReject { get; init; } = 0.75;
    /// <summary>How far above the baseline the eccentricity must be as well.</summary>
    public double EccentricityMinimumDelta { get; init; } = 0.10;
    /// <summary>
    /// Lasting reference (<see cref="LastingReference"/>): star size this far above the rig's usual for the filter is
    /// marginal. Wider than the rolling 15 % on purpose: a night's seeing moves the whole night by 10–25 %.
    /// </summary>
    public double LastingSizeMarginalRatio { get; init; } = 1.35;
    /// <summary>Lasting reference: star brightness below this share of the field's clear level is marginal (thin cloud, haze, dew).</summary>
    public double LastingBrightnessMarginalRatio { get; init; } = 0.70;
    /// <summary>
    /// Lasting reference: guiding that makes the stars this much bigger than the rig's usual guiding would is marginal.
    /// The same line as the rolling star-size check (<see cref="HfrMarginalRatio"/>): where stars start to count as bigger.
    /// </summary>
    public double LastingGuidingMarginalGrowth { get; init; } = 1.15;
    /// <summary>
    /// Whether the lasting guiding check marks subs. Off (log only) since 1 Dec 2026: at one site it marked 26–29 % of good
    /// guiding. The comparison is still worked out and sent with the sub, so it can be tuned from real nights.
    /// </summary>
    public bool LastingGuidingMarks { get; init; }
    /// <summary>
    /// Sanity rules (<see cref="FrameGrader.SanityRules"/>, off by default): guiding RMS this many times the image
    /// scale ("/px) is marginal or a reject, whatever the baseline says. Trails that long show in every star.
    /// </summary>
    public double SanityGuidingMarginalScales { get; init; } = 3;
    public double SanityGuidingRejectScales { get; init; } = 5;
    /// <summary>Sanity rules: stars this elongated, measured on at least <see cref="SanityEccentricityStars"/>, are a reject.</summary>
    public double SanityEccentricityReject { get; init; } = 0.80;
    public int SanityEccentricityStars { get; init; } = 10;

    public static GradingThresholds For(GradingSensitivity sensitivity) => sensitivity switch {
        GradingSensitivity.Relaxed => new GradingThresholds {
            HfrMarginalRatio = 1.25, HfrRejectRatio = 1.50,
            StarsMarginalRatio = 0.60, StarsRejectRatio = 0.35,
            GuidingMarginalRatio = 2.0, GuidingRejectRatio = 3.0,
            BackgroundMarginalRatio = 2.0,
            LastingSizeMarginalRatio = 1.50, LastingBrightnessMarginalRatio = 0.60, LastingGuidingMarginalGrowth = 1.25,
            ScoreMarginalRatio = 0.65, ScoreRejectRatio = 0.45,
            EccentricityMarginal = 0.65, EccentricityReject = 0.80
        },
        GradingSensitivity.Strict => new GradingThresholds {
            HfrMarginalRatio = 1.10, HfrRejectRatio = 1.25,
            StarsMarginalRatio = 0.80, StarsRejectRatio = 0.55,
            GuidingMarginalRatio = 1.4, GuidingRejectRatio = 1.8,
            BackgroundMarginalRatio = 1.4,
            LastingSizeMarginalRatio = 1.25, LastingBrightnessMarginalRatio = 0.80, LastingGuidingMarginalGrowth = 1.10,
            ScoreMarginalRatio = 0.82, ScoreRejectRatio = 0.65,
            EccentricityMarginal = 0.55, EccentricityReject = 0.70
        },
        _ => new GradingThresholds()
    };
}

/// <summary>
/// Comparison result kept alongside the grade, so Night Watch can reuse it. <paramref name="FrameWide"/>: the grade from
/// the checks that do not depend on the stars' colour (guiding RMS and sky background) on their own, so a per-channel
/// grade (dual-band) can keep them; null when the frame was not compared.
/// </summary>
public sealed record GradeAnalysis(FrameGrade Grade, double? HfrRatio, double? StarsRatio, bool HasBaseline, FrameGrade? FrameWide = null) {
    /// <summary>The sub against the lasting reference (null: no reference in use).</summary>
    public LastingComparison? Lasting { get; init; }
    /// <summary>True when the lasting reference alone made this sub marginal (the rolling comparison had nothing to say).</summary>
    public bool LastingOnly { get; init; }
}

/// <summary>
/// Grades light frames against a rolling median of recent good frames from the same
/// target / filter / exposure / binning group. Relative comparison makes it work for any
/// optics, sensor and sky without per-rig tuning. Not thread-safe; call from one thread.
///
/// Second opinion: the rig's <see cref="LastingReference"/> from earlier nights, when one is set. The rolling baseline
/// is cleared by every autofocus, takes its first subs unchecked and learns from marginal ones; the lasting reference
/// does none of that. It may only mark a sub marginal, never reject it (it knows this rig's usual, not tonight's sky).
/// The rolling baseline carries on as before underneath it; a bad stretch can still become the rolling normal, but the
/// lasting reference goes on marking every sub of it.
/// </summary>
public sealed class FrameGrader {
    private readonly Dictionary<string, Baseline> baselines = new(StringComparer.OrdinalIgnoreCase);
    private GradingThresholds thresholds;

    public FrameGrader(GradingThresholds? thresholds = null) {
        this.thresholds = thresholds ?? new GradingThresholds();
    }

    public void SetThresholds(GradingThresholds updated) => thresholds = updated;

    /// <summary>The rig's lasting reference; null (the default) grades exactly as before it existed.</summary>
    public LastingReference? Reference { get; set; }

    /// <summary>The user's hard limits for this setup; null or empty (the default) changes nothing.</summary>
    public GradingLimits? Limits { get; set; }

    /// <summary>
    /// Whether the sanity rules (guiding against the image scale, eccentricity) mark subs. Off by default until they
    /// have been checked against subs already graded.
    /// </summary>
    public bool SanityRules { get; set; }

    /// <summary>Whether a guide star lost during the exposure rejects the sub. On by default.</summary>
    public bool LostStarRejects { get; set; } = true;

    /// <summary>The night a sub belongs to ("2026-10-16": the local date of its evening). The PC's own time zone unless set.</summary>
    public Func<DateTimeOffset, string> NightKeyOf { get; set; } =
        at => BestSubRule.NightKey(at, (int)TimeZoneInfo.Local.GetUtcOffset(at).TotalMinutes);

    /// <summary>After autofocus the optical state changed; start fresh baselines.</summary>
    public void ResetBaselines() => baselines.Clear();

    public GradeAnalysis Grade(FrameMetrics frame) {
        if (!IsLight(frame.ImageType)) {
            return new GradeAnalysis(new FrameGrade { Score = 100, Verdict = Verdicts.NotGraded }, null, null, false);
        }

        if (frame.Stars is 0 || (frame.Stars is null && frame.Hfr is null)) {
            var reason = frame.Stars is 0
                ? "No stars detected: clouds, dew, a closed roof or lost focus?"
                : "No star metrics available for this frame.";
            var emptyVerdict = frame.Stars is 0 ? Verdicts.Reject : Verdicts.NotGraded;
            return new GradeAnalysis(new FrameGrade { Score = frame.Stars is 0 ? 0 : 100, Verdict = emptyVerdict, Reasons = [reason] }, null, frame.Stars is 0 ? 0 : null, false);
        }

        var key = GroupKey(frame);

        if (!baselines.TryGetValue(key, out var baseline)) {
            baseline = new Baseline(thresholds.BaselineWindow);
            baselines[key] = baseline;
        }

        var reasons = new List<string>();
        var marginal = false;
        var reject = false;
        double penalty = 0;
        // Guiding and sky background on their own (they hold for every channel of a dual-band frame).
        var wideReasons = new List<string>();
        bool wideMarginal = false, wideReject = false;
        double widePenalty = 0;
        double? hfrRatio = null;
        double? starsRatio = null;
        var hasBaseline = baseline.Count >= thresholds.WarmupFrames;
        var baseHfr = baseline.MedianHfr;
        var baseStars = baseline.MedianStars;

        // The absolute checks: every light sub, the warm-up included (which is when the comparison below is blind).
        // They hold for the whole frame, so a dual-band sub's channels cannot outvote them.
        var absolute = Absolute(frame, Limits, SanityRules, LostStarRejects, thresholds);
        if (absolute.Reject) {
            reject = wideReject = true;
            penalty += 70;
            widePenalty += 70;
        } else if (absolute.Marginal) {
            marginal = wideMarginal = true;
            penalty += 35;
            widePenalty += 35;
        }
        reasons.AddRange(absolute.Reasons);
        wideReasons.AddRange(absolute.Reasons);

        if (hasBaseline) {
            if (frame.Hfr is double hfr && baseHfr is double referenceHfr && referenceHfr > 0) {
                hfrRatio = hfr / referenceHfr;
                var delta = hfr - referenceHfr;

                if (delta >= thresholds.HfrMinimumDelta) {
                    if (hfrRatio >= thresholds.HfrRejectRatio) {
                        reject = true;
                        reasons.Add(Invariant($"HFR {hfr:0.00} is {Percent(hfrRatio.Value - 1)} above the baseline {referenceHfr:0.00}."));
                    } else if (hfrRatio >= thresholds.HfrMarginalRatio) {
                        marginal = true;
                        reasons.Add(Invariant($"HFR {hfr:0.00} is {Percent(hfrRatio.Value - 1)} above the baseline {referenceHfr:0.00}."));
                    }
                }

                penalty += Math.Clamp((hfrRatio.Value - 1) * 150, 0, 60);
            }

            if (frame.Stars is int stars && baseStars is double referenceStars && referenceStars > 0) {
                starsRatio = stars / referenceStars;

                if (starsRatio <= thresholds.StarsRejectRatio) {
                    reject = true;
                    reasons.Add(Invariant($"Only {stars} stars vs a baseline of {referenceStars:0} ({Percent(1 - starsRatio.Value)} fewer): likely clouds or haze."));
                } else if (starsRatio <= thresholds.StarsMarginalRatio) {
                    marginal = true;
                    reasons.Add(Invariant($"{stars} stars vs a baseline of {referenceStars:0} ({Percent(1 - starsRatio.Value)} fewer)."));
                }

                penalty += Math.Clamp((1 - starsRatio.Value) * 100, 0, 60);
            }

            if (frame.GuidingRmsTotal is double rms && baseline.MedianGuiding is double referenceRms && referenceRms > 0) {
                var guidingRatio = rms / referenceRms;

                var text = Invariant($"Guiding RMS {rms:0.00}\" is {guidingRatio:0.0}× the usual {referenceRms:0.00}\".");
                if (guidingRatio >= thresholds.GuidingRejectRatio) {
                    reject = wideReject = true;
                    reasons.Add(text);
                    wideReasons.Add(text);
                } else if (guidingRatio >= thresholds.GuidingMarginalRatio) {
                    marginal = wideMarginal = true;
                    reasons.Add(text);
                    wideReasons.Add(text);
                }

                var guidingPenalty = Math.Clamp((guidingRatio - 1) * 30, 0, 30);
                penalty += guidingPenalty;
                widePenalty += guidingPenalty;
            }

            if (frame.Median is double median && baseline.MedianBackground is double referenceBackground && referenceBackground > 0) {
                var backgroundRatio = median / referenceBackground;

                if (backgroundRatio >= thresholds.BackgroundMarginalRatio) {
                    var text = Invariant($"Sky background is {backgroundRatio:0.0}× brighter than usual (moon, dawn or high cloud?).");
                    marginal = wideMarginal = true;
                    reasons.Add(text);
                    wideReasons.Add(text);
                    penalty += 10;
                    widePenalty += 10;
                }
            }
        }

        // The lasting reference: also during the warm-up, which is when the rolling comparison is blind.
        LastingComparison? lasting = null;
        var lastingOnly = false;
        string? nightKey = null;
        if (Reference is not null) {
            nightKey = NightKeyOf(frame.Timestamp);
            lasting = Reference.Compare(frame, nightKey);
            var before = marginal || reject;
            if (lasting.SizeRatio is double sizeRatio && sizeRatio >= thresholds.LastingSizeMarginalRatio && lasting.Size is double size && lasting.SizeReference is double usual
                && (frame.Scale is > 0 ? (size - usual) / frame.Scale.Value : size - usual) >= thresholds.HfrMinimumDelta) {
                marginal = true;
                var unit = lasting.SizeInArcsec ? "\"" : " px";
                reasons.Add(Invariant($"Stars are {Percent(sizeRatio - 1)} bigger than this rig's usual through {frame.Filter ?? "this filter"} ({size:0.00}{unit} against {usual:0.00}{unit} over {lasting.SizeNights} nights)."));
                penalty += Math.Clamp((sizeRatio - 1) * 100, 0, 40);
            }
            if (lasting.BrightnessRatio is double brightness && brightness <= thresholds.LastingBrightnessMarginalRatio) {
                marginal = true;
                reasons.Add(lasting.BrightnessNights > 0
                    ? Invariant($"Stars are {Percent(1 - brightness)} dimmer than on this target's clear nights: thin cloud, haze or dew.")
                    : Invariant($"Stars are {Percent(1 - brightness)} dimmer than earlier tonight: thin cloud, haze or dew."));
                penalty += Math.Clamp((1 - brightness) * 100, 0, 40);
            }
            if (thresholds.LastingGuidingMarks && lasting.GuidingGrowth is double growth && growth >= thresholds.LastingGuidingMarginalGrowth && lasting.GuidingBase is double against
                && lasting.GuidingReference is double usualRms && frame.GuidingRmsTotal is double rmsNow
                && against * (growth - 1) / frame.Scale!.Value >= thresholds.HfrMinimumDelta) {
                marginal = wideMarginal = true;
                var text = Invariant($"Guiding RMS {rmsNow:0.00}\" against this rig's usual {usualRms:0.00}\" over {lasting.GuidingNights} nights: enough to make stars about {Percent(growth - 1)} bigger.");
                reasons.Add(text);
                wideReasons.Add(text);
                var guidingPenalty = Math.Clamp((growth - 1) * 100, 0, 40);
                penalty += guidingPenalty;
                widePenalty += guidingPenalty;
            }
            lastingOnly = !before && marginal;
        }

        // Said, never judged: the guiding figure describes only part of the sub.
        if (frame.GuidingCoverage is double coverage && coverage < GuidingCoverage.Partial) {
            reasons.Add(PartialGuidingReason);
        }

        var verdict = reject ? Verdicts.Reject : marginal ? Verdicts.Marginal : Verdicts.Accept;
        // Keep score and verdict consistent so lists sort the way users expect.
        var score = BandScore(verdict, penalty);
        var wideVerdict = wideReject ? Verdicts.Reject : wideMarginal ? Verdicts.Marginal : Verdicts.Accept;
        var frameWide = new FrameGrade { Score = BandScore(wideVerdict, widePenalty), Verdict = wideVerdict, Reasons = wideReasons };

        // Marginal subs feed the rolling baseline, whoever marked them. Keeping the lasting reference's out was tried on
        // real nights and did harm: with the baseline starved, defocused subs that followed went through unchecked. The
        // lasting reference does not need it: it marks each sub on its own, whatever the rolling baseline has become.
        if (verdict != Verdicts.Reject) {
            baseline.Add(frame);
        }
        Reference?.Observe(frame, verdict, nightKey!);

        var grade = new FrameGrade {
            Score = score,
            Verdict = verdict,
            Reasons = reasons,
            BaselineHfr = hasBaseline ? Round(baseHfr) : null,
            BaselineStars = hasBaseline ? Round(baseStars) : null
        };

        return new GradeAnalysis(grade, hfrRatio, starsRatio, hasBaseline, frameWide) { Lasting = lasting, LastingOnly = lastingOnly };
    }

    public const string LostStarReason = "The guide star was lost during this sub";
    public const string PartialGuidingReason = "Guiding figure covers only part of this sub";

    /// <summary>What the absolute checks say about a sub: no baseline, no earlier night, only the sub itself.</summary>
    internal readonly record struct AbsoluteResult(bool Reject, bool Marginal, IReadOnlyList<string> Reasons);

    /// <summary>
    /// The checks that need nothing but the sub: the guide star lost during it, the sanity rules (when on) and the
    /// user's limits (when set). A value that was not measured skips its check; it never counts against the sub.
    /// </summary>
    internal static AbsoluteResult Absolute(FrameMetrics frame, GradingLimits? limits, bool sanityRules, bool lostStarRejects, GradingThresholds thresholds) {
        var reasons = new List<string>();
        bool reject = false, marginal = false;

        if (lostStarRejects && frame.GuideStarLost) {
            reject = true;
            reasons.Add(LostStarReason);
        }

        if (sanityRules) {
            if (frame.GuidingRmsTotal is double rms && double.IsFinite(rms) && frame.Scale is double scale && double.IsFinite(scale) && scale > 0) {
                var scales = rms / scale;
                if (scales >= thresholds.SanityGuidingRejectScales) {
                    reject = true;
                    reasons.Add(Invariant($"Guiding RMS {rms:0.00}\" is {scales:0.0}× the image scale ({scale:0.00}\"/px): the stars are trailed."));
                } else if (scales >= thresholds.SanityGuidingMarginalScales) {
                    marginal = true;
                    reasons.Add(Invariant($"Guiding RMS {rms:0.00}\" is {scales:0.0}× the image scale ({scale:0.00}\"/px)."));
                }
            }
            if (frame.Eccentricity is double eccentricity && double.IsFinite(eccentricity) && frame.ShapeStars is int measured
                && measured >= thresholds.SanityEccentricityStars && eccentricity >= thresholds.SanityEccentricityReject) {
                reject = true;
                reasons.Add(Invariant($"Stars are elongated: eccentricity {eccentricity:0.00} over {measured} stars."));
            }
        }

        if (limits is { IsEmpty: false }) {
            void Over(string what, double? value, double? limit, string unit) {
                if (value is double v && double.IsFinite(v) && limit is double max && v > max) {
                    reject = true;
                    reasons.Add(Invariant($"Over your limit: {what} {v:0.00}{unit} against {max:0.00}{unit}"));
                }
            }
            Over("guiding", frame.GuidingRmsTotal, limits.GuidingMax, "\"");
            Over("FWHM", frame.FwhmArcsec, limits.FwhmMax, "\"");
            Over("HFR", frame.Hfr, limits.HfrMax, " px");
            Over("eccentricity", frame.Eccentricity, limits.EccentricityMax, "");
            if (frame.Stars is int stars && limits.MinStars is int fewest && stars < fewest) {
                reject = true;
                reasons.Add(Invariant($"Under your limit: {stars} stars against at least {fewest}"));
            }
        }

        return new AbsoluteResult(reject, marginal && !reject, reasons);
    }

    /// <summary>A 0–100 score from the penalty, kept inside the verdict's band (reject ≤ 39, marginal 40–69, accept ≥ 70).</summary>
    internal static int BandScore(string verdict, double penalty) {
        var score = (int)Math.Round(Math.Clamp(100 - penalty, 0, 100));
        return verdict switch {
            Verdicts.Reject => Math.Min(score, 39),
            Verdicts.Marginal => Math.Clamp(score, 40, 69),
            _ => Math.Max(score, 70)
        };
    }

    public static bool IsLight(string? imageType) =>
        string.Equals(imageType, "LIGHT", StringComparison.OrdinalIgnoreCase);

    internal static string GroupKey(FrameMetrics frame) => string.Join('|',
        frame.Target ?? string.Empty,
        frame.Filter ?? string.Empty,
        frame.ExposureSeconds?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty,
        frame.Binning ?? string.Empty);

    private static string Percent(double fraction) => Invariant($"{fraction * 100:0}%");

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static double? Round(double? value) => value is null ? null : Math.Round(value.Value, 2);

    private sealed class Baseline(int window) {
        private readonly Queue<FrameMetrics> frames = new();

        public int Count => frames.Count;

        public double? MedianHfr => Median(frames.Select(f => f.Hfr));

        public double? MedianStars => Median(frames.Select(f => (double?)f.Stars));

        public double? MedianGuiding => Median(frames.Select(f => f.GuidingRmsTotal));

        public double? MedianBackground => Median(frames.Select(f => f.Median));

        public void Add(FrameMetrics frame) {
            frames.Enqueue(frame);

            while (frames.Count > window) {
                frames.Dequeue();
            }
        }
    }

    internal static double? Median(IEnumerable<double?> values) {
        var sorted = values.Where(v => v is not null && double.IsFinite(v.Value)).Select(v => v!.Value).Order().ToArray();

        if (sorted.Length == 0) {
            return null;
        }

        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}

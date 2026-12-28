using System.Globalization;
using NightManager.Core.Contracts;

namespace NightManager.Core.Analysis.DualBand;

/// <summary>
/// Grades a dual-band sub's Hα and [O III] channels the way <see cref="FrameGrader"/> grades mono frames: each against a
/// rolling median of tonight's good subs of the same channel, target, filter, exposure and binning (score drop, fewer
/// stars, bigger or more elongated stars). The frame's grade is then the worse of the trusted channels' grades; a
/// channel too weak to judge by never rejects a frame on its own. Not thread-safe; call from one thread (as the grader).
/// </summary>
public sealed class DualBandGrader {
    private readonly Dictionary<string, Baseline> baselines = new(StringComparer.OrdinalIgnoreCase);
    private GradingThresholds thresholds;

    public DualBandGrader(GradingThresholds? thresholds = null) {
        this.thresholds = thresholds ?? new GradingThresholds();
    }

    public void SetThresholds(GradingThresholds updated) => thresholds = updated;

    /// <summary>After autofocus the optical state changed; start fresh baselines.</summary>
    public void ResetBaselines() => baselines.Clear();

    /// <summary>
    /// The frame's dual-band report (both channels graded) and its overall grade. <paramref name="wholeFrame"/> is the
    /// ordinary grade of the frame, used when neither channel is strong enough to grade by. <paramref name="frameWide"/>:
    /// the whole frame's checks that hold for every channel (guiding RMS, sky background; <see cref="GradeAnalysis.FrameWide"/>),
    /// which the channel grades cannot see and so are kept. <paramref name="scale"/>: arcseconds per sensor pixel, when known.
    /// </summary>
    public (DualBandReport Report, FrameGrade Grade) Grade(FrameMetrics frame, DualBandMeasurement measured, FrameGrade wholeFrame, double? scale = null, FrameGrade? frameWide = null) {
        var ha = ToReport(measured.Ha, measured.HaTrust, scale);
        var oiii = ToReport(measured.Oiii, measured.OiiiTrust, scale);
        FrameGrade? gradeHa = null, gradeOiii = null;
        if (FrameGrader.IsLight(frame.ImageType)) {
            var key = FrameGrader.GroupKey(frame);
            // A sub the frame-wide checks reject (guide star lost, the user's limits, guiding) is not a good sub: its
            // channels are graded but kept out of the baselines, or the next subs would be compared with a bad one.
            var keep = frameWide?.Verdict != Verdicts.Reject;
            gradeHa = GradeChannel(key + "|ha", "Hα", ha, keep);
            gradeOiii = GradeChannel(key + "|oiii", "[O III]", oiii, keep);
        }
        var report = new DualBandReport {
            Filter = frame.Filter,
            Bayer = measured.Layout.PatternName,
            Ha = ha,
            Oiii = oiii,
            GradeHa = gradeHa,
            GradeOiii = gradeOiii,
        };
        return (report, Combine(wholeFrame, frameWide, (ha, gradeHa, "Hα"), (oiii, gradeOiii, "[O III]")));
    }

    /// <summary>
    /// The frame's grade: the worse of the trusted channels' grades (lower score on a tie), with both channels' reasons;
    /// a channel too weak to trust is named but not counted. With neither trusted, the ordinary whole-frame grade. A
    /// failed frame-wide check (<paramref name="frameWide"/>: guiding, sky background) still marks the frame down: the
    /// verdict is the worse of the two, the score no better than that check allows, and its reasons come first.
    /// </summary>
    internal static FrameGrade Combine(FrameGrade wholeFrame, FrameGrade? frameWide, params (DualBandChannelReport Channel, FrameGrade? Grade, string Name)[] channels) {
        var trusted = channels.Where(c => c.Channel.Trusted && c.Grade is { } g && g.Verdict != Verdicts.NotGraded).ToList();
        var notes = channels.Where(c => !c.Channel.Trusted)
            .Select(c => $"{c.Name} not used for the verdict: too weak to grade by ({string.Join("; ", c.Channel.Reasons)}).").ToList();
        if (trusted.Count == 0) {
            if (channels.All(c => c.Grade is null)) {
                return wholeFrame;
            }
            return wholeFrame with { Reasons = [.. wholeFrame.Reasons, .. notes, "Neither Hα nor [O III] is strong enough to grade by on its own: graded on the whole frame."] };
        }
        var worst = trusted.OrderBy(c => Rank(c.Grade!.Verdict)).ThenBy(c => c.Grade!.Score).First().Grade!;
        var score = trusted.Min(c => c.Grade!.Score);
        var verdict = worst.Verdict;
        List<string> wideReasons = [];
        if (frameWide is { } wide && (wide.Verdict == Verdicts.Reject || wide.Verdict == Verdicts.Marginal)) {
            if (Rank(wide.Verdict) < Rank(verdict)) {
                verdict = wide.Verdict;
            }
            score = Math.Min(score, wide.Score);
            wideReasons = [.. wide.Reasons];
        }
        return new FrameGrade {
            Score = score,
            Verdict = verdict,
            Reasons = [.. wideReasons, .. trusted.SelectMany(c => c.Grade!.Reasons), .. notes],
            BaselineHfr = wholeFrame.BaselineHfr,
            BaselineStars = wholeFrame.BaselineStars,
        };
    }

    private static int Rank(string verdict) => verdict switch {
        Verdicts.Reject => 0,
        Verdicts.Marginal => 1,
        Verdicts.Accept => 2,
        _ => 3,
    };

    private FrameGrade GradeChannel(string key, string name, DualBandChannelReport channel, bool keep = true) {
        if (!channel.Trusted) {
            return new FrameGrade {
                Score = 100,
                Verdict = Verdicts.NotGraded,
                Reasons = [$"{name} too weak to grade by: {string.Join("; ", channel.Reasons)}."],
            };
        }
        if (!baselines.TryGetValue(key, out var baseline)) {
            baseline = new Baseline(thresholds.BaselineWindow);
            baselines[key] = baseline;
        }
        var reasons = new List<string>();
        bool marginal = false, reject = false;
        double penalty = 0;
        var hasBaseline = baseline.Count >= thresholds.WarmupFrames;
        var baseScore = baseline.Median(c => c.Score);
        var baseStars = baseline.Median(c => c.Stars);
        var baseFwhm = baseline.Median(c => c.Fwhm);
        var baseEcc = baseline.Median(c => c.Eccentricity);

        if (hasBaseline) {
            if (channel.Score is double score && baseScore is double referenceScore && referenceScore > 0) {
                var ratio = score / referenceScore;
                var text = Invariant($"{name} stars {Percent(1 - ratio)} weaker than tonight's usual (signal-to-noise {score:0} vs {referenceScore:0}).");
                if (ratio <= thresholds.ScoreRejectRatio) {
                    reject = true;
                    reasons.Add(text);
                } else if (ratio <= thresholds.ScoreMarginalRatio) {
                    marginal = true;
                    reasons.Add(text);
                }
                penalty += Math.Clamp((1 - ratio) * 100, 0, 60);
            }

            if (baseStars is double referenceStars && referenceStars > 0) {
                var ratio = channel.Stars / referenceStars;
                var text = Invariant($"{name}: {channel.Stars} stars vs tonight's usual {referenceStars:0} ({Percent(1 - ratio)} fewer).");
                if (ratio <= thresholds.StarsRejectRatio) {
                    reject = true;
                    reasons.Add(text);
                } else if (ratio <= thresholds.StarsMarginalRatio) {
                    marginal = true;
                    reasons.Add(text);
                }
                penalty += Math.Clamp((1 - ratio) * 60, 0, 40);
            }

            if (channel.Fwhm is double fwhm && baseFwhm is double referenceFwhm && referenceFwhm > 0) {
                var ratio = fwhm / referenceFwhm;
                // FWHM is twice the HFR, measured on half-size pixels: the HFR's minimum change in sensor pixels is the same number here.
                if (fwhm - referenceFwhm >= thresholds.HfrMinimumDelta) {
                    var text = Invariant($"{name} stars {Percent(ratio - 1)} bigger than tonight's usual (FWHM {fwhm:0.00} vs {referenceFwhm:0.00}).");
                    if (ratio >= thresholds.HfrRejectRatio) {
                        reject = true;
                        reasons.Add(text);
                    } else if (ratio >= thresholds.HfrMarginalRatio) {
                        marginal = true;
                        reasons.Add(text);
                    }
                }
                penalty += Math.Clamp((ratio - 1) * 150, 0, 60);
            }

            if (channel.Eccentricity is double ecc && baseEcc is double referenceEcc && ecc - referenceEcc >= thresholds.EccentricityMinimumDelta) {
                var text = Invariant($"{name} stars elongated (eccentricity {ecc:0.00} vs tonight's usual {referenceEcc:0.00}): wind, guiding or tilt?");
                if (ecc >= thresholds.EccentricityReject) {
                    reject = true;
                    reasons.Add(text);
                } else if (ecc >= thresholds.EccentricityMarginal) {
                    marginal = true;
                    reasons.Add(text);
                }
                penalty += Math.Clamp((ecc - referenceEcc) * 100, 0, 30);
            }
        }

        var verdict = reject ? Verdicts.Reject : marginal ? Verdicts.Marginal : Verdicts.Accept;
        var graded = (int)Math.Round(Math.Clamp(100 - penalty, 0, 100));
        graded = verdict switch {
            Verdicts.Reject => Math.Min(graded, 39),
            Verdicts.Marginal => Math.Clamp(graded, 40, 69),
            _ => Math.Max(graded, 70),
        };
        if (keep && verdict != Verdicts.Reject) {
            baseline.Add(channel);
        }
        return new FrameGrade {
            Score = graded,
            Verdict = verdict,
            Reasons = reasons,
            // Half-size pixels, as the channel's own figures.
            BaselineHfr = hasBaseline && baseline.Median(c => c.Hfr) is double hfr ? Math.Round(hfr, 2) : null,
            BaselineStars = hasBaseline && baseStars is double s ? Math.Round(s, 2) : null,
        };
    }

    /// <summary>One channel's figures for the frame report.</summary>
    public static DualBandChannelReport ToReport(ChannelMeasure m, ChannelTrust trust, double? scale) => new() {
        Score = m.StarSnr,
        Stars = m.Stars,
        Hfr = m.Hfr,
        Fwhm = m.Fwhm,
        // A half-size pixel covers two sensor pixels.
        FwhmArcsec = m.Fwhm is double fwhm && scale is > 0 ? Math.Round(fwhm * 2 * scale.Value, 2) : null,
        Eccentricity = m.Eccentricity,
        Background = m.Background,
        Noise = m.Noise,
        SnrWeight = m.SnrWeight,
        Trusted = trust.Trusted,
        Reasons = trust.Reasons,
    };

    private static string Percent(double fraction) => Invariant($"{Math.Max(0, fraction) * 100:0} %");

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private sealed class Baseline(int window) {
        private readonly Queue<DualBandChannelReport> channels = new();

        public int Count => channels.Count;

        public double? Median(Func<DualBandChannelReport, double?> select) => FrameGrader.Median(channels.Select(select));

        public void Add(DualBandChannelReport channel) {
            channels.Enqueue(channel);
            while (channels.Count > window) channels.Dequeue();
        }
    }
}

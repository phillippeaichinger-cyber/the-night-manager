using NightManager.Core.Analysis;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Live;
using NightManager.Core.Settings;

namespace NightManager.Core.Tests;

/// <summary>
/// The grader's absolute checks (17 Dec 2026): a tester's trailed subs during bad guiding were graded 100, because the
/// first three subs after an autofocus were taken unchecked and became the normal.
/// </summary>
public class GradingLimitsTests {
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 22, 0, 0, TimeSpan.Zero);

    /// <summary>The tester's sub 1: trailed, guiding 42.71", but a plausible HFR and plenty of stars.</summary>
    private static FrameMetrics Trailed(int minute = 0) => FrameGraderTests.Light(2.56, 147, minute, rms: 42.71) with {
        Scale = 0.95, Eccentricity = 0.81, ShapeStars = 60, FwhmArcsec = 11.33
    };

    private static FrameMetrics Good(int minute = 0) => FrameGraderTests.Light(2.0, 400, minute) with {
        Scale = 0.95, Eccentricity = 0.35, ShapeStars = 120, FwhmArcsec = 3.1
    };

    [Test]
    public void TrailedThirdSubAfterAReset_DefaultsStillAcceptIt() {
        // What happened: nothing to compare with yet, so it went through. Unchanged unless a rule or limit is on.
        var grader = new FrameGrader();
        grader.Grade(Good());
        grader.Grade(Good(5));
        var result = grader.Grade(Trailed(10));

        Assert.That(result.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(result.Grade.Score, Is.EqualTo(100));
        Assert.That(result.HasBaseline, Is.False);
    }

    [Test]
    public void TrailedThirdSubAfterAReset_SanityRulesRejectIt() {
        var grader = new FrameGrader { SanityRules = true };
        grader.Grade(Good());
        grader.Grade(Good(5));
        var result = grader.Grade(Trailed(10));

        Assert.That(result.Grade.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(result.Grade.Score, Is.LessThanOrEqualTo(39));
        Assert.That(result.Grade.Reasons, Has.Some.Contains("the image scale"));
        Assert.That(result.Grade.Reasons, Has.Some.Contains("eccentricity 0.81"));
        Assert.That(result.FrameWide!.Verdict, Is.EqualTo(Verdicts.Reject), "holds for every channel of a dual-band sub");
    }

    [Test]
    public void SanityRules_MarkBetweenThreeAndFiveScales_AndNeedEnoughStars() {
        var grader = new FrameGrader { SanityRules = true };
        // 3.0" at 0.95"/px is 3.2 scales: marginal.
        Assert.That(grader.Grade(Good() with { GuidingRmsTotal = 3.0 }).Grade.Verdict, Is.EqualTo(Verdicts.Marginal));
        Assert.That(grader.Grade(Good(1) with { GuidingRmsTotal = 2.8 }).Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(grader.Grade(Good(2) with { GuidingRmsTotal = 4.75 }).Grade.Verdict, Is.EqualTo(Verdicts.Reject), "exactly 5 scales");
        // Elongation from a handful of stars is not trusted; nor is anything without the image scale.
        Assert.That(grader.Grade(Good(3) with { Eccentricity = 0.9, ShapeStars = 9 }).Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(grader.Grade(Good(4) with { Eccentricity = 0.80, ShapeStars = 10 }).Grade.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(FrameGrader.Absolute(Good() with { GuidingRmsTotal = 42.71, Scale = null }, null, true, true, new GradingThresholds()).Reject, Is.False);
    }

    [Test]
    public void TrailedThirdSubAfterAReset_UserLimitsRejectItNamingBoth() {
        var grader = new FrameGrader { Limits = new GradingLimits { GuidingMax = 1.0, FwhmMax = 10 } };
        grader.Grade(Good());
        grader.Grade(Good(5));
        var result = grader.Grade(Trailed(10));

        Assert.That(result.Grade.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(result.Grade.Score, Is.LessThanOrEqualTo(39));
        Assert.That(result.Grade.Reasons, Does.Contain("Over your limit: guiding 42.71\" against 1.00\""));
        Assert.That(result.Grade.Reasons, Does.Contain("Over your limit: FWHM 11.33\" against 10.00\""));
        Assert.That(result.Grade.Reasons, Has.Count.EqualTo(2));
    }

    [Test]
    public void EveryLimit_HasItsLine_AndAMissingMeasurementNeverCounts() {
        var limits = new GradingLimits { GuidingMax = 1, FwhmMax = 4, HfrMax = 2.5, EccentricityMax = 0.5, MinStars = 200 };
        var all = FrameGrader.Absolute(Trailed(), limits, false, true, new GradingThresholds());
        Assert.That(all.Reject, Is.True);
        Assert.That(all.Reasons, Is.EqualTo(new[] {
            "Over your limit: guiding 42.71\" against 1.00\"", "Over your limit: FWHM 11.33\" against 4.00\"",
            "Over your limit: HFR 2.56 px against 2.50 px", "Over your limit: eccentricity 0.81 against 0.50",
            "Under your limit: 147 stars against at least 200"
        }));
        // Exactly on a limit is inside it.
        var on = FrameGrader.Absolute(Good() with { GuidingRmsTotal = 1.0, Stars = 200, Hfr = 2.5, FwhmArcsec = 4, Eccentricity = 0.5 }, limits, false, true, new GradingThresholds());
        Assert.That(on.Reject, Is.False);
        Assert.That(on.Reasons, Is.Empty);
        var unknown = new FrameMetrics { Timestamp = T0, ImageType = "LIGHT", Hfr = 2.0 };
        Assert.That(FrameGrader.Absolute(unknown, limits, true, true, new GradingThresholds()).Reject, Is.False);
        Assert.That(FrameGrader.Absolute(Good() with { GuidingRmsTotal = double.NaN }, limits, true, true, new GradingThresholds()).Reject, Is.False);
    }

    [Test]
    public void WarmUp_BadSubsRejectedByAnAbsoluteCheck_NeverBecomeTheBaseline() {
        var grader = new FrameGrader { Limits = new GradingLimits { GuidingMax = 1.0 } };
        grader.ResetBaselines(); // after autofocus
        for (var i = 0; i < 3; i++) {
            Assert.That(grader.Grade(Trailed(i)).Grade.Verdict, Is.EqualTo(Verdicts.Reject));
        }
        // The fourth, a good one, is still the first of its baseline: the bad three are not in it.
        var fourth = grader.Grade(Good(4));
        Assert.That(fourth.HasBaseline, Is.False);
        Assert.That(fourth.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        grader.Grade(Good(5));
        grader.Grade(Good(6));
        var later = grader.Grade(Good(7));
        Assert.That(later.HasBaseline, Is.True);
        Assert.That(later.Grade.BaselineHfr, Is.EqualTo(2.0));
        Assert.That(later.Grade.BaselineStars, Is.EqualTo(400));

        // Without the limit the same three become the normal, which is the fault reported.
        var before = new FrameGrader();
        for (var i = 0; i < 3; i++) before.Grade(Trailed(i));
        Assert.That(before.Grade(Trailed(4)).Grade.Score, Is.EqualTo(100));
    }

    [Test]
    public void LostGuideStar_RejectsTheSub_AlsoInTheWarmUp() {
        // The tester's sub 2: HFR 3.09, 14 stars, guiding 0.41".
        var sub2 = FrameGraderTests.Light(3.09, 14, rms: 0.41) with { GuideStarLost = true };
        var first = new FrameGrader().Grade(sub2);
        Assert.That(first.Grade.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(first.Grade.Reasons, Does.Contain("The guide star was lost during this sub"));

        var switchedOff = new FrameGrader { LostStarRejects = false }.Grade(sub2);
        Assert.That(switchedOff.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
    }

    [Test]
    public void Sub2_WithoutTheLostStar_IsStillRejectedOnStars() {
        var grader = new FrameGrader();
        foreach (var (hfr, stars) in new[] { (2.0, 400), (2.1, 410), (1.9, 390), (2.0, 405) }) grader.Grade(FrameGraderTests.Light(hfr, stars));
        var result = grader.Grade(FrameGraderTests.Light(3.09, 14, rms: 0.41));

        Assert.That(result.Grade.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(result.Grade.Reasons, Has.Some.Contains("Only 14 stars"));
        Assert.That(result.Grade.Reasons, Has.None.Contains("guide star"));
    }

    [Test]
    public void LimitsOff_GradesANormalSequenceExactlyAsBefore() {
        var plain = new FrameGrader();
        var withOff = new FrameGrader { Limits = new GradingLimits(), SanityRules = false };
        var night = new[] { (2.0, 400, 0.6), (2.1, 410, 0.7), (1.9, 390, 0.5), (2.0, 405, 0.6), (2.4, 380, 0.6), (3.2, 150, 0.6), (2.0, 400, 1.8), (2.05, 300, 1.1), (2.0, 0, 0.6) };
        var minute = 0;
        foreach (var (hfr, stars, rms) in night) {
            var frame = FrameGraderTests.Light(hfr, stars, minute++, rms) with { Scale = 0.95, Eccentricity = 0.4, ShapeStars = 80, FwhmArcsec = 3, GuidingCoverage = 0.9 };
            var a = plain.Grade(frame with { Scale = null, Eccentricity = null, ShapeStars = null, FwhmArcsec = null, GuidingCoverage = null });
            var b = withOff.Grade(frame);
            Assert.That(b.Grade.Verdict, Is.EqualTo(a.Grade.Verdict));
            Assert.That(b.Grade.Score, Is.EqualTo(a.Grade.Score));
            Assert.That(b.Grade.Reasons, Is.EqualTo(a.Grade.Reasons));
            Assert.That(b.FrameWide?.Score, Is.EqualTo(a.FrameWide?.Score));
        }
    }

    [Test]
    public void PartialGuidingCoverage_IsSaid_ButNeverJudged() {
        var result = new FrameGrader().Grade(Good() with { GuidingCoverage = 0.3 });
        Assert.That(result.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(result.Grade.Score, Is.EqualTo(100));
        Assert.That(result.Grade.Reasons, Is.EqualTo(new[] { "Guiding figure covers only part of this sub" }));
        Assert.That(new FrameGrader().Grade(Good() with { GuidingCoverage = 0.5 }).Grade.Reasons, Is.Empty);
        Assert.That(new FrameGrader().Grade(Good() with { GuidingCoverage = null }).Grade.Reasons, Is.Empty);
    }

    [Test]
    public void GuidingCoverage_CountsFifteenSecondStretchesWithAStep() {
        var from = T0;
        var to = T0.AddSeconds(300);
        // Steps every 3 s for the first 90 s only: 6 of 20 stretches.
        var steps = Enumerable.Range(0, 30).Select(i => from.AddSeconds(i * 3)).ToList();
        Assert.That(GuidingCoverage.Fraction(steps, from, to), Is.EqualTo(0.3).Within(1e-9));
        Assert.That(GuidingCoverage.Fraction(Enumerable.Range(0, 101).Select(i => from.AddSeconds(i * 3)), from, to), Is.EqualTo(1.0));
        Assert.That(GuidingCoverage.Fraction([], from, to), Is.EqualTo(0));
        Assert.That(GuidingCoverage.Fraction([from.AddSeconds(-1), to.AddSeconds(1)], from, to), Is.EqualTo(0), "steps outside the exposure do not count");
        Assert.That(GuidingCoverage.Fraction(steps, from, from.AddSeconds(20)), Is.Null, "too short to judge");
        Assert.That(GuidingCoverage.Fraction(steps, to, from), Is.Null);

        var log = new NightLog(null);
        foreach (var at in steps) log.Add(new LiveGuideStep(at, 0.1, 0.1, 0, 0));
        Assert.That(log.StepTimes(from.AddSeconds(30), from.AddSeconds(60)), Has.Count.EqualTo(11));
        Assert.That(GuidingCoverage.Fraction(log.StepTimes(from, to), from, to), Is.EqualTo(0.3).Within(1e-9));
    }

    [Test]
    public void StarLostLog_AnswersForAnExposure() {
        var log = new StarLostLog();
        log.Add(T0.AddSeconds(100));
        Assert.That(log.During(T0, T0.AddSeconds(300)), Is.True);
        Assert.That(log.During(T0.AddSeconds(100), T0.AddSeconds(100)), Is.True);
        Assert.That(log.During(T0.AddSeconds(101), T0.AddSeconds(300)), Is.False);
        Assert.That(log.During(T0.AddSeconds(-300), T0.AddSeconds(99)), Is.False);
        // Old reports are dropped.
        log.Add(T0.AddHours(4));
        Assert.That(log.During(T0, T0.AddSeconds(300)), Is.False);
    }

    [Test]
    public void Command_ParsesTheWholeSet_AndRefusesNonsense() {
        var limits = GradingLimits.Parse(new Dictionary<string, string> { ["guidingMax"] = "1.0", ["fwhmMax"] = " 10 ", ["minStars"] = "50" }, out var error);
        Assert.That(error, Is.Null);
        Assert.That(limits, Is.EqualTo(new GradingLimits { GuidingMax = 1.0, FwhmMax = 10, MinStars = 50 }));
        Assert.That(limits!.Describe(), Is.EqualTo("guiding 1.00\", FWHM 10.00\", at least 50 stars"));
        Assert.That(limits.ToArgs(), Is.EqualTo(new Dictionary<string, string> { ["guidingMax"] = "1", ["fwhmMax"] = "10", ["minStars"] = "50" }));
        Assert.That(GradingLimits.Parse(limits.ToArgs(), out _), Is.EqualTo(limits), "what is reported back reads as the same limits");

        // Left out, empty, "off" or 0: that limit is off. No arguments at all: every limit off.
        Assert.That(GradingLimits.Parse(new Dictionary<string, string> { ["guidingMax"] = "", ["fwhmMax"] = "off", ["hfrMax"] = "0", ["eccentricityMax"] = "0.6" }, out _),
            Is.EqualTo(new GradingLimits { EccentricityMax = 0.6 }));
        Assert.That(GradingLimits.Parse(null, out _)!.IsEmpty, Is.True);
        Assert.That(GradingLimits.Parse(new Dictionary<string, string>(), out _)!.IsEmpty, Is.True);

        foreach (var (key, value) in new[] {
            ("guidingMax", "-1"), ("guidingMax", "NaN"), ("guidingMax", "Infinity"), ("guidingMax", "abc"), ("guidingMax", "1,5"), ("guidingMax", "100.1"),
            ("fwhmMax", "1e9"), ("hfrMax", "101"), ("eccentricityMax", "1"), ("eccentricityMax", "1.5"), ("minStars", "2.5"), ("minStars", "1000001"),
            ("minStars", "-3"), ("somethingElse", "1") }) {
            var refused = GradingLimits.Parse(new Dictionary<string, string> { ["fwhmMax"] = "5", [key] = value }, out var why);
            Assert.That(refused, Is.Null, $"{key}={value}");
            Assert.That(why, Is.Not.Null.And.Not.Empty, $"{key}={value}");
        }
    }

    [Test]
    public void Command_IsKnown_Free_AndAlwaysAllowed() {
        Assert.That(CommandTypes.SetGradingLimits, Is.EqualTo("setGradingLimits"));
        Assert.That(CommandTypes.All, Does.Contain(CommandTypes.SetGradingLimits));
        Assert.That(CommandProcessor.AlwaysAllowed, Does.Contain(CommandTypes.SetGradingLimits));
        Assert.That(NightManager.Core.Plans.PlanGate.Feature(CommandTypes.SetGradingLimits, null), Is.Null, "free: no plan flag");
    }

    [Test]
    public void StoredLimits_AreReportedExactly_AndASmallOneIsNeverOff() {
        var small = new GradingLimits { GuidingMax = 0.0004, FwhmMax = 1.23456, HfrMax = 1e-7, EccentricityMax = 0.60049, MinStars = 50 };
        var args = small.ToArgs();
        Assert.That(args["guidingMax"], Is.EqualTo("0.0004"));
        Assert.That(args["fwhmMax"], Is.EqualTo("1.23456"));
        Assert.That(args["hfrMax"], Is.EqualTo("0.0000001"), "plain digits, no exponent");
        Assert.That(args["eccentricityMax"], Is.EqualTo("0.60049"));
        Assert.That(args["minStars"], Is.EqualTo("50"));
        Assert.That(args.Values, Has.None.EqualTo("0"));
        Assert.That(GradingLimits.Parse(args, out var error), Is.EqualTo(small), "read back as exactly the same limits");
        Assert.That(error, Is.Null);
        Assert.That(GradingLimits.Exact(double.Epsilon), Does.StartWith("0.000").And.EndsWith("005"));
        Assert.That(double.Parse(GradingLimits.Exact(1.5e-7), System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(1.5e-7));
        Assert.That(GradingLimits.Exact(1.5e-7), Is.EqualTo("0.00000015"));
        Assert.That(GradingLimits.Exact(1e20), Is.EqualTo("100000000000000000000"));
        Assert.That(small.Describe(), Does.Contain("guiding 0.0004").And.Contain("HFR 0.0000001 px").And.Contain("FWHM 1.23\""));
    }

    [Test]
    public void GuidingCoverage_OnlyCountsWhenRecordingWasOnForTheWholeExposure() {
        var from = T0.AddMinutes(10);
        var recording = new GuideRecording(T0);
        Assert.That(recording.Whole(from), Is.True, "on since the plugin started");
        recording.Observe(true, from.AddSeconds(30));
        Assert.That(recording.Whole(from), Is.True, "still the same unbroken stretch");
        recording.Observe(false, from.AddSeconds(60));
        Assert.That(recording.Whole(from), Is.False, "switched off: no coverage figure");
        recording.Observe(true, from.AddSeconds(90));
        Assert.That(recording.Whole(from), Is.False, "turned on partway through this sub");
        Assert.That(recording.Whole(from.AddSeconds(90)), Is.True, "a sub that starts once it is on again");
        Assert.That(recording.Whole(from.AddSeconds(300)), Is.True);
    }

    [Test]
    public void Limits_SurviveARestart_AndADamagedFileOnlyLosesTheBadOnes() {
        var folder = Path.Combine(Path.GetTempPath(), "nm-grading-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try {
            var path = Path.Combine(folder, "rig.json");
            var limits = new GradingLimits { GuidingMax = 1.0, FwhmMax = 10, HfrMax = 4, EccentricityMax = 0.6, MinStars = 50 };
            (new RigSettings() with { GradingLimits = limits, GradingSanityRules = true }).Save(path);
            var loaded = RigSettings.Load(path);
            Assert.That(loaded.GradingLimits, Is.EqualTo(limits));
            Assert.That(loaded.GradingSanityRules, Is.True);

            var fresh = new RigSettings();
            Assert.That(fresh.GradingLimits.IsEmpty, Is.True);
            Assert.That(fresh.GradingSanityRules, Is.False, "sanity rules stay off until validated");
            Assert.That(fresh.GradingLostStar, Is.True);

            // A hand-edited file, saved as it is (not normalised): loading it drops only the bad limits.
            var saved = File.ReadAllText(path);
            var damaged = new GradingLimits { GuidingMax = -2, FwhmMax = 250, HfrMax = 4, EccentricityMax = 3, MinStars = 0 };
            (new RigSettings() with { GradingLimits = damaged }).Save(path);
            Assert.That(File.ReadAllText(path), Does.Contain("-2").And.Contain("250"), "the file on disk really holds the bad values");
            Assert.That(File.ReadAllText(path), Is.Not.EqualTo(saved));
            Assert.That(RigSettings.Load(path).GradingLimits, Is.EqualTo(new GradingLimits { HfrMax = 4 }));
        } finally {
            Directory.Delete(folder, true);
        }
    }
}

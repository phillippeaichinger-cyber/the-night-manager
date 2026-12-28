using NightManager.Core.Analysis;
using NightManager.Core.Contracts;

namespace NightManager.Core.Tests;

/// <summary>The rig's lasting reference (<see cref="LastingReference"/>) as the grader's second opinion.</summary>
public class LastingReferenceTests {
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 21, 0, 0, TimeSpan.Zero);

    private static FrameMetrics Sub(DateTimeOffset at, double hfr = 1.5, int stars = 2000, string filter = "L", string target = "M 31", double airmass = 1.2,
        double? flux = null, double? scale = 1.7, double rms = 0.6) => new() {
        Timestamp = at, ImageType = "LIGHT", Target = target, Filter = filter, ExposureSeconds = 300, Binning = "1x1", Hfr = hfr, Stars = stars, Median = 1000,
        GuidingRmsTotal = rms, Airmass = airmass, Scale = scale, FieldFlux = flux, FieldKey = flux is null ? null : $"{target}|{filter}|300|1x1|100|50|ab12cd34",
    };

    private static FrameGrader Grader(LastingReference? reference, bool guidingMarks = false) =>
        new(new GradingThresholds { LastingGuidingMarks = guidingMarks }) { Reference = reference, NightKeyOf = at => BestSubRule.NightKey(at, 0) };

    /// <summary>Nights of ordinary subs: 12 a night, HFR around <paramref name="hfr"/>, a clear field.</summary>
    private static void Nights(FrameGrader grader, int nights, double hfr = 1.5, double flux = 100_000, int from = 0, int subs = 12) {
        for (var n = from; n < from + nights; n++) {
            grader.ResetBaselines();
            for (var i = 0; i < subs; i++) grader.Grade(Sub(Start.AddDays(n).AddMinutes(5 * i), hfr * (1 + 0.02 * ((i % 3) - 1)), flux: flux * (1 - 0.01 * (i % 4))));
        }
    }

    [Test]
    public void Without_A_Reference_The_Grader_Is_Unchanged() {
        FrameGrader plain = Grader(null), with = Grader(new LastingReference());
        // One night only: no reference exists yet, so every grade must be identical.
        var random = new Random(3);
        for (var i = 0; i < 40; i++) {
            var sub = Sub(Start.AddMinutes(5 * i), 1.5 * (1 + 0.5 * random.NextDouble() * (i % 7 == 0 ? 1 : 0.1)), 2000 - (i % 9 == 0 ? 1200 : 0), rms: i % 11 == 0 ? 1.9 : 0.6);
            var (a, b) = (plain.Grade(sub), with.Grade(sub));
            Assert.That(b.Grade.Verdict, Is.EqualTo(a.Grade.Verdict), $"sub {i}");
            Assert.That(b.Grade.Score, Is.EqualTo(a.Grade.Score));
            Assert.That(b.Grade.Reasons, Is.EqualTo(a.Grade.Reasons));
            Assert.That(b.LastingOnly, Is.False);
        }
    }

    [Test]
    public void It_Exists_After_Three_Nights_And_Checks_The_Subs_The_Rolling_Baseline_Cannot() {
        var reference = new LastingReference();
        var grader = Grader(reference);
        Nights(grader, 2);
        grader.ResetBaselines();
        // Two nights: not yet. A soft first sub after an autofocus goes through unchecked, as it always did.
        var early = grader.Grade(Sub(Start.AddDays(2), 2.4));
        Assert.That(early.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(early.Lasting!.SizeRatio, Is.Null);

        reference = new LastingReference();
        grader = Grader(reference);
        Nights(grader, 3);
        grader.ResetBaselines();
        var soft = grader.Grade(Sub(Start.AddDays(3), 2.4));
        Assert.That(soft.HasBaseline, Is.False, "the rolling comparison is blind here");
        Assert.That(soft.Grade.Verdict, Is.EqualTo(Verdicts.Marginal));
        Assert.That(soft.LastingOnly, Is.True);
        Assert.That(soft.Lasting!.SizeNights, Is.EqualTo(3));
        Assert.That(soft.Grade.Reasons.Single(), Does.StartWith("Stars are 60% bigger than this rig's usual through L (").And.Contain("\" against ").And.Contain("over 3 nights"));
        Assert.That(soft.Grade.Score, Is.InRange(40, 69));
        // An ordinary sub is untouched.
        Assert.That(grader.Grade(Sub(Start.AddDays(3).AddMinutes(5), 1.55)).Grade.Verdict, Is.EqualTo(Verdicts.Accept));
    }

    [Test]
    public void It_Never_Rejects_And_Bad_Subs_After_An_Autofocus_Do_Not_Become_The_New_Normal() {
        var reference = new LastingReference();
        var grader = Grader(reference);
        Nights(grader, 4);
        grader.ResetBaselines();
        // Cloud or lost focus right after an autofocus: every sub soft. Before, the first three set the baseline and the rest passed.
        var night = Start.AddDays(4);
        for (var i = 0; i < 10; i++) {
            var graded = grader.Grade(Sub(night.AddMinutes(5 * i), 3.0));
            Assert.That(graded.Grade.Verdict, Is.EqualTo(Verdicts.Marginal), $"sub {i}: marginal, never accepted, never rejected by the reference");
            Assert.That(graded.LastingOnly, Is.True, "the rolling comparison has nothing against them: they are its normal");
            // The rolling baseline still fills (starving it let defocused subs through on a real night).
            Assert.That(graded.HasBaseline, Is.EqualTo(i >= 3));
        }
        // And they never reach the reference itself: it is built from accepted subs only.
        var after = grader.Grade(Sub(night.AddDays(1), 2.4));
        Assert.That(after.Lasting!.SizeReference, Is.EqualTo(1.5 * 1.7 / Math.Pow(1.2, LastingReference.SizeAirmassExponent)).Within(0.05));
        Assert.That(after.Lasting.SizeNights, Is.EqualTo(4));
    }

    [Test]
    public void A_Slow_Decline_Is_Seen() {
        var reference = new LastingReference();
        var grader = Grader(reference);
        Nights(grader, 3);
        grader.ResetBaselines();
        // +1.5 % a sub (focus creeping with the temperature): the rolling median follows it and never sees more than 12 %.
        string? first = null;
        for (var i = 0; i < 30; i++) {
            var graded = grader.Grade(Sub(Start.AddDays(3).AddMinutes(5 * i), 1.5 * Math.Pow(1.015, i)));
            if (graded.Grade.Verdict != Verdicts.Accept) { first = $"{i}:{graded.LastingOnly}"; break; }
        }
        Assert.That(first, Is.EqualTo("21:True"), "caught by the lasting reference once the stars are 35 % above the rig's usual");
    }

    [Test]
    public void Star_Size_Is_Compared_At_The_Zenith() {
        var reference = new LastingReference();
        var grader = Grader(reference);
        Nights(grader, 3);
        grader.ResetBaselines();
        // 30 % bigger at airmass 2.5 is what the altitude alone does to a 1.5 px star at airmass 1.2 (x^0.25 = +20 %), plus a little.
        var low = grader.Grade(Sub(Start.AddDays(3), 1.5 * 1.3, airmass: 2.5));
        Assert.That(low.Lasting!.SizeRatio, Is.EqualTo(1.3 / Math.Pow(2.5 / 1.2, 0.25)).Within(0.02));
        Assert.That(low.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        // Without a scale the comparison is in pixels, and says so.
        var pixels = Grader(new LastingReference());
        for (var n = 0; n < 3; n++) for (var i = 0; i < 10; i++) pixels.Grade(Sub(Start.AddDays(n).AddMinutes(5 * i), scale: null));
        pixels.ResetBaselines();
        Assert.That(pixels.Grade(Sub(Start.AddDays(3), 2.4, scale: null)).Grade.Reasons.Single(), Does.Contain(" px against "));
    }

    [Test]
    public void Hazy_Subs_Are_Marked_And_A_Run_Of_Hazy_Nights_Does_Not_Lower_The_Clear_Level() {
        var reference = new LastingReference();
        var grader = Grader(reference);
        Nights(grader, 3, flux: 100_000);
        // Six hazy nights in a row (stars at 60 %): each sub is marked, none of them reaches the reference, the level holds.
        for (var n = 3; n < 9; n++) {
            grader.ResetBaselines();
            for (var i = 0; i < 12; i++) {
                var graded = grader.Grade(Sub(Start.AddDays(n).AddMinutes(5 * i), flux: 60_000));
                Assert.That(graded.Grade.Verdict, Is.EqualTo(Verdicts.Marginal), $"night {n} sub {i}");
                Assert.That(graded.Lasting!.BrightnessRatio, Is.EqualTo(0.6).Within(0.02));
                Assert.That(graded.Grade.Reasons.Single(), Is.EqualTo("Stars are 40% dimmer than on this target's clear nights: thin cloud, haze or dew."));
            }
        }
        // Mild haze (85 %) is not held against a sub.
        Assert.That(grader.Grade(Sub(Start.AddDays(9), flux: 85_000)).Grade.Verdict, Is.EqualTo(Verdicts.Accept));
    }

    [Test]
    public void A_New_Target_Has_A_Level_During_Its_First_Night() {
        var grader = Grader(new LastingReference());
        for (var i = 0; i < LastingReference.MinOpenSubs; i++) {
            var graded = grader.Grade(Sub(Start.AddMinutes(5 * i), flux: 50_000));
            Assert.That(graded.Lasting!.BrightnessRatio, Is.Null, "no level yet");
        }
        // Cloud comes in during an autofocus: the rolling baseline is cleared, the night's own clear level is not.
        grader.ResetBaselines();
        var cloudy = grader.Grade(Sub(Start.AddMinutes(60), flux: 30_000));
        Assert.That(cloudy.Grade.Verdict, Is.EqualTo(Verdicts.Marginal));
        Assert.That(cloudy.Grade.Reasons.Single(), Is.EqualTo("Stars are 40% dimmer than earlier tonight: thin cloud, haze or dew."));
        // Another target's field is not compared with this one.
        Assert.That(grader.Grade(Sub(Start.AddMinutes(65), flux: 30_000, target: "M 33")).Lasting!.BrightnessRatio, Is.Null);
    }

    [Test]
    public void Brightness_Is_Compared_At_The_Zenith() {
        Assert.That(LastingReference.Extinction("H"), Is.EqualTo(0.10));
        Assert.That(LastingReference.Extinction("Ha 3nm"), Is.EqualTo(0.10));
        Assert.That(LastingReference.Extinction("B"), Is.EqualTo(0.25));
        Assert.That(LastingReference.Extinction("OIII"), Is.EqualTo(0.16));
        Assert.That(LastingReference.Extinction(null), Is.EqualTo(0.16));
        Assert.That(LastingReference.AtZenith(100, 2, "L"), Is.EqualTo(100 * Math.Pow(10, 0.4 * 0.16)).Within(1e-9));
        Assert.That(LastingReference.AtZenith(100, null, "L"), Is.EqualTo(100));
    }

    [Test]
    public void After_The_Optics_Change_The_Usual_Is_The_New_Usual() {
        var reference = new LastingReference();
        var grader = Grader(reference);
        Nights(grader, 6, hfr: 1.5);
        // A reducer goes on: stars 45 % bigger from now on. Marked while it is new...
        grader.ResetBaselines();
        Assert.That(grader.Grade(Sub(Start.AddDays(6), 2.2)).LastingOnly, Is.True);
        // ...but the reference only learns from accepted subs, so the new normal has to be told (the reset), or arrive
        // through nights the rolling comparison accepted. Here: the reset.
        reference.ResetStarSize(Start.AddDays(6));
        Nights(grader, 3, hfr: 2.2, from: 6);
        grader.ResetBaselines();
        var settled = grader.Grade(Sub(Start.AddDays(9), 2.2));
        Assert.That(settled.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(settled.Lasting!.SizeRatio, Is.EqualTo(1).Within(0.05));
    }

    [Test]
    public void Five_Nights_Beyond_The_Old_Range_Rebase_It() {
        LastingNight Night(int day, double value) => new() { Key = Start.AddDays(day).ToString("yyyy-MM-dd"), Value = value, Count = 12 };
        var steady = Enumerable.Range(0, 10).Select(d => Night(d, 2.0 + 0.02 * (d % 3))).ToList();
        // Sharper optics: five nights all below everything before.
        var better = steady.Concat(Enumerable.Range(10, 5).Select(d => Night(d, 1.5))).ToList();
        Assert.That(LastingReference.Rebased(better).Select(n => n.Value), Is.All.EqualTo(1.5));
        // Four such nights, or five with one ordinary among them: the old nights stay.
        Assert.That(LastingReference.Rebased(steady.Concat(Enumerable.Range(10, 4).Select(d => Night(d, 1.5))).ToList()), Has.Count.EqualTo(14));
        var mixed = steady.Concat(new[] { Night(10, 1.5), Night(11, 1.5), Night(12, 2.02), Night(13, 1.5), Night(14, 1.5) }).ToList();
        Assert.That(LastingReference.Rebased(mixed), Has.Count.EqualTo(15));
    }

    [Test]
    public void It_Follows_The_Seasons_By_Forgetting_Old_Nights() {
        var reference = new LastingReference();
        var grader = Grader(reference);
        Nights(grader, 3, hfr: 1.5);
        // Five months on, those nights are too old to speak for the rig: no reference until three new nights.
        var later = Start.AddDays(LastingReference.MaxAgeDays + 10);
        grader.ResetBaselines();
        Assert.That(grader.Grade(Sub(later, 2.4)).Lasting!.SizeRatio, Is.Null);
    }

    [Test]
    public void It_Survives_A_Restart_And_A_Lost_File() {
        var folder = Path.Combine(Path.GetTempPath(), "nm-lasting-" + Guid.NewGuid().ToString("N"));
        try {
            var path = Path.Combine(folder, "lasting-reference.json");
            var reference = new LastingReference();
            var grader = Grader(reference);
            Nights(grader, 3);
            Assert.That(reference.Dirty, Is.True);
            reference.Save(path);
            Assert.That(reference.Dirty, Is.False);
            var again = Grader(LastingReference.Load(path));
            var soft = again.Grade(Sub(Start.AddDays(3), 2.4, flux: 55_000));
            Assert.That(soft.Lasting!.SizeNights, Is.EqualTo(3), "the third night was still open when NINA closed: it counts from the next night");
            Assert.That(soft.Grade.Reasons, Has.Count.EqualTo(2));
            File.WriteAllText(path, "{ not json");
            Assert.That(Grader(LastingReference.Load(path)).Grade(Sub(Start.AddDays(3), 2.4)).Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        } finally {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [TestCase(GradingSensitivity.Relaxed, 1.50, 0.60)]
    [TestCase(GradingSensitivity.Normal, 1.35, 0.70)]
    [TestCase(GradingSensitivity.Strict, 1.25, 0.80)]
    public void Sensitivity_Moves_Its_Thresholds_Too(GradingSensitivity sensitivity, double size, double brightness) {
        var thresholds = GradingThresholds.For(sensitivity);
        Assert.That(thresholds.LastingSizeMarginalRatio, Is.EqualTo(size));
        Assert.That(thresholds.LastingBrightnessMarginalRatio, Is.EqualTo(brightness));
    }

    [Test]
    public void Guiding_Has_A_Lasting_Reference_That_Marks_By_What_It_Does_To_The_Stars() {
        var reference = new LastingReference();
        var grader = Grader(reference, guidingMarks: true);
        Nights(grader, 3);
        grader.ResetBaselines();
        // The rig's usual: 0.6″ guiding, 1.5 px × 1.7″ = 2.55″ stars (2.44″ at the zenith). First sub after an
        // autofocus, so the rolling comparison is blind. 2.0″ of guiding: √(1 + 0.693·(4 − 0.36)/2.44²) = 1.19.
        var poor = grader.Grade(Sub(Start.AddDays(3), rms: 2.0));
        Assert.Multiple(() => {
            Assert.That(poor.HasBaseline, Is.False);
            Assert.That(poor.Lasting!.GuidingReference, Is.EqualTo(0.6).Within(0.001));
            Assert.That(poor.Lasting.GuidingNights, Is.EqualTo(3));
            Assert.That(poor.Lasting.GuidingGrowth, Is.EqualTo(1.19).Within(0.01));
            Assert.That(poor.Grade.Verdict, Is.EqualTo(Verdicts.Marginal));
            Assert.That(poor.LastingOnly, Is.True);
            Assert.That(poor.Grade.Reasons.Single(), Does.Contain("this rig's usual 0.60\"").And.Contain("bigger"));
            // Frame-wide: it holds for both channels of a dual-band sub.
            Assert.That(poor.FrameWide!.Verdict, Is.EqualTo(Verdicts.Marginal));
        });
        // Twice the usual RMS is nothing on this rig: 1.2″ swells 2.44″ stars by 6 %. No mark.
        var fine = grader.Grade(Sub(Start.AddDays(3).AddMinutes(5), rms: 1.2));
        Assert.That(fine.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(fine.Lasting!.GuidingGrowth, Is.EqualTo(1.06).Within(0.01));
        // Never a reject, however bad (the rolling comparison is the only thing that rejects).
        grader.ResetBaselines();
        Assert.That(grader.Grade(Sub(Start.AddDays(3).AddMinutes(10), rms: 8)).Grade.Verdict, Is.EqualTo(Verdicts.Marginal));
        // The marked subs did not join the reference: it is built from accepted subs only.
        Assert.That(reference.Guiding[LastingReference.GuidingKey].Open, Has.All.LessThan(1.3));
    }

    [Test]
    public void The_Guiding_Reference_Is_Log_Only_By_Default() {
        var grader = Grader(new LastingReference());
        Nights(grader, 3);
        grader.ResetBaselines();
        var poor = grader.Grade(Sub(Start.AddDays(3), rms: 2.0));
        Assert.Multiple(() => {
            Assert.That(poor.Lasting!.GuidingGrowth, Is.EqualTo(1.19).Within(0.01), "still worked out and sent");
            Assert.That(poor.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
            Assert.That(GradingThresholds.For(GradingSensitivity.Strict).LastingGuidingMarks, Is.False);
        });
    }

    [Test]
    public void The_Guiding_Reference_Needs_Three_Nights_The_Image_Scale_And_Uses_The_Rigs_Own_K() {
        var reference = new LastingReference();
        var grader = Grader(reference);
        Nights(grader, 2);
        grader.ResetBaselines();
        Assert.That(grader.Grade(Sub(Start.AddDays(2), rms: 3)).Lasting!.GuidingReference, Is.Null, "two nights: not yet");

        reference = new LastingReference();
        grader = Grader(reference);
        Nights(grader, 3);
        grader.ResetBaselines();
        // Without the image scale star size is in pixels and cannot be set against arcseconds of guiding: no mark.
        var unscaled = grader.Grade(Sub(Start.AddDays(3), rms: 3, scale: null));
        Assert.That(unscaled.Lasting!.GuidingGrowth, Is.Null);
        // A rig whose own fit says guiding swells its stars less (k = 0.2): the same 2.0″ is 6 %, not 19 %.
        reference.SetGuidingK(0.2);
        grader.ResetBaselines();
        var mild = grader.Grade(Sub(Start.AddDays(3).AddMinutes(5), rms: 2.0));
        Assert.Multiple(() => {
            Assert.That(mild.Lasting!.GuidingGrowth, Is.EqualTo(1.06).Within(0.01));
            Assert.That(mild.Grade.Verdict, Is.EqualTo(Verdicts.Accept));
        });
        // A k above the theory is not believed.
        reference.SetGuidingK(2);
        grader.ResetBaselines();
        Assert.That(grader.Grade(Sub(Start.AddDays(3).AddMinutes(10), rms: 2.0)).Lasting!.GuidingGrowth, Is.EqualTo(1.19).Within(0.01));
    }

    [Test]
    public void The_Guiding_Reference_Is_Kept_With_The_File_And_Older_Files_Still_Load() {
        var reference = new LastingReference();
        Nights(Grader(reference), 3);
        reference.SetGuidingK(0.31);
        var path = Path.Combine(Path.GetTempPath(), $"nm-lasting-{Guid.NewGuid():N}.json");
        try {
            reference.Save(path);
            var loaded = LastingReference.Load(path);
            Assert.That(loaded.GuidingK, Is.EqualTo(0.31));
            Assert.That(loaded.Guiding[LastingReference.GuidingKey].Nights.Count + (loaded.Guiding[LastingReference.GuidingKey].Open.Count > 0 ? 1 : 0), Is.EqualTo(3));
            // A file from before the guiding reference: loads, with none.
            File.WriteAllText(path, "{\"version\":1,\"starSize\":{},\"brightness\":{}}");
            var older = LastingReference.Load(path);
            Assert.That(older.Guiding, Is.Empty);
            Assert.That(older.GuidingK, Is.Null);
        } finally {
            File.Delete(path);
        }
    }
}

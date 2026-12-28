using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Live;

namespace NightManager.Core.Tests;

public class TriggerTrackerTests {
    private static readonly DateTimeOffset T0 = new(2026, 11, 7, 21, 0, 0, TimeSpan.Zero);
    private const string Ns = "NINA.Sequencer.Trigger.";

    private static ArmedTrigger Trigger(string type, string name, params (string Key, string Value)[] settings) =>
        new() { Type = Ns + type, Name = name, Settings = settings.ToDictionary(s => s.Key, s => s.Value) };

    private static readonly TriggerContext Mount = new() { MountConnected = true, HoursToMeridian = 0.25, FocuserTemperature = 8.0, CurrentFilter = "L", GuiderConnected = true, GuiderState = "guiding" };

    private static TriggerStatus Only(TriggerTracker tracker, DateTimeOffset now, ArmedTrigger trigger, TriggerContext? context = null) =>
        tracker.Build(now, [trigger], context ?? Mount)!.Armed.Single();

    private static AutofocusState Run(DateTimeOffset at, params (double Position, double Value)[] points) => new() {
        Status = AutofocusStatus.Finished, StartedAt = at.AddMinutes(-3), UpdatedAt = at, FinishedAt = at, Filter = "L", Temperature = 8.0,
        Points = points.Select(p => new FocusPoint { Position = p.Position, Value = p.Value }).ToList(),
        Final = points.Length == 0 ? new FocusPoint { Position = 5000, Value = 2.0 } : new FocusPoint { Position = points.MinBy(p => p.Value).Position, Value = points.Min(p => p.Value) },
        FinalHfr = points.Length == 0 ? 2.0 : points.Min(p => p.Value),
    };

    private static readonly (double, double)[] GoodCurve = [(4800, 4.0), (4900, 3.0), (5000, 2.1), (5100, 3.1), (5200, 4.1)];

    [Test]
    public void Classifies_nina_triggers_and_lists_others_as_armed() {
        Assert.Multiple(() => {
            Assert.That(TriggerTracker.KindOf(Ns + "MeridianFlip.MeridianFlipTrigger"), Is.EqualTo(TriggerKinds.MeridianFlip));
            Assert.That(TriggerTracker.KindOf(Ns + "MeridianFlip.ProgrammableMeridianFlipTrigger"), Is.EqualTo(TriggerKinds.MeridianFlip));
            Assert.That(TriggerTracker.KindOf(Ns + "Autofocus.AutofocusAfterHFRIncreaseTrigger"), Is.EqualTo(TriggerKinds.AfterHfr));
            Assert.That(TriggerTracker.KindOf(Ns + "Guider.DitherAfterExposures"), Is.EqualTo(TriggerKinds.Dither));
            Assert.That(TriggerTracker.KindOf(Ns + "Platesolving.CenterAfterDriftTrigger"), Is.EqualTo(TriggerKinds.CenterDrift));
            // Another plugin's trigger of the same name may mean something else: listed, not measured.
            Assert.That(TriggerTracker.KindOf("SomePlugin.Triggers.AutofocusAfterHFRIncreaseTrigger"), Is.EqualTo(TriggerKinds.Other));
        });
        var other = Only(new TriggerTracker(), T0, new ArmedTrigger { Type = "Hocus.Focus.SomeTrigger", Name = "Smart refocus" });
        Assert.That((other.Kind, other.Name, other.Text), Is.EqualTo((TriggerKinds.Other, "Smart refocus", "Armed")));
    }

    [Test]
    public void Meridian_flip_time_comes_from_the_mount_and_the_triggers_minutes_after() {
        var tracker = new TriggerTracker();
        var flip = Trigger("MeridianFlip.MeridianFlipTrigger", "Meridian Flip", ("MinutesAfterMeridian", "5"), ("MaxMinutesAfterMeridian", "15"), ("PauseTimeBeforeMeridian", "0"));
        var status = Only(tracker, T0, flip);
        Assert.Multiple(() => {
            Assert.That(status.FireAt, Is.EqualTo(T0.AddMinutes(20)), "15 min to the meridian + 5 min after");
            Assert.That(status.FireBy, Is.EqualTo(T0.AddMinutes(30)));
            Assert.That(status.Estimate, Is.True);
            Assert.That(status.Due, Is.False);
            Assert.That(status.Rule, Is.EqualTo("Flips 5–15 min after the meridian"));
        });

        // A little jitter in the mount's reading keeps the same time (no snapshot churn).
        var later = Only(tracker, T0.AddSeconds(30), flip, Mount with { HoursToMeridian = 0.25 - 30 / 3600.0 + 0.005 });
        Assert.That(later.FireAt, Is.EqualTo(status.FireAt));

        Assert.That(Only(tracker, T0, flip, Mount with { MountConnected = false }).Text, Is.EqualTo("Needs the mount connected to estimate"));
        Assert.That(Only(new TriggerTracker(), T0, flip, Mount with { HoursToMeridian = -0.5 }).Text, Is.EqualTo("Past the flip window"));
    }

    [Test]
    public void A_flip_is_followed_by_its_settle_and_the_first_solve_after_it() {
        var tracker = new TriggerTracker();
        tracker.OnFlipStarted(T0);
        var flip = Trigger("MeridianFlip.MeridianFlipTrigger", "Meridian Flip", ("MinutesAfterMeridian", "5"));
        Assert.That(Only(tracker, T0.AddMinutes(1), flip).Text, Is.EqualTo("Flipping now"));

        tracker.OnFlipFinished(T0.AddMinutes(3), success: true);
        tracker.OnSettle(new SettleResult(T0.AddMinutes(4), 38, true, null));
        var drift = Trigger("Platesolving.CenterAfterDriftTrigger", "Center After Drift", ("DistanceArcMinutes", "1"), ("AfterExposures", "1"), ("LastDistanceArcMinutes", "0.4"));
        tracker.Build(T0.AddMinutes(6), [drift], Mount);

        var state = tracker.Build(T0.AddMinutes(7), [flip], Mount with { HoursToMeridian = -0.1 })!;
        var outcome = state.Recent.Single(o => o.Kind == "flip");
        Assert.Multiple(() => {
            Assert.That(outcome.Text, Is.EqualTo("Flip completed in 3 min, first solve after it 0.4′ off, guiding settled in 38 s"));
            Assert.That(outcome.Ok, Is.True);
            Assert.That(outcome.SettleSeconds, Is.EqualTo(38));
            Assert.That(state.Armed.Single().Done, Is.True);
            Assert.That(state.Armed.Single().Text, Is.EqualTo("Flipped"));
        });
    }

    [Test]
    public void Hfr_trend_is_measured_against_the_first_sub_after_autofocus() {
        var tracker = new TriggerTracker();
        tracker.OnAutofocusFinished(T0, Run(T0, GoodCurve), failed: false);
        var hfr = Trigger("Autofocus.AutofocusAfterHFRIncreaseTrigger", "AF After HFR Increase", ("Amount", "10"), ("SampleSize", "5"));
        tracker.OnLightFrame(T0.AddMinutes(5), "L", 2.0);
        tracker.OnLightFrame(T0.AddMinutes(10), "L", 2.05);
        Assert.That(Only(tracker, T0.AddMinutes(11), hfr).Text, Is.EqualTo("Measuring: 2 subs since autofocus"));

        tracker.OnLightFrame(T0.AddMinutes(15), "L", 2.1);
        tracker.OnLightFrame(T0.AddMinutes(20), "Ha", 3.5); // another filter's subs aren't mixed in
        tracker.OnLightFrame(T0.AddMinutes(25), "L", 2.15);
        var status = Only(tracker, T0.AddMinutes(26), hfr);
        Assert.Multiple(() => {
            // Trend of 2.0, 2.05, 2.1, 2.15 at the last sub = 2.15: +7.5% over 2.0.
            Assert.That(status.Value, Is.EqualTo(7.5).Within(0.05));
            Assert.That(status.Text, Is.EqualTo("HFR +8% of 10%"));
            Assert.That(status.Progress, Is.EqualTo(0.75));
            Assert.That(status.Estimate, Is.True);
            Assert.That(status.Rule, Is.EqualTo("When HFR rises 10% (trend of 5 subs)"));
        });
    }

    [Test]
    public void Time_temperature_and_filter_triggers_run_from_the_last_autofocus() {
        var tracker = new TriggerTracker();
        var time = Trigger("Autofocus.AutofocusAfterTimeTrigger", "AF After Time", ("Amount", "60"));
        Assert.That(Only(tracker, T0, time).Text, Is.EqualTo("No autofocus seen yet tonight"));

        tracker.OnAutofocusFinished(T0, Run(T0, GoodCurve), failed: false);
        var status = Only(tracker, T0.AddMinutes(10), time);
        Assert.That((status.Since, status.FireAt, status.Due), Is.EqualTo(((DateTimeOffset?)T0, (DateTimeOffset?)T0.AddMinutes(60), false)));

        var temp = Trigger("Autofocus.AutofocusAfterTemperatureChangeTrigger", "AF After Temperature", ("Amount", "2"));
        var t = Only(tracker, T0.AddMinutes(10), temp, Mount with { FocuserTemperature = 6.8 });
        Assert.That((t.Text, t.Progress), Is.EqualTo(("1.2 °C of 2 °C since autofocus", (double?)0.6)));
        // A wobble smaller than the hysteresis doesn't change the shown value.
        Assert.That(Only(tracker, T0.AddMinutes(11), temp, Mount with { FocuserTemperature = 6.75 }).Value, Is.EqualTo(1.2));

        var filter = Trigger("Autofocus.AutofocusAfterFilterChange", "AF After Filter Change");
        Assert.That(Only(tracker, T0.AddMinutes(10), filter).Due, Is.False);
        var changed = Only(tracker, T0.AddMinutes(10), filter, Mount with { CurrentFilter = "Ha" });
        Assert.That((changed.Due, changed.Text), Is.EqualTo((true, "Now Ha, last autofocus with L")));
    }

    [Test]
    public void Exposure_counts_prefer_ninas_own_counter() {
        var tracker = new TriggerTracker();
        for (var i = 0; i < 3; i++) {
            tracker.OnLightFrame(T0.AddMinutes(i), "L", 2);
        }
        var ours = Only(tracker, T0.AddMinutes(4), Trigger("Guider.DitherAfterExposures", "Dither", ("AfterExposures", "5")));
        Assert.That((ours.Text, ours.Estimate, ours.Progress), Is.EqualTo(("3 of 5 subs", true, (double?)0.6)));

        var nina = Only(tracker, T0.AddMinutes(4), Trigger("Guider.DitherAfterExposures", "Dither", ("AfterExposures", "5"), ("ProgressExposures", "4")));
        Assert.That((nina.Text, nina.Estimate), Is.EqualTo(("4 of 5 subs", false)));

        tracker.OnDither(T0.AddMinutes(5));
        Assert.That(Only(tracker, T0.AddMinutes(5), Trigger("Guider.DitherAfterExposures", "Dither", ("AfterExposures", "5"))).Value, Is.EqualTo(0));
    }

    [Test]
    public void Centre_after_drift_needs_a_solve_and_records_the_recentre() {
        var tracker = new TriggerTracker();
        ArmedTrigger Drift(string last) => Trigger("Platesolving.CenterAfterDriftTrigger", "Center After Drift", ("DistanceArcMinutes", "1"), ("AfterExposures", "3"), ("LastDistanceArcMinutes", last));
        Assert.That(Only(tracker, T0, Drift("0")).Text, Is.EqualTo("Needs a plate solve to measure (solves every 3 subs)"));

        var status = Only(tracker, T0, Drift("0.8"));
        Assert.That((status.Text, status.Progress, status.Estimate), Is.EqualTo(("0.8′ of 1.0′", (double?)0.8, false)));

        tracker.Build(T0.AddMinutes(10), [Drift("1.3")], Mount);
        var fired = tracker.Build(T0.AddMinutes(11), [Drift("1.3")], Mount)!.Recent.Single();
        Assert.That(fired.Text, Is.EqualTo("Drifted 1.3′: re-centring"));

        var after = tracker.Build(T0.AddMinutes(20), [Drift("0.2")], Mount)!.Recent.Single();
        Assert.That((after.Text, after.Ok, after.OffsetArcmin, after.AfterArcmin), Is.EqualTo(("Drifted 1.3′: re-centred, next solve 0.2′ off", (bool?)true, (double?)1.3, (double?)0.2)));
    }

    [Test]
    public void Autofocus_outcomes_judge_the_curve_and_use_the_first_sub_after() {
        var tracker = new TriggerTracker();
        tracker.OnLightFrame(T0.AddMinutes(-20), "L", 2.4);
        tracker.OnLightFrame(T0.AddMinutes(-10), "L", 2.5);
        tracker.OnLightFrame(T0.AddMinutes(-5), "L", 2.4);
        tracker.OnAutofocusStarted(T0.AddMinutes(-3), "L");
        tracker.OnAutofocusFinished(T0, Run(T0, GoodCurve), failed: false);
        var outcome = tracker.Build(T0, [], Mount)!.Recent.Single();
        Assert.That(outcome.Text, Is.EqualTo("Good curve, HFR 2.40 before, best on the curve 2.10, position 5000"));

        tracker.OnLightFrame(T0.AddMinutes(4), "L", 2.12);
        outcome = tracker.Build(T0.AddMinutes(5), [], Mount)!.Recent.Single();
        Assert.That((outcome.Text, outcome.HfrAfterFrom), Is.EqualTo(("Good curve, HFR 2.40 → 2.12, position 5000", "sub")));

        Assert.Multiple(() => {
            Assert.That(TriggerTracker.CurveQuality(Run(T0, (4800, 2.0), (4900, 2.5), (5000, 3.0), (5100, 3.5), (5200, 4.0))), Is.EqualTo(TriggerCurve.RanOffEnd));
            Assert.That(TriggerTracker.CurveQuality(Run(T0, (4900, 3.0), (5000, 2.1), (5100, 3.1))), Is.EqualTo(TriggerCurve.FewPoints));
            Assert.That(TriggerTracker.CurveQuality(Run(T0, GoodCurve) with { Fit = new FocusFit { Type = "hyperbolic", RSquared = 0.6 } }), Is.EqualTo(TriggerCurve.PoorFit));
            Assert.That(TriggerTracker.CurveQuality(Run(T0, GoodCurve) with { Status = AutofocusStatus.Failed }), Is.EqualTo(TriggerCurve.Failed));
            Assert.That(TriggerTracker.CurveQuality(Run(T0)), Is.EqualTo(TriggerCurve.Good), "no curve (Hocus Focus without a report) but a result");
        });

        tracker.OnAutofocusFinished(T0.AddMinutes(30), null, failed: true);
        Assert.That(tracker.Build(T0.AddMinutes(30), [], Mount)!.Recent[0].Text, Is.EqualTo("Autofocus failed"));
    }

    [Test]
    public void Dithers_take_the_settle_reported_just_before_them_and_only_a_few_are_kept() {
        var tracker = new TriggerTracker();
        tracker.OnSettle(new SettleResult(T0.AddSeconds(-5), 12.4, true, null));
        tracker.OnDither(T0);
        Assert.That(tracker.Build(T0, [], Mount)!.Recent.Single().Text, Is.EqualTo("Dithered, guiding settled in 12 s"));

        tracker.OnFlipStarted(T0.AddMinutes(1));
        for (var i = 0; i < 10; i++) {
            tracker.OnDither(T0.AddMinutes(2 + i));
        }
        var recent = tracker.Build(T0.AddMinutes(20), [], Mount)!.Recent;
        Assert.That(recent.Count(o => o.Kind == "dither"), Is.EqualTo(3));
        Assert.That(recent.Any(o => o.Kind == "flip"), Is.True, "dithers don't push the flip out");
    }

    [Test]
    public void Nothing_armed_and_nothing_happened_is_no_section() {
        Assert.That(new TriggerTracker().Build(T0, [], Mount), Is.Null);
    }

    [Test]
    public void A_steady_flip_countdown_keeps_the_snapshot_signature() {
        var tracker = new TriggerTracker();
        var flip = Trigger("MeridianFlip.MeridianFlipTrigger", "Meridian Flip", ("MinutesAfterMeridian", "5"));
        var a = new ObservatorySnapshot { Triggers = tracker.Build(T0, [flip], Mount) };
        var b = new ObservatorySnapshot { Triggers = tracker.Build(T0.AddSeconds(20), [flip], Mount with { HoursToMeridian = 0.25 - 20 / 3600.0 }) };
        Assert.That(SnapshotSignature.Compute(a), Is.EqualTo(SnapshotSignature.Compute(b)));
    }

    [Test]
    public void Phd2_settle_is_timed_from_settle_begin() {
        var settle = new Phd2Settle();
        Assert.That(settle.Feed("{\"Event\":\"SettleBegin\",\"Timestamp\":1762549200.0,\"Host\":\"PC\",\"Inst\":1}", T0), Is.Null);
        Assert.That(settle.Feed("{\"Event\":\"Settling\",\"Timestamp\":1762549210.0,\"Distance\":0.8,\"Time\":10.0,\"SettleTime\":10,\"StarLocked\":true}", T0), Is.Null);
        var done = settle.Feed("{\"Event\":\"SettleDone\",\"Timestamp\":1762549238.5,\"Status\":0,\"TotalFrames\":20,\"DroppedFrames\":0}", T0)!;
        Assert.That((done.Seconds, done.Ok, done.DoneAt), Is.EqualTo(((double?)38.5, true, DateTimeOffset.FromUnixTimeMilliseconds(1762549238500))));

        var failed = settle.Feed("{\"Event\":\"SettleDone\",\"Status\":1,\"Error\":\"timed-out waiting for guider to settle\"}", T0)!;
        Assert.That((failed.Ok, failed.Error, failed.Seconds), Is.EqualTo((false, "timed-out waiting for guider to settle", (double?)null)));
        Assert.That(settle.Feed("not json", T0), Is.Null);
        Assert.That(settle.Feed("{\"jsonrpc\":\"2.0\",\"result\":0,\"id\":1}", T0), Is.Null);
    }

    [Test]
    public void Texts_use_a_decimal_point_on_a_spanish_pc() {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("es-ES");
            var tracker = new TriggerTracker();
            tracker.OnAutofocusFinished(T0, Run(T0, GoodCurve), failed: false);
            var temp = Trigger("Autofocus.AutofocusAfterTemperatureChangeTrigger", "AF After Temperature", ("Amount", "1.5"));
            var t = Only(tracker, T0.AddMinutes(10), temp, Mount with { FocuserTemperature = 6.8 });
            Assert.That(t.Text, Is.EqualTo("1.2 °C of 1.5 °C since autofocus"));
        } finally {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }
}

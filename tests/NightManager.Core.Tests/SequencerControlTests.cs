using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Sequencing;

namespace NightManager.Core.Tests;

public class FailureWatchTests {
    private static readonly DateTimeOffset T0 = new(2026, 10, 12, 23, 0, 0, TimeSpan.Zero);

    private static FailureReport Center(long key = 1, int attempts = 3, string behavior = "SkipInstructionSetOnError") => new() {
        Key = key, Name = "Slew, center and rotate", Parent = "M31", Attempts = attempts, ErrorBehavior = behavior,
        Error = "Plate solve failed: no stars found",
    };

    private static bool Notifies(EventItem e) => e.Data?["notify"] is true;

    [Test]
    public void Retries_are_quiet_and_the_final_failure_notifies_with_what_happens_next() {
        var watch = new FailureWatch();
        var first = watch.OnFailure(Center(), T0).Single();
        var second = watch.OnFailure(Center(), T0.AddMinutes(1)).Single();
        var final = watch.OnFailure(Center(), T0.AddMinutes(2)).Single();

        Assert.Multiple(() => {
            Assert.That(Notifies(first), Is.False);
            Assert.That(first.Title, Is.EqualTo("Slew, center and rotate failed in M31, retrying"));
            Assert.That(first.Message, Does.EndWith("Retrying (attempt 2 of 3)."));
            Assert.That(Notifies(second), Is.False);
            Assert.That(Notifies(final), Is.True);
            Assert.That(final.Severity, Is.EqualTo(Severity.Warning));
            Assert.That(final.Message, Is.EqualTo("Plate solve failed: no stars found. NINA skips the rest of this block."));
        });
    }

    [Test]
    public void A_retry_that_works_is_a_recovery_not_an_alert() {
        var watch = new FailureWatch();
        watch.OnFailure(Center(), T0);
        var recovered = watch.OnRecovered(1, "Slew, center and rotate", T0.AddMinutes(1)).Single();
        Assert.That(recovered.Kind, Is.EqualTo(EventKinds.SequenceItemRecovered));
        Assert.That(recovered.Title, Is.EqualTo("Slew, center and rotate succeeded after 1 failed attempt"));
        Assert.That(watch.Retrying, Is.Empty);
    }

    [Test]
    public void Aborting_failures_are_critical_and_remembered_for_the_end_of_sequence_message() {
        var watch = new FailureWatch();
        var e = watch.OnFailure(Center(attempts: 1, behavior: "AbortOnError"), T0).Single();
        Assert.That(e.Severity, Is.EqualTo(Severity.Critical));
        Assert.That(e.Message, Does.EndWith("NINA is aborting the sequence."));
        Assert.That(watch.LastAbort?.Name, Is.EqualTo("Slew, center and rotate"));
    }

    [Test]
    public void A_cascade_sends_one_alert_then_one_summary() {
        var watch = new FailureWatch();
        var events = new List<EventItem>();
        for (var i = 0; i < 6; i++) {
            events.AddRange(watch.OnFailure(new FailureReport { Key = 10 + i, Name = i % 2 == 0 ? "Take exposure" : "Dither", Error = "Camera disconnected" }, T0.AddSeconds(i * 5)));
        }
        Assert.That(events.Count(Notifies), Is.EqualTo(1), "only the first failure notifies right away");
        Assert.That(watch.Tick(T0.AddMinutes(1)), Is.Empty, "window still open");
        var summary = watch.Tick(T0.AddMinutes(2)).Single();
        Assert.That(summary.Kind, Is.EqualTo(EventKinds.SequenceFailureBurst));
        Assert.That(summary.Title, Is.EqualTo("5 more instructions failed"));
        Assert.That(summary.Message, Does.StartWith("Dither ×3, Take exposure ×2"));
    }

    [Test]
    public void A_block_policy_can_ignore_or_raise_failures() {
        var watch = new FailureWatch();
        var ignored = watch.OnFailure(Center(attempts: 1) with { Policy = new FailurePolicy { Ignore = ["center"] } }, T0).Single();
        Assert.That(Notifies(ignored), Is.False);

        var loud = watch.OnFailure(Center(key: 2, attempts: 3) with { Policy = new FailurePolicy { EveryAttempt = true, Level = Severity.Critical } }, T0.AddHours(1)).Single();
        Assert.That(Notifies(loud), Is.True, "every attempt notifies when asked to");
    }

    [Test]
    public void A_failed_meridian_flip_trigger_is_critical() {
        var watch = new FailureWatch();
        var e = watch.OnFailure(new FailureReport { Key = 5, Name = "Meridian Flip", Kind = "trigger", Error = "Slew failed" }, T0).Single();
        Assert.That(e.Severity, Is.EqualTo(Severity.Critical));
        Assert.That(Notifies(e), Is.True);
    }
}

public class PhoneControlTests {
    [Test]
    public async Task An_answer_from_the_phone_releases_the_waiting_instruction() {
        var phone = new PhoneControl();
        var prompt = phone.Ask("ask", "Open the roof?", null, "Open", "Skip", TimeSpan.FromMinutes(10), "no");
        Assert.That(phone.State.Prompts.Single().Id, Is.EqualTo(prompt.Id));

        var waiting = phone.WaitForAnswerAsync(prompt.Id, CancellationToken.None);
        var message = phone.Handle(new RemoteCommand {
            Id = "c1", Type = CommandTypes.Answer, IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            Args = new Dictionary<string, string> { ["promptId"] = prompt.Id, ["answer"] = "yes" },
        });
        var (answer, timedOut) = await waiting;
        Assert.Multiple(() => {
            Assert.That(message, Is.EqualTo("Answer received."));
            Assert.That(answer, Is.EqualTo("yes"));
            Assert.That(timedOut, Is.False);
            Assert.That(phone.State.Prompts, Is.Empty);
        });
    }

    [Test]
    public async Task No_answer_in_time_uses_the_default() {
        var phone = new PhoneControl();
        var prompt = phone.Ask("ask", "Open the roof?", null, "Open", "Skip", TimeSpan.FromMilliseconds(50), "no");
        var (answer, timedOut) = await phone.WaitForAnswerAsync(prompt.Id, CancellationToken.None);
        Assert.That(answer, Is.EqualTo("no"));
        Assert.That(timedOut, Is.True);
    }

    [Test]
    public async Task A_pause_point_holds_until_resumed_and_finish_releases_it_too() {
        var phone = new PhoneControl();
        Assert.That(await phone.HoldIfPausedAsync(null, CancellationToken.None), Is.False, "not paused: pass straight through");

        phone.Pause();
        var holding = phone.HoldIfPausedAsync(null, CancellationToken.None);
        await Task.Delay(30);
        Assert.That(holding.IsCompleted, Is.False);
        Assert.That(phone.State.HoldingAtPause, Is.True);
        phone.RequestFinish();
        Assert.That(await holding, Is.True);
        Assert.That(phone.FinishRequested, Is.True);

        phone.ResetForNewSequence();
        Assert.That(phone.FinishRequested, Is.False);
    }

    [Test]
    public void Acknowledging_stops_every_alarm() {
        var phone = new PhoneControl();
        var a = phone.RaiseAlarm("Roof didn't close", null);
        phone.RaiseAlarm("Rain", null);
        Assert.That(phone.Acknowledge(null), Is.EqualTo(2));
        Assert.That(phone.Acknowledged(a.Id).IsCompleted, Is.True);
    }
}

public class MessageTokensTests {
    [Test]
    public void Fills_in_known_placeholders_and_leaves_others() {
        var s = new ObservatorySnapshot {
            Sequence = new SequenceState { Running = true, TargetName = "M31" },
            FilterWheel = new FilterWheelState { Connected = true, CurrentFilter = "Ha" },
            Session = new SessionSummary { Id = "s", Frames = 24, Accepted = 22, IntegrationSeconds = 6300, Last = new LastFrame { Verdict = "accept", Hfr = 2.186 } },
        };
        var text = MessageTokens.Resolve("{target} in {filter}: {accepted}/{subs} subs, {usable}, HFR {hfr} {unknown}", s);
        Assert.That(text, Is.EqualTo("M31 in Ha: 22/24 subs, 1h 45m, HFR 2.19 {unknown}"));
    }
}

public class FilterChangeWithoutWheelTests {
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 21, 0, 0, TimeSpan.Zero);

    /// <summary>A filter change that fails because no wheel is connected. By default: no wheel in the NINA profile, the sequence carries on.</summary>
    private static FailureReport SwitchFilter(long key, bool withoutWheel = true, bool inProfile = false, string? behavior = "ContinueOnError") => new() {
        Key = key, Name = "Switch Filter", Parent = "M31", Attempts = 1, ErrorBehavior = behavior,
        Error = "Filter wheel not connected", FilterChangeWithoutWheel = withoutWheel, FilterWheelInProfile = inProfile,
    };

    private static FailureReport Exposure(long key) => new() {
        Key = key, Name = "Take Exposure", Parent = "M31", Attempts = 1, ErrorBehavior = "ContinueOnError", Error = "Camera timed out",
    };

    private static bool Notifies(EventItem e) => e.Data?["notify"] is true;

    /// <summary>A night of three-minute subs from <paramref name="start"/>: a filter change before each, and the watch's tick after.</summary>
    private static List<EventItem> Night(FailureWatch watch, DateTimeOffset start, bool inProfile, int frames = 20, long firstKey = 100) {
        var events = new List<EventItem>();
        for (var frame = 0; frame < frames; frame++) {
            events.AddRange(watch.OnFailure(SwitchFilter(firstKey + frame, inProfile: inProfile), start.AddMinutes(3 * frame)));
            events.AddRange(watch.Tick(start.AddMinutes(3 * frame + 2.5)));
        }
        return events;
    }

    [Test]
    public void No_wheel_in_the_profile_is_one_quiet_line_a_night_and_never_an_alert() {
        var watch = new FailureWatch();
        var first = Night(watch, T0, inProfile: false);
        // The sequence is started again the same night: not said again.
        watch.Reset();
        var sameNight = Night(watch, T0.AddHours(2), inProfile: false, firstKey: 200);
        var nextNight = Night(watch, T0.AddDays(1).AddHours(-1), inProfile: false, firstKey: 300);

        Assert.Multiple(() => {
            Assert.That(first, Has.Count.EqualTo(1));
            Assert.That(first[0].Kind, Is.EqualTo(EventKinds.SequenceItemFailed));
            Assert.That(first[0].Severity, Is.EqualTo(Severity.Info));
            Assert.That(first[0].Title, Is.EqualTo("Filter changes skipped: no filter wheel in this profile"));
            Assert.That(Notifies(first[0]), Is.False);
            Assert.That(first[0].Data?["wheelInProfile"], Is.EqualTo(false));
            Assert.That(sameNight, Is.Empty);
            Assert.That(nextNight, Has.Count.EqualTo(1));
            Assert.That(Notifies(nextNight[0]), Is.False);
            Assert.That(watch.Retrying, Is.Empty);
            Assert.That(watch.LastAbort, Is.Null);
        });
    }

    [Test]
    public void A_wheel_chosen_in_the_profile_and_not_connected_warns_once_a_night() {
        var watch = new FailureWatch();
        var first = Night(watch, T0, inProfile: true);
        watch.Reset();
        var sameNight = Night(watch, T0.AddHours(2), inProfile: true, firstKey: 200);
        var nextNight = Night(watch, T0.AddDays(1).AddHours(-1), inProfile: true, firstKey: 300);

        Assert.Multiple(() => {
            // One warning, pushed; no later ones, and no "N more instructions failed" summary counting them.
            Assert.That(first, Has.Count.EqualTo(1));
            Assert.That(first[0].Kind, Is.EqualTo(EventKinds.SequenceItemFailed));
            Assert.That(first[0].Severity, Is.EqualTo(Severity.Warning));
            Assert.That(Notifies(first[0]), Is.True);
            Assert.That(first[0].Title, Is.EqualTo("Switch Filter failed in M31"));
            Assert.That(first[0].Message, Is.EqualTo("Filter wheel not connected. The sequence carries on. The filter wheel in this NINA profile is not connected, so filter changes are failing. You won't be told again tonight."));
            Assert.That(first[0].Data?["wheelInProfile"], Is.EqualTo(true));
            Assert.That(sameNight, Is.Empty);
            Assert.That(nextNight, Has.Count.EqualTo(1));
            Assert.That(Notifies(nextNight[0]), Is.True);
        });
    }

    [Test]
    public void A_wheel_fault_held_back_behind_another_alert_is_told_by_the_next_failed_filter_change() {
        var watch = new FailureWatch();
        // Another failure is pushed; a minute later the night's first failed filter change is held back for the summary.
        var other = watch.OnFailure(Exposure(1), T0);
        var held = watch.OnFailure(SwitchFilter(2, inProfile: true), T0.AddMinutes(1));
        var summary = watch.Tick(T0.AddMinutes(2.5));
        var next = watch.OnFailure(SwitchFilter(3, inProfile: true), T0.AddMinutes(4));
        var later = watch.OnFailure(SwitchFilter(4, inProfile: true), T0.AddMinutes(7));

        Assert.Multiple(() => {
            Assert.That(Notifies(other[0]), Is.True);
            Assert.That(held, Has.Count.EqualTo(1));
            Assert.That(Notifies(held[0]), Is.False);
            Assert.That(held[0].Message, Does.Not.Contain("told again"));
            Assert.That(summary, Has.Count.EqualTo(1));
            Assert.That(summary[0].Data?["count"], Is.EqualTo(1));
            // The wheel fault itself is still pushed that night, marked as a wheel in the profile.
            Assert.That(next, Has.Count.EqualTo(1));
            Assert.That(Notifies(next[0]), Is.True);
            Assert.That(next[0].Data?["wheelInProfile"], Is.EqualTo(true));
            Assert.That(next[0].Message, Does.Contain("You won't be told again tonight."));
            Assert.That(later, Is.Empty);
        });
    }

    [Test]
    public void A_filter_change_no_one_asked_to_hear_about_is_one_timeline_line_a_night() {
        var watch = new FailureWatch();
        var quiet = new FailurePolicy { Ignore = ["Switch Filter"] };
        var first = watch.OnFailure(SwitchFilter(1, inProfile: true) with { Policy = quiet }, T0);
        var second = watch.OnFailure(SwitchFilter(2, inProfile: true) with { Policy = quiet }, T0.AddMinutes(3));

        Assert.Multiple(() => {
            Assert.That(first, Has.Count.EqualTo(1));
            Assert.That(Notifies(first[0]), Is.False);
            Assert.That(second, Is.Empty);
        });
    }

    [Test]
    public void A_retried_filter_change_is_not_left_waiting_once_the_night_has_been_told() {
        var watch = new FailureWatch();
        // First attempt of three; then another filter change tells the night; then this one's second attempt.
        var attempt1 = watch.OnFailure(SwitchFilter(1, inProfile: true) with { Attempts = 3 }, T0);
        var waiting = watch.Retrying.ToList();
        var told = watch.OnFailure(SwitchFilter(2, inProfile: true), T0.AddSeconds(10));
        var attempt2 = watch.OnFailure(SwitchFilter(1, inProfile: true) with { Attempts = 3 }, T0.AddSeconds(20));

        Assert.Multiple(() => {
            Assert.That(attempt1, Has.Count.EqualTo(1));
            Assert.That(waiting, Is.EqualTo(new[] { 1L }));
            Assert.That(Notifies(told[0]), Is.True);
            Assert.That(attempt2, Is.Empty);
            Assert.That(watch.Retrying, Is.Empty);
        });
    }

    [Test]
    public void A_wheel_that_drops_out_mid_night_is_told_apart_from_no_wheel_and_each_is_said_once() {
        var watch = new FailureWatch();
        // The profile has no wheel at first (the one quiet line); then a wheel is chosen and is not connected.
        var none = Night(watch, T0, inProfile: false, frames: 3);
        var down = Night(watch, T0.AddMinutes(10), inProfile: true, frames: 5, firstKey: 200);

        Assert.Multiple(() => {
            Assert.That(none.Select(Notifies), Is.EqualTo(new[] { false }));
            Assert.That(down.Select(Notifies), Is.EqualTo(new[] { true }));
        });
    }

    [Test]
    public void Later_ones_take_no_place_in_the_burst_so_a_real_failure_beside_them_still_notifies_and_no_summary_counts_them() {
        foreach (var inProfile in new[] { false, true }) {
            var watch = new FailureWatch();
            var first = watch.OnFailure(SwitchFilter(1, inProfile: inProfile), T0);
            // Past the first one's own burst window.
            var later = watch.OnFailure(SwitchFilter(2, inProfile: inProfile), T0.AddMinutes(3));
            var real = watch.OnFailure(Exposure(3), T0.AddMinutes(3).AddSeconds(5)).Single();
            var laterStill = watch.OnFailure(SwitchFilter(4, inProfile: inProfile), T0.AddMinutes(3).AddSeconds(30));
            var held = watch.OnFailure(Exposure(5), T0.AddMinutes(4)).Single();
            var summary = watch.Tick(T0.AddMinutes(6));

            Assert.Multiple(() => {
                Assert.That(first, Has.Count.EqualTo(1));
                Assert.That(later, Is.Empty);
                Assert.That(Notifies(real), Is.True);
                Assert.That(laterStill, Is.Empty);
                Assert.That(Notifies(held), Is.False);
                // The summary counts the held-back exposure and not the filter changes.
                Assert.That(summary.Single().Title, Is.EqualTo("1 more instruction failed"));
                Assert.That(summary.Single().Data?["items"], Is.EqualTo(new[] { "Take Exposure" }));
            });
        }
    }

    [Test]
    public void With_a_filter_wheel_connected_every_failed_filter_change_still_warns() {
        var watch = new FailureWatch();
        var failed = watch.OnFailure(SwitchFilter(1, withoutWheel: false, inProfile: true), T0).Single();
        var again = watch.OnFailure(SwitchFilter(2, withoutWheel: false, inProfile: true), T0.AddMinutes(3)).Single();

        Assert.Multiple(() => {
            Assert.That(failed.Severity, Is.EqualTo(Severity.Warning));
            Assert.That(Notifies(failed), Is.True);
            Assert.That(failed.Message, Is.EqualTo("Filter wheel not connected. The sequence carries on."));
            Assert.That(failed.Data?["wheelInProfile"], Is.Null);
            Assert.That(Notifies(again), Is.True);
        });
    }

    [TestCase("AbortOnError", Severity.Critical, false)]
    [TestCase("SkipToSequenceEndInstructions", Severity.Critical, false)]
    [TestCase("SkipInstructionSetOnError", Severity.Warning, false)]
    [TestCase("AbortOnError", Severity.Critical, true)]
    [TestCase("SkipInstructionSetOnError", Severity.Warning, true)]
    public void Without_a_wheel_it_is_reported_every_time_when_NINA_stops_or_leaves_the_block_for_it(string behavior, string severity, bool inProfile) {
        var watch = new FailureWatch();
        var failed = watch.OnFailure(SwitchFilter(1, inProfile: inProfile, behavior: behavior), T0).Single();
        var again = watch.OnFailure(SwitchFilter(2, inProfile: inProfile, behavior: behavior), T0.AddMinutes(3)).Single();

        Assert.Multiple(() => {
            Assert.That(failed.Severity, Is.EqualTo(severity));
            Assert.That(Notifies(failed), Is.True);
            Assert.That(failed.Message, Does.Not.Contain("told again"));
            Assert.That(Notifies(again), Is.True);
        });
    }

    [Test]
    public void A_retried_filter_change_with_a_wheel_in_the_profile_warns_on_its_final_attempt_and_then_no_more_that_night() {
        var watch = new FailureWatch();
        var retried = SwitchFilter(1, inProfile: true) with { Attempts = 2 };
        var attempt = watch.OnFailure(retried, T0).Single();
        var final = watch.OnFailure(retried, T0.AddSeconds(20)).Single();
        var later = watch.OnFailure(SwitchFilter(2, inProfile: true), T0.AddMinutes(3));

        Assert.Multiple(() => {
            Assert.That(Notifies(attempt), Is.False);
            Assert.That(Notifies(final), Is.True);
            Assert.That(final.Message, Does.EndWith("You won't be told again tonight."));
            Assert.That(later, Is.Empty);
        });
    }
}

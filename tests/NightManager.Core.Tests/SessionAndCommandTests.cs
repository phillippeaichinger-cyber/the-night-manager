using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Sessions;

namespace NightManager.Core.Tests;

public class SessionTrackerTests {
    private static readonly DateTimeOffset T0 = new(2026, 10, 12, 20, 0, 0, TimeSpan.Zero);
    private string root = null!;

    [SetUp]
    public void SetUp() => root = Path.Combine(Path.GetTempPath(), "nm-session-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown() {
        if (Directory.Exists(root)) {
            Directory.Delete(root, recursive: true);
        }
    }

    private string StatePath => Path.Combine(root, "session.json");

    internal static SessionFrame Frame(int minute, string verdict = Verdicts.Accept, string filter = "Ha", string target = "M42", string type = "LIGHT", double hfr = 2.0) => new() {
        FrameId = $"f{minute}",
        Timestamp = T0.AddMinutes(minute),
        FileName = $"{target}_{filter}_{minute:000}.fits",
        LocalPath = $@"D:\Astro\{target}\{target}_{filter}_{minute:000}.fits",
        ImageType = type,
        Target = target,
        Filter = filter,
        ExposureSeconds = 300,
        Hfr = hfr,
        Stars = 400,
        GuidingRms = 0.6,
        Score = verdict == Verdicts.Reject ? 20 : 90,
        Verdict = verdict,
        Reasons = verdict == Verdicts.Reject ? ["Only 50 stars"] : []
    };

    [Test]
    public void SequenceStart_StartsSession_OnlyOnce() {
        var tracker = new SessionTracker(StatePath);

        var first = tracker.OnSequenceStarted(T0);
        var second = tracker.OnSequenceStarted(T0.AddMinutes(1));

        Assert.That(first.OfType<SessionItem>().Single().Phase, Is.EqualTo(SessionPhases.Started));
        Assert.That(second, Is.Empty);
        Assert.That(tracker.CurrentSessionId, Is.Not.Null);
    }

    [Test]
    public void CalibrationFramesAlone_DoNotStartASession() {
        var tracker = new SessionTracker(StatePath);

        Assert.That(tracker.OnFrame(Frame(0, Verdicts.NotGraded, type: "DARK")), Is.Empty);
        Assert.That(tracker.CurrentSessionId, Is.Null);
    }

    [Test]
    public void Totals_GroupByTargetAndFilter_AndExcludeRejectsFromUsableTime() {
        var tracker = new SessionTracker(StatePath);
        tracker.OnFrame(Frame(0));
        tracker.OnFrame(Frame(5));
        tracker.OnFrame(Frame(10, Verdicts.Reject));
        tracker.OnFrame(Frame(15, Verdicts.Marginal, filter: "OIII", hfr: 2.4));
        tracker.OnFrame(Frame(20, Verdicts.NotGraded, type: "FLAT"));

        var ended = tracker.End(T0.AddHours(1), "manual")!;
        var totals = ended.Item.Totals;

        Assert.That(totals.Frames, Is.EqualTo(5));
        Assert.That(totals.LightFrames, Is.EqualTo(4));
        Assert.That((totals.Accepted, totals.Marginal, totals.Rejected), Is.EqualTo((2, 1, 1)));
        Assert.That(totals.IntegrationSeconds, Is.EqualTo(1200));
        Assert.That(totals.AcceptedIntegrationSeconds, Is.EqualTo(900));
        Assert.That(totals.BestHfr, Is.EqualTo(2.0));
        // Lights only (the flat isn't counted): the site comparison's transparency hint.
        Assert.That(totals.MedianStars, Is.EqualTo(400));
        var m42 = totals.Targets.Single();
        Assert.That(m42.Filters.Select(f => (f.Filter, f.Frames, f.Accepted)), Is.EqualTo(new[] { ("Ha", 3, 2), ("OIII", 1, 1) }));
        Assert.That(ended.Item.EndReason, Is.EqualTo("manual"));
        Assert.That(tracker.CurrentSessionId, Is.Null);
    }

    [Test]
    public void LiveSummary_CountsLightsOnly_UsableIsKeptTime_AndCalibrationApart() {
        var tracker = new SessionTracker(StatePath);
        tracker.OnFrame(Frame(0));
        tracker.OnFrame(Frame(5, Verdicts.NotGraded));
        tracker.OnFrame(Frame(10, Verdicts.Reject));
        tracker.OnFrame(Frame(15, Verdicts.NotGraded, type: "FLAT"));
        tracker.OnFrame(Frame(16, Verdicts.NotGraded, type: "FLAT"));
        tracker.OnFrame(Frame(17, Verdicts.NotGraded, type: "DARKFLAT"));
        tracker.OnFrame(Frame(18, Verdicts.NotGraded, type: "Bias"));

        var s = tracker.Summary!;
        Assert.Multiple(() => {
            Assert.That(s.Frames, Is.EqualTo(3), "lights taken");
            Assert.That(s.Accepted, Is.EqualTo(2), "kept: good and not yet graded");
            Assert.That(s.Rejected, Is.EqualTo(1));
            Assert.That(s.IntegrationSeconds, Is.EqualTo(600), "two kept 300 s subs");
            Assert.That(s.Calibration, Is.EquivalentTo(new Dictionary<string, int> { ["flat"] = 2, ["darkFlat"] = 1, ["bias"] = 1 }));
        });
        Assert.That(tracker.End(T0.AddHours(1), "manual")!.Item.Totals.Calibration!["flat"], Is.EqualTo(2));
    }

    [Test]
    public void Session_SurvivesRestart() {
        var before = new SessionTracker(StatePath);
        before.OnSequenceStarted(T0);
        before.OnFrame(Frame(5));
        var id = before.CurrentSessionId;

        var after = new SessionTracker(StatePath);
        after.OnFrame(Frame(10));

        Assert.That(after.CurrentSessionId, Is.EqualTo(id));
        Assert.That(after.Summary!.Frames, Is.EqualTo(2));
    }

    [Test]
    public void SequenceFinished_EndsAfterGrace_UnlessRestarted() {
        var tracker = new SessionTracker(StatePath);
        tracker.OnSequenceStarted(T0);
        tracker.OnSequenceFinished(T0.AddMinutes(60));

        Assert.That(tracker.Tick(T0.AddMinutes(70), null).OfType<SessionItem>().Where(s => s.Phase == SessionPhases.Ended), Is.Empty);

        // Restarting the sequence within the grace period keeps the same night.
        tracker.OnSequenceStarted(T0.AddMinutes(75));
        tracker.OnSequenceFinished(T0.AddMinutes(200));
        var ended = tracker.Tick(T0.AddMinutes(221), null).OfType<SessionItem>().Single(s => s.Phase == SessionPhases.Ended);

        Assert.That(ended.EndReason, Is.EqualTo("sequenceFinished"));
    }

    [Test]
    public void Idle_EndsSession_AndRaisesEndedWithFramesForCullList() {
        var tracker = new SessionTracker(StatePath);
        SessionEnded? ended = null;
        tracker.Ended += (_, e) => ended = e;
        tracker.OnFrame(Frame(0));

        tracker.Tick(T0.AddMinutes(46), null);

        Assert.That(ended, Is.Not.Null);
        Assert.That(ended!.Item.EndReason, Is.EqualTo("idle"));
        Assert.That(ended.Frames, Has.Count.EqualTo(1));
    }

    [Test]
    public void Dawn_EndsSessionWhenNoSequenceRuns() {
        var tracker = new SessionTracker(StatePath);
        tracker.OnFrame(Frame(0));
        var night = new NightState { Sunrise = T0.AddMinutes(30) };

        var items = tracker.Tick(T0.AddMinutes(31), night);

        Assert.That(items.OfType<SessionItem>().Single().EndReason, Is.EqualTo("dawn"));
    }

    [Test]
    public void Dawn_EndsSessionWhenALoopingSequenceGoesQuiet() {
        // Target Scheduler's loop starts at dusk, waits out a cloudy night and is still running at dawn.
        var tracker = new SessionTracker(StatePath);
        tracker.OnSequenceStarted(T0);
        var night = new NightState { Sunrise = T0.AddHours(12) };

        Assert.That(tracker.Tick(T0.AddHours(11), night).OfType<SessionItem>().Where(s => s.Phase == SessionPhases.Ended), Is.Empty);
        var ended = tracker.Tick(T0.AddHours(12).AddMinutes(1), night).OfType<SessionItem>().Single(s => s.Phase == SessionPhases.Ended);

        Assert.That(ended.EndReason, Is.EqualTo("dawn"));
        Assert.That(tracker.CurrentSessionId, Is.Null);
    }

    [Test]
    public void Dawn_WaitsForDawnFlats_WhileTheSequenceRuns() {
        var tracker = new SessionTracker(StatePath);
        tracker.OnSequenceStarted(T0);
        var night = new NightState { Sunrise = T0.AddMinutes(30) };
        tracker.OnFrame(Frame(25, Verdicts.NotGraded, type: "FLAT"));

        Assert.That(tracker.Tick(T0.AddMinutes(40), night).OfType<SessionItem>().Where(s => s.Phase == SessionPhases.Ended), Is.Empty);
        Assert.That(tracker.Tick(T0.AddMinutes(71), night).OfType<SessionItem>().Single(s => s.Phase == SessionPhases.Ended).EndReason, Is.EqualTo("dawn"));
    }

    [Test]
    public void Dawn_IsAstronomicalDawn_OnceTheLastSubsAreIn() {
        var tracker = new SessionTracker(StatePath);
        tracker.OnSequenceStarted(T0);
        var night = new NightState { AstronomicalDawn = T0.AddHours(10), Sunrise = T0.AddHours(11).AddMinutes(30) };
        tracker.OnFrame(Frame(10 * 60 - 5));

        // Still imaging just after dawn (a sub two minutes ago): open.
        tracker.OnFrame(Frame(10 * 60 + 3));
        Assert.That(tracker.Tick(T0.AddHours(10).AddMinutes(5), night).OfType<SessionItem>().Where(s => s.Phase == SessionPhases.Ended), Is.Empty);
        // Ten minutes after the last sub (well before sunrise), the night is over.
        var ended = tracker.Tick(T0.AddHours(10).AddMinutes(25), night).OfType<SessionItem>().Single(s => s.Phase == SessionPhases.Ended);
        Assert.That(ended.EndReason, Is.EqualTo("dawn"));
    }

    [Test]
    public void Dawn_WithoutAstronomicalDarkness_UsesNauticalDawn() {
        Assert.That(SessionTracker.Dawn(new NightState { NauticalDawn = T0, Sunrise = T0.AddHours(1) }), Is.EqualTo(T0));
        Assert.That(SessionTracker.Dawn(new NightState { Sunrise = T0 }), Is.EqualTo(T0));
        Assert.That(SessionTracker.Dawn(null), Is.Null);
    }

    [Test]
    public void NextNight_AfterALoopingSequence_IsANewSessionThatKnowsTheSequenceRuns() {
        var tracker = new SessionTracker(StatePath);
        tracker.OnSequenceStarted(T0);
        tracker.Tick(T0.AddHours(12).AddMinutes(1), new NightState { Sunrise = T0.AddHours(12) });

        // The loop takes its first sub the next evening: a new night, starting at that sub.
        var started = tracker.OnFrame(Frame(24 * 60)).OfType<SessionItem>().Single();
        Assert.That(started.StartedAt, Is.EqualTo(T0.AddHours(24)));

        // A cloudy hour mid-night doesn't split it: the sequence is still running.
        var tomorrow = new NightState { Sunrise = T0.AddHours(36) };
        Assert.That(tracker.Tick(T0.AddHours(25).AddMinutes(30), tomorrow).OfType<SessionItem>().Where(s => s.Phase == SessionPhases.Ended), Is.Empty);
    }

    [Test]
    public void LongerThanANight_EndsAtTheNextQuietSpell_EvenWithoutEphemeris() {
        var tracker = new SessionTracker(StatePath);
        tracker.OnSequenceStarted(T0);

        Assert.That(tracker.Tick(T0.AddHours(19), null).OfType<SessionItem>().Where(s => s.Phase == SessionPhases.Ended), Is.Empty);
        Assert.That(tracker.Tick(T0.AddHours(20), null).OfType<SessionItem>().Single(s => s.Phase == SessionPhases.Ended).EndReason, Is.EqualTo("dawn"));
    }

    [Test]
    public void CullReport_ListsRejects_AndEscapesCsv() {
        var frames = new[] {
            Frame(0),
            Frame(5, Verdicts.Reject) with { Target = "=HYPERLINK(\"x\")", Reasons = ["Only 50 stars, likely clouds"] }
        };

        var csv = CullReport.BuildCsv(frames);
        var rejects = CullReport.BuildRejectList(frames);

        Assert.That(rejects.Trim(), Is.EqualTo(@"D:\Astro\M42\M42_Ha_005.fits"));
        Assert.That(csv, Does.Contain("\"'=HYPERLINK(\"\"x\"\")\""), "Formula injection must be neutralised.");
        Assert.That(csv, Does.Contain("\"Only 50 stars, likely clouds\""));
        Assert.That(csv.Split('\n', StringSplitOptions.RemoveEmptyEntries), Has.Length.EqualTo(3));
    }
}

public class CommandProcessorTests {
    private FakeTimeProvider time = null!;
    private FakeExecutor executor = null!;
    private HashSet<string> allowed = null!;

    [SetUp]
    public void SetUp() {
        time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 12, 23, 0, 0, TimeSpan.Zero));
        executor = new FakeExecutor();
        allowed = [CommandTypes.AbortSequence];
    }

    private CommandProcessor Create(string? path = null) => new(executor, () => allowed, path, time);

    private RemoteCommand Command(string type, string id = "c1", int expiresInMinutes = 5) => new() {
        Id = id,
        Type = type,
        IssuedAt = time.GetUtcNow(),
        ExpiresAt = time.GetUtcNow().AddMinutes(expiresInMinutes),
        IssuedBy = "owner@example.com"
    };

    [Test]
    public async Task AllowedCommand_Executes() {
        var result = (await Create().ProcessAsync([Command(CommandTypes.AbortSequence)], CancellationToken.None)).Single();

        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Executed));
        Assert.That(executor.Calls, Is.EqualTo(new[] { "abort" }));
    }

    [Test]
    public async Task DisallowedCommand_IsRejectedWithoutTouchingEquipment() {
        var result = (await Create().ProcessAsync([Command(CommandTypes.ParkMount)], CancellationToken.None)).Single();

        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Rejected));
        Assert.That(result.Message, Does.Contain("disabled"));
        Assert.That(executor.Calls, Is.Empty);
    }

    [Test]
    public async Task Ping_IsAlwaysAllowed() {
        allowed.Clear();

        var result = (await Create().ProcessAsync([Command(CommandTypes.Ping)], CancellationToken.None)).Single();

        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Executed));
    }

    // MARK: Remote actions are opt-in: the gate follows the rig's ticks

    private CommandProcessor ForRig(Func<Settings.RigSettings> rig) => new(executor, () => rig().EffectiveAllowedCommands(), null, time) {
        PhoneControl = (command, _) => Task.FromResult("handled " + command.Type),
    };

    private async Task<CommandResultItem> Send(CommandProcessor processor, string type) =>
        (await processor.ProcessAsync([Command(type, Guid.NewGuid().ToString("N"))], CancellationToken.None)).Single();

    [Test]
    public async Task ANewRig_RefusesAbort_PauseResumeFinishAnswers_AndPlans() {
        var processor = ForRig(() => new Settings.RigSettings());

        foreach (var type in new[] { CommandTypes.AbortSequence }.Concat(CommandTypes.PhoneControl).Concat(CommandTypes.Plans)) {
            var result = await Send(processor, type);
            Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Rejected), type);
            Assert.That(result.Message, Does.Contain("disabled on the observatory PC"), type);
        }
        Assert.That(executor.Calls, Is.Empty);
    }

    [Test]
    public async Task PauseResumeFinishAndAnswers_FollowTheirOneTick() {
        var rig = new Settings.RigSettings();
        var processor = ForRig(() => rig);

        Assert.That((await Send(processor, CommandTypes.Pause)).Outcome, Is.EqualTo(CommandOutcomes.Rejected));

        rig = rig with { AllowPhoneControl = true };
        foreach (var type in CommandTypes.PhoneControl) {
            var result = await Send(processor, type);
            Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Executed), type);
            Assert.That(result.Message, Is.EqualTo("handled " + type));
        }
        // That tick allows nothing else.
        Assert.That((await Send(processor, CommandTypes.AbortSequence)).Outcome, Is.EqualTo(CommandOutcomes.Rejected));
        Assert.That((await Send(processor, CommandTypes.LoadSequence)).Outcome, Is.EqualTo(CommandOutcomes.Rejected));
    }

    [Test]
    public async Task PlanCommands_FollowAllowPlansFromApp() {
        var rig = new Settings.RigSettings();
        var processor = ForRig(() => rig);

        foreach (var type in CommandTypes.Plans) {
            Assert.That((await Send(processor, type)).Outcome, Is.EqualTo(CommandOutcomes.Rejected), type);
        }

        rig = rig with { AllowPlansFromApp = true };
        foreach (var type in CommandTypes.Plans) {
            Assert.That((await Send(processor, type)).Outcome, Is.EqualTo(CommandOutcomes.Executed), type);
        }
        Assert.That((await Send(processor, CommandTypes.Pause)).Outcome, Is.EqualTo(CommandOutcomes.Rejected));
    }

    [Test]
    public async Task ReadsAndThePluginsOwnSettings_NeedNoTick() {
        var processor = ForRig(() => new Settings.RigSettings());
        var noTick = new[] {
            CommandTypes.Ping, CommandTypes.CheckReadiness, CommandTypes.AdviseExposure, CommandTypes.AdviseFocus, CommandTypes.BestSubFull, CommandTypes.ZoomTiles,
            CommandTypes.ImportHistory, CommandTypes.SetFilterBandwidths, CommandTypes.SetReadoutModes, CommandTypes.SetGradingLimits, CommandTypes.OpticsChanged,
            CommandTypes.RestartNina,
        };

        foreach (var type in noTick) {
            Assert.That((await Send(processor, type)).Outcome, Is.EqualTo(CommandOutcomes.Executed), type);
        }
        // Exactly these and the Syncthing commands (which Syncthing's own switch decides): nothing that acts on NINA.
        Assert.That(CommandProcessor.AlwaysAllowed, Is.EquivalentTo(noTick.Concat(CommandTypes.Sync)));
        Assert.That(CommandProcessor.AlwaysAllowed.Intersect(CommandTypes.PhoneControl.Concat(CommandTypes.Plans)), Is.Empty);
        Assert.That(CommandProcessor.DefaultAllowed, Is.EquivalentTo(new[] { CommandTypes.Ping }));
    }

    [Test]
    public void TheListSentToTheServer_HoldsWhatMayReallyBeAsked() {
        // The service sends AlwaysAllowed plus the rig's effective list.
        static HashSet<string> Sent(Settings.RigSettings rig) => CommandProcessor.AlwaysAllowed.Concat(rig.EffectiveAllowedCommands()).ToHashSet();

        var fresh = Sent(new Settings.RigSettings());
        Assert.That(fresh.Intersect(CommandTypes.PhoneControl.Concat(CommandTypes.Plans).Append(CommandTypes.AbortSequence)), Is.Empty);

        var ticked = Sent(new Settings.RigSettings { AllowPhoneControl = true, AllowedCommands = [CommandTypes.Ping, CommandTypes.AbortSequence] });
        Assert.That(ticked, Is.SupersetOf(CommandTypes.PhoneControl).And.Contain(CommandTypes.AbortSequence));
        Assert.That(ticked.Intersect(CommandTypes.Plans), Is.Empty);
        Assert.That(Sent(new Settings.RigSettings { AllowPlansFromApp = true }), Is.SupersetOf(CommandTypes.Plans));
        // Only known command types ever go out.
        Assert.That(ticked.Except(CommandTypes.All), Is.Empty);
    }

    [Test]
    public void ParkingTheDome_FollowsTheRoofRule() {
        // Parking a dome closes the shutter on some drivers, so the hands-on dome.park asks the same question.
        Assert.That(RoofGuard.DomeParkRefusal(RoofGuard.ConfirmedParked(true, true)), Is.Null);
        foreach (var (connected, atPark) in new (bool?, bool?)[] { (true, false), (true, null), (false, true), (null, true), (null, null) }) {
            Assert.That(RoofGuard.DomeParkRefusal(RoofGuard.ConfirmedParked(connected, atPark)), Is.EqualTo(RoofGuard.DomeParkRefusedMessage), $"{connected} {atPark}");
        }
        Assert.That(RoofGuard.DomeParkRefusedMessage, Does.Contain("Park the mount first"));
    }

    [Test]
    public async Task ExpiredCommand_IsNeverExecuted() {
        var command = Command(CommandTypes.AbortSequence);
        time.Advance(TimeSpan.FromMinutes(6));

        var result = (await Create().ProcessAsync([command], CancellationToken.None)).Single();

        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Expired));
        Assert.That(executor.Calls, Is.Empty);
    }

    [Test]
    public async Task DuplicateDelivery_ExecutesOnce_EvenAcrossRestarts() {
        var path = Path.Combine(Path.GetTempPath(), "nm-cmd-" + Guid.NewGuid().ToString("N") + ".txt");

        try {
            await Create(path).ProcessAsync([Command(CommandTypes.AbortSequence)], CancellationToken.None);
            var again = await Create(path).ProcessAsync([Command(CommandTypes.AbortSequence)], CancellationToken.None);

            Assert.That(again, Is.Empty);
            Assert.That(executor.Calls, Has.Count.EqualTo(1));
        } finally {
            File.Delete(path);
        }
    }

    [Test]
    public async Task CommandRunningWhenNinaStops_IsAnsweredAsInterrupted_AndNeverRunAgain() {
        var path = Path.Combine(Path.GetTempPath(), "nm-cmd-" + Guid.NewGuid().ToString("N") + ".txt");
        using var closing = new CancellationTokenSource();
        allowed.Add(CommandTypes.ParkMount);
        var park = Command(CommandTypes.ParkMount, "park-1");

        try {
            // The park is under way when NINA closes.
            executor.OnPark = () => closing.Cancel();
            Assert.ThrowsAsync<OperationCanceledException>(() => Create(path).ProcessAsync([park], closing.Token));
            Assert.That(File.Exists(path + ".running"), Is.True);

            executor.OnPark = null;
            var restarted = Create(path);
            var answers = restarted.TakeInterrupted();

            Assert.That(answers, Has.Count.EqualTo(1));
            Assert.That(answers[0].CommandId, Is.EqualTo(park.Id));
            Assert.That(answers[0].CommandType, Is.EqualTo(CommandTypes.ParkMount));
            Assert.That(answers[0].Outcome, Is.EqualTo(CommandOutcomes.Failed)); // the value every server accepts
            Assert.That(answers[0].Interrupted, Is.True);
            Assert.That(answers[0].Message, Does.Contain("unknown").And.Contain("Check the PC"));
            Assert.That(restarted.TakeInterrupted(), Is.Empty); // given out once
            Assert.That(File.Exists(path + ".running"), Is.False);

            // The same command delivered again after the restart is never run a second time.
            var again = await restarted.ProcessAsync([park], CancellationToken.None);
            Assert.That(again, Is.Empty);
            Assert.That(executor.Calls.Count(c => c == "park"), Is.EqualTo(1));
            Assert.That(Create(path).TakeInterrupted(), Is.Empty); // and the next start has nothing to report
        } finally {
            File.Delete(path);
            File.Delete(path + ".running");
        }
    }

    [Test]
    public async Task ABatchThatCrashesHalfWay_KeepsTheFinishedAnswer_AndReportsTheRestAsInterrupted() {
        var path = Path.Combine(Path.GetTempPath(), "nm-cmd-" + Guid.NewGuid().ToString("N") + ".txt");
        using var closing = new CancellationTokenSource();
        allowed.Add(CommandTypes.ParkMount);
        allowed.Add(CommandTypes.CloseDome);
        var park = Command(CommandTypes.ParkMount, "park-1");
        var close = Command(CommandTypes.CloseDome, "close-1");
        close = close with { IssuedAt = park.IssuedAt.AddSeconds(1) };
        // Stands in for the service's on-disk outbox: what was queued survives the crash.
        var outbox = new List<CommandResultItem>();

        try {
            // One check-in brings both; the park finishes, then NINA closes while the roof is closing.
            executor.OnClose = () => closing.Cancel();
            Assert.ThrowsAsync<OperationCanceledException>(() => Create(path).ProcessAsync([park, close], closing.Token, outbox.Add));

            Assert.That(outbox.Select(r => (r.CommandId, r.Outcome, r.Interrupted)), Is.EqualTo(new[] { (park.Id, CommandOutcomes.Executed, (bool?)null) }));
            Assert.That(File.ReadAllLines(path + ".running"), Is.EqualTo(new[] { $"{close.Id}\t{CommandTypes.CloseDome}" }));

            executor.OnClose = null;
            var restarted = Create(path);
            var interrupted = restarted.TakeInterrupted();
            Assert.That(interrupted.Select(r => (r.CommandId, r.Interrupted)), Is.EqualTo(new[] { (close.Id, (bool?)true) }));

            // Both delivered again after the restart: neither runs a second time.
            Assert.That(await restarted.ProcessAsync([park, close], CancellationToken.None), Is.Empty);
            Assert.That(executor.Calls.Count(c => c == "park"), Is.EqualTo(1));
            Assert.That(executor.Calls.Count(c => c == "closeDome"), Is.EqualTo(1));
        } finally {
            File.Delete(path);
            File.Delete(path + ".running");
        }
    }

    [Test]
    public async Task InterruptedAnswers_GoToTheOutboxFirst_WhenTakenByABatch() {
        var path = Path.Combine(Path.GetTempPath(), "nm-cmd-" + Guid.NewGuid().ToString("N") + ".txt");
        var outbox = new List<CommandResultItem>();

        try {
            File.WriteAllLines(path + ".running", [$"close-1\t{CommandTypes.CloseDome}"]);
            await Create(path).ProcessAsync([Command(CommandTypes.AbortSequence, "abort-1")], CancellationToken.None, outbox.Add);

            Assert.That(outbox.Select(r => (r.CommandId, r.Interrupted)), Is.EqualTo(new[] { ("close-1", (bool?)true), ("abort-1", (bool?)null) }));
        } finally {
            File.Delete(path);
            File.Delete(path + ".running");
        }
    }

    [Test]
    public async Task ACrashBetweenTheTwoWrites_StillAnswersTheCommandAsInterrupted() {
        // The running list is written first: a crash right after it leaves the command running but not in the processed
        // list. The next start answers it as interrupted and never runs it.
        var path = Path.Combine(Path.GetTempPath(), "nm-cmd-" + Guid.NewGuid().ToString("N") + ".txt");
        allowed.Add(CommandTypes.ParkMount);
        var park = Command(CommandTypes.ParkMount, "park-1");

        try {
            File.WriteAllLines(path + ".running", [$"{park.Id}\t{CommandTypes.ParkMount}"]);
            Assert.That(File.Exists(path), Is.False);

            var restarted = Create(path);
            Assert.That(restarted.TakeInterrupted().Select(r => (r.CommandId, r.Interrupted)), Is.EqualTo(new[] { (park.Id, (bool?)true) }));
            Assert.That(await restarted.ProcessAsync([park], CancellationToken.None), Is.Empty);
            Assert.That(executor.Calls, Is.Empty);
        } finally {
            File.Delete(path);
            File.Delete(path + ".running");
        }
    }

    [Test]
    public async Task InterruptedAnswer_ComesFirstInTheNextBatch_WhenNotTakenAtStart() {
        var path = Path.Combine(Path.GetTempPath(), "nm-cmd-" + Guid.NewGuid().ToString("N") + ".txt");
        allowed.Add(CommandTypes.CloseDome);
        var close = Command(CommandTypes.CloseDome, "close-1");

        try {
            File.WriteAllLines(path, [close.Id]);
            File.WriteAllLines(path + ".running", [$"{close.Id}\t{CommandTypes.CloseDome}"]);

            var results = await Create(path).ProcessAsync([Command(CommandTypes.AbortSequence, "abort-1")], CancellationToken.None);

            Assert.That(results.Select(r => (r.CommandType, r.Outcome, r.Interrupted)), Is.EqualTo(new[] {
                (CommandTypes.CloseDome, CommandOutcomes.Failed, (bool?)true),
                (CommandTypes.AbortSequence, CommandOutcomes.Executed, (bool?)null)
            }));
            Assert.That(executor.Calls, Is.EqualTo(new[] { "abort" })); // the dome isn't closed again blindly
        } finally {
            File.Delete(path);
            File.Delete(path + ".running");
        }
    }

    [Test]
    public async Task FinishedCommands_LeaveNothingRunning() {
        var path = Path.Combine(Path.GetTempPath(), "nm-cmd-" + Guid.NewGuid().ToString("N") + ".txt");

        try {
            allowed.Add(CommandTypes.ParkMount);
            executor.Failing.Add("park");
            var results = await Create(path).ProcessAsync([Command(CommandTypes.AbortSequence, "abort-1"), Command(CommandTypes.ParkMount, "park-1")], CancellationToken.None);

            Assert.That(results.Select(r => r.Outcome), Is.EqualTo(new[] { CommandOutcomes.Executed, CommandOutcomes.Failed }));
            Assert.That(results.All(r => r.Interrupted is null), Is.True);
            Assert.That(File.Exists(path + ".running"), Is.False);
            Assert.That(Create(path).TakeInterrupted(), Is.Empty);
        } finally {
            File.Delete(path);
            File.Delete(path + ".running");
        }
    }

    [Test]
    public async Task SafeShutdown_ContinuesPastFailures_AndSkipsMissingEquipment() {
        allowed.Add(CommandTypes.SafeShutdown);
        executor.Unavailable.Add(CommandTypes.CloseDome);
        executor.Failing.Add("park");

        var result = (await Create().ProcessAsync([Command(CommandTypes.SafeShutdown)], CancellationToken.None)).Single();

        Assert.That(executor.Calls, Is.EqualTo(new[] { "abort", "stopGuiding", "park", "warm" }));
        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Failed));
        Assert.That(result.Message, Does.Contain("Done: abort sequence, stop guiding, warm camera").And.Contain("Failed: park mount"));
    }

    [Test]
    public async Task SafeShutdown_ParksThenClosesTheRoof_WhenTheMountConfirmsPark() {
        allowed.Add(CommandTypes.SafeShutdown);

        var result = (await Create().ProcessAsync([Command(CommandTypes.SafeShutdown)], CancellationToken.None)).Single();

        Assert.That(executor.Calls, Is.EqualTo(new[] { "abort", "stopGuiding", "park", "closeDome", "warm" }));
        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Executed));
    }

    [Test]
    public async Task SafeShutdown_NeverClosesTheRoof_WhenTheParkFails_ButStillWarmsTheCamera() {
        allowed.Add(CommandTypes.SafeShutdown);
        executor.Failing.Add("park");

        var result = (await Create().ProcessAsync([Command(CommandTypes.SafeShutdown)], CancellationToken.None)).Single();

        Assert.That(executor.Calls, Is.EqualTo(new[] { "abort", "stopGuiding", "park", "warm" }));
        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Failed));
        Assert.That(result.Message, Does.Contain("Done: abort sequence, stop guiding, warm camera")
            .And.Contain("park mount (Mount did not respond)").And.Contain(RoofGuard.ShutdownStepNotAttempted));
    }

    [Test]
    public async Task SafeShutdown_NeverClosesTheRoof_WhenTheParkAnswersButTheMountIsNotAtPark() {
        allowed.Add(CommandTypes.SafeShutdown);
        executor.ParkConfirms = false;

        var result = (await Create().ProcessAsync([Command(CommandTypes.SafeShutdown)], CancellationToken.None)).Single();

        Assert.That(executor.Calls, Is.EqualTo(new[] { "abort", "stopGuiding", "park", "warm" }));
        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Failed));
        Assert.That(result.Message, Does.Contain("Failed: close dome (not attempted: mount not confirmed parked)"));
    }

    [Test]
    public async Task SafeShutdown_NeverClosesTheRoof_WhenNoMountIsConnected() {
        allowed.Add(CommandTypes.SafeShutdown);
        executor.MountConnected = false;
        executor.MountAtPark = true; // a stale reading must not count
        executor.Unavailable.Add(CommandTypes.ParkMount);

        var result = (await Create().ProcessAsync([Command(CommandTypes.SafeShutdown)], CancellationToken.None)).Single();

        Assert.That(executor.Calls, Is.EqualTo(new[] { "abort", "stopGuiding", "warm" }));
        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Failed));
        Assert.That(result.Message, Does.Contain(RoofGuard.ShutdownStepNotAttempted));
    }

    [Test]
    public async Task SafeShutdown_WithNoDome_DoesNotComplainAboutTheRoof() {
        allowed.Add(CommandTypes.SafeShutdown);
        executor.Unavailable.Add(CommandTypes.CloseDome);
        executor.ParkConfirms = false;

        var result = (await Create().ProcessAsync([Command(CommandTypes.SafeShutdown)], CancellationToken.None)).Single();

        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Executed));
        Assert.That(result.Message, Does.Not.Contain("close dome"));
    }

    [Test]
    public async Task CloseDome_IsRefused_UnlessTheMountIsConnectedAndConfirmedParked() {
        allowed.Add(CommandTypes.CloseDome);

        var unparked = (await Create().ProcessAsync([Command(CommandTypes.CloseDome, "c1")], CancellationToken.None)).Single();
        executor.MountAtPark = true;
        executor.MountConnected = false;
        var disconnected = (await Create().ProcessAsync([Command(CommandTypes.CloseDome, "c2")], CancellationToken.None)).Single();

        Assert.That(executor.Calls, Is.Empty);
        Assert.That(unparked.Outcome, Is.EqualTo(CommandOutcomes.Failed));
        Assert.That(unparked.Message, Is.EqualTo(RoofGuard.RefusedMessage));
        Assert.That(disconnected.Outcome, Is.EqualTo(CommandOutcomes.Failed));
        Assert.That(disconnected.Message, Is.EqualTo(RoofGuard.RefusedMessage));

        executor.MountConnected = true;
        var parked = (await Create().ProcessAsync([Command(CommandTypes.CloseDome, "c3")], CancellationToken.None)).Single();

        Assert.That(executor.Calls, Is.EqualTo(new[] { "closeDome" }));
        Assert.That(parked.Outcome, Is.EqualTo(CommandOutcomes.Executed));
    }

    [Test]
    public void RoofGuard_AllowsOnlyAConnectedMountThatSaysItIsParked() {
        Assert.That(RoofGuard.ConfirmedParked(true, true), Is.True);
        foreach (var (connected, atPark) in new (bool?, bool?)[] { (true, false), (true, null), (false, true), (null, true), (null, null), (false, false) }) {
            Assert.That(RoofGuard.ConfirmedParked(connected, atPark), Is.False, $"{connected} {atPark}");
        }

        // The hands-on dome.close asks the same question and gets the same answer.
        Assert.That(RoofGuard.Refusal(true), Is.Null);
        Assert.That(RoofGuard.Refusal(false), Is.EqualTo("The mount isn't confirmed parked, so the roof was not closed. Park it first."));
        Assert.That(() => RoofGuard.EnsureMayClose(false), Throws.InvalidOperationException.With.Message.EqualTo(RoofGuard.RefusedMessage));
        Assert.That(() => RoofGuard.EnsureMayClose(true), Throws.Nothing);
    }

    [Test]
    public async Task WaitForPark_ReturnsAsSoonAsTheMountShowsParked_AndGivesUpAfterTheLimit() {
        var pauses = new List<TimeSpan>();
        Task Pause(TimeSpan t, CancellationToken _) { pauses.Add(t); return Task.CompletedTask; }

        // Parked on the third reading: two pauses, no more.
        var readings = 0;
        Assert.That(await RoofGuard.WaitForParkAsync(() => ++readings >= 3, CancellationToken.None, delay: Pause), Is.True);
        Assert.That(pauses, Has.Count.EqualTo(2));

        // Already parked: no pause at all.
        pauses.Clear();
        Assert.That(await RoofGuard.WaitForParkAsync(() => true, CancellationToken.None, delay: Pause), Is.True);
        Assert.That(pauses, Is.Empty);

        // Never parked: about ten seconds of pauses, then no.
        pauses.Clear();
        readings = 0;
        Assert.That(await RoofGuard.WaitForParkAsync(() => { readings++; return false; }, CancellationToken.None, delay: Pause), Is.False);
        Assert.That(TimeSpan.FromTicks(pauses.Sum(p => p.Ticks)), Is.EqualTo(RoofGuard.ParkConfirmTimeout));
        Assert.That(readings, Is.EqualTo(pauses.Count + 1)); // one last look when the time is up

        // Cancelling (NINA closing) stops the wait.
        using var closing = new CancellationTokenSource();
        closing.Cancel();
        Assert.That(async () => await RoofGuard.WaitForParkAsync(() => false, closing.Token), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task UnavailableEquipment_FailsWithClearMessage() {
        allowed.Add(CommandTypes.CloseDome);
        executor.Unavailable.Add(CommandTypes.CloseDome);

        var result = (await Create().ProcessAsync([Command(CommandTypes.CloseDome)], CancellationToken.None)).Single();

        Assert.That(result.Outcome, Is.EqualTo(CommandOutcomes.Failed));
        Assert.That(result.Message, Is.EqualTo("No dome is connected."));
    }

    private sealed class FakeExecutor : ICommandExecutor {
        public List<string> Calls { get; } = [];

        public HashSet<string> Unavailable { get; } = [];

        public HashSet<string> Failing { get; } = [];

        public Task AbortSequenceAsync(CancellationToken token) => Run("abort");

        public Task StopGuidingAsync(CancellationToken token) => Run("stopGuiding");

        /// <summary>Runs during the park (e.g. NINA closing half-way through it).</summary>
        public Action? OnPark { get; set; }

        public Task ParkMountAsync(CancellationToken token) {
            if (OnPark is null) {
                var park = Run("park");
                if (park.IsCompletedSuccessfully && ParkConfirms) {
                    MountAtPark = true;
                }
                return park;
            }

            Calls.Add("park");
            MountAtPark = ParkConfirms;
            OnPark();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        /// <summary>Runs during the roof close (e.g. NINA closing half-way through it).</summary>
        public Action? OnClose { get; set; }

        public Task CloseDomeAsync(CancellationToken token) {
            if (OnClose is null) {
                return Run("closeDome");
            }

            Calls.Add("closeDome");
            OnClose();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task WarmCameraAsync(CancellationToken token) => Run("warm");

        public bool IsAvailable(string commandType) => !Unavailable.Contains(commandType);

        /// <summary>The mount as it reads: connected, and at park. A park that works leaves it parked unless <see cref="ParkConfirms"/> is off.</summary>
        public bool MountConnected { get; set; } = true;

        public bool MountAtPark { get; set; }

        /// <summary>Off: the park command answers, but the mount never shows as parked.</summary>
        public bool ParkConfirms { get; set; } = true;

        public bool MountConfirmedParked() => RoofGuard.ConfirmedParked(MountConnected, MountAtPark);

        private Task Run(string name) {
            Calls.Add(name);
            return Failing.Contains(name) ? Task.FromException(new InvalidOperationException("Mount did not respond")) : Task.CompletedTask;
        }
    }
}

public class SetupRoleTests {
    private string root = null!;

    [SetUp]
    public void SetUp() => root = Path.Combine(Path.GetTempPath(), "nm-rigs-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown() {
        if (Directory.Exists(root)) {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void MainRig_IsItsOwnSetup_NamedAfterProfileUnlessRenamed() {
        var registry = new NightManager.Core.Settings.RigRegistry(root);

        var plain = NightManager.Core.Settings.SetupIdentity.Resolve("A", "Pier 1", new NightManager.Core.Settings.RigSettings(), registry);
        var named = NightManager.Core.Settings.SetupIdentity.Resolve("A", "Pier 1", new NightManager.Core.Settings.RigSettings { SetupName = "Twin RedCat" }, registry);

        Assert.That((plain.SetupId, plain.SetupName, plain.ControlsMount), Is.EqualTo(("A", "Pier 1", true)));
        Assert.That(named.SetupName, Is.EqualTo("Twin RedCat"));
    }

    [Test]
    public void LinkedRig_JoinsMainRigsSetup_AndRegistryOffersOnlyOtherMains() {
        var registry = new NightManager.Core.Settings.RigRegistry(root);
        registry.Publish(new NightManager.Core.Settings.RigRecord { RigId = "A", RigName = "RedCat A", SetupName = "Twin RedCat" });
        registry.Publish(new NightManager.Core.Settings.RigRecord { RigId = "B", RigName = "RedCat B", Role = NightManager.Core.Settings.RigRole.Linked, MainRigId = "A" });
        registry.Publish(new NightManager.Core.Settings.RigRecord { RigId = "C", RigName = "Rokinon" });

        var linked = NightManager.Core.Settings.SetupIdentity.Resolve("B", "RedCat B",
            new NightManager.Core.Settings.RigSettings { Role = NightManager.Core.Settings.RigRole.Linked, MainRigId = "A" }, registry);

        Assert.That((linked.SetupId, linked.SetupName, linked.ControlsMount, linked.Problem), Is.EqualTo(("A", "Twin RedCat", false, (string?)null)));
        Assert.That(registry.MainRigs("B").Select(r => r.RigId), Is.EquivalentTo(new[] { "A", "C" }));
        Assert.That(registry.MainRigs("A").Select(r => r.RigId), Is.EqualTo(new[] { "C" }));
    }

    [Test]
    public void LinkedRig_WithoutMain_IsShownAloneWithAProblem() {
        var identity = NightManager.Core.Settings.SetupIdentity.Resolve("B", "RedCat B",
            new NightManager.Core.Settings.RigSettings { Role = NightManager.Core.Settings.RigRole.Linked }, new NightManager.Core.Settings.RigRegistry(root));

        Assert.That(identity.SetupId, Is.EqualTo("B"));
        Assert.That(identity.Problem, Does.Contain("no main rig"));
    }

    [Test]
    public async Task LinkedRig_RefusesMountActions_AndSafeShutdownSkipsThem() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 12, 23, 0, 0, TimeSpan.Zero));
        var executor = new RecordingExecutor();
        var allowed = new HashSet<string> { CommandTypes.ParkMount, CommandTypes.SafeShutdown };
        var processor = new CommandProcessor(executor, () => allowed, null, time, controlsMount: () => false);
        RemoteCommand Cmd(string id, string type) => new() { Id = id, Type = type, IssuedAt = time.GetUtcNow(), ExpiresAt = time.GetUtcNow().AddMinutes(5) };

        var park = (await processor.ProcessAsync([Cmd("1", CommandTypes.ParkMount)], CancellationToken.None)).Single();
        var shutdown = (await processor.ProcessAsync([Cmd("2", CommandTypes.SafeShutdown)], CancellationToken.None)).Single();

        Assert.That(park.Outcome, Is.EqualTo(CommandOutcomes.Rejected));
        Assert.That(park.Message, Does.Contain("main rig"));
        Assert.That(shutdown.Outcome, Is.EqualTo(CommandOutcomes.Executed));
        Assert.That(executor.Calls, Is.EqualTo(new[] { "abort", "stopGuiding", "warm" }));
    }

    private sealed class RecordingExecutor : ICommandExecutor {
        public List<string> Calls { get; } = [];

        public Task AbortSequenceAsync(CancellationToken token) => Add("abort");

        public Task StopGuidingAsync(CancellationToken token) => Add("stopGuiding");

        public Task ParkMountAsync(CancellationToken token) => Add("park");

        public Task CloseDomeAsync(CancellationToken token) => Add("closeDome");

        public Task WarmCameraAsync(CancellationToken token) => Add("warm");

        public bool IsAvailable(string commandType) => true;

        public bool MountConfirmedParked() => true;

        private Task Add(string name) {
            Calls.Add(name);
            return Task.CompletedTask;
        }
    }
}

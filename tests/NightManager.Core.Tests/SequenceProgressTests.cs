using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Sequencing;
using NightManager.Core.Startup;

namespace NightManager.Core.Tests;

public class SequenceProgressTests {
    private const string Path1 = @"C:\Users\me\Documents\N.I.N.A\Galaxy night.json";
    private const string Hash = "abc123";
    private static readonly DateTimeOffset Now = new(2026, 11, 7, 23, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Dawn = new(2026, 11, 8, 5, 30, 0, TimeSpan.Zero);

    private const string Sequential = "NINA.Sequencer.Container.SequentialContainer";
    private const string Dso = "NINA.Sequencer.Container.DeepSkyObjectContainer";
    private const string Smart = "NINA.Sequencer.SequenceItem.Imaging.SmartExposure";
    private const string Loop = "NINA.Sequencer.Conditions.LoopCondition";
    private const string Exposure = "NINA.Sequencer.SequenceItem.Imaging.TakeExposure";

    private static ProgressNode Item(string name, string status = ProgressStatus.Created, string type = "NINA.Sequencer.SequenceItem.Telescope.SlewScopeToRaDec", int? count = null, bool builtin = true) => new() {
        Type = type, Name = name, Status = status, Builtin = builtin, CanSetStatus = true, Count = count, CanSetCount = count is not null,
    };

    private static ProgressNode Block(string name, string type, string status, IReadOnlyList<ProgressNode> children, int? loopDone = null, int? loopOf = null, string? target = null, bool builtin = true, string loopType = Loop) => new() {
        Type = type, Name = name, Status = status, IsContainer = true, Builtin = builtin, CanSetStatus = true, Target = target, Children = children,
        Loops = loopDone is null ? [] : [new ProgressLoop { Index = 0, Type = loopType, Completed = loopDone.Value, Iterations = loopOf, Builtin = loopType == Loop }],
    };

    /// <summary>Start: cool. Targets: M 31 (L done, R at 3 of 10), M 33 not started. End: park.</summary>
    private static ProgressNode Sequence(int rDone = 3, string m31 = ProgressStatus.Running, string lStatus = ProgressStatus.Finished, int rLoopOf = 10) => Block("Galaxy night", "NINA.Sequencer.Container.SequenceRootContainer", ProgressStatus.Running, [
        Block("Start", "NINA.Sequencer.Container.StartAreaContainer", ProgressStatus.Finished, [Item("Cool camera", ProgressStatus.Finished, "NINA.Sequencer.SequenceItem.Camera.CoolCamera")]),
        Block("Targets", SequenceProgressPlanner.TargetAreaType, ProgressStatus.Running, [
            Block("M 31", Dso, m31, [
                Item("Slew and centre", ProgressStatus.Finished),
                Block("Smart Exposure L", Smart, lStatus, [Item("Take exposure", ProgressStatus.Finished, Exposure, count: 10)], loopDone: 10, loopOf: 10),
                Block("Smart Exposure R", Smart, ProgressStatus.Running, [Item("Switch filter", ProgressStatus.Finished, "NINA.Sequencer.SequenceItem.FilterWheel.SwitchFilter"), Item("Take exposure", ProgressStatus.Running, Exposure, count: rDone)], loopDone: rDone, loopOf: rLoopOf),
            ], target: "M 31"),
            Block("M 33", Dso, ProgressStatus.Created, [Item("Slew and centre")], target: "M 33"),
        ]),
        Block("End", "NINA.Sequencer.Container.EndAreaContainer", ProgressStatus.Created, [Item("Park", type: "NINA.Sequencer.SequenceItem.Telescope.ParkScope")]),
    ]);

    private static SavedSequenceProgress Saved(ProgressNode? tree = null, DateTimeOffset? at = null, bool carryOver = false) =>
        SequenceProgressPlanner.Capture(tree ?? Sequence(), Path1, Hash, at ?? Now, nightEndsAt: Dawn, carryOver: carryOver)!;

    private static ProgressNode Fresh() => Strip(Sequence());

    /// <summary>The same sequence as NINA loads it after a restart: nothing done, every loop at 0.</summary>
    private static ProgressNode Strip(ProgressNode node) => node with {
        Status = ProgressStatus.Created, Count = node.Count is null ? null : 0,
        Loops = node.Loops.Select(l => l with { Completed = 0 }).ToList(), Children = node.Children.Select(Strip).ToList(),
    };

    [Test]
    public void CaptureKeepsFinishedStepsLoopsAndCounts() {
        var saved = Saved();
        Assert.That(saved.Done.Select(d => d.Name), Does.Contain("Smart Exposure L").And.Contain("Slew and centre").And.Contain("Start"));
        Assert.That(saved.Loops.Select(l => (l.Name, l.Completed, l.Target)), Is.EquivalentTo(new[] { ("Smart Exposure L", 10, "M 31"), ("Smart Exposure R", 3, "M 31") }));
        Assert.That(saved.Counts.Select(c => c.Count), Is.EquivalentTo(new[] { 10, 3 }));
        Assert.That(saved.Finished, Is.False);
        Assert.That(SequenceProgressPlanner.Capture(Sequence(), null, Hash, Now), Is.Null, "an unsaved sequence has no file to key it by");
    }

    [Test]
    public void SameProgressIgnoresOnlyTheTime() {
        Assert.That(SequenceProgressPlanner.SameProgress(Saved(), Saved(at: Now.AddMinutes(1))), Is.True);
        Assert.That(SequenceProgressPlanner.SameProgress(Saved(), Saved(Sequence(rDone: 4))), Is.False);
    }

    [Test]
    public void RestoreContinuesTheLoopAndKeepsFinishedBlocksButRunsSetupAgain() {
        var plan = SequenceProgressPlanner.Restore(Saved(), Fresh(), Path1, Hash);
        Assert.That(plan.Refusal, Is.Null);
        // Smart Exposure L stays finished; R goes on at 3; M 31's slew, R's filter switch and the start area run again.
        Assert.That(plan.Finish.Select(f => f.Key), Is.EqualTo(new[] { "1:Targets/0:M 31/1:Smart Exposure L" }));
        Assert.That(plan.Loops.Select(l => (l.Key, l.Completed)), Is.EqualTo(new[] { ("1:Targets/0:M 31/2:Smart Exposure R", 3) }));
        Assert.That(plan.Counts.Select(c => c.Count), Is.EquivalentTo(new[] { 10, 3 }));
        Assert.That(plan.NotRestored, Is.Empty);
        Assert.That(plan.Summary, Is.EqualTo("Resumed from loop 4 of 10 on M 31"));
    }

    [Test]
    public void AFinishedTargetIsKeptAsOneBlock() {
        var saved = Saved(Sequence(rDone: 10, m31: ProgressStatus.Finished));
        var plan = SequenceProgressPlanner.Restore(saved, Fresh(), Path1, Hash);
        Assert.That(plan.Finish.Select(f => f.Key), Is.EqualTo(new[] { "1:Targets/0:M 31" }), "what's inside a finished block needn't be touched");
        Assert.That(plan.Loops, Is.Empty);
        Assert.That(plan.Summary, Is.EqualTo("Resumed: 1 finished target skipped"));
    }

    [Test]
    public void AChangedFileOrAnotherSequenceGetsNothing() {
        Assert.That(SequenceProgressPlanner.Restore(Saved(), Fresh(), Path1, "different").Refusal, Does.Contain("changed"));
        Assert.That(SequenceProgressPlanner.Restore(Saved(), Fresh(), @"C:\Other.json", Hash).Refusal, Does.Contain("another sequence"));
        Assert.That(SequenceProgressPlanner.Restore(Saved(), Fresh(), Path1.Replace('\\', '/').ToUpperInvariant(), Hash).Refusal, Is.Null, "same file, spelt differently");
    }

    [Test]
    public void PluginBlocksAndLoopsAreLeftAloneAndReported() {
        const string ts = "NINA.Plugin.TargetScheduler.Sequencer.TargetSchedulerContainer";
        ProgressNode Tree(bool progress) => Block("root", "NINA.Sequencer.Container.SequenceRootContainer", ProgressStatus.Running, [
            Block("Start", "NINA.Sequencer.Container.StartAreaContainer", ProgressStatus.Created, []),
            Block("Targets", SequenceProgressPlanner.TargetAreaType, ProgressStatus.Running, [
                Block("Target Scheduler", ts, progress ? ProgressStatus.Finished : ProgressStatus.Created, [], builtin: false),
                Block("Plugin block", "Some.Plugin.Block", ProgressStatus.Running, [
                    Block("Inner", Sequential, progress ? ProgressStatus.Finished : ProgressStatus.Created, []),
                ], builtin: false),
                Block("Odd loop", Sequential, ProgressStatus.Running, [], loopDone: progress ? 2 : 0, loopOf: 5, loopType: "Some.Plugin.LoopForFrames"),
                Block("Fine", Sequential, progress ? ProgressStatus.Finished : ProgressStatus.Created, []),
            ]),
        ]);
        var saved = SequenceProgressPlanner.Capture(Tree(true), Path1, Hash, Now, nightEndsAt: Dawn)!;
        var plan = SequenceProgressPlanner.Restore(saved, Tree(false), Path1, Hash);
        Assert.That(plan.Finish.Select(f => f.Key), Is.EqualTo(new[] { "1:Targets/3:Fine" }));
        Assert.That(plan.Loops, Is.Empty);
        Assert.That(plan.NotRestored, Has.Count.EqualTo(3));
        Assert.That(plan.NotRestored, Does.Contain("Target Scheduler (from a plugin)").And.Contain("Plugin block (a plugin's block)"));
        Assert.That(SequenceProgressPlanner.NotRestoredText(plan.NotRestored), Does.StartWith("Couldn't restore 3 items: "));
    }

    [Test]
    public void ALoopIsNeverRestoredPastItsCount() {
        var saved = Saved(Sequence(rDone: 8));
        var shorter = Strip(Sequence(rLoopOf: 5));
        var plan = SequenceProgressPlanner.Restore(saved, shorter, Path1, Hash);
        Assert.That(plan.Loops.Single().Completed, Is.EqualTo(5));
        Assert.That(plan.Summary, Is.EqualTo("Resumed from loop 5 of 5 on M 31"));
    }

    [Test]
    public void TheSameNightAlwaysContinuesTheNextOnlyWhenCarriedOver() {
        var saved = Saved();
        Assert.That(SequenceProgressPlanner.Unusable(saved, Now.AddHours(2), carryOver: false), Is.Null);
        Assert.That(SequenceProgressPlanner.Unusable(saved, Dawn.AddHours(14), carryOver: false), Does.Contain("isn't carried over"));
        Assert.That(SequenceProgressPlanner.Unusable(saved, Dawn.AddHours(14), carryOver: true), Is.Null);
        var finished = saved with { Finished = true };
        Assert.That(SequenceProgressPlanner.Unusable(finished, Dawn.AddHours(14), carryOver: true), Does.Contain("ran to its end"));
        Assert.That(SequenceProgressPlanner.Unusable(finished, Now.AddHours(1), carryOver: false), Is.Null, "finished tonight: a restart doesn't run it all again");
    }

    [Test]
    public void DuskResetOnlyAtDuskForASequenceThatFinishedBeforeAndNeverWhileRunning() {
        var dusk = new DateTimeOffset(2026, 11, 8, 16, 30, 0, TimeSpan.Zero);
        var due = new DuskReset.Inputs { Enabled = true, LoadedFinished = true, FinishedAt = Dawn, Now = dusk.AddMinutes(1), Dusk = dusk };
        Assert.That(DuskReset.Due(due), Is.True);
        Assert.That(DuskReset.Due(due with { Enabled = false }), Is.False, "off by default");
        Assert.That(DuskReset.Due(due with { Running = true }), Is.False);
        Assert.That(DuskReset.Due(due with { LoadedFinished = false }), Is.False);
        Assert.That(DuskReset.Due(due with { Now = dusk.AddMinutes(-5) }), Is.False, "not before dusk");
        Assert.That(DuskReset.Due(due with { FinishedAt = dusk.AddHours(2), Now = dusk.AddHours(3) }), Is.False, "finished tonight");
        Assert.That(DuskReset.Due(due with { LastResetAt = dusk.AddSeconds(30) }), Is.False, "once a night");
        Assert.That(DuskReset.Due(due with { FinishedAt = null }), Is.True);
        Assert.That(DuskReset.DuskOf(new NightState { NauticalDusk = dusk }), Is.EqualTo(dusk));
    }

    [Test]
    public void TheFileWatchWarnsOnlyWhenTheContentChanged() {
        var watch = new SequenceFileWatch();
        var loaded = Now.AddHours(-3);
        watch.Begin(Path1, loaded, "h1");
        Assert.That(watch.Check(loaded, () => "h1"), Is.False);
        Assert.That(watch.Check(loaded.AddMinutes(5), () => "h1"), Is.False, "touched, same content");
        Assert.That(watch.ChangedAt, Is.Null);
        Assert.That(watch.Check(Now, () => "h2"), Is.True);
        Assert.That(watch.ChangedAt, Is.EqualTo(Now));
        Assert.That(watch.Check(Now.AddMinutes(1), () => "h1"), Is.True, "changed back");
        Assert.That(watch.ChangedAt, Is.Null);
        watch.Begin(null, null, null);
        Assert.That(watch.Check(Now, () => "h3"), Is.False, "no file loaded");
    }

    [Test]
    public void ResetIsAMoveActionNeverWhileRunning() {
        RemoteCommand Command(string type) => new() {
            Id = "c1", Type = type, IssuedAt = Now, ExpiresAt = Now.AddMinutes(5), Args = new Dictionary<string, string> { ["action"] = "sequence.reset" },
        };
        Assert.That(EquipmentActions.Refusal(Command(CommandTypes.Move), false, true), Is.Null);
        Assert.That(EquipmentActions.Refusal(Command(CommandTypes.Move), true, true), Does.Contain("sequence is running"));
        Assert.That(EquipmentActions.Refusal(Command(CommandTypes.Equipment), false, true), Does.Contain("wrong permission"));
    }
}

public class SequenceProgressStoreTests {
    private string root = null!;

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-progress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private string Sequence(string text = "{\"a\":1}") {
        var path = Path.Combine(root, "Galaxy night.json");
        File.WriteAllText(path, text);
        return path;
    }

    private static SavedSequenceProgress Progress(string path, string hash, DateTimeOffset at, bool carryOver = false) => new() {
        SequencePath = path, FileHash = hash, SavedAt = at, NightEndsAt = at.AddHours(5), CarryOver = carryOver,
        Loops = [new SavedLoop { Key = "1:Targets/0:M 31", Type = "NINA.Sequencer.Conditions.LoopCondition", Completed = 3, Iterations = 10 }],
    };

    [Test]
    public void SavesAtomicallyAndReadsBack() {
        var file = SequenceProgressStore.PathIn(root);
        var progress = Progress(@"C:\x.json", "h", DateTimeOffset.UtcNow);
        SequenceProgressStore.Save(file, progress);
        SequenceProgressStore.Save(file, progress with { Finished = true });
        Assert.That(SequenceProgressStore.Load(file)!.Finished, Is.True);
        Assert.That(Directory.GetFiles(root).Select(Path.GetFileName), Is.EqualTo(new[] { SequenceProgressStore.FileName }), "no temporary file left behind");
        File.WriteAllText(file, "{ half a fi");
        Assert.That(SequenceProgressStore.Load(file), Is.Null, "a broken file is no progress, not a crash");
        SequenceProgressStore.Delete(file);
        Assert.That(File.Exists(file), Is.False);
    }

    [Test]
    public void TheLauncherRestoresFirstOnlyForTheSameUnchangedFile() {
        var now = DateTimeOffset.UtcNow;
        var sequence = Sequence();
        var hash = SequenceProgressStore.HashFile(sequence)!;
        SequenceProgressStore.Save(SequenceProgressStore.PathIn(root), Progress(sequence, hash, now.AddHours(-1)));
        Assert.That(SequenceProgressStore.UsableAtLaunch(root, sequence, now), Is.True);
        Assert.That(SequenceProgressStore.UsableAtLaunch(root, Path.Combine(root, "other.json"), now), Is.False);
        Assert.That(SequenceProgressStore.UsableAtLaunch(root, sequence, now.AddDays(1)), Is.False, "next night, not carried over");
        File.WriteAllText(sequence, "{\"a\":2}");
        Assert.That(SequenceProgressStore.UsableAtLaunch(root, sequence, now), Is.False, "the file changed");
    }

    [Test]
    public void TheStartNoteIsTakenOnceAndOnlyWhenFresh() {
        var now = DateTimeOffset.UtcNow;
        SequenceProgressStore.WriteStartAfterRestore(root, new StartAfterRestore { SequencePath = @"C:\x.json", At = now, Resuming = true });
        Assert.That(SequenceProgressStore.TakeStartAfterRestore(root, now.AddMinutes(1))?.Resuming, Is.True);
        Assert.That(SequenceProgressStore.TakeStartAfterRestore(root, now.AddMinutes(1)), Is.Null, "taken");
        SequenceProgressStore.WriteStartAfterRestore(root, new StartAfterRestore { SequencePath = @"C:\x.json", At = now.AddHours(-2) });
        Assert.That(SequenceProgressStore.TakeStartAfterRestore(root, now), Is.Null, "from another boot");
    }
}

public class LaunchRestoreFirstTests {
    private static readonly ProfileInfo Left = new() { Id = "22222222-2222-2222-2222-222222222222", Name = "Rig A" };

    [Test]
    public void WithSavedProgressNinaIsStartedWithoutRunSequence() {
        LaunchPlanner.Context Context(bool restore) => new() {
            Plan = new StartupPlan { Enabled = true, MasterProfileId = Left.Id, Profiles = [new PlanProfile { ProfileId = Left.Id, SequencePath = @"C:\Seq\Loop.json" }] },
            Profiles = [Left], SequenceStartAllowed = new HashSet<string> { Left.Id }, Resume = new HashSet<string> { Left.Id },
            FileExists = _ => true, RestoreFirst = (_, _) => restore,
        };
        var plain = LaunchPlanner.Plan(Context(false)).Single();
        Assert.That(plain.Arguments, Does.Contain("--runsequence"));
        Assert.That(plain.RestoreFirst, Is.False);
        var restoring = LaunchPlanner.Plan(Context(true)).Single();
        Assert.That(restoring.Arguments, Does.Not.Contain("--runsequence"));
        Assert.That(restoring.Arguments, Does.Contain("--sequencefile"));
        Assert.That(restoring.RestoreFirst && restoring.RunSequence && restoring.Resuming, Is.True);
    }
}

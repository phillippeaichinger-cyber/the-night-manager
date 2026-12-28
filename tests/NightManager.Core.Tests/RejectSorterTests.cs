using NightManager.Core.Contracts;
using NightManager.Core.Sorting;

namespace NightManager.Core.Tests;

/// <summary>"Move rejected subs" against a real folder tree in a temporary directory.</summary>
public class RejectSorterTests {
    private string root = null!;
    private string images = null!;
    private NightManifestStore store = null!;
    private RejectSortService service = null!;
    private string logPath = null!;
    private int minute;
    private static readonly DateTimeOffset Started = new(2026, 11, 12, 19, 0, 0, TimeSpan.Zero);

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-sort-" + Guid.NewGuid().ToString("N"));
        images = Path.Combine(root, "images", "M31", "LIGHT");
        Directory.CreateDirectory(images);
        store = new NightManifestStore(Path.Combine(root, "data", "nights"));
        logPath = Path.Combine(root, "data", "reject-moves.log");
        service = new RejectSortService(store, new MoveLog(logPath), new RejectSorter());
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private NightSub Sub(string name, string verdict, int bytes = 1000, string? folder = null, bool onDisk = true) {
        var path = Path.Combine(folder ?? images, name);
        if (onDisk) {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[bytes]);
        }
        return new NightSub { FrameId = name, At = Started.AddMinutes(++minute), Path = path, Verdict = verdict, Target = "M31", Filter = "Ha" };
    }

    private NightManifest Night(params NightSub[] subs) {
        var night = new NightManifest { SessionId = "night1", StartedAt = Started, EndedAt = Started.AddHours(9), Subs = subs };
        store.Save(night);
        return night;
    }

    private static RejectSortService.Host Host(bool running = false, SchedulerGrades? scheduler = null, string? pattern = null, string? open = null) =>
        new() { SequenceRunning = running, OpenSessionId = open, SchedulerGrades = _ => scheduler ?? SchedulerGrades.None, Pattern = pattern, By = "owner@example.com" };

    private string[] Files(string folder) => Directory.Exists(folder) ? Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order().ToArray() : [];

    private string Rejected => Path.Combine(images, "rejected");

    [Test]
    public void MovesOnlyRejectsIntoAFolderBesideThemAndLogsEveryMove() {
        Night(Sub("a.fits", Verdicts.Accept), Sub("b.fits", Verdicts.Reject, 2_000_000), Sub("c.fits", Verdicts.Marginal), Sub("d.fits", Verdicts.Reject, 3_000_000), Sub("e.fits", Verdicts.NotGraded));

        Assert.That(service.Run("preview", "night1", Host()), Does.StartWith("2 subs to move, 5 MB, into " + Rejected));
        Assert.That(Files(Rejected), Is.Empty, "a check changes nothing");

        Assert.That(service.Run("move", "night1", Host()), Does.StartWith("Moved 2 subs, 5 MB"));
        Assert.That(Files(images), Is.EqualTo(new[] { "a.fits", "c.fits", "e.fits" }), "marginal and ungraded subs stay");
        Assert.That(Files(Rejected), Is.EqualTo(new[] { "b.fits", "d.fits" }));
        Assert.That(new FileInfo(Path.Combine(Rejected, "d.fits")).Length, Is.EqualTo(3_000_000));

        var log = File.ReadAllLines(logPath);
        Assert.That(log, Has.Length.EqualTo(2));
        Assert.That(log[0], Does.Contain("\"action\":\"move\"").And.Contain("b.fits").And.Contain("owner@example.com"));
        Assert.That(store.Load("night1")!.Moved, Has.Count.EqualTo(2));

        // Asked again: nothing left, and nothing changes.
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("move", "night1", Host()))!.Message, Does.StartWith("Nothing to move."));
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("preview", "night1", Host()))!.Message, Does.Contain("already in the rejected folder"));
    }

    [Test]
    public void UndoPutsEveryFileBack() {
        Night(Sub("a.fits", Verdicts.Accept), Sub("b.fits", Verdicts.Reject), Sub("d.fits", Verdicts.Reject));
        service.Run("move", "night1", Host());
        Assert.That(service.Run("undo", "night1", Host()), Does.StartWith("Put 2 subs back"));
        Assert.That(Files(images), Is.EqualTo(new[] { "a.fits", "b.fits", "d.fits" }));
        Assert.That(Files(Rejected), Is.Empty);
        Assert.That(Directory.Exists(Rejected), "nothing is deleted, not even the empty folder");
        Assert.That(store.Load("night1")!.Moved, Is.Empty);
        Assert.That(File.ReadAllLines(logPath).Count(l => l.Contains("\"action\":\"undo\"")), Is.EqualTo(2));
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("undo", "night1", Host()))!.Message, Does.StartWith("Nothing to put back"));
        // And it can be moved again.
        Assert.That(service.Run("move", "night1", Host()), Does.StartWith("Moved 2 subs"));
    }

    [Test]
    public void NeverOverwritesANameClash() {
        Night(Sub("b.fits", Verdicts.Reject, 10), Sub("d.fits", Verdicts.Reject, 20));
        Directory.CreateDirectory(Rejected);
        File.WriteAllText(Path.Combine(Rejected, "b.fits"), "someone else's file");

        var answer = service.Run("move", "night1", Host());
        Assert.That(answer, Does.StartWith("Moved 1 sub,").And.Contain("1 sub left alone: a file of that name is already in the rejected folder."));
        Assert.That(File.ReadAllText(Path.Combine(Rejected, "b.fits")), Is.EqualTo("someone else's file"));
        Assert.That(File.Exists(Path.Combine(images, "b.fits")), "the clashing sub stays where it was");

        // Undo with a clash at the original place: the file in the rejected folder is left there, the other untouched.
        File.WriteAllText(Path.Combine(images, "d.fits"), "a new file with the old name");
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("undo", "night1", Host()))!.Message, Does.Contain(RejectSorter.Clash));
        Assert.That(File.ReadAllText(Path.Combine(images, "d.fits")), Is.EqualTo("a new file with the old name"));
        Assert.That(new FileInfo(Path.Combine(Rejected, "d.fits")).Length, Is.EqualTo(20));
        Assert.That(store.Load("night1")!.Moved, Has.Count.EqualTo(1), "still recorded, so Undo works once the clash is gone");
    }

    [Test]
    public void TwoSubsWithOneNameFromDifferentFoldersNeverCollide() {
        var other = Path.Combine(root, "images", "M33", "LIGHT");
        Night(Sub("x.fits", Verdicts.Reject), Sub("x.fits", Verdicts.Reject, folder: other) with { FrameId = "x2" });
        // One shared folder for both: the second would overwrite the first, so it is left alone.
        var shared = Path.Combine(root, "images", "all-rejected");
        var answer = service.Run("move", "night1", Host(pattern: shared));
        Assert.That(answer, Does.StartWith("Moved 1 sub,").And.Contain("1 sub left alone"));
        Assert.That(Files(shared), Is.EqualTo(new[] { "x.fits" }));
        Assert.That(File.Exists(Path.Combine(images, "x.fits")) ^ File.Exists(Path.Combine(other, "x.fits")));
    }

    [Test]
    public void MissingFilesAreCountedAndSkipped() {
        Night(Sub("b.fits", Verdicts.Reject), Sub("gone.fits", Verdicts.Reject, onDisk: false));
        Assert.That(service.Run("preview", "night1", Host()), Does.StartWith("1 sub to move").And.Contain("1 sub no longer where NINA saved it."));
        Assert.That(service.Run("move", "night1", Host()), Does.StartWith("Moved 1 sub,"));
        // Deleted by hand between the check and the move: reported, the rest still moves.
        Night(Sub("p.fits", Verdicts.Reject), Sub("q.fits", Verdicts.Reject));
        var sorter = new RejectSorter();
        var plan = sorter.Plan(store.Load("night1")!, SchedulerGrades.None, null);
        File.Delete(Path.Combine(images, "p.fits"));
        var result = sorter.Move(plan.Moves, _ => { });
        Assert.That(result.Done, Is.EqualTo(1));
        Assert.That(result.Failures.Single().Reason, Is.EqualTo(RejectSorter.Gone));
    }

    [Test]
    public void AFileInUseStaysWhereItIsAndTheRestMove() {
        Night(Sub("b.fits", Verdicts.Reject), Sub("d.fits", Verdicts.Reject));
        using (new FileStream(Path.Combine(images, "b.fits"), FileMode.Open, FileAccess.Read, FileShare.Read)) {
            var answer = service.Run("move", "night1", Host());
            Assert.That(answer, Does.StartWith("Moved 1 sub,").And.Contain("1 sub left where it is: in use by another program."));
            Assert.That(File.Exists(Path.Combine(images, "b.fits")));
            Assert.That(Files(Rejected), Is.EqualTo(new[] { "d.fits" }));
        }
        // Free again: the next press moves it.
        Assert.That(service.Run("move", "night1", Host()), Does.StartWith("Moved 1 sub,"));
        Assert.That(Files(Rejected), Is.EqualTo(new[] { "b.fits", "d.fits" }));
    }

    /// <summary>A mover that fails from the n-th file on (a disk error, a permission).</summary>
    private sealed class FailingMover(int failFrom) : IFileMover {
        private int count;
        public void Move(string from, string to) {
            if (++count >= failFrom) throw new IOException("The device is not ready.");
            File.Move(from, to, overwrite: false);
        }
    }

    [Test]
    public void APartialFailureLeavesEveryFileInOnePlaceAndOnRecord() {
        Night(Sub("a.fits", Verdicts.Reject), Sub("b.fits", Verdicts.Reject), Sub("c.fits", Verdicts.Reject));
        var failing = new RejectSortService(store, new MoveLog(logPath), new RejectSorter(new FailingMover(2)));
        var answer = failing.Run("move", "night1", Host());
        Assert.That(answer, Does.StartWith("Moved 1 sub,").And.Contain("2 subs could not be moved (The device is not ready.)"));
        var moved = store.Load("night1")!.Moved;
        Assert.That(moved, Has.Count.EqualTo(1));
        Assert.That(File.Exists(moved[0].To) && !File.Exists(moved[0].From));
        Assert.That(Files(images).Length + Files(Rejected).Length, Is.EqualTo(3), "no file lost, none doubled");
        Assert.That(File.ReadAllLines(logPath), Has.Length.EqualTo(1));
        // The record survives, so a working run can undo exactly what was moved, then move all three.
        Assert.That(service.Run("undo", "night1", Host()), Does.StartWith("Put 1 sub back"));
        Assert.That(service.Run("move", "night1", Host()), Does.StartWith("Moved 3 subs"));
    }

    [Test]
    public void AMoveThatCantBeRecordedIsPutBackAndTheRunStops() {
        Night(Sub("a.fits", Verdicts.Reject), Sub("b.fits", Verdicts.Reject), Sub("c.fits", Verdicts.Reject));
        var plan = new RejectSorter().Plan(store.Load("night1")!, SchedulerGrades.None, null);
        var recorded = new List<SubMove>();
        var result = new RejectSorter().Move(plan.Moves, done => {
            if (recorded.Count == 1) throw new IOException("The disk is full.");
            recorded.Add(done);
        });
        Assert.That(result.Done, Is.EqualTo(1));
        Assert.That(result.Failures.Single().Reason, Does.Contain("couldn't be recorded (The disk is full.)").And.Contain("put back"));
        Assert.That(Files(Rejected), Is.EqualTo(new[] { "a.fits" }), "only the recorded file is in the rejected folder");
        Assert.That(Files(images), Is.EqualTo(new[] { "b.fits", "c.fits" }), "the unrecorded one was put back, the rest untouched");
    }

    [Test]
    public void AFailingLogNeverOrphansAFileInTheRejectedFolder() {
        Night(Sub("a.fits", Verdicts.Reject), Sub("b.fits", Verdicts.Reject));
        // The log can't be written: its path is a folder.
        var badLog = Path.Combine(root, "data", "log-is-a-folder");
        Directory.CreateDirectory(badLog);
        var failing = new RejectSortService(store, new MoveLog(badLog), new RejectSorter());
        var message = Assert.Throws<InvalidOperationException>(() => failing.Run("move", "night1", Host()))!.Message;
        Assert.That(message, Does.StartWith("Nothing was moved.").And.Contain("couldn't be recorded"));
        Assert.That(Files(images), Is.EqualTo(new[] { "a.fits", "b.fits" }));
        Assert.That(Files(Rejected), Is.Empty);
        Assert.That(store.Load("night1")!.Moved, Is.Empty);
        // With a working log the same night moves normally.
        Assert.That(service.Run("move", "night1", Host()), Does.StartWith("Moved 2 subs"));
    }

    [Test]
    public void NeverWhileASequenceRunsOrTheNightIsStillOpen() {
        Night(Sub("b.fits", Verdicts.Reject));
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("move", "night1", Host(running: true)))!.Message, Does.StartWith("A sequence is running"));
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("move", "night1", Host(open: "NIGHT1")))!.Message, Does.StartWith("That night is still running"));
        Assert.That(service.Run("preview", "night1", Host(running: true)), Does.Contain("A sequence is running now"));
        Assert.That(File.Exists(Path.Combine(images, "b.fits")));
        service.Run("move", "night1", Host());
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("undo", "night1", Host(running: true)))!.Message, Does.StartWith("A sequence is running"));
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("move", "other", Host()))!.Message, Does.StartWith("This PC has no file list"));
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("move", "..", Host()))!.Message, Does.StartWith("This PC has no file list"));
    }

    [Test]
    public void TargetSchedulersVerdictDecidesForTheSubsItGrades() {
        Night(Sub("ours-reject.fits", Verdicts.Reject), Sub("ts-accepted.fits", Verdicts.Reject), Sub("ts-rejected.fits", Verdicts.Accept),
            Sub("ts-pending.fits", Verdicts.Reject), Sub("ts-grader-off.fits", Verdicts.Reject), Sub("ts-marginal.fits", Verdicts.Marginal));
        var scheduler = new SchedulerGrades { Subs = [
            new SchedulerGrade { FileName = @"D:\Astro\M31\LIGHT\TS-ACCEPTED.fits", GradingStatus = 1 },
            new SchedulerGrade { FileName = Path.Combine(images, "ts-rejected.fits"), GradingStatus = 2 },
            new SchedulerGrade { FileName = "ts-pending.fits", GradingStatus = 0 },
            new SchedulerGrade { FileName = "ts-grader-off.fits", GradingStatus = 0, GraderEnabled = false },
            new SchedulerGrade { FileName = "ts-marginal.fits", GradingStatus = 1 },
        ] };
        var answer = service.Run("move", "night1", Host(scheduler: scheduler));
        Assert.That(Files(Rejected), Is.EqualTo(new[] { "ours-reject.fits", "ts-grader-off.fits", "ts-rejected.fits" }));
        Assert.That(answer, Does.Contain("Target Scheduler's verdict was used for 1 sub.").And.Contain("1 sub left alone: Target Scheduler has not graded it yet."));
    }

    [Test]
    public void DoesNothingAndSaysSoWhenTargetSchedulersGradesCannotBeKnown() {
        Night(Sub("b.fits", Verdicts.Reject));
        var unreadable = Assert.Throws<InvalidOperationException>(() => service.Run("move", "night1", Host(scheduler: new SchedulerGrades { Unreadable = true })))!;
        Assert.That(unreadable.Message, Does.Contain("could not be read").And.Contain("Nothing was moved"));
        var unnamed = new SchedulerGrades { Subs = [new SchedulerGrade { FileName = null, GradingStatus = 1 }] };
        Assert.That(Assert.Throws<InvalidOperationException>(() => service.Run("preview", "night1", Host(scheduler: unnamed)))!.Message, Does.Contain("do not name the files"));
        Assert.That(File.Exists(Path.Combine(images, "b.fits")));
        Assert.That(File.Exists(logPath), Is.False);
    }

    [Test]
    public void TheFolderPatternIsRelativeToEachSubAndFillsInNightTargetAndFilter() {
        var sub = new NightSub { FrameId = "f", At = Started, Path = Path.Combine(images, "x.fits"), Verdict = Verdicts.Reject, Target = "NGC 7000: Wall?", Filter = "Ha" };
        Assert.That(RejectSorter.FolderFor(sub, Started, null), Is.EqualTo(Path.Combine(images, "rejected")));
        Assert.That(RejectSorter.FolderFor(sub, Started, "  "), Is.EqualTo(Path.Combine(images, "rejected")));
        var up = Path.Combine("..", "rejected", "{target}", "{filter}");
        Assert.That(RejectSorter.FolderFor(sub, Started, up), Is.EqualTo(Path.Combine(root, "images", "M31", "rejected", "NGC 7000_ Wall_", "Ha")));
        Assert.That(RejectSorter.FolderFor(sub, new DateTimeOffset(2026, 11, 13, 1, 0, 0, TimeSpan.Zero), "bad {night}"), Does.EndWith("bad 2026-11-12").Or.EndWith("bad 2026-11-13"));
        var absolute = Path.Combine(root, "elsewhere");
        Assert.That(RejectSorter.FolderFor(sub, Started, absolute), Is.EqualTo(absolute));

        Night(Sub("b.fits", Verdicts.Reject));
        service.Run("move", "night1", Host(pattern: up));
        Assert.That(Files(Path.Combine(root, "images", "M31", "rejected", "M31", "Ha")), Is.EqualTo(new[] { "b.fits" }));
        service.Run("undo", "night1", Host());
        Assert.That(File.Exists(Path.Combine(images, "b.fits")));
    }

    [Test]
    public void ARejectedFolderOnAnotherDriveIsRefusedNotCopied() {
        if (!OperatingSystem.IsWindows()) {
            Assert.Ignore("Drive letters exist only on Windows; there the mover also refuses any cross-volume rename.");
        }
        var other = DriveInfo.GetDrives().Select(d => d.Name).FirstOrDefault(n => !string.Equals(n, Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase));
        if (other is null) Assert.Ignore("This PC has one drive.");
        Night(Sub("b.fits", Verdicts.Reject));
        var refused = Assert.Throws<InvalidOperationException>(() => service.Run("move", "night1", Host(pattern: Path.Combine(other!, "nm-rejected"))))!;
        Assert.That(refused.Message, Does.Contain("another drive"));
        Assert.That(File.Exists(Path.Combine(images, "b.fits")));
    }

    [Test]
    public void TheStoreKeepsNightsWithFilesStillMoved() {
        var small = new NightManifestStore(Path.Combine(root, "data", "few"), keep: 2);
        var moved = new NightManifest { SessionId = "old", StartedAt = Started, EndedAt = Started, Moved = [new SubMove { From = "a", To = "b", At = Started }] };
        small.Add(moved);
        File.SetLastWriteTimeUtc(Path.Combine(root, "data", "few", "old.json"), DateTime.UtcNow.AddDays(-9));
        for (var i = 0; i < 4; i++) {
            small.Add(new NightManifest { SessionId = "n" + i, StartedAt = Started, EndedAt = Started });
            File.SetLastWriteTimeUtc(Path.Combine(root, "data", "few", $"n{i}.json"), DateTime.UtcNow.AddDays(-4 + i));
        }
        small.Add(new NightManifest { SessionId = "n9", StartedAt = Started, EndedAt = Started });
        Assert.That(small.Load("old"), Is.Not.Null);
        Assert.That(small.Load("n0"), Is.Null);
        Assert.That(small.Load("n9"), Is.Not.Null);
    }
}

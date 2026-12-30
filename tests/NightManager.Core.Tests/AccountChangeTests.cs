using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Outbox;
using NightManager.Core.Security;
using NightManager.Core.Sessions;
using NightManager.Core.Sync;

namespace NightManager.Core.Tests;

/// <summary>
/// Unpairing, or pairing with another account, forgets what this PC holds for the old one: nothing collected for one
/// account is sent under the key of another (docs/NINA-PLUGIN-RULES.md, 8.6).
/// </summary>
public class AccountChangeTests {
    private string root = null!;
    private ApiCredential? credential;
    private SyncEngineTests.FakeTransport transport = null!;

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-account-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        transport = new SyncEngineTests.FakeTransport();
        ApiCredential.TryParse("nm2_key1_0123456789abcdef0123456789abcdefXYZ", out credential);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private string Rig(string id) => Path.Combine(root, "rigs", id);

    /// <summary>A profile folder as a running plugin leaves it: a queue with a picture and a second destination, and the stores.</summary>
    private DurableOutbox FilledRig(string id) {
        var rig = Rig(id);
        var outbox = new DurableOutbox(Path.Combine(rig, "outbox"));
        outbox.AddDestination("hub", () => true);
        outbox.Enqueue(OutboxTests.Event(id + "-e1"), [1, 2, 3]);
        outbox.Enqueue(OutboxTests.Event(id + "-e2"));
        outbox.SetAside(outbox.Peek(1, long.MaxValue)[0]);
        File.WriteAllText(Path.Combine(rig, "session.json"), "{}");
        File.WriteAllText(Path.Combine(rig, "processed-commands.txt"), "c1\n");
        File.WriteAllText(Path.Combine(rig, "processed-commands.txt.running"), "c2\tpark\n");
        File.WriteAllText(Path.Combine(rig, "recorder.json.gz"), "x");
        File.WriteAllText(Path.Combine(rig, "recorder-night.txt"), "x");
        Directory.CreateDirectory(Path.Combine(rig, "night-log"));
        File.WriteAllText(Path.Combine(rig, "night-log", "block-1.json"), "{}");
        Directory.CreateDirectory(Path.Combine(rig, "best-full"));
        File.WriteAllText(Path.Combine(rig, "best-full", "2026-12-28.jpg"), "x");
        File.WriteAllText(Path.Combine(rig, "settings.json"), "{}");
        return outbox;
    }

    private static List<string> AccountFiles(string rig) =>
        Directory.EnumerateFiles(rig, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(rig, f).Replace('\\', '/'))
            .Where(f => f is not ("settings.json" or AccountMemory.RigNoteName)).Order().ToList();

    private SyncEngine Engine(DurableOutbox outbox) => new(outbox, transport, () => credential,
        () => new ClientInfo { RigId = "rig-1", RigName = "Pier 1", SetupId = "rig-1", RigRole = "main", PluginVersion = "2.5.7.0" });

    [Test]
    public void UnpairEmptiesTheQueueAndTheStoresOfEveryProfile() {
        var first = FilledRig("a");
        var second = FilledRig("b");
        var memory = new AccountMemory(root);
        memory.Confirm("obs-1");
        Assert.That(AccountFiles(Rig("a")), Is.Not.Empty);

        memory.Forget(null);

        Assert.Multiple(() => {
            Assert.That(AccountFiles(Rig("a")), Is.Empty, "first profile");
            Assert.That(AccountFiles(Rig("b")), Is.Empty, "second profile");
            Assert.That(first.Count + second.Count, Is.EqualTo(0));
            Assert.That(File.Exists(Path.Combine(Rig("a"), "settings.json")), Is.True, "the profile's settings are not the account's");
            Assert.That(memory.ObservatoryId, Is.Null);
        });
    }

    [Test]
    public void PairingAgainWithTheSameObservatoryKeepsTheQueue() {
        var outbox = FilledRig("a");
        var memory = new AccountMemory(root);
        memory.Confirm("obs-1");
        var generation = memory.Generation;

        // What the plugin does when pairing finishes: forget only for another account.
        if (memory.IsAnotherAccount("obs-1")) memory.Forget("obs-1");

        Assert.Multiple(() => {
            Assert.That(outbox.Count, Is.EqualTo(1));
            Assert.That(memory.Generation, Is.EqualTo(generation));
            Assert.That(memory.RigIsBehind(Rig("a")), Is.False, "a running instance has nothing to drop either");
        });
    }

    [Test]
    public void PairingWithAnotherObservatoryEmptiesTheQueue() {
        var outbox = FilledRig("a");
        var memory = new AccountMemory(root);
        memory.Confirm("obs-1");

        Assert.That(memory.IsAnotherAccount("obs-2"), Is.True);
        memory.Forget("obs-2");

        Assert.Multiple(() => {
            Assert.That(outbox.Count, Is.EqualTo(0));
            Assert.That(AccountFiles(Rig("a")), Is.Empty);
            Assert.That(memory.ObservatoryId, Is.EqualTo("obs-2"));
            Assert.That(memory.IsAnotherAccount("obs-2"), Is.False);
        });
    }

    [Test]
    public void AnUnknownObservatoryCountsAsAnother() {
        var memory = new AccountMemory(root);
        Assert.That(memory.IsAnotherAccount("obs-1"), Is.True, "no record on this PC");
        memory.Confirm("obs-1");
        Assert.That(memory.IsAnotherAccount(null), Is.True, "a pasted key does not say which observatory");
        Assert.That(memory.IsAnotherAccount(""), Is.True);
    }

    [Test]
    public void NothingIsQueuedWhileUnpaired() {
        var outbox = new DurableOutbox(Path.Combine(Rig("a"), "outbox"));
        var paired = credential;
        credential = null;
        var engine = Engine(outbox);

        engine.Enqueue(OutboxTests.Event("before-pairing"), [1, 2, 3]);
        Assert.That(outbox.Count, Is.EqualTo(0));
        Assert.That(Directory.EnumerateFiles(Path.Combine(Rig("a"), "outbox"), "*", SearchOption.AllDirectories), Is.Empty);

        credential = paired;
        engine.Enqueue(OutboxTests.Event("after-pairing"));
        Assert.That(outbox.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task ASecondInstanceDropsItsQueueBeforeItsNextSend() {
        var firstOutbox = FilledRig("a");
        var secondOutbox = FilledRig("b");
        var second = Engine(secondOutbox);
        var memory = new AccountMemory(root);
        memory.Confirm("obs-1");

        // The first instance pairs with another account: every folder is emptied, and its own is marked.
        memory.Forget("obs-2");
        memory.MarkRig(Rig("a"));
        // The second NINA is still running and queues something before it notices.
        second.Enqueue(OutboxTests.Event("b-late"));
        Assert.That(secondOutbox.Count, Is.EqualTo(1));

        // It sees the key file change: its folder is behind, so it forgets before using the new key.
        Assert.That(memory.RigIsBehind(Rig("b")), Is.True);
        Assert.That(memory.RigIsBehind(Rig("a")), Is.False);
        second.ForgetAccount();
        memory.MarkRig(Rig("b"));

        Assert.That(secondOutbox.Count, Is.EqualTo(0));
        Assert.That(memory.RigIsBehind(Rig("b")), Is.False);
        transport.RespondOkForever = true;
        second.UpdateSnapshot(new ObservatorySnapshot());
        await second.FlushOnceAsync(CancellationToken.None);
        Assert.That(transport.Requests.Select(r => r.Json), Has.None.Contains("b-late").And.None.Contains("b-e1"));
        Assert.That(firstOutbox.Count, Is.EqualTo(0));
    }

    [Test]
    public async Task AfterUnpairNothingTellsTheLiveLaneWhereToSend() {
        // The live lane and the hub link start only once the engine knows the observatory and the hub's address.
        var outbox = new DurableOutbox(Path.Combine(Rig("a"), "outbox"));
        var engine = Engine(outbox);
        transport.NextResponses.Enqueue(new ApiResult(200, """{"observatoryId":"obs-1","observatoryName":"Old","localLinkEpoch":4}"""));
        engine.Enqueue(OutboxTests.Event("e1"));
        await engine.FlushOnceAsync(CancellationToken.None);
        Assert.That(engine.ObservatoryId, Is.EqualTo("obs-1"));
        var waiting = engine.Watch("e2");
        engine.Enqueue(OutboxTests.Event("e2"));

        credential = null;
        engine.ForgetAccount();

        Assert.Multiple(() => {
            Assert.That(engine.ObservatoryId, Is.Null);
            Assert.That(engine.LocalLinkEpoch, Is.Null);
            Assert.That(engine.Hub.Enabled, Is.False);
            Assert.That(engine.Status.State, Is.EqualTo(SyncState.NotPaired));
            Assert.That(engine.Status.ObservatoryName, Is.Null);
            Assert.That(engine.Status.PendingItems, Is.EqualTo(0));
            Assert.That(outbox.Count, Is.EqualTo(0));
            Assert.That(waiting.IsCompleted && !waiting.Result.Delivered, Is.True, "whoever waited for an item is told it was not sent");
        });
    }

    [Test]
    public async Task AnAnswerOnItsWayFromTheOldAccountIsIgnored() {
        var outbox = new DurableOutbox(Path.Combine(Rig("a"), "outbox"));
        SyncEngine engine = null!;
        var late = new LateTransport(() => engine.ForgetAccount());
        engine = new SyncEngine(outbox, late, () => credential,
            () => new ClientInfo { RigId = "rig-1", RigName = "Pier 1", SetupId = "rig-1", RigRole = "main", PluginVersion = "2.5.7.0" });
        var answers = 0;
        engine.Answered += (_, _) => answers++;
        engine.Enqueue(OutboxTests.Event("e1"));

        await engine.FlushOnceAsync(CancellationToken.None);

        Assert.Multiple(() => {
            Assert.That(engine.ObservatoryId, Is.Null, "the old observatory is not remembered again");
            Assert.That(answers, Is.EqualTo(0));
            Assert.That(outbox.Count, Is.EqualTo(0));
        });
    }

    [Test]
    public void TheChangeIsNotedBeforeAnythingIsDeleted() {
        // Unpair writes the note first and deletes the key after it: a second NINA instance that looks at any moment
        // from then on finds its folder behind, also while the folders are still being emptied.
        var outbox = FilledRig("b");
        var memory = new AccountMemory(root);
        memory.Confirm("obs-1");
        Assert.That(memory.RigIsBehind(Rig("b")), Is.False);

        memory.Begin(null);

        Assert.Multiple(() => {
            Assert.That(memory.RigIsBehind(Rig("b")), Is.True);
            Assert.That(memory.ObservatoryId, Is.Null);
            Assert.That(outbox.Count, Is.EqualTo(1), "nothing deleted yet");
        });
        Assert.That(memory.ForgetRigs(), Is.EqualTo(0));
        Assert.That(outbox.Count, Is.EqualTo(0));
        Assert.That(memory.RigIsBehind(Rig("b")), Is.True, "still behind until that instance has dropped what it holds in memory");
    }

    [Test]
    public void AnItemAddedAcrossAChangeOfAccountIsTakenBack() {
        var outbox = new DurableOutbox(Path.Combine(Rig("a"), "outbox"));
        var hub = outbox.AddDestination("hub", () => true);
        SyncEngine engine = null!;
        var change = false;
        // The key is asked for between the check and the add: the account changes exactly there.
        engine = new SyncEngine(outbox, transport, () => {
            if (change) {
                change = false;
                engine.ForgetAccount();
            }
            return credential;
        }, () => new ClientInfo { RigId = "rig-1", RigName = "Pier 1", SetupId = "rig-1", RigRole = "main", PluginVersion = "2.5.7.0" });

        change = true;
        engine.Enqueue(OutboxTests.Event("old-account-item"), [1, 2, 3]);

        Assert.Multiple(() => {
            Assert.That(outbox.Count, Is.EqualTo(0));
            Assert.That(hub.Count, Is.EqualTo(0));
            Assert.That(Directory.EnumerateFiles(Path.Combine(Rig("a"), "outbox"), "*", SearchOption.AllDirectories), Is.Empty);
        });
        engine.Enqueue(OutboxTests.Event("new-account-item"));
        Assert.That(outbox.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task ACheckInThatReadTheKeyAcrossAChangeIsNotApplied() {
        var outbox = new DurableOutbox(Path.Combine(Rig("a"), "outbox"));
        SyncEngine engine = null!;
        var change = false;
        // The account changes just before this check-in reads the key: its counter is from before the change.
        engine = new SyncEngine(outbox, transport, () => {
            if (change) {
                change = false;
                engine.ForgetAccount();
            }
            return credential;
        }, () => new ClientInfo { RigId = "rig-1", RigName = "Pier 1", SetupId = "rig-1", RigRole = "main", PluginVersion = "2.5.7.0" });
        engine.UpdateSnapshot(new ObservatorySnapshot());
        transport.NextResponses.Enqueue(new ApiResult(200, """{"observatoryId":"obs-1"}"""));
        transport.NextResponses.Enqueue(new ApiResult(200, """{"observatoryId":"obs-2"}"""));

        change = true;
        await engine.FlushOnceAsync(CancellationToken.None);
        Assert.That(engine.ObservatoryId, Is.Null, "an answer is applied only to the account its request was counted under");

        engine.UpdateSnapshot(new ObservatorySnapshot());
        await engine.FlushOnceAsync(CancellationToken.None);
        Assert.That(engine.ObservatoryId, Is.EqualTo("obs-2"), "the next check-in is applied as usual");
    }

    /// <summary>Another program holds a file of the queue: on Windows an open file, elsewhere folders that may not be changed.</summary>
    private static IDisposable HoldAFile(string outboxFolder) {
        var items = Path.Combine(outboxFolder, "items");
        if (OperatingSystem.IsWindows()) {
            return new FileStream(Directory.EnumerateFiles(items).First(), FileMode.Open, FileAccess.Read, FileShare.None);
        }
        const UnixFileMode readOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        File.SetUnixFileMode(items, readOnly);
        File.SetUnixFileMode(outboxFolder, readOnly);
        return new Release(() => {
            File.SetUnixFileMode(outboxFolder, readOnly | UnixFileMode.UserWrite);
            File.SetUnixFileMode(items, readOnly | UnixFileMode.UserWrite);
        });
    }

    private sealed class Release(Action release) : IDisposable {
        public void Dispose() => release();
    }

    [Test]
    public void AFileThatCannotBeDeletedIsCounted() {
        FilledRig("a");
        using (HoldAFile(Path.Combine(Rig("a"), "outbox"))) {
            Assert.That(new AccountMemory(root).Forget(null), Is.EqualTo(1));
        }
        Assert.That(new AccountMemory(root).ForgetRigs(), Is.EqualTo(0), "gone at the next try");
    }

    [Test]
    public async Task ForgettingPutsTheQueueAsideAtOnce_AndItIsNeverReadAgain() {
        var folder = Path.Combine(Rig("a"), "outbox");
        var outbox = FilledRig("a");
        var hub = outbox.AddDestination("hub", () => true);
        var engine = Engine(outbox);
        Assert.That(outbox.Count + hub.Count, Is.GreaterThan(1));

        // One rename per folder, however long the queue: this is what runs under the key's lock.
        Assert.That(engine.ForgetAccount(), Is.True);

        var aside = Directory.EnumerateDirectories(folder, "forget-*").ToList();
        Assert.Multiple(() => {
            Assert.That(aside, Is.Not.Empty, "renamed aside, not deleted yet");
            Assert.That(aside.SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)), Is.Not.Empty);
            Assert.That(outbox.Count, Is.EqualTo(0));
            Assert.That(outbox.Peek(100, long.MaxValue), Is.Empty);
            Assert.That(hub.Count, Is.EqualTo(0));
            Assert.That(engine.QueueHeld, Is.False);
        });

        // Not by this engine, and not by a NINA started before the folders were deleted.
        transport.RespondOkForever = true;
        engine.UpdateSnapshot(new ObservatorySnapshot());
        engine.Enqueue(OutboxTests.Event("new-item"));
        await engine.FlushOnceAsync(CancellationToken.None);
        var restarted = new DurableOutbox(folder);
        var restartedHub = restarted.AddDestination("hub", () => true);
        Assert.Multiple(() => {
            Assert.That(transport.Requests.Select(r => r.Json), Has.None.Contains("a-e1").And.None.Contains("a-e2"));
            Assert.That(transport.Requests.Select(r => r.Json), Has.Some.Contains("new-item"));
            Assert.That(restarted.Peek(100, long.MaxValue), Is.Empty);
            Assert.That(restartedHub.Peek(100).Select(r => r.Id), Has.None.StartsWith("a"));
        });

        Assert.That(engine.PurgeForgotten(), Is.EqualTo(0));
        Assert.That(Directory.EnumerateDirectories(folder, "forget-*"), Is.Empty);
    }

    [Test]
    public async Task AQueueThatCannotBePutAsideIsHeld_NothingOfItIsSentWithTheNewKey() {
        var folder = Path.Combine(Rig("a"), "outbox");
        var outbox = FilledRig("a");
        var engine = Engine(outbox);
        transport.RespondOkForever = true;
        var held = HoldAFile(folder);
        try {
            Assert.That(engine.ForgetAccount(), Is.False, "the folder could not be renamed");
            Assert.That(engine.QueueHeld, Is.True);
            Assert.That(Directory.EnumerateFiles(Path.Combine(folder, "items")), Is.Not.Empty, "the old item is still on disk");

            // A check-in under the new key: the status goes, the old item does not, and nothing new is taken in.
            engine.UpdateSnapshot(new ObservatorySnapshot());
            engine.Enqueue(OutboxTests.Event("while-held"));
            Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.Sent));
            Assert.Multiple(() => {
                Assert.That(transport.Requests, Has.Count.EqualTo(1));
                Assert.That(transport.Requests[0].Json, Does.Not.Contain("a-e1").And.Not.Contain("a-e2").And.Not.Contain("while-held"));
                Assert.That(outbox.Peek(100, long.MaxValue), Is.Empty);
                Assert.That(engine.Status.PendingItems, Is.EqualTo(0));
            });

            // Trying again while the file is still in use changes nothing.
            Assert.That(engine.PurgeForgotten(), Is.GreaterThan(0));
            Assert.That(engine.QueueHeld, Is.True);
        } finally {
            held.Dispose();
        }

        // The other program let go: the next try empties the folders and the queue works again.
        Assert.That(engine.PurgeForgotten(), Is.EqualTo(0));
        Assert.That(engine.QueueHeld, Is.False);
        Assert.That(Directory.EnumerateFiles(Path.Combine(folder, "items")), Is.Empty);
        engine.Enqueue(OutboxTests.Event("after"));
        Assert.That(outbox.Count, Is.EqualTo(1));
    }

    [Test]
    public void AMarkForAnEarlierGenerationLeavesTheFolderBehind() {
        // The account changed once more while a NINA instance was still forgetting for the change before.
        var memory = new AccountMemory(root);
        memory.Begin(null);
        var first = memory.Generation;
        memory.Begin("obs-2");

        memory.MarkRig(Rig("a"), first);

        Assert.That(memory.RigIsBehind(Rig("a")), Is.True);
        memory.MarkRig(Rig("a"), memory.Generation);
        Assert.That(memory.RigIsBehind(Rig("a")), Is.False);
    }

    [Test]
    public void TheSessionInProgressIsDroppedWithoutAnEnding() {
        var path = Path.Combine(Rig("a"), "session.json");
        var sessions = new SessionTracker(path);
        var ended = 0;
        sessions.Ended += (_, _) => ended++;
        sessions.OnSequenceStarted(DateTimeOffset.UtcNow);
        Assert.That(File.Exists(path), Is.True);

        sessions.Forget();

        Assert.Multiple(() => {
            Assert.That(sessions.CurrentSessionId, Is.Null);
            Assert.That(File.Exists(path), Is.False);
            Assert.That(ended, Is.EqualTo(0), "nothing about the old session is queued for the new account");
        });
    }

    [Test]
    public void TheOldAccountsPlanDoesNotLockTheNext() {
        FilledRig("a");
        var path = Path.Combine(root, Plans.PlanFeatures.FileName);
        Plans.PlanFeatures.Unknown.With(new Dictionary<string, bool> { [Plans.PlanFeatures.PowerPorts] = false }, DateTimeOffset.UtcNow).Save(path);
        Assert.That(Plans.PlanFeatures.Load(path).Has(Plans.PlanFeatures.PowerPorts), Is.False);

        var left = new AccountMemory(root).Forget("obs-2");

        Assert.Multiple(() => {
            Assert.That(left, Is.EqualTo(0));
            Assert.That(Plans.PlanFeatures.Load(path).Known, Is.False);
            Assert.That(Plans.PlanFeatures.Load(path).Has(Plans.PlanFeatures.PowerPorts), Is.True);
        });
    }

    [Test]
    public void OnlyTheAccountsOwnFilesGo() {
        FilledRig("a");
        var rig = Rig("a");
        // Kept: the PC's settings, what it measured of the equipment, and the lists "Move rejected subs" needs for its Undo.
        string[] kept = ["settings.json", "focus-history.json", "exposure-history.json", "field-stars.json", "lasting-reference.json",
            "power-baseline.json", "reject-moves.log", "history-imported.txt", "catalog.json", "night-manifests/2026-12-28.json"];
        foreach (var name in kept) {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(rig, name))!);
            File.WriteAllText(Path.Combine(rig, name), "kept");
        }
        // NINA's list of instructions was sent to the old account, not to the next: the note of that goes.
        File.WriteAllText(Path.Combine(rig, "catalog-hash.txt"), "abc");
        string[] beside = ["settings.json", "credential.bin", "launcher/launcher.json"];
        foreach (var name in beside) {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, name))!);
            File.WriteAllText(Path.Combine(root, name), "kept");
        }
        // Outside the plugin's folder: images, NINA's files, Target Scheduler's database.
        var outside = Path.Combine(root, "..", Path.GetFileName(root) + "-outside");
        Directory.CreateDirectory(outside);
        try {
            string[] others = ["M31_L_0001.fits", "schedulerdb.sqlite", "sequence.json"];
            foreach (var name in others) {
                File.WriteAllText(Path.Combine(outside, name), "kept");
            }

            new AccountMemory(root).Forget(null);

            Assert.Multiple(() => {
                foreach (var name in kept) {
                    Assert.That(File.Exists(Path.Combine(rig, name)) && File.ReadAllText(Path.Combine(rig, name)) == "kept", Is.True, name);
                }
                foreach (var name in beside) {
                    Assert.That(File.Exists(Path.Combine(root, name)), Is.True, name);
                }
                Assert.That(Directory.EnumerateFiles(outside).Count(), Is.EqualTo(others.Length));
                Assert.That(File.Exists(Path.Combine(rig, "catalog-hash.txt")), Is.False);
            });
        } finally {
            Directory.Delete(outside, recursive: true);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnAnswerWhoseAccountChangesDuringTheUploadsIsNotApplied(bool onlyBegun) {
        var outbox = new DurableOutbox(Path.Combine(Rig("a"), "outbox"));
        SyncEngine engine = null!;
        var slow = new SlowUploadTransport(() => {
            // The key goes first, then the files: either way the old answer is void from the first step on.
            if (onlyBegun) engine.BeginAccountChange(); else engine.ForgetAccount();
        });
        engine = new SyncEngine(outbox, slow, () => credential, () => new ClientInfo { RigId = "rig-1", RigName = "Pier 1", SetupId = "rig-1", RigRole = "main", PluginVersion = "2.5.8.0" });
        var commands = 0;
        var answers = 0;
        engine.CommandsReceived += (_, received) => commands += received.Count;
        engine.Answered += (_, _) => answers++;
        engine.Enqueue(new FrameItem { Id = "f1", Timestamp = DateTimeOffset.UtcNow, FileName = "M31_L_0001.fits", Thumbnail = new ThumbnailInfo { Width = 1, Height = 1, Bytes = 3 } }, [1, 2, 3]);

        await engine.FlushOnceAsync(CancellationToken.None);

        Assert.Multiple(() => {
            Assert.That(slow.Uploaded, Is.EqualTo(1), "the change came during the upload");
            Assert.That(commands, Is.EqualTo(0), "the old account's command does not run");
            Assert.That(answers, Is.EqualTo(0), "nor is anything else of its answer applied (plan, support ID)");
            Assert.That(engine.ObservatoryId, Is.Null);
            Assert.That(engine.Status.State, Is.Not.EqualTo(SyncState.Online));
        });
    }

    [Test]
    public async Task ACommandRunningAcrossAChangeOfAccountIsNotAnsweredToTheNext() {
        var outbox = new DurableOutbox(Path.Combine(Rig("a"), "outbox"));
        var engine = Engine(outbox);
        var executor = new CommandOnceTests.CountingExecutor();
        var parking = new TaskCompletionSource();
        executor.WhileParking = () => parking.Task;
        var processor = new CommandProcessor(executor, () => new HashSet<string> { CommandTypes.ParkMount }, Path.Combine(Rig("a"), "processed-commands.txt"));
        var now = DateTimeOffset.UtcNow;
        RemoteCommand Park(string id, int order) => new() { Id = id, RigId = "rig-1", Type = CommandTypes.ParkMount, IssuedAt = now.AddSeconds(order), ExpiresAt = now.AddMinutes(5) };
        Task<IReadOnlyList<CommandResultItem>> Run(int epoch, params RemoteCommand[] batch) =>
            processor.ProcessAsync(batch, CancellationToken.None, answer => engine.EnqueueFor(epoch, answer), () => engine.AccountEpoch == epoch);

        var old = Run(engine.AccountEpoch, Park("old-1", 0), Park("old-2", 1));
        Assert.That(executor.Parks, Is.EqualTo(1), "the first is running");
        engine.BeginAccountChange();
        engine.ForgetAccount();
        processor.Forget();
        parking.SetResult();

        Assert.That(await old, Is.Empty);
        Assert.Multiple(() => {
            Assert.That(executor.Parks, Is.EqualTo(1), "the old account's second command is not run");
            Assert.That(outbox.Count, Is.EqualTo(0), "no answer waits for the new account");
        });
        // An answer that slips past the check is still bound to its own account.
        engine.EnqueueFor(engine.AccountEpoch - 1, OutboxTests.Event("late"));
        Assert.That(outbox.Count, Is.EqualTo(0));

        await Run(engine.AccountEpoch, Park("new-1", 2));
        Assert.That((executor.Parks, outbox.Count), Is.EqualTo((2, 1)), "the new account's commands run and are answered as usual");
    }

    /// <summary>A server that asks for the picture and sends a command; something happens while the picture goes up.</summary>
    private sealed class SlowUploadTransport(Action whileUploading) : IApiTransport {
        public int Uploaded { get; private set; }

        public Task<ApiResult> PostJsonAsync(string path, string json, ApiCredential? credential, CancellationToken token) =>
            Task.FromResult(new ApiResult(200, $$"""
                {"observatoryId":"obs-1","uploads":[{"itemId":"f1","url":"https://example.invalid/f1"}],
                 "commands":[{"id":"c1","rigId":"rig-1","type":"parkMount","issuedAt":"{{DateTimeOffset.UtcNow:O}}","expiresAt":"{{DateTimeOffset.UtcNow.AddMinutes(5):O}}"}]}
                """));

        public Task<ApiResult> UploadBlobAsync(BlobUpload upload, string filePath, string contentType, CancellationToken token) {
            Uploaded++;
            whileUploading();
            return Task.FromResult(new ApiResult(200, null));
        }
    }

    /// <summary>Answers as the old account's server would, after the account changed while the request was on its way.</summary>
    private sealed class LateTransport(Action whileOnItsWay) : IApiTransport {
        public Task<ApiResult> PostJsonAsync(string path, string json, ApiCredential? credential, CancellationToken token) {
            whileOnItsWay();
            return Task.FromResult(new ApiResult(200, """{"observatoryId":"obs-1"}"""));
        }

        public Task<ApiResult> UploadBlobAsync(BlobUpload upload, string filePath, string contentType, CancellationToken token) =>
            Task.FromResult(new ApiResult(200, null));
    }
}

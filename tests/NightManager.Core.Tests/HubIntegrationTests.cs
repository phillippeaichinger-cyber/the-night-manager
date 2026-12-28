using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Live;
using NightManager.Core.Outbox;
using NightManager.Core.Security;
using NightManager.Core.Sync;
using NightManager.HubSoak;

namespace NightManager.Core.Tests;

/// <summary>
/// The real <see cref="HubLink"/> (a real WebSocket, the real request signer) against the real hub, started on this
/// PC from its repository with a credential made for the run. Skipped, with the reason, on a machine without the
/// hub's repository or cargo.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("HubIntegration")]
public class HubIntegrationTests {
    private static readonly DateTimeOffset Old = DateTimeOffset.UtcNow.AddMinutes(-30);
    private LocalHub? hub;
    private string? whyNot;
    private string root = null!;

    [OneTimeSetUp]
    public void StartHub() {
        hub = LocalHub.TryStart(out whyNot, TestContext.Progress.WriteLine);
        if (hub is null) {
            TestContext.Progress.WriteLine("Hub integration tests skipped: " + whyNot);
        }
    }

    [OneTimeTearDown]
    public void StopHub() => hub?.Dispose();

    [SetUp]
    public void SetUp() {
        if (hub is null) {
            Assert.Ignore("Hub integration tests skipped: " + whyNot);
        }
        if (!hub.Running) {
            hub.Start();
        }
        root = Path.Combine(Path.GetTempPath(), "nm-hubint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    [TearDown]
    public void TearDown() {
        if (root is not null && Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private static ObservatorySnapshot Snap(double temp, bool rotator = false, bool guiding = true) => new() {
        Activity = new NinaActivity { State = ActivityStates.Imaging, Headline = "Imaging M 31", Detail = "Ha 300 s" },
        Sequence = new SequenceState { Running = true, TargetName = "M 31" },
        Camera = new CameraState { Connected = true, State = "exposing", Temperature = temp, CoolerPower = 41 },
        Mount = new MountState { Connected = true, RightAscension = 0.7123, Declination = 41.269, Altitude = 55.2, Azimuth = 120.4, Tracking = true },
        Guider = new GuiderState { Connected = true, State = guiding ? "guiding" : "stopped", RmsTotal = 0.61, RmsRa = 0.4, RmsDec = 0.46, PixelScale = 1.29 },
        Rotator = rotator ? new RotatorState { Connected = true, Position = 181.5 } : null,
        Safety = new SafetyState { Connected = true, IsSafe = true },
    };

    /// <summary>The sections a phone should hold for this snapshot (devices that aren't there have no section).</summary>
    private static Dictionary<string, string> Expected(ObservatorySnapshot snapshot) =>
        LiveTelemetry.Sections(snapshot).Where(s => s.Section is not null).ToDictionary(s => s.Key, s => JsonNode.Parse(s.Section!.ToJsonString())!.ToJsonString());

    private static async Task<bool> Until(Func<bool> condition, double seconds = 15) {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until) {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    /// <summary>One rig as the plugin wires it: the link, its outbox with the hub's copy, the night log, the command executor.</summary>
    private sealed class TestRig : IAsyncDisposable {
        private readonly CancellationTokenSource stop = new();
        private Task? running;

        public TestRig(LocalHub hub, string root, ApiCredential? credential = null, TimeProvider? commandClock = null) {
            Outbox = new DurableOutbox(Path.Combine(root, "outbox-" + RigId));
            HubQueue = Outbox.AddDestination("hub", () => Allowed);
            Processor = new CommandProcessor(Executor, () => new HashSet<string> { CommandTypes.ParkMount }, Path.Combine(root, RigId + "-commands.txt"), commandClock);
            Link = new HubLink(new HubLinkOptions {
                HubUrl = hub.Url, RigId = RigId, Credential = () => credential ?? hub.Credential, Snapshot = () => Snapshot,
                Allowed = () => Allowed, GuidingAllowed = () => Guiding, NightLog = () => Night, Records = HubQueue, OnCommand = OnCommand,
            }, log: Log);
        }

        public string RigId { get; } = "T" + Guid.NewGuid().ToString("N")[..12];
        public volatile ObservatorySnapshot? Snapshot = Snap(-10);
        public volatile bool Allowed = true;
        public volatile bool Guiding = true;
        public NightLog Night { get; } = new(null);
        public DurableOutbox Outbox { get; }
        public DestinationQueue HubQueue { get; }
        public CommandOnceTests.CountingExecutor Executor { get; } = new();
        public CommandProcessor Processor { get; }
        public List<CommandResultItem> Results { get; } = [];
        public List<string> HubCommands { get; } = [];
        public HubLinkTests.RecordingLog Log { get; } = new();
        public HubLink Link { get; }

        public void Start() => running = Task.Run(() => Link.RunAsync(stop.Token));

        /// <summary>The plugin's command path: the same executor whichever way a command came; results go out through the outbox.</summary>
        public void Handle(RemoteCommand command) => _ = Task.Run(async () => {
            var results = await Processor.ProcessAsync([command], stop.Token);
            lock (Results) Results.AddRange(results);
            foreach (var result in results) Outbox.Enqueue(result);
        });

        private bool OnCommand(RemoteCommand command) {
            lock (HubCommands) HubCommands.Add(command.Id);
            Handle(command);
            return true;
        }

        public async ValueTask DisposeAsync() {
            stop.Cancel();
            if (running is not null) {
                try {
                    await running.WaitAsync(TimeSpan.FromSeconds(5));
                } catch (Exception) {
                }
            }
            stop.Dispose();
        }
    }

    private TestWatcher Watch(TestRig rig) {
        var watcher = new TestWatcher(hub!.Url, () => hub.MintToken(), LocalHub.ObservatoryId, rig.RigId);
        watcher.Start();
        return watcher;
    }

    [Test]
    public async Task It_connects_with_the_plugins_signature_and_a_wrong_secret_is_refused() {
        await using var rig = new TestRig(hub!, root);
        rig.Start();
        Assert.That(await Until(() => rig.Link.IsConnected), Is.True, "the hub took the unchanged request signer's headers");
        Assert.That(await Until(() => rig.Link.Stats.FullSnapshotsSent == 1), Is.True);
        JsonObject? state = null;
        Assert.That(await Until(() => (state = hub!.StateAsync(rig.RigId).GetAwaiter().GetResult())?["seq"]?.GetValue<long>() >= 1), Is.True);
        Assert.Multiple(() => {
            Assert.That(state!["online"]!.GetValue<bool>(), Is.True);
            Assert.That(state["d"]!["cam"]!["tmp"]!.GetValue<double>(), Is.EqualTo(-10));
            Assert.That(rig.Log.Lines.Count(l => l.Level == "Info" && l.Message.StartsWith("Hub link connected")), Is.EqualTo(1));
            Assert.That(rig.Log.Lines.Any(l => l.Level is "Warning" or "Error"), Is.False);
        });

        // The same key id with another secret: HTTP 401 before any socket; said once, nothing sent.
        ApiCredential.TryParse($"nm2_{hub!.Credential.KeyId}_{new string('x', 43)}", out var forged);
        await using var intruder = new TestRig(hub, root, forged);
        intruder.Start();
        Assert.That(await Until(() => intruder.Link.Stats.ConnectAttempts >= 1 && intruder.Log.Lines.Any(l => l.Level == "Warning"), 10), Is.True);
        await Task.Delay(500);
        Assert.Multiple(() => {
            Assert.That(intruder.Link.IsConnected, Is.False);
            Assert.That(intruder.Log.Lines.Single(l => l.Level == "Warning").Message, Does.Contain("HTTP 401"));
            Assert.That(intruder.Link.Stats.ConnectAttempts, Is.EqualTo(1), "401: tried again only after a minute");
            Assert.That(hub.StateAsync(intruder.RigId).GetAwaiter().GetResult(), Is.Null, "the hub never heard of that rig");
        });
    }

    [Test]
    public async Task A_watcher_gets_the_state_then_deltas_and_holds_the_same_merged_state_as_the_rig() {
        await using var rig = new TestRig(hub!, root);
        for (var s = 300; s > 0; s -= 2) rig.Night.Add(new LiveGuideStep(DateTimeOffset.UtcNow.AddSeconds(-s), 0.3, -0.2, 12, -4));
        await using var early = Watch(rig);
        Assert.That(await early.WaitAsync(() => early.Subscribed), Is.True);
        rig.Start();
        Assert.That(await early.WaitAsync(() => early.Tels >= 1), Is.True);
        Assert.That(early.Telemetry[0]["t"]!.GetValue<string>(), Is.EqualTo("state"), "the first thing about a rig is its state");
        Assert.That(early.Telemetry[1]["full"]!.GetValue<bool>(), Is.True, "then the rig's full snapshot");
        Assert.That(early.Capture.Steps, Has.Count.EqualTo(150), "with the backfill, passed on as guide steps");

        // A run of changes: values, a device appearing and going, guide steps. Nobody has to be watching for them to go.
        var steps = 0;
        for (var i = 1; i <= 6; i++) {
            rig.Snapshot = Snap(-10 + i * 0.5, rotator: i is >= 2 and <= 4, guiding: i != 5);
            rig.Link.AddGuideStep(new LiveGuideStep(DateTimeOffset.UtcNow, 0.1 * i, -0.05 * i, i, -i));
            steps++;
            await Task.Delay(1100);
        }
        var last = rig.Snapshot!;
        Assert.That(await early.WaitAsync(() => early.Capture.Sections.TryGetValue("cam", out var cam) && cam == Expected(last)["cam"]), Is.True);
        Assert.Multiple(() => {
            Assert.That(early.Capture.Sections, Is.EqualTo(Expected(last)), "merged section by section, the rotator gone again");
            Assert.That(early.Capture.History["rot"], Is.EqualTo(new[] { "null", "{\"pos\":181.5}", "null" }), "not there, it appeared, then went (null removes a section)");
            Assert.That(early.Capture.Steps, Has.Count.EqualTo(150 + steps));
            Assert.That(early.Gaps, Is.EqualTo(0));
            Assert.That(early.TelBeforeState, Is.EqualTo(0));
            Assert.That(early.Tels, Is.EqualTo(rig.Link.Stats.TelemetrySent), "every update the plugin sent, once");
            Assert.That(early.FullTels, Is.EqualTo(1));
        });
        Assert.That(await Until(() => rig.Link.Watchers == 1, 5), Is.True, "the hub tells the rig how many watch");

        // A phone that opens the app now gets the same state in one message, with the recent guiding.
        await using var late = Watch(rig);
        Assert.That(await late.WaitAsync(() => late.States >= 1), Is.True);
        Assert.Multiple(() => {
            Assert.That(late.Capture.Sections, Is.EqualTo(Expected(last)));
            Assert.That(late.Capture.Steps, Is.EquivalentTo(early.Capture.Steps));
            Assert.That(late.Online, Is.True);
        });
        Assert.That(await Until(() => rig.Link.Watchers == 2, 5), Is.True);

        // Sequence numbers continue for both; the keep-alive carries only the rig's clock.
        rig.Snapshot = Snap(-3);
        Assert.That(await late.WaitAsync(() => late.Tels >= 1 && early.LastSeq == late.LastSeq), Is.True);
        Assert.That(late.Gaps + early.Gaps, Is.EqualTo(0));
    }

    [Test]
    public async Task A_hub_restart_mid_stream_gives_a_fresh_full_state_and_no_record_twice() {
        await using var rig = new TestRig(hub!, root);
        await using var watcher = Watch(rig);
        rig.Start();
        Assert.That(await Until(() => rig.Link.IsConnected), Is.True);
        rig.Outbox.Enqueue(OutboxTests.Event("before1"));
        rig.Outbox.Enqueue(OutboxTests.Event("before2"));
        Assert.That(await Until(() => rig.HubQueue.Count == 0), Is.True, "both acknowledged by the first hub");
        Assert.That(await watcher.WaitAsync(() => watcher.Records.Count == 2), Is.True);

        // The hub goes (it says bye first), stays away for a moment, and comes back with nothing in memory.
        hub!.Stop(graceful: true);
        Assert.That(await Until(() => !rig.Link.IsConnected, 10), Is.True);
        rig.Outbox.Enqueue(OutboxTests.Event("during"));
        rig.Snapshot = Snap(-7.5, rotator: true);
        await Task.Delay(1500);
        Assert.That(rig.HubQueue.Count, Is.EqualTo(1), "kept on disk while the hub is away");
        Assert.That(rig.Outbox.Count, Is.EqualTo(3), "ingest's queue is its own: nothing of it was touched by the hub going");
        hub.Start();

        Assert.That(await Until(() => rig.Link.IsConnected && rig.Link.Stats.FullSnapshotsSent == 2, 60), Is.True, "reconnected by itself and sent the full state again");
        Assert.That(await Until(() => rig.HubQueue.Count == 0, 15), Is.True);
        rig.Outbox.Enqueue(OutboxTests.Event("after"));
        Assert.That(await Until(() => rig.HubQueue.Count == 0 && rig.Link.Stats.RecordsAcked == 4, 15), Is.True);

        Assert.That(await watcher.WaitAsync(() => watcher.Connections >= 2 && watcher.Subscribed && watcher.Capture.Sections.ContainsKey("rot"), 20), Is.True);
        var stored = await watcher.StoredRecordsAsync();
        Assert.Multiple(() => {
            Assert.That(watcher.Capture.Sections, Is.EqualTo(Expected(rig.Snapshot!)), "the state after the restart is the rig's current one");
            Assert.That(watcher.Epochs, Is.EqualTo(2), "a new hub epoch: sequence numbers started again");
            Assert.That(watcher.Gaps, Is.EqualTo(0));
            Assert.That(stored.Select(r => r["id"]!.GetValue<string>()), Is.EqualTo(new[] { "during", "after" }),
                "what was acknowledged before the restart is never sent again; what waited is stored once");
            Assert.That(rig.Link.Stats.RecordsSent, Is.EqualTo(4), "four records, four sends");
            Assert.That(rig.Link.Stats.RecordsDuplicate, Is.EqualTo(0));
            Assert.That(rig.Link.Stats.Connects, Is.EqualTo(2));
            Assert.That(rig.Log.Lines.Count(l => l.Message.StartsWith("Hub link lost")), Is.EqualTo(1), "one line when it went");
            Assert.That(rig.Log.Lines.Count(l => l.Message.StartsWith("Hub link back")), Is.EqualTo(1), "one when it came back");
            Assert.That(rig.Log.Lines.Count(l => l.Level is "Warning" or "Error"), Is.EqualTo(0), "an announced restart is not a fault");
        });
    }

    [Test]
    public async Task A_command_over_the_hub_runs_once_even_when_the_check_in_delivers_it_too() {
        await using var rig = new TestRig(hub!, root);
        await using var watcher = Watch(rig);
        rig.Start();
        Assert.That(await Until(() => rig.Link.IsConnected && watcher.Subscribed), Is.True);

        // The backend hands the command to the hub and, as during dual-send, also puts it in the check-in answer.
        var id = "cmd-" + Guid.NewGuid().ToString("N")[..8];
        var now = DateTimeOffset.UtcNow;
        var transport = new SyncEngineTests.FakeTransport { RespondOkForever = true };
        var engine = new SyncEngine(rig.Outbox, transport, () => hub!.Credential,
            () => new ClientInfo { RigId = rig.RigId, SetupId = rig.RigId, RigRole = "main", PluginVersion = "2.5.0.0" });
        engine.CommandsReceived += (_, received) => {
            foreach (var command in received) rig.Handle(command);
        };
        transport.NextResponses.Enqueue(new ApiResult(200, NmJson.Serialize(new IngestResponse {
            ObservatoryId = LocalHub.ObservatoryId,
            Commands = [new RemoteCommand { Id = id, Type = CommandTypes.ParkMount, RigId = rig.RigId, IssuedAt = now, ExpiresAt = now.AddMinutes(5), IssuedBy = "ann@example.org" }],
        })));
        engine.UpdateSnapshot(rig.Snapshot!);
        var (status, body) = await hub!.IssueCommandAsync(rig.RigId, id, CommandTypes.ParkMount, ttlSeconds: 300);
        Assert.That(status, Is.EqualTo(200), body);
        await engine.FlushOnceAsync(CancellationToken.None);

        Assert.That(await Until(() => rig.HubCommands.Contains(id) && rig.Results.Count == 1), Is.True);
        Assert.That(await Until(() => hub.CommandAsync(rig.RigId, id).GetAwaiter().GetResult()?["st"]?.GetValue<string>() == "done"), Is.True,
            "the result reached the hub as a record and finished the command");
        await engine.FlushOnceAsync(CancellationToken.None);
        await Task.Delay(300);
        var statuses = watcher.CommandStatuses.Where(s => s["id"]!.GetValue<string>() == id).Select(s => s["st"]!.GetValue<string>()).ToList();
        var toIngest = transport.Requests.Select(r => JsonNode.Parse(r.Json)!["items"]!.AsArray()).SelectMany(items => items)
            .Where(item => item!["type"]!.GetValue<string>() == "commandResult").ToList();
        Assert.Multiple(() => {
            Assert.That(rig.Executor.Parks, Is.EqualTo(1), "the mount parked once");
            Assert.That(rig.Results.Single().Outcome, Is.EqualTo(CommandOutcomes.Executed));
            Assert.That(statuses, Does.Contain("received").And.Contain("done"), "the phone sees received, then the result");
            Assert.That(statuses.Count(s => s == "done"), Is.EqualTo(1));
            Assert.That(toIngest, Has.Count.EqualTo(1), "and the server gets the one result the usual way");
            Assert.That(toIngest[0]!["commandId"]!.GetValue<string>(), Is.EqualTo(id));
            Assert.That(rig.Processor.Seen(id), Is.True);
        });

        // The hub's copy again after a reconnect (its ack was lost, say) would still not run it: the id is on disk.
        var again = await rig.Processor.ProcessAsync([new RemoteCommand { Id = id, Type = CommandTypes.ParkMount, RigId = rig.RigId, IssuedAt = now, ExpiresAt = now.AddMinutes(5) }], default);
        Assert.That(again, Is.Empty);
        Assert.That(rig.Executor.Parks, Is.EqualTo(1));
    }

    [Test]
    public async Task A_command_that_has_expired_when_the_rig_takes_it_is_reported_expired_not_run() {
        // The rig's command clock is ten minutes ahead of the hub's: the command is past its expiry when it arrives.
        var ahead = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(10));
        await using var rig = new TestRig(hub!, root, commandClock: ahead);
        rig.Start();
        Assert.That(await Until(() => rig.Link.IsConnected), Is.True);
        var id = "late-" + Guid.NewGuid().ToString("N")[..8];
        Assert.That((await hub!.IssueCommandAsync(rig.RigId, id, CommandTypes.ParkMount, ttlSeconds: 120)).Status, Is.EqualTo(200));
        Assert.That(await Until(() => rig.Results.Count == 1), Is.True);
        Assert.That(await Until(() => hub.CommandAsync(rig.RigId, id).GetAwaiter().GetResult()?["st"]?.GetValue<string>() == "expired"), Is.True);
        Assert.Multiple(() => {
            Assert.That(rig.Results.Single().Outcome, Is.EqualTo(CommandOutcomes.Expired));
            Assert.That(rig.Executor.Parks, Is.EqualTo(0));
            Assert.That(rig.Link.Stats.CommandsAcked, Is.EqualTo(1), "taken off the hub's hands all the same");
        });
    }

    [Test]
    public async Task Records_are_stored_by_the_hub_before_they_leave_the_hubs_queue_and_ingest_keeps_its_own() {
        await using var rig = new TestRig(hub!, root);
        await using var watcher = Watch(rig);
        rig.Start();
        Assert.That(await Until(() => rig.Link.IsConnected && watcher.Subscribed), Is.True);

        var frame = new FrameItem { Id = Guid.NewGuid().ToString("N"), Timestamp = DateTimeOffset.UtcNow, FileName = "M31_Ha_0001.fits", ImageType = "LIGHT", Filter = "Ha", ExposureSeconds = 300, Hfr = 2.31 };
        var note = OutboxTests.Event(Guid.NewGuid().ToString("N"), "a \"quoted\" message, ünïcode and a\nnew line", Severity.Warning);
        rig.Outbox.Enqueue(frame, [1, 2, 3]);
        rig.Outbox.Enqueue(note);
        Assert.That(await Until(() => rig.HubQueue.Count == 0), Is.True);
        Assert.That(await watcher.WaitAsync(() => watcher.Records.Count == 2), Is.True, "stored records are pushed to phones");

        var stored = await watcher.StoredRecordsAsync();
        var asIngestTakesIt = rig.Outbox.Peek(10, long.MaxValue).ToDictionary(e => e.Item.Id, e => JsonNode.Parse(NmJson.Serialize<IngestItem>(e.Item))!);
        Assert.Multiple(() => {
            // (Two records sent back to back may be stored in either order: the hub stores each on its own task.)
            Assert.That(stored.Select(r => (r["id"]!.GetValue<string>(), r["k"]!.GetValue<string>())), Is.EquivalentTo(new[] { (frame.Id, "frame"), (note.Id, "event") }));
            foreach (var record in stored) {
                Assert.That(JsonNode.DeepEquals(record["d"], asIngestTakesIt[record["id"]!.GetValue<string>()]), Is.True, "the hub holds the item exactly as ingest takes it");
            }
            Assert.That(rig.Outbox.Count, Is.EqualTo(2), "acknowledged by the hub; still queued for ingest, with the picture");
            Assert.That(rig.Outbox.Peek(10, long.MaxValue)[0].BlobPath, Is.Not.Null);
            Assert.That((rig.Link.Stats.RecordsSent, rig.Link.Stats.RecordsAcked, rig.Link.Stats.RecordsDuplicate), Is.EqualTo((2L, 2L, 0L)));
        });

        // An acknowledgement that got lost: the record goes again and the hub says "had it" (also a success).
        rig.HubQueue.Add(note.Id, "event", NmJson.Serialize<IngestItem>(note));
        Assert.That(await Until(() => rig.HubQueue.Count == 0 && rig.Link.Stats.RecordsDuplicate == 1), Is.True);
        Assert.That(await watcher.StoredRecordsAsync(), Has.Count.EqualTo(2), "stored once");
        Assert.That(watcher.Records, Has.Count.EqualTo(2), "and pushed to phones once");
    }

    [Test]
    public async Task Recent_dithers_pass_through_the_hub_inside_the_guider_section() {
        await using var rig = new TestRig(hub!, root);
        var from = DateTimeOffset.UtcNow.AddSeconds(-90);
        var to = from.AddSeconds(14);
        rig.Night.Dithered(from, to);
        var expected = $"[[{from.ToUnixTimeMilliseconds()},{to.ToUnixTimeMilliseconds()}]]";
        await using var watcher = Watch(rig);
        Assert.That(await watcher.WaitAsync(() => watcher.Subscribed), Is.True);
        rig.Start();
        Assert.That(await watcher.WaitAsync(() => watcher.Capture.Sections.ContainsKey("gd")), Is.True);
        Assert.That(JsonNode.Parse(watcher.Capture.Sections["gd"])!["dz"]!.ToJsonString(), Is.EqualTo(expected), "the first (full) update has it");

        // A second dither while watched: the section goes again with both, oldest first.
        var from2 = DateTimeOffset.UtcNow.AddSeconds(-10);
        var to2 = from2.AddSeconds(8);
        rig.Night.Dithered(from2, to2);
        var both = $"[[{from.ToUnixTimeMilliseconds()},{to.ToUnixTimeMilliseconds()}],[{from2.ToUnixTimeMilliseconds()},{to2.ToUnixTimeMilliseconds()}]]";
        Assert.That(await watcher.WaitAsync(() => JsonNode.Parse(watcher.Capture.Sections["gd"])!["dz"]?.ToJsonString() == both, 10), Is.True);

        // Someone joining later gets it from the hub's stored state, unchanged.
        await using var late = Watch(rig);
        Assert.That(await late.WaitAsync(() => late.States >= 1 && late.Capture.Sections.ContainsKey("gd")), Is.True);
        Assert.That(JsonNode.Parse(late.Capture.Sections["gd"])!["dz"]!.ToJsonString(), Is.EqualTo(both));
    }

    [Test]
    public async Task With_the_guide_graph_off_no_steps_no_backfill_and_no_night_blocks_reach_the_hub() {
        await using var rig = new TestRig(hub!, root) { Guiding = false };
        for (var s = 1500; s > 0; s -= 2) rig.Night.Add(new LiveGuideStep(Old.AddSeconds(-s), 0.3, -0.2, 12, -4));
        for (var s = 120; s > 0; s -= 2) rig.Night.Add(new LiveGuideStep(DateTimeOffset.UtcNow.AddSeconds(-s), 0.3, -0.2, 12, -4));
        rig.Night.Dithered(DateTimeOffset.UtcNow.AddSeconds(-60), DateTimeOffset.UtcNow.AddSeconds(-45));
        await using var watcher = Watch(rig);
        Assert.That(await watcher.WaitAsync(() => watcher.Subscribed), Is.True);
        rig.Start();
        Assert.That(await watcher.WaitAsync(() => watcher.Tels >= 1), Is.True);
        for (var i = 0; i < 3; i++) {
            rig.Link.AddGuideStep(new LiveGuideStep(DateTimeOffset.UtcNow, 0.2, 0.1, 3, 1));
            rig.Snapshot = Snap(-9 + i);
            await Task.Delay(1100);
        }
        await using var late = Watch(rig);
        Assert.That(await late.WaitAsync(() => late.States >= 1), Is.True);
        Assert.Multiple(() => {
            Assert.That(watcher.Tels, Is.GreaterThanOrEqualTo(3));
            Assert.That(watcher.Telemetry.Concat(late.Telemetry).Any(m => m["d"]!.AsObject().ContainsKey("gs") || m["d"]!.AsObject().ContainsKey("gh")), Is.False);
            Assert.That(watcher.Capture.Steps, Is.Empty);
            Assert.That(late.Capture.Steps, Is.Empty, "the hub's own 15-minute ring is empty too");
            Assert.That(watcher.Capture.Sections.ContainsKey("gd"), Is.True, "the guider's section (state, RMS) is not a guide step: it still goes");
            Assert.That(watcher.Capture.Sections["gd"], Does.Not.Contain("\"dz\""), "but without the dithers: they are guide data");
        });
        Assert.That(await late.NightBlocksAsync(), Is.Empty);

        // Ticked again: from now on steps go, and the finished blocks follow.
        rig.Guiding = true;
        rig.Link.AddGuideStep(new LiveGuideStep(DateTimeOffset.UtcNow, 0.2, 0.1, 3, 1));
        Assert.That(await watcher.WaitAsync(() => watcher.Capture.Steps.Count == 1, 5), Is.True);
        Assert.That(await Until(() => rig.Link.Stats.NightBlocksAcked >= 2, 10), Is.True);
    }

    [Test]
    public async Task Night_blocks_reach_the_hub_as_the_night_log_builds_them_and_only_once() {
        await using var rig = new TestRig(hub!, root);
        // Forty minutes of guiding that ended a quarter of an hour ago, with a dither and a minute's readings.
        var from = DateTimeOffset.UtcNow.AddMinutes(-55);
        for (var s = 0; s < 40 * 60; s += 2) rig.Night.Add(new LiveGuideStep(from.AddSeconds(s), 0.3, -0.2, 12, -4));
        rig.Night.Dithered(from.AddMinutes(12), from.AddMinutes(12).AddSeconds(9));
        rig.Night.AddSample(from.AddMinutes(13), NightLog.SampleFrom(rig.Snapshot!));
        await using var watcher = Watch(rig);
        rig.Start();
        Assert.That(await Until(() => rig.Link.Stats.NightBlocksAcked >= 4, 15), Is.True);

        rig.Night.CloudHas([], "expected");
        var expected = rig.Night.DueBlocks(DateTimeOffset.UtcNow, "arcsec", 100, "expected", removeOld: false)!;
        var held = await watcher.NightBlocksAsync();
        Assert.Multiple(() => {
            Assert.That(held.Keys, Is.EqualTo(expected.Select(p => p.Key)));
            foreach (var (key, block) in expected) {
                Assert.That(JsonNode.DeepEquals(JsonNode.Parse(held[key].ToJsonString()), JsonNode.Parse(block!.ToJsonString())), Is.True, $"block {key}");
            }
            Assert.That(held.Values.Any(b => b["d"] is not null) && held.Values.Any(b => b["m"] is not null), Is.True, "dithers and minute readings travel in the blocks");
            Assert.That(rig.Link.Stats.NightBlocksAcked, Is.EqualTo(expected.Count), "each block once");
            Assert.That(rig.Night.Knows(NightLog.Firebase), Is.False, "what Firebase holds is tracked apart and was never touched");
        });
    }

    [Test]
    public async Task With_live_updates_off_the_hub_never_hears_from_the_rig_and_switching_off_closes_the_socket() {
        await using var rig = new TestRig(hub!, root) { Allowed = false };
        await using var watcher = Watch(rig);
        rig.Start();
        rig.Outbox.Enqueue(OutboxTests.Event("quiet"));
        await Task.Delay(2500);
        Assert.Multiple(() => {
            Assert.That(rig.Link.Stats.ConnectAttempts, Is.EqualTo(0), "no socket at all");
            Assert.That(rig.HubQueue.Count, Is.EqualTo(0), "and no record is copied for the hub");
            Assert.That(rig.Outbox.Count, Is.EqualTo(1), "ingest gets it as always");
            Assert.That(watcher.Online, Is.Not.True);
        });

        rig.Allowed = true;
        Assert.That(await watcher.WaitAsync(() => watcher.Online == true && watcher.Tels >= 1, 10), Is.True);
        rig.Allowed = false;
        Assert.That(await watcher.WaitAsync(() => watcher.Online == false, 5), Is.True, "the socket was closed, so phones see it at once");
        Assert.That(watcher.Presence.Last()["reason"]!.GetValue<string>(), Is.EqualTo("closed"));
        var attempts = rig.Link.Stats.ConnectAttempts;
        await Task.Delay(2500);
        Assert.That(rig.Link.Stats.ConnectAttempts, Is.EqualTo(attempts));
        Assert.That(rig.Log.Lines.Any(l => l.Level is "Warning" or "Error"), Is.False);
    }
}

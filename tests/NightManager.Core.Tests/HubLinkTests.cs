using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Live;
using NightManager.Core.Logging;
using NightManager.Core.Outbox;
using NightManager.Core.Security;

namespace NightManager.Core.Tests;

/// <summary>
/// <see cref="HubLink"/> against a scripted hub and a clock the test moves: what it sends after hello, how it paces,
/// what it does when the hub is down, slow, restarting or says no.
/// </summary>
public class HubLinkTests {
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 21, 0, 0, TimeSpan.Zero);

    private FakeTimeProvider time = null!;
    private ScriptedHub hubSide = null!;
    private RecordingLog log = null!;
    private CancellationTokenSource stop = null!;
    private Task? running;
    private string root = null!;
    private ObservatorySnapshot? snapshot;
    private bool allowed, guiding, lowBandwidth;
    private NightLog? night;
    private DestinationQueue? records;
    private List<RemoteCommand> commands = null!;
    private Func<RemoteCommand, bool>? onCommand;
    private double random;

    [SetUp]
    public void SetUp() {
        time = new FakeTimeProvider(T0);
        hubSide = new ScriptedHub(time);
        log = new RecordingLog();
        stop = new CancellationTokenSource();
        root = Path.Combine(Path.GetTempPath(), "nm-hublink-" + Guid.NewGuid().ToString("N"));
        snapshot = LivePublisherTests.Snap(-10);
        allowed = true;
        guiding = true;
        lowBandwidth = false;
        night = null;
        records = null;
        commands = [];
        onCommand = null;
        random = 0.5;
    }

    [TearDown]
    public async Task TearDown() {
        stop.Cancel();
        if (running is not null) {
            // The goodbye waits on the test's clock: keep it moving until the link has gone.
            for (var i = 0; i < 400 && !running.IsCompleted; i++) {
                time.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(2);
            }
            Assert.That(running.IsCompleted, Is.True, "the link stops when asked");
        }
        stop.Dispose();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private HubLink Start(string rigId = "Main") {
        ApiCredential.TryParse("nm2_KeyAaaaa12345678_secretAsecretAsecretAsecretAsecretAsecretA0", out var credential);
        var link = new HubLink(new HubLinkOptions {
            HubUrl = HubAddress.Base("wss://hub.example.org")!,
            RigId = rigId,
            Credential = () => credential,
            Snapshot = () => snapshot,
            Allowed = () => allowed,
            GuidingAllowed = () => guiding,
            LowBandwidth = () => lowBandwidth,
            NightLog = () => night,
            Records = records,
            OnCommand = command => {
                lock (commands) commands.Add(command);
                return onCommand?.Invoke(command) ?? true;
            },
        }, hubSide, time, log, () => random);
        running = Task.Run(() => link.RunAsync(stop.Token));
        return link;
    }

    /// <summary>Moves the clock in small steps (letting the link's loops run in between) until the condition holds.</summary>
    private async Task<bool> Until(Func<bool> condition, double seconds = 30, double stepMs = 200) {
        for (var elapsed = 0.0; elapsed < seconds * 1000; elapsed += stepMs) {
            for (var i = 0; i < 4; i++) {
                if (condition()) return true;
                await Task.Delay(1);
            }
            time.Advance(TimeSpan.FromMilliseconds(stepMs));
        }
        await Task.Delay(5);
        return condition();
    }

    private Task Pass(double seconds, double stepMs = 200) => Until(() => false, seconds, stepMs);

    private DestinationQueue Queue() => new("hub", Path.Combine(root, "dest-hub"));

    // MARK: Connecting

    [Test]
    public async Task It_connects_signed_and_sends_the_full_state_with_the_backfill_then_changes() {
        night = new NightLog(null);
        for (var s = 600; s > 0; s -= 2) night.Add(new LiveGuideStep(T0.AddSeconds(-s), 0.3, -0.2, 12, -4));
        var link = Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);

        var attempt = hubSide.Attempts.Single();
        var expected = RequestSigner.ComputeSignature("secretAsecretAsecretAsecretAsecretAsecretA0", "GET", "/rig/Main", attempt.Headers.Timestamp, ReadOnlySpan<byte>.Empty);
        Assert.Multiple(() => {
            Assert.That(attempt.Uri.ToString(), Is.EqualTo("wss://hub.example.org/rig/Main?v=1"));
            Assert.That(attempt.Headers.KeyId, Is.EqualTo("KeyAaaaa12345678"));
            Assert.That(attempt.Headers.Signature, Is.EqualTo(expected), "the unchanged request signer over GET /rig/{rigId} and an empty body");
            Assert.That(link.IsConnected, Is.True);
            Assert.That(link.Watchers, Is.EqualTo(0));
        });

        var first = hubSide.Sent("tel")[0];
        Assert.Multiple(() => {
            Assert.That(first["full"]!.GetValue<bool>(), Is.True, "after every connect: one full snapshot before any delta");
            Assert.That(first["d"]!["cam"]!["tmp"]!.GetValue<double>(), Is.EqualTo(-10));
            Assert.That(first["d"]!.AsObject().ContainsKey("rot"), Is.True, "absent devices are in the full state as null");
            Assert.That(first["d"]!["gh"]!.AsArray(), Has.Count.EqualTo(300), "the last 15 minutes of guide steps");
            Assert.That(first["d"]!["t"]!.GetValue<long>(), Is.EqualTo(T0.ToUnixTimeMilliseconds()).Within(2000));
        });

        // A change and a guide step go as a delta within a second or two, nobody watching.
        snapshot = LivePublisherTests.Snap(-9.5);
        link.AddGuideStep(new LiveGuideStep(time.GetUtcNow(), 0.11, -0.07, 5, 0));
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 2, 5), Is.True);
        var delta = hubSide.Sent("tel")[1];
        Assert.Multiple(() => {
            Assert.That(delta.ContainsKey("full"), Is.False);
            Assert.That(delta["d"]!.AsObject().Select(p => p.Key), Is.EquivalentTo(new[] { "cam", "gs", "t" }));
            Assert.That(delta["d"]!["gs"]![0]![1]!.GetValue<double>(), Is.EqualTo(0.11));
        });

        // Nothing changes: a keep-alive every ten seconds, and nothing else.
        var before = hubSide.Sent("tel").Count;
        await Pass(25);
        var quiet = hubSide.Sent("tel").Skip(before).ToList();
        Assert.That(quiet, Has.Count.InRange(2, 3));
        Assert.That(quiet.All(m => m["d"]!.AsObject().Count == 1 && m["d"]!.AsObject().ContainsKey("t")), Is.True);
        Assert.That(link.Stats.FullSnapshotsSent, Is.EqualTo(1));
    }

    [Test]
    public async Task Resync_or_need_full_gets_a_full_state_again() {
        Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);
        hubSide.Current.FromHub("""{"v":1,"t":"resync"}""");
        Assert.That(await Until(() => hubSide.Sent("tel").Count(m => m["full"] is not null) >= 2, 5), Is.True);
        hubSide.Current.FromHub("""{"v":1,"t":"err","code":"need_full","msg":"a delta arrived before any full snapshot","re":"tel"}""");
        Assert.That(await Until(() => hubSide.Sent("tel").Count(m => m["full"] is not null) >= 3, 5), Is.True);
    }

    // MARK: Settings

    [Test]
    public async Task With_live_updates_off_there_is_no_socket_at_all() {
        allowed = false;
        records = Queue();
        var link = Start();
        await Pass(120, 1000);
        Assert.That(hubSide.Attempts, Is.Empty);
        Assert.That(log.Lines.Count(l => l.Level == "Info"), Is.EqualTo(1), "said once, not every two seconds");

        allowed = true;
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1, 10), Is.True);

        // Switched off while connected: the socket is closed properly and nothing is tried again.
        allowed = false;
        Assert.That(await Until(() => hubSide.Current.ClosedByClient, 5), Is.True);
        var attempts = hubSide.Attempts.Count;
        await Pass(120, 1000);
        Assert.That(hubSide.Attempts, Has.Count.EqualTo(attempts));
        Assert.That(link.IsConnected, Is.False);
        Assert.That(log.Lines.Any(l => l.Level == "Warning"), Is.False, "switching it off is not a fault");
    }

    [Test]
    public async Task With_the_guide_graph_off_no_steps_no_backfill_and_no_night_blocks_go() {
        guiding = false;
        night = new NightLog(null);
        for (var s = 1500; s > 0; s -= 2) night.Add(new LiveGuideStep(T0.AddSeconds(-s), 0.3, -0.2));
        var link = Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);
        link.AddGuideStep(new LiveGuideStep(time.GetUtcNow(), 0.1, 0.1));
        snapshot = LivePublisherTests.Snap(-9);
        await Pass(70);
        Assert.Multiple(() => {
            Assert.That(hubSide.Sent("tel"), Has.Count.GreaterThan(3));
            Assert.That(hubSide.Sent("tel").Any(m => m["d"]!.AsObject().ContainsKey("gh") || m["d"]!.AsObject().ContainsKey("gs")), Is.False);
            Assert.That(hubSide.Sent("night.have"), Is.Empty);
            Assert.That(hubSide.Sent("night"), Is.Empty);
        });
    }

    [Test]
    public async Task Low_bandwidth_sends_every_five_seconds_and_slower_still_while_the_hub_reports_nobody_watching() {
        lowBandwidth = true;
        hubSide.Watchers = 2;
        var link = Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);
        Assert.That(link.Watchers, Is.EqualTo(2));

        // Watched, something changing every second: one update per five seconds.
        var count = hubSide.Sent("tel").Count;
        for (var i = 0; i < 30; i++) {
            snapshot = LivePublisherTests.Snap(-9 + i * 0.1);
            await Pass(1);
        }
        Assert.That(hubSide.Sent("tel").Count - count, Is.InRange(5, 7), "about six in thirty seconds");

        // Nobody watching: every fifteen seconds. It never stops.
        hubSide.Current.FromHub("""{"v":1,"t":"watchers","n":0}""");
        await Until(() => link.Watchers == 0, 2);
        count = hubSide.Sent("tel").Count;
        for (var i = 0; i < 60; i++) {
            snapshot = LivePublisherTests.Snap(-5 + i * 0.1);
            await Pass(1);
        }
        Assert.That(hubSide.Sent("tel").Count - count, Is.InRange(3, 5), "about four in a minute");

        // Without low bandwidth the watcher count changes nothing: once a second.
        lowBandwidth = false;
        count = hubSide.Sent("tel").Count;
        for (var i = 0; i < 10; i++) {
            snapshot = LivePublisherTests.Snap(5 + i * 0.1);
            await Pass(1);
        }
        Assert.That(hubSide.Sent("tel").Count - count, Is.InRange(8, 11));
    }

    // MARK: Hub down, slow, restarting

    [Test]
    public async Task While_the_hub_is_down_it_backs_off_with_a_cap_and_says_so_once() {
        hubSide.Refuse = _ => new IOException("connection refused");
        records = Queue();
        Start();
        await Pass(25 * 60, 1000);

        var gaps = hubSide.Attempts.Zip(hubSide.Attempts.Skip(1), (a, b) => (b.At - a.At).TotalSeconds).ToList();
        Assert.Multiple(() => {
            // random = 0.5: half of the ceilings 5, 10, 20, 40, then 60 for ever.
            Assert.That(gaps.Take(4).Select(g => Math.Round(g)), Is.EqualTo(new[] { 2.5, 5, 10, 20 }).Within(1.1));
            Assert.That(gaps.Skip(4).All(g => g is >= 29 and <= 32), Is.True, "capped: never slower than the 60 s ceiling allows, never a burst");
            Assert.That(hubSide.Attempts.Count, Is.InRange(45, 55), "about two a minute for 25 minutes");
        });

        var loud = log.Lines.Where(l => l.Level is "Info" or "Warning" or "Error").ToList();
        Assert.Multiple(() => {
            Assert.That(loud.Count(l => l.Level == "Warning"), Is.EqualTo(1), "one line when it goes");
            Assert.That(loud[0].Message, Does.Contain("not connected").And.Contain("keep going the usual way"));
            Assert.That(loud.Count(l => l.Message.Contains("still down")), Is.EqualTo(2), "a summary every ten minutes at most");
            Assert.That(loud, Has.Count.EqualTo(3));
            Assert.That(log.Lines.Any(l => l.Level == "Error"), Is.False);
        });

        // The hub comes back: one line, and the full state.
        hubSide.Refuse = null;
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1, 70, 1000), Is.True);
        Assert.That(log.Lines.Count(l => l.Level == "Info" && l.Message.StartsWith("Hub link connected")), Is.EqualTo(1));
    }

    [Test]
    public async Task A_dropped_connection_is_retried_after_one_to_five_seconds_and_starts_from_the_full_state() {
        var link = Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);
        await Pass(40);
        var droppedAt = time.GetUtcNow();
        hubSide.Current.Drop();
        Assert.That(await Until(() => hubSide.Attempts.Count == 2, 10), Is.True);
        Assert.That((hubSide.Attempts[1].At - droppedAt).TotalSeconds, Is.EqualTo(3).Within(1.1), "1 + half of 4 s");
        Assert.That(await Until(() => hubSide.Sockets[1].SentOf("tel").Count >= 1, 5), Is.True);
        Assert.Multiple(() => {
            Assert.That(hubSide.Sockets[1].SentOf("tel")[0]["full"]!.GetValue<bool>(), Is.True);
            Assert.That(link.Stats.Connects, Is.EqualTo(2));
            Assert.That(log.Lines.Count(l => l.Message.StartsWith("Hub link lost")), Is.EqualTo(1));
            Assert.That(log.Lines.Count(l => l.Message.StartsWith("Hub link back")), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Bye_waits_what_the_hub_asked_plus_jitter() {
        Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);
        hubSide.Current.FromHub("""{"v":1,"t":"bye","reason":"restart","retry_ms":4000,"jitter_ms":20000}""");
        hubSide.Current.Close(1012, "shutdown");
        var closedAt = time.GetUtcNow();
        Assert.That(await Until(() => hubSide.Attempts.Count == 2, 40), Is.True);
        Assert.That((hubSide.Attempts[1].At - closedAt).TotalSeconds, Is.EqualTo(14).Within(1.1), "4 s plus half of 20 s");
        Assert.That(log.Lines.Any(l => l.Level == "Warning"), Is.False, "a restart the hub announced is not a fault");
    }

    [Test]
    public async Task Forbidden_stops_trying_until_something_changes_and_unauthorized_waits_a_minute() {
        hubSide.Refuse = _ => new HubRefusedException(403);
        var link = Start();
        await Pass(600, 1000);
        Assert.That(hubSide.Attempts, Has.Count.EqualTo(1), "no retry until re-paired");
        Assert.That(log.Lines.Count(l => l.Level == "Warning"), Is.EqualTo(1));

        hubSide.Refuse = n => n < 4 ? new HubRefusedException(401) : null;
        link.Retry();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1, 200, 1000), Is.True);
        var gaps = hubSide.Attempts.Skip(1).Zip(hubSide.Attempts.Skip(2), (a, b) => (b.At - a.At).TotalSeconds).ToList();
        Assert.That(gaps, Is.All.InRange(59, 62), "401: the clock may be wrong; once a minute");
    }

    [Test]
    public async Task A_replaced_connection_is_not_fought_over() {
        Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);
        var at = time.GetUtcNow();
        hubSide.Current.Close(4409, "replaced");
        Assert.That(await Until(() => hubSide.Attempts.Count == 2, 120, 1000), Is.True);
        Assert.That((hubSide.Attempts[1].At - at).TotalSeconds, Is.EqualTo(90).Within(2));
    }

    [Test]
    public async Task A_slow_socket_skips_ticks_instead_of_queueing_and_is_given_up_after_ten_seconds() {
        var link = Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);
        var socket = hubSide.Current;
        socket.Stall = new TaskCompletionSource();
        var sentBefore = socket.SendCalls;
        // Eight seconds of changes while the hub takes nothing.
        for (var i = 0; i < 8; i++) {
            snapshot = LivePublisherTests.Snap(-9 + i);
            await Pass(1);
        }
        Assert.That(socket.SendCalls - sentBefore, Is.EqualTo(1), "one write is waiting; the seven ticks after it were skipped, not queued");

        // Still stuck after ten seconds: the socket is dropped and a new one starts from the full state.
        Assert.That(await Until(() => hubSide.Attempts.Count == 2, 30), Is.True);
        Assert.That(await Until(() => hubSide.Sockets[1].SentOf("tel").Count >= 1, 5), Is.True);
        Assert.That(hubSide.Sockets[1].SentOf("tel")[0]["d"]!["cam"]!["tmp"]!.GetValue<double>(), Is.EqualTo(-2), "the latest state, nothing replayed");
        Assert.That(link.Stats.TelemetryFailed, Is.EqualTo(1));
    }

    [Test]
    public async Task A_hub_that_goes_silent_is_noticed() {
        Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);
        hubSide.Current.AnswerPings = false;
        Assert.That(await Until(() => hubSide.Attempts.Count == 2, 150, 500), Is.True, "no word for 90 s: reconnect");
        Assert.That(hubSide.Sockets[0].SentOf("ping"), Has.Count.InRange(2, 4), "our own ping every 30 s");
        Assert.That(log.Lines.Any(l => l.Message.Contains("nothing heard from the hub")), Is.True);
    }

    // MARK: Records

    [Test]
    public async Task Records_are_kept_until_acknowledged_resent_after_five_seconds_and_after_a_reconnect() {
        records = Queue();
        hubSide.AckRecords = false;
        var link = Start();
        Assert.That(await Until(() => link.IsConnected), Is.True);
        records.Add("e1", "event", NmJson.Serialize<IngestItem>(OutboxTests.Event("e1")));
        records.Add("e2", "event", NmJson.Serialize<IngestItem>(OutboxTests.Event("e2")));
        Assert.That(await Until(() => hubSide.Sent("rec").Count >= 2, 3), Is.True);
        var rec = hubSide.Sent("rec")[0];
        Assert.Multiple(() => {
            Assert.That(rec["id"]!.GetValue<string>(), Is.EqualTo("e1"));
            Assert.That(rec["k"]!.GetValue<string>(), Is.EqualTo("event"));
            Assert.That(rec["d"]!["id"]!.GetValue<string>(), Is.EqualTo("e1"));
            Assert.That(rec["d"]!["type"]!.GetValue<string>(), Is.EqualTo("event"));
        });

        // No acknowledgement: nothing is sent again for five seconds, then both are.
        await Pass(4);
        Assert.That(hubSide.Sent("rec"), Has.Count.EqualTo(2));
        Assert.That(await Until(() => hubSide.Sent("rec").Count >= 4, 4), Is.True);
        Assert.That(records.Count, Is.EqualTo(2), "still on disk");

        // One is acknowledged (as a duplicate: also a success); the other survives a reconnect and goes again.
        hubSide.Current.FromHub("""{"v":1,"t":"ack","id":"e1","dup":true}""");
        Assert.That(await Until(() => records.Count == 1, 2), Is.True);
        hubSide.Current.Drop();
        Assert.That(await Until(() => hubSide.Sockets.Count == 2 && hubSide.Sockets[1].SentOf("rec").Count >= 1, 20), Is.True);
        Assert.That(hubSide.Sockets[1].SentOf("rec").Select(m => m["id"]!.GetValue<string>()).Distinct(), Is.EqualTo(new[] { "e2" }), "e1 was acknowledged: never again");
        hubSide.Current.FromHub("""{"v":1,"t":"ack","id":"e2"}""");
        Assert.That(await Until(() => records.Count == 0, 2), Is.True);
        Assert.That((link.Stats.RecordsAcked, link.Stats.RecordsDuplicate), Is.EqualTo((2L, 1L)));
    }

    [Test]
    public async Task A_record_the_hub_refuses_three_times_is_set_aside_and_the_rest_carry_on() {
        records = Queue();
        hubSide.AckRecords = false;
        hubSide.OnRecord = (socket, id) => socket.FromHub(id == "bad"
            ? """{"v":1,"t":"err","code":"bad_payload","msg":"rec needs an object","re":"rec","id":"bad"}"""
            : id == "busy" && socket.SentOf("rec").Count(m => m["id"]!.GetValue<string>() == "busy") < 2
                ? """{"v":1,"t":"err","code":"store_failed","msg":"not stored; send it again","re":"rec","id":"busy"}"""
                : $$"""{"v":1,"t":"ack","id":"{{id}}"}""");
        var link = Start();
        Assert.That(await Until(() => link.IsConnected), Is.True);
        records.Add("bad", "event", "{}");
        records.Add("busy", "event", "{}");
        records.Add("good", "event", "{}");
        Assert.That(await Until(() => records.Count == 0, 40), Is.True);
        Assert.Multiple(() => {
            Assert.That(hubSide.Sent("rec").Count(m => m["id"]!.GetValue<string>() == "bad"), Is.EqualTo(3), "three identical refusals, then no more");
            Assert.That(hubSide.Sent("rec").Count(m => m["id"]!.GetValue<string>() == "busy"), Is.EqualTo(2), "store_failed: kept and sent again");
            Assert.That(hubSide.Sent("rec").Count(m => m["id"]!.GetValue<string>() == "good"), Is.EqualTo(1));
            Assert.That(link.Stats.RecordsSetAside, Is.EqualTo(1));
            Assert.That(Directory.GetFiles(records.SetAsideDirectory), Has.Length.EqualTo(1));
            Assert.That(log.Lines.Count(l => l.Level == "Warning"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task A_long_catch_up_is_paced_under_the_hubs_rate_limit() {
        records = Queue();
        for (var i = 0; i < 200; i++) records.Add($"e{i:000}", "event", "{}");
        var link = Start();
        Assert.That(await Until(() => link.IsConnected), Is.True);
        await Pass(10);
        var sent = hubSide.Sent("rec").Count;
        Assert.That(sent, Is.InRange(60, 100), "a burst of 30, then 6 a second (the hub allows 10 a second for everything)");
        Assert.That(await Until(() => records.Count == 0, 60), Is.True);
        Assert.That(hubSide.Sent("rec").Select(m => m["id"]!.GetValue<string>()), Is.Unique.And.Ordered, "each once, oldest first");
    }

    // MARK: Night blocks

    [Test]
    public async Task Night_blocks_go_after_the_hub_says_which_it_holds_and_are_marked_only_when_acknowledged() {
        night = new NightLog(null);
        // Guiding from 20:05 to 20:50: five blocks, all finished by 21:00.
        for (var s = 55 * 60; s > 10 * 60; s -= 2) night.Add(new LiveGuideStep(T0.AddSeconds(-s), 0.3, -0.2, 12, -4));
        var first = NightLog.BlockStart(T0.AddMinutes(-55).ToUnixTimeMilliseconds());
        hubSide.NightKeys = [first.ToString()];
        hubSide.AckNight = false;
        Start();
        Assert.That(await Until(() => hubSide.Sent("night").Count >= 1, 10), Is.True);
        Assert.That(hubSide.Sent("night.have").Single()["after"]!.GetValue<string>(), Has.Length.EqualTo(13));
        var sent = hubSide.Sent("night")[0];
        var keys = sent["blocks"]!.AsObject().Select(p => p.Key).ToList();
        Assert.Multiple(() => {
            Assert.That(keys, Does.Not.Contain(first.ToString()), "the hub has that one");
            Assert.That(keys, Has.Count.EqualTo(4));
            Assert.That(sent["blocks"]!.AsObject().All(p => p.Value is not null), Is.True, "never the nulls that delete old blocks");
            Assert.That(night.Knows(NightLog.Firebase), Is.False, "Firebase's side is untouched by all this");
        });

        // No acknowledgement: after a minute they go again (not marked as held).
        Assert.That(await Until(() => hubSide.Sent("night").Count >= 2, 130), Is.True);
        Assert.That(hubSide.Sent("night")[1]["blocks"]!.AsObject().Select(p => p.Key), Is.EqualTo(keys));

        // Acknowledged: never again.
        hubSide.Current.FromHub(new JsonObject { ["v"] = 1, ["t"] = "night.ack", ["keys"] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray()), ["rid"] = hubSide.Sent("night")[1]["rid"]!.GetValue<string>() }.ToJsonString());
        var count = hubSide.Sent("night").Count;
        await Pass(300, 1000);
        Assert.That(hubSide.Sent("night"), Has.Count.EqualTo(count));
        Assert.That(night.DueBlocks(time.GetUtcNow(), "arcsec", destination: NightLog.Hub, removeOld: false), Is.Null);
    }

    // MARK: Commands

    [Test]
    public async Task A_command_is_handed_over_acknowledged_and_runs_once_however_often_it_arrives() {
        var executor = new CommandOnceTests.CountingExecutor();
        var processor = new CommandProcessor(executor, () => new HashSet<string> { CommandTypes.ParkMount }, null, time);
        var results = new List<CommandResultItem>();
        onCommand = command => {
            _ = Task.Run(async () => {
                var done = await processor.ProcessAsync([command], default);
                lock (results) results.AddRange(done);
            });
            return true;
        };
        Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);

        var now = time.GetUtcNow();
        string Cmd(string id, DateTimeOffset expires) => new JsonObject {
            ["v"] = 1, ["t"] = "cmd", ["id"] = id, ["exp"] = expires.ToUnixTimeMilliseconds(),
            ["d"] = JsonNode.Parse(NmJson.Serialize(CommandOnceTests.Park(id, now) with { ExpiresAt = now.AddMinutes(5) })),
        }.ToJsonString();

        // The hub sends it, sends it again (its five-second resend), and the check-in answer delivers it too.
        hubSide.Current.FromHub(Cmd("c1", now.AddMinutes(5)));
        hubSide.Current.FromHub(Cmd("c1", now.AddMinutes(5)));
        var viaIngest = await processor.ProcessAsync([CommandOnceTests.Park("c1", now)], default);
        Assert.That(await Until(() => hubSide.Sent("cmd.ack").Count >= 2 && (results.Count + viaIngest.Count) >= 1, 5), Is.True);
        await Pass(2);
        Assert.Multiple(() => {
            Assert.That(executor.Parks, Is.EqualTo(1), "run once");
            Assert.That(results.Count + viaIngest.Count, Is.EqualTo(1), "one result");
            Assert.That(hubSide.Sent("cmd.ack").Select(m => m["id"]!.GetValue<string>()), Is.EqualTo(new[] { "c1", "c1" }), "acknowledged each time, so the hub stops sending it");
        });

        // Expired by the envelope's exp, although the command's own expiry is later: not run, reported expired.
        hubSide.Current.FromHub(Cmd("c2", now.AddSeconds(-1)));
        Assert.That(await Until(() => results.Any(r => r.CommandId == "c2"), 5), Is.True);
        Assert.Multiple(() => {
            Assert.That(results.Single(r => r.CommandId == "c2").Outcome, Is.EqualTo(CommandOutcomes.Expired));
            Assert.That(executor.Parks, Is.EqualTo(1));
            Assert.That(hubSide.Sent("cmd.ack").Last()["id"]!.GetValue<string>(), Is.EqualTo("c2"));
        });

        // Not taken (the plugin is stopping): no acknowledgement, so the hub keeps it for the next connection.
        onCommand = _ => false;
        hubSide.Current.FromHub(Cmd("c3", now.AddMinutes(5)));
        await Pass(3);
        Assert.That(hubSide.Sent("cmd.ack").Any(m => m["id"]!.GetValue<string>() == "c3"), Is.False);

        // Unreadable: acknowledged so it isn't re-sent for ever, never run.
        hubSide.Current.FromHub("""{"v":1,"t":"cmd","id":"c4","exp":1,"d":{"id":"c4"}}""");
        Assert.That(await Until(() => hubSide.Sent("cmd.ack").Any(m => m["id"]!.GetValue<string>() == "c4"), 5), Is.True);
        Assert.That(commands.Select(c => c.Id), Is.EqualTo(new[] { "c1", "c1", "c2", "c3" }));
    }

    [Test]
    public async Task Messages_this_build_does_not_know_are_ignored() {
        var link = Start();
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 1), Is.True);
        hubSide.Current.FromHub("""{"v":1,"t":"something.new","x":[1,2]}""");
        hubSide.Current.FromHub("not json at all");
        hubSide.Current.FromHub("""{"v":1,"t":"err","code":"a_code_from_the_future","msg":"?","re":"tel"}""");
        snapshot = LivePublisherTests.Snap(-3);
        Assert.That(await Until(() => hubSide.Sent("tel").Count >= 2, 5), Is.True);
        Assert.That(link.IsConnected, Is.True);
        Assert.That(hubSide.Attempts, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task An_invalid_rig_id_never_connects() {
        Start("not a rig id");
        await Pass(30, 1000);
        Assert.That(hubSide.Attempts, Is.Empty);
    }

    // MARK: Fakes

    internal sealed class RecordingLog : INmLog {
        public List<(string Level, string Message)> Lines { get; } = [];
        private void Add(string level, string message) { lock (Lines) Lines.Add((level, message)); }
        public void Debug(string message) => Add("Debug", message);
        public void Info(string message) => Add("Info", message);
        public void Warning(string message) => Add("Warning", message);
        public void Error(string message, Exception? exception = null) => Add("Error", message);
    }

    /// <summary>The hub's side, scripted: says hello, answers pings, night.have and (unless told not to) records and blocks.</summary>
    internal sealed class ScriptedHub(TimeProvider time) : IHubConnector {
        private readonly List<(DateTimeOffset At, Uri Uri, SignedHeaders Headers)> attempts = [];
        private readonly List<ScriptedSocket> sockets = [];

        public Func<int, Exception?>? Refuse { get; set; }
        public int Watchers { get; set; }
        public bool AckRecords { get; set; } = true;
        public bool AckNight { get; set; } = true;
        public IReadOnlyList<string> NightKeys { get; set; } = [];
        public Action<ScriptedSocket, string>? OnRecord { get; set; }

        public IReadOnlyList<(DateTimeOffset At, Uri Uri, SignedHeaders Headers)> Attempts { get { lock (attempts) return attempts.ToList(); } }
        public IReadOnlyList<ScriptedSocket> Sockets { get { lock (sockets) return sockets.ToList(); } }
        public ScriptedSocket Current => Sockets[^1];

        /// <summary>Everything of this type the link sent, over every socket, in order.</summary>
        public IReadOnlyList<JsonObject> Sent(string type) => Sockets.SelectMany(s => s.SentOf(type)).ToList();

        public Task<IHubSocket> ConnectAsync(Uri uri, SignedHeaders headers, CancellationToken token) {
            int n;
            lock (attempts) {
                attempts.Add((time.GetUtcNow(), uri, headers));
                n = attempts.Count;
            }
            if (Refuse?.Invoke(n) is { } refusal) {
                return Task.FromException<IHubSocket>(refusal);
            }
            var socket = new ScriptedSocket(this);
            lock (sockets) sockets.Add(socket);
            socket.FromHub("""{"v":1,"t":"hello","obs":"obsA","rig":"Main","ep":1,"hts":1,"seq":0,"watchers":WATCHERS,"ping_s":30,"idle_timeout_s":75,"active_timeout_s":10,"limits":{"msg":262144,"tel":65536,"section":16384,"gs":300,"gh":1000,"block_steps":1500,"blocks_per_msg":6,"rec":204800,"rate":10.0,"burst":60.0}}""".Replace("WATCHERS", Watchers.ToString()));
            return Task.FromResult<IHubSocket>(socket);
        }
    }

    internal sealed class ScriptedSocket(ScriptedHub hub) : IHubSocket {
        private readonly Channel<HubFrame> incoming = Channel.CreateUnbounded<HubFrame>();
        private readonly List<JsonObject> sent = [];
        private int sendCalls;

        public TaskCompletionSource? Stall { get; set; }
        public bool AnswerPings { get; set; } = true;
        public bool ClosedByClient { get; private set; }
        public int SendCalls => Volatile.Read(ref sendCalls);

        public IReadOnlyList<JsonObject> SentOf(string type) {
            lock (sent) return sent.Where(m => m["t"]!.GetValue<string>() == type).ToList();
        }

        public void FromHub(string text) => incoming.Writer.TryWrite(new HubFrame(text));
        public void Close(int code, string reason) => incoming.Writer.TryWrite(new HubFrame(null, code, reason));
        /// <summary>The network goes: the read fails.</summary>
        public void Drop() => incoming.Writer.TryComplete(new IOException("connection reset"));

        public async Task SendAsync(string text, CancellationToken token) {
            Interlocked.Increment(ref sendCalls);
            if (Stall is { } stall) await stall.Task.WaitAsync(token);
            var message = JsonNode.Parse(text)!.AsObject();
            lock (sent) sent.Add(message);
            switch (message["t"]!.GetValue<string>()) {
                case "ping" when AnswerPings:
                    FromHub("""{"v":1,"t":"pong","hts":1}""");
                    break;
                case "night.have":
                    FromHub(new JsonObject { ["v"] = 1, ["t"] = "night.keys", ["keys"] = new JsonArray(hub.NightKeys.Select(k => (JsonNode)k).ToArray()), ["rid"] = message["rid"]?.DeepClone() }.ToJsonString());
                    break;
                case "night" when hub.AckNight:
                    FromHub(new JsonObject { ["v"] = 1, ["t"] = "night.ack", ["keys"] = new JsonArray(message["blocks"]!.AsObject().Select(p => (JsonNode)p.Key).ToArray()), ["rid"] = message["rid"]?.DeepClone() }.ToJsonString());
                    break;
                case "rec":
                    var id = message["id"]!.GetValue<string>();
                    if (hub.OnRecord is { } script) script(this, id);
                    else if (hub.AckRecords) FromHub($$"""{"v":1,"t":"ack","id":"{{id}}"}""");
                    break;
            }
        }

        public async Task<HubFrame> ReceiveAsync(CancellationToken token) => await incoming.Reader.ReadAsync(token);

        public Task CloseAsync(CancellationToken token) {
            ClosedByClient = true;
            Close(1000, "closed");
            return Task.CompletedTask;
        }

        public void Abort() => incoming.Writer.TryComplete(new IOException("aborted"));

        public void Dispose() => Abort();
    }
}

using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Live;
using NightManager.Core.Outbox;
using NightManager.Core.Security;
using NightManager.Core.Settings;
using NightManager.Core.Sync;

namespace NightManager.Core.Tests;

/// <summary>The hub's wire messages as the plugin writes and reads them.</summary>
public class HubMessagesTests {
    [Test]
    public void The_socket_is_signed_exactly_like_the_hubs_test_vector() {
        // The hub's own test vector, rig.sig (made with the backend's own expressions).
        const string secret = "s3cretS3cretS3cretS3cretS3cretS3cretS3cret0";
        const string expected = "fb8b5f36b815adf49c200bf5f866b2b12c13570f0753873240cf0a11b72f6235";
        Assert.That(RequestSigner.ComputeSignature(secret, "GET", "/rig/Main", "2026-12-02T21:04:05.123Z", ReadOnlySpan<byte>.Empty), Is.EqualTo(expected));

        ApiCredential.TryParse("nm2_AbCdEfGh12345678_" + secret, out var credential);
        var uri = HubAddress.Rig(HubAddress.Base("wss://live-dev.example.org")!, "Main");
        var at = new DateTimeOffset(2026, 12, 2, 21, 4, 5, 123, TimeSpan.Zero);
        var signed = RequestSigner.Sign(credential!, "GET", uri.AbsolutePath, ReadOnlySpan<byte>.Empty, at);
        Assert.Multiple(() => {
            Assert.That(uri.ToString(), Is.EqualTo("wss://live-dev.example.org/rig/Main?v=1"));
            Assert.That(signed.Signature, Is.EqualTo(expected), "the path with the rig id is signed, the query is not");
            Assert.That(signed.KeyId, Is.EqualTo("AbCdEfGh12345678"));
            Assert.That(signed.Timestamp, Is.EqualTo("2026-12-02T21:04:05.123Z"));
        });

        var vector = NightManager.HubSoak.LocalHub.FindRepo() is { } repo ? Path.Combine(repo, "crates", "nm-hub", "tests", "vectors", "rig.sig") : null;
        if (vector is not null && File.Exists(vector)) {
            Assert.That(File.ReadAllText(vector).Trim(), Is.EqualTo(expected), "the vector file in the hub's repository");
        }
    }

    [Test]
    public void A_path_prefix_is_kept_and_signed_from_v2_onwards() {
        var uri = HubAddress.Rig(HubAddress.Base("https://example.org/api/v2/hub/")!, "rig-1");
        Assert.That(uri.ToString(), Is.EqualTo("wss://example.org/api/v2/hub/rig/rig-1?v=1"));
        Assert.That(RequestSigner.CanonicalPath(uri.AbsolutePath), Is.EqualTo("/v2/hub/rig/rig-1"));
    }

    [Test]
    public void Addresses_that_are_not_a_secure_socket_are_refused() {
        Assert.Multiple(() => {
            Assert.That(HubAddress.Base("wss://hub.example.org")!.ToString(), Is.EqualTo("wss://hub.example.org/"));
            Assert.That(HubAddress.Base("wss://hub.example.org:8443/x/")!.ToString(), Is.EqualTo("wss://hub.example.org:8443/x"));
            Assert.That(HubAddress.Base("ws://127.0.0.1:9100")!.ToString(), Is.EqualTo("ws://127.0.0.1:9100/"));
            Assert.That(HubAddress.Base("http://localhost:9100")!.Scheme, Is.EqualTo("ws"));
            Assert.That(HubAddress.Base("ws://hub.example.org"), Is.Null, "plain text only on this PC");
            Assert.That(HubAddress.Base("http://hub.example.org"), Is.Null);
            Assert.That(HubAddress.Base("wss://user:pw@hub.example.org"), Is.Null);
            Assert.That(HubAddress.Base("wss://hub.example.org/?token=x"), Is.Null);
            Assert.That(HubAddress.Base("ftp://hub.example.org"), Is.Null);
            Assert.That(HubAddress.Base("hub.example.org"), Is.Null);
            Assert.That(HubAddress.Base(""), Is.Null);
            Assert.That(HubAddress.Base(null), Is.Null);
        });
    }

    [Test]
    public void Rig_ids_are_the_hubs() {
        Assert.Multiple(() => {
            Assert.That(HubAddress.ValidRigId("3f2b6c1e-0a4d-4a57-9d0e-1b2c3d4e5f60"), Is.True, "a NINA profile id");
            Assert.That(HubAddress.ValidRigId("default"), Is.True);
            Assert.That(HubAddress.ValidRigId("a/b"), Is.False);
            Assert.That(HubAddress.ValidRigId(""), Is.False);
            Assert.That(HubAddress.ValidRigId(new string('a', 65)), Is.False);
        });
    }

    [Test]
    public void Envelopes() {
        var d = new JsonObject { ["t"] = 1796245445123, ["cam"] = new JsonObject { ["tmp"] = -10.0 }, ["rot"] = null };
        var full = JsonNode.Parse(HubMessages.Tel(d, full: true))!;
        var delta = JsonNode.Parse(HubMessages.Tel(d, full: false))!.AsObject();
        Assert.Multiple(() => {
            Assert.That(full["t"]!.GetValue<string>(), Is.EqualTo("tel"));
            Assert.That(full["full"]!.GetValue<bool>(), Is.True);
            Assert.That(full["d"]!.ToJsonString(), Is.EqualTo(d.ToJsonString()), "today's live JSON, unchanged");
            Assert.That(delta.ContainsKey("full"), Is.False);
            Assert.That(delta["d"]!["rot"], Is.Null);
        });

        var item = NmJson.Serialize<IngestItem>(OutboxTests.Event("e\"1"));
        var rec = JsonNode.Parse(HubMessages.Rec("e\"1", "event", item))!;
        Assert.Multiple(() => {
            Assert.That(rec["t"]!.GetValue<string>(), Is.EqualTo("rec"));
            Assert.That(rec["id"]!.GetValue<string>(), Is.EqualTo("e\"1"));
            Assert.That(rec["k"]!.GetValue<string>(), Is.EqualTo("event"));
            Assert.That(rec["d"]!.ToJsonString(), Is.EqualTo(JsonNode.Parse(item)!.ToJsonString()), "the item exactly as ingest takes it");
            Assert.That(HubMessages.KindOf(item), Is.EqualTo("event"));
        });

        var night = JsonNode.Parse(HubMessages.Night(new JsonObject { ["1796245200000"] = new JsonObject { ["s"] = new JsonArray(), ["u"] = "arcsec" } }, "n1"))!;
        Assert.That(night.ToJsonString(), Is.EqualTo("""{"t":"night","rid":"n1","blocks":{"1796245200000":{"s":[],"u":"arcsec"}}}"""));
        Assert.That(HubMessages.NightHave(1796200000000, "h1"), Is.EqualTo("""{"t":"night.have","rid":"h1","after":"1796200000000"}"""));
        Assert.That(HubMessages.NightHave(null, "h1"), Is.EqualTo("""{"t":"night.have","rid":"h1"}"""));
        Assert.That(HubMessages.CmdAck("c-71f0"), Is.EqualTo("""{"t":"cmd.ack","id":"c-71f0"}"""));
        Assert.That(HubMessages.Ping, Is.EqualTo("""{"t":"ping"}"""));
    }

    [Test]
    public void Ids_and_kinds_the_hub_takes() {
        Assert.Multiple(() => {
            Assert.That(HubMessages.ValidId("0f3c9a2c"), Is.True);
            Assert.That(HubMessages.ValidId("a b"), Is.False);
            Assert.That(HubMessages.ValidId("a\"b"), Is.False);
            Assert.That(HubMessages.ValidId(""), Is.False);
            Assert.That(HubMessages.ValidKind("commandResult"), Is.True);
            Assert.That(HubMessages.ValidKind("a b"), Is.False);
            Assert.That(HubMessages.KindOf("[]"), Is.Null);
            Assert.That(HubMessages.KindOf("not json"), Is.Null);
        });
    }

    [Test]
    public void A_command_is_the_object_the_check_in_delivers_and_the_envelopes_expiry_wins_when_earlier() {
        const string text = """
            { "v": 1, "t": "cmd", "id": "c-71f0", "exp": 1796245565123, "future": true,
              "d": { "id": "c-71f0", "type": "parkMount", "rigId": "Main", "issuedAt": "2026-12-02T21:04:05.123Z",
                     "expiresAt": "2026-12-02T21:09:05.123Z", "issuedBy": "ann@example.org", "args": { "why": "clouds" } } }
            """;
        var message = HubMessage.Parse(text)!;
        var command = message.Command()!;
        Assert.Multiple(() => {
            Assert.That(message.Type, Is.EqualTo("cmd"));
            Assert.That(command.Id, Is.EqualTo("c-71f0"));
            Assert.That(command.Type, Is.EqualTo(CommandTypes.ParkMount));
            Assert.That(command.RigId, Is.EqualTo("Main"));
            Assert.That(command.Args!["why"], Is.EqualTo("clouds"));
            Assert.That(command.ExpiresAt, Is.EqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1796245565123)), "exp is three minutes before expiresAt");
        });

        var later = HubMessage.Parse(text.Replace("1796245565123", "1796299999999"))!.Command()!;
        Assert.That(later.ExpiresAt, Is.EqualTo(new DateTimeOffset(2026, 12, 2, 21, 9, 5, 123, TimeSpan.Zero)));

        Assert.That(HubMessage.Parse("""{"t":"cmd","id":"x","d":{"id":"x"}}""")!.Command(), Is.Null, "no type: unreadable");
        Assert.That(HubMessage.Parse("""{"t":"cmd","id":"x"}""")!.Command(), Is.Null);
        Assert.That(HubMessage.Parse("[1]"), Is.Null);
        Assert.That(HubMessage.Parse("""{"d":1}"""), Is.Null, "no type");
        Assert.That(HubMessage.Parse("{nope"), Is.Null);
    }

    [Test]
    public void Messages_are_read_loosely() {
        var keys = HubMessage.Parse("""{"v":1,"t":"night.ack","keys":["1796245200000",7,"1796245800000"],"rid":"n1"}""")!;
        Assert.That(keys.Keys(), Is.EqualTo(new[] { "1796245200000", "1796245800000" }));
        Assert.That(keys.Rid, Is.EqualTo("n1"));
        var err = HubMessage.Parse("""{"v":1,"t":"err","code":"bad_payload","msg":"no","re":"rec","id":"r1"}""")!;
        Assert.That((err.Code, err.Re, err.Id), Is.EqualTo(("bad_payload", "rec", "r1")));
        Assert.That(HubMessage.Parse("""{"t":"ack","id":"a","dup":true}""")!.Flag("dup"), Is.True);
        Assert.That(HubMessage.Parse("""{"t":"watchers","n":2.0}""")!.Number("n"), Is.EqualTo(2));
    }
}

/// <summary>The server-controlled switch: off unless the server clearly says otherwise.</summary>
public class HubSwitchTests {
    private static HubInfo Info(string? mode, string? url = "wss://live-dev.example.org") => new() { Mode = mode, Url = url };

    [Test]
    public void Absent_null_or_unknown_means_off() {
        Assert.Multiple(() => {
            Assert.That(HubSwitch.Parse(null), Is.EqualTo(HubSwitch.Off));
            Assert.That(HubSwitch.Parse(new HubInfo()), Is.EqualTo(HubSwitch.Off));
            Assert.That(HubSwitch.Parse(Info("off")), Is.EqualTo(HubSwitch.Off));
            Assert.That(HubSwitch.Parse(Info("on")), Is.EqualTo(HubSwitch.Off), "not a mode");
            Assert.That(HubSwitch.Parse(Info("hub-only")), Is.EqualTo(HubSwitch.Off), "a mode from the future");
            Assert.That(HubSwitch.Parse(Info("")), Is.EqualTo(HubSwitch.Off));
            Assert.That(HubSwitch.Parse(Info("dual", null)), Is.EqualTo(HubSwitch.Off), "no address");
            Assert.That(HubSwitch.Parse(Info("dual", "http://hub.example.org")), Is.EqualTo(HubSwitch.Off), "not secure");
            Assert.That(HubSwitch.Parse(Info("dual", "nonsense")), Is.EqualTo(HubSwitch.Off));
            Assert.That(HubSwitch.Off.Enabled, Is.False);
        });
    }

    [Test]
    public void Dual_and_primary_are_read() {
        var dual = HubSwitch.Parse(Info(" Dual "));
        var primary = HubSwitch.Parse(Info("primary", "wss://live.example.org/"));
        Assert.Multiple(() => {
            Assert.That(dual.Mode, Is.EqualTo(HubMode.Dual));
            Assert.That(dual.Enabled, Is.True);
            Assert.That(dual.Url!.ToString(), Is.EqualTo("wss://live-dev.example.org/"));
            Assert.That(primary.Mode, Is.EqualTo(HubMode.Primary));
            Assert.That(primary.Url!.Host, Is.EqualTo("live.example.org"));
            Assert.That(HubSwitch.Parse(Info("dual")), Is.EqualTo(dual), "the same answer twice is the same switch (no restart)");
        });
    }

    [Test]
    public void The_check_in_answer_carries_it_and_todays_answers_do_not() {
        var with = NmJson.Deserialize<IngestResponse>("""{"observatoryId":"o1","heartbeatSeconds":60,"hub":{"mode":"dual","url":"wss://live-dev.example.org","later":1}}""")!;
        Assert.That(with.Hub!.Mode, Is.EqualTo("dual"));
        Assert.That(with.Hub.Url, Is.EqualTo("wss://live-dev.example.org"));
        Assert.That(NmJson.Deserialize<IngestResponse>("""{"observatoryId":"o1","heartbeatSeconds":60}""")!.Hub, Is.Null);
        Assert.That(NmJson.Deserialize<IngestResponse>("""{"observatoryId":"o1","hub":null}""")!.Hub, Is.Null);
        Assert.That(HubSwitch.Parse(NmJson.Deserialize<IngestResponse>("""{"hub":{}}""")!.Hub), Is.EqualTo(HubSwitch.Off));
    }

    [Test]
    public void Only_the_dev_channel_obeys_it_in_this_version() {
        var resolved = HubSwitch.Resolve(Info("dual"));
        Assert.That(HubSwitch.ChannelAllowsHub, Is.EqualTo(InstallationSettings.IsDevChannel));
        // The normal plugin behaves as before whatever the server sends.
        var expected = HubSwitch.ChannelAllowsHub ? HubMode.Dual : HubMode.Off;
        Assert.That(resolved.Mode, Is.EqualTo(expected));
        Assert.That(resolved.Enabled, Is.EqualTo(HubSwitch.ChannelAllowsHub));
    }

    [Test]
    public async Task The_sync_engine_follows_each_answer() {
        var root = Path.Combine(Path.GetTempPath(), "nm-hubswitch-" + Guid.NewGuid().ToString("N"));
        try {
            var transport = new SyncEngineTests.FakeTransport();
            ApiCredential.TryParse("nm2_key1_0123456789abcdef0123456789abcdefXYZ", out var credential);
            var engine = new SyncEngine(new DurableOutbox(root), transport, () => credential,
                () => new ClientInfo { RigId = "rig-1", SetupId = "rig-1", RigRole = "main", PluginVersion = "2.5.0.0" });
            Assert.That(engine.Hub, Is.EqualTo(HubSwitch.Off), "before any answer");

            transport.NextResponses.Enqueue(new ApiResult(200, """{"observatoryId":"o1","hub":{"mode":"dual","url":"wss://live-dev.example.org"}}"""));
            engine.Enqueue(OutboxTests.Event("e1"));
            await engine.FlushOnceAsync(CancellationToken.None);
            Assert.That(engine.Hub.Enabled, Is.EqualTo(InstallationSettings.IsDevChannel));

            transport.NextResponses.Enqueue(new ApiResult(200, """{"observatoryId":"o1"}"""));
            engine.Enqueue(OutboxTests.Event("e2"));
            await engine.FlushOnceAsync(CancellationToken.None);
            Assert.That(engine.Hub, Is.EqualTo(HubSwitch.Off), "an answer without the field switches it off");
        } finally {
            Directory.Delete(root, recursive: true);
        }
    }
}

/// <summary>When to try the hub again (PROTOCOL.md §12).</summary>
public class HubBackoffTests {
    [Test]
    public void Failures_double_the_ceiling_to_a_minute_with_full_jitter() {
        var backoff = new HubBackoff(() => 0.5);
        var waits = Enumerable.Range(0, 7).Select(_ => backoff.AfterFailure().TotalSeconds).ToArray();
        Assert.That(waits, Is.EqualTo(new[] { 2.5, 5, 10, 20, 30, 30, 30 }), "half of 5, 10, 20, 40, 60, 60, 60");

        var none = new HubBackoff(() => 0);
        Assert.That(none.AfterFailure(), Is.EqualTo(TimeSpan.Zero), "full jitter starts at nothing");
        var most = new HubBackoff(() => 0.999999);
        Assert.That(Enumerable.Range(0, 8).Select(_ => most.AfterFailure()).Max(), Is.LessThanOrEqualTo(HubBackoff.Cap));
    }

    [Test]
    public void A_drop_waits_one_to_five_seconds_and_a_lasting_connection_starts_again() {
        var value = 0.0;
        var backoff = new HubBackoff(() => value);
        Assert.That(backoff.AfterDrop(TimeSpan.FromMinutes(5)), Is.EqualTo(TimeSpan.FromSeconds(1)));
        value = 0.999;
        Assert.That(backoff.AfterDrop(TimeSpan.FromMinutes(5)).TotalSeconds, Is.EqualTo(5).Within(0.01));

        value = 0.5;
        backoff.AfterFailure();
        backoff.AfterFailure();
        backoff.AfterFailure();
        Assert.That(backoff.Ceiling, Is.EqualTo(TimeSpan.FromSeconds(40)));
        Assert.That(backoff.AfterDrop(TimeSpan.FromSeconds(31)).TotalSeconds, Is.EqualTo(3), "1 + half of 4");
        Assert.That(backoff.Ceiling, Is.EqualTo(HubBackoff.FirstCeiling), "30 s connected: the ceiling starts again");
    }

    [Test]
    public void A_connection_that_dies_young_counts_as_a_failure() {
        var backoff = new HubBackoff(() => 0.5);
        var waits = Enumerable.Range(0, 5).Select(_ => backoff.AfterDrop(TimeSpan.FromSeconds(2)).TotalSeconds).ToArray();
        Assert.That(waits, Is.EqualTo(new[] { 2.5, 5, 10, 20, 30 }));
        Assert.That(new HubBackoff(() => 0).AfterDrop(TimeSpan.FromSeconds(2)), Is.EqualTo(TimeSpan.FromSeconds(1)), "never under a second");
    }

    [Test]
    public void Bye_unauthorized_and_replaced() {
        var backoff = new HubBackoff(() => 0.5);
        Assert.Multiple(() => {
            Assert.That(backoff.AfterBye(1000, 30_000), Is.EqualTo(TimeSpan.FromSeconds(16)), "retry_ms plus half the jitter");
            Assert.That(backoff.AfterBye(0, 0), Is.EqualTo(TimeSpan.FromSeconds(1)));
            Assert.That(backoff.AfterBye(86_400_000, 0), Is.EqualTo(HubBackoff.LongestBye));
            Assert.That(backoff.AtCap(), Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(backoff.AfterReplaced(), Is.EqualTo(TimeSpan.FromSeconds(90)), "not at once: another instance is running");
        });
    }
}

/// <summary>One sender per destination, each with its own record of what it sent.</summary>
public class LivePublisherTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 21, 0, 0, TimeSpan.Zero);

    internal static ObservatorySnapshot Snap(double temp, double rms = 0.61, int steps = 40) => new() {
        Camera = new CameraState { Connected = true, State = "exposing", Temperature = temp },
        Guider = new GuiderState { Connected = true, State = "guiding", RmsTotal = rms, RmsSteps = steps },
    };

    internal sealed class CaptureSink : ILiveSink {
        public List<(JsonObject Update, bool Full)> Sent { get; } = [];
        public bool Ok { get; set; } = true;
        public TaskCompletionSource? Hold { get; set; }

        public async Task<bool> SendAsync(JsonObject update, bool full, CancellationToken token) {
            if (Hold is { } hold) await hold.Task.WaitAsync(token);
            lock (Sent) Sent.Add(((JsonObject)update.DeepClone(), full));
            return Ok;
        }
    }

    [Test]
    public async Task After_a_failed_send_the_next_one_carries_every_section_even_unchanged_safety() {
        var sink = new CaptureSink();
        var publisher = new LivePublisher(sink);
        var safe = Snap(-10) with { Safety = new SafetyState { Connected = true, IsSafe = true } };
        var unsafeNow = safe with { Safety = new SafetyState { Connected = true, IsSafe = false } };

        Assert.That(await publisher.PublishAsync(safe, Now, default), Is.EqualTo(LivePublishResult.Sent));
        sink.Ok = false; // the change to unsafe is lost on the way
        Assert.That(await publisher.PublishAsync(unsafeNow, Now.AddSeconds(1), default), Is.EqualTo(LivePublishResult.Failed));

        sink.Ok = true; // nothing changed since: the unsafe value must still go
        Assert.That(await publisher.PublishAsync(unsafeNow, Now.AddSeconds(2), default), Is.EqualTo(LivePublishResult.Sent));
        var next = sink.Sent[^1].Update;
        Assert.That(next["sf"]?["safe"]?.GetValue<bool>(), Is.False);
        Assert.That(next.ContainsKey("cam") && next.ContainsKey("gd"), Is.True, "every section, not only safety");

        // Delivered now: back to sending only what changes.
        Assert.That(await publisher.PublishAsync(unsafeNow, Now.AddSeconds(3), default), Is.EqualTo(LivePublishResult.Nothing));
    }

    [Test]
    public async Task Everything_first_then_only_what_changed_and_a_full_one_when_asked() {
        var sink = new CaptureSink();
        var publisher = new LivePublisher(sink) { History = _ => new JsonArray(new JsonArray(1, 0.1, 0.2, 3, 4)) };

        Assert.That(await publisher.PublishAsync(Snap(-10), Now, default), Is.EqualTo(LivePublishResult.Sent));
        Assert.That(sink.Sent[0].Update.ContainsKey("cam") && sink.Sent[0].Update.ContainsKey("gd"));
        Assert.That(sink.Sent[0].Full, Is.False, "nobody asked for a full one");
        Assert.That(sink.Sent[0].Update.ContainsKey("gh"), Is.False);

        Assert.That(await publisher.PublishAsync(Snap(-10), Now.AddSeconds(1), default), Is.EqualTo(LivePublishResult.Nothing));
        Assert.That(await publisher.PublishAsync(Snap(-9.5), Now.AddSeconds(2), default), Is.EqualTo(LivePublishResult.Sent));
        Assert.That(sink.Sent[1].Update.Select(p => p.Key), Is.EquivalentTo(new[] { "cam", "t" }));

        publisher.RequestFull();
        Assert.That(await publisher.PublishAsync(Snap(-9.5), Now.AddSeconds(3), default), Is.EqualTo(LivePublishResult.Sent));
        var (update, full) = sink.Sent[2];
        Assert.Multiple(() => {
            Assert.That(full, Is.True);
            Assert.That(update.Select(p => p.Key), Is.SupersetOf(new[] { "st", "cam", "mnt", "gd", "foc", "rot", "dome", "wx", "sf", "ses", "gh", "t" }), "every section, absent devices as null");
            Assert.That(update["cam"]!["tmp"]!.GetValue<double>(), Is.EqualTo(-9.5));
            Assert.That(update["rot"], Is.Null);
            Assert.That(update["gh"]!.AsArray(), Has.Count.EqualTo(1));
        });
        Assert.That(publisher.FullDue, Is.False);

        Assert.That(await publisher.PublishAsync(Snap(-9.5), Now.AddSeconds(14), default), Is.EqualTo(LivePublishResult.Sent));
        Assert.That(sink.Sent[3].Update.Select(p => p.Key), Is.EqualTo(new[] { "t" }), "the keep-alive after ten quiet seconds");
    }

    [Test]
    public async Task Recent_dithers_reach_the_sink_inside_the_guider_section() {
        var sink = new CaptureSink();
        var night = new NightLog(null);
        // Guide steps alone wait for the batch: a new dither must not.
        var publisher = new LivePublisher(sink) { StepBatch = TimeSpan.FromSeconds(5), Dithers = now => night.RecentDithers(now) };

        Assert.That(await publisher.PublishAsync(Snap(-10), Now, default), Is.EqualTo(LivePublishResult.Sent));
        Assert.That(sink.Sent[0].Update["gd"]!.AsObject().ContainsKey("dz"), Is.False);

        night.Dithered(Now.AddSeconds(1), Now.AddSeconds(2));
        var expected = $"[[{Now.AddSeconds(1).ToUnixTimeMilliseconds()},{Now.AddSeconds(2).ToUnixTimeMilliseconds()}]]";
        Assert.That(await publisher.PublishAsync(Snap(-10), Now.AddSeconds(3), default), Is.EqualTo(LivePublishResult.Sent), "not held back as if it were only guide steps");
        Assert.Multiple(() => {
            Assert.That(sink.Sent[1].Update.Select(p => p.Key), Is.EquivalentTo(new[] { "gd", "t" }), "inside the guider section: no new top-level key");
            Assert.That(sink.Sent[1].Update["gd"]!["dz"]!.ToJsonString(), Is.EqualTo(expected));
        });
        Assert.That(await publisher.PublishAsync(Snap(-10), Now.AddSeconds(4), default), Is.EqualTo(LivePublishResult.Paced));

        publisher.RequestFull();
        Assert.That(await publisher.PublishAsync(Snap(-10), Now.AddSeconds(5), default), Is.EqualTo(LivePublishResult.Sent));
        Assert.That(sink.Sent[2].Full && sink.Sent[2].Update["gd"]!["dz"]!.ToJsonString() == expected, Is.True, "a full update has them too");
    }

    [Test]
    public async Task Three_destinations_keep_their_own_state() {
        var firebase = new CaptureSink();
        var local = new CaptureSink();
        var hub = new CaptureSink();
        var toFirebase = new LivePublisher(firebase);
        var toLocal = new LivePublisher(local);
        var toHub = new LivePublisher(hub);
        Assert.That(new[] { toFirebase.Telemetry, toLocal.Telemetry, toHub.Telemetry }.Distinct().Count(), Is.EqualTo(3));

        // The hub streams from the start; nobody watches Firebase or the Local link yet.
        await toHub.PublishAsync(Snap(-10), Now, default);
        await toHub.PublishAsync(Snap(-9), Now.AddSeconds(1), default);
        toHub.AddGuideStep(new LiveGuideStep(Now.AddSeconds(2), 0.3, -0.1));
        await toHub.PublishAsync(Snap(-9), Now.AddSeconds(2), default);

        // A phone starts watching on Firebase: it gets everything, although the hub already had it all.
        toFirebase.RequestFull();
        await toFirebase.PublishAsync(Snap(-9), Now.AddSeconds(3), default);
        Assert.That(firebase.Sent.Single().Update.ContainsKey("cam") && firebase.Sent.Single().Update.ContainsKey("gd"));
        Assert.That(firebase.Sent.Single().Update.ContainsKey("gs"), Is.False, "the hub's guide step was the hub's alone");

        // The hub is not disturbed by that: nothing changed for it.
        Assert.That(await toHub.PublishAsync(Snap(-9), Now.AddSeconds(4), default), Is.EqualTo(LivePublishResult.Nothing));

        // A change goes to each destination once, whatever the others did.
        await toLocal.PublishAsync(Snap(-8), Now.AddSeconds(5), default);
        await toHub.PublishAsync(Snap(-8), Now.AddSeconds(5), default);
        await toFirebase.PublishAsync(Snap(-8), Now.AddSeconds(5), default);
        Assert.Multiple(() => {
            Assert.That(local.Sent.Single().Update.ContainsKey("gd"), Is.True, "the Local link's first update is everything");
            Assert.That(hub.Sent[^1].Update.Select(p => p.Key), Is.EquivalentTo(new[] { "cam", "t" }));
            Assert.That(firebase.Sent[^1].Update.Select(p => p.Key), Is.EquivalentTo(new[] { "cam", "t" }));
            Assert.That(hub.Sent, Has.Count.EqualTo(4));
        });

        // One destination failing changes nothing for the others.
        hub.Ok = false;
        Assert.That(await toHub.PublishAsync(Snap(-7), Now.AddSeconds(6), default), Is.EqualTo(LivePublishResult.Failed));
        Assert.That(await toFirebase.PublishAsync(Snap(-7), Now.AddSeconds(6), default), Is.EqualTo(LivePublishResult.Sent));
    }

    [Test]
    public async Task While_one_update_is_being_sent_the_next_tick_is_skipped() {
        var sink = new CaptureSink { Hold = new TaskCompletionSource() };
        var publisher = new LivePublisher(sink);
        var first = publisher.PublishAsync(Snap(-10), Now, default);
        Assert.That(publisher.Busy, Is.True);
        Assert.That(await publisher.PublishAsync(Snap(-9), Now.AddSeconds(1), default), Is.EqualTo(LivePublishResult.Busy));
        Assert.That(await publisher.PublishAsync(Snap(-8), Now.AddSeconds(2), default), Is.EqualTo(LivePublishResult.Busy));
        sink.Hold.SetResult();
        Assert.That(await first, Is.EqualTo(LivePublishResult.Sent));
        sink.Hold = null;
        Assert.That(await publisher.PublishAsync(Snap(-7), Now.AddSeconds(3), default), Is.EqualTo(LivePublishResult.Sent));
        Assert.Multiple(() => {
            Assert.That(sink.Sent, Has.Count.EqualTo(2), "nothing queued up behind the slow one");
            Assert.That(sink.Sent[1].Update["cam"]!["tmp"]!.GetValue<double>(), Is.EqualTo(-7), "the latest wins");
        });
    }

    [Test]
    public async Task Low_bandwidth_pacing_never_holds_a_full_update_back() {
        var sink = new CaptureSink();
        var tick = TimeSpan.FromSeconds(5);
        var publisher = new LivePublisher(sink) { MinInterval = () => tick };
        await publisher.PublishAsync(Snap(-10), Now, default);
        Assert.That(await publisher.PublishAsync(Snap(-9), Now.AddSeconds(2), default), Is.EqualTo(LivePublishResult.Paced));
        Assert.That(await publisher.PublishAsync(Snap(-9), Now.AddSeconds(4.9), default), Is.EqualTo(LivePublishResult.Paced));
        Assert.That(await publisher.PublishAsync(Snap(-9), Now.AddSeconds(5), default), Is.EqualTo(LivePublishResult.Sent));
        publisher.RequestFull();
        Assert.That(await publisher.PublishAsync(Snap(-9), Now.AddSeconds(6), default), Is.EqualTo(LivePublishResult.Sent), "someone joined");
        tick = TimeSpan.Zero;
        Assert.That(await publisher.PublishAsync(Snap(-8), Now.AddSeconds(7), default), Is.EqualTo(LivePublishResult.Sent), "low bandwidth unticked");
    }

    [Test]
    public async Task Guide_steps_alone_wait_for_the_batch_as_on_the_firebase_lane() {
        var sink = new CaptureSink();
        var publisher = new LivePublisher(sink) { StepBatch = TimeSpan.FromSeconds(2) };
        await publisher.PublishAsync(Snap(-10), Now, default);
        publisher.AddGuideStep(new LiveGuideStep(Now.AddSeconds(1), 0.3, -0.1));
        Assert.That(await publisher.PublishAsync(Snap(-10, rms: 0.62, steps: 41), Now.AddSeconds(1), default), Is.EqualTo(LivePublishResult.Paced));
        Assert.That(await publisher.PublishAsync(Snap(-9), Now.AddSeconds(1.5), default), Is.EqualTo(LivePublishResult.Sent), "a real change goes at once");
        Assert.That(sink.Sent[^1].Update["gs"]!.AsArray(), Has.Count.EqualTo(1), "and takes the waiting step with it");
    }

    [Test]
    public async Task With_guide_steps_switched_off_buffered_steps_are_dropped_not_sent() {
        var sink = new CaptureSink();
        var allowed = true;
        var publisher = new LivePublisher(sink) { GuideSteps = () => allowed, History = _ => allowed ? new JsonArray() : null };
        await publisher.PublishAsync(Snap(-10), Now, default);
        publisher.AddGuideStep(new LiveGuideStep(Now.AddSeconds(1), 0.3, -0.1));
        allowed = false;
        publisher.RequestFull();
        await publisher.PublishAsync(Snap(-9), Now.AddSeconds(1), default);
        allowed = true;
        await publisher.PublishAsync(Snap(-8), Now.AddSeconds(2), default);
        Assert.That(sink.Sent.Any(s => s.Update.ContainsKey("gs") || s.Update.ContainsKey("gh")), Is.False);
    }

    [Test]
    public async Task A_destinations_own_fields_ride_along_or_make_an_update_of_their_own() {
        var sink = new CaptureSink();
        string? frame = "frame-1";
        var publisher = new LivePublisher(sink) {
            Extras = (update, snapshot, full, now) => {
                if (frame is null) return update;
                update ??= new JsonObject { ["t"] = now.ToUnixTimeMilliseconds() };
                update["lf"] = frame;
                frame = null;
                return update;
            }
        };
        await publisher.PublishAsync(Snap(-10), Now, default);
        Assert.That(sink.Sent[0].Update["lf"]!.GetValue<string>(), Is.EqualTo("frame-1"));
        frame = "frame-2";
        Assert.That(await publisher.PublishAsync(Snap(-10), Now.AddSeconds(1), default), Is.EqualTo(LivePublishResult.Sent));
        Assert.That(sink.Sent[1].Update.Select(p => p.Key), Is.EquivalentTo(new[] { "t", "lf" }));
    }
}

/// <summary>What Firebase holds and what the hub holds are tracked apart.</summary>
public class NightLogDestinationTests {
    private static readonly DateTimeOffset T0 = new(2026, 11, 11, 20, 0, 0, TimeSpan.Zero);

    private static NightLog Filled(int minutes = 25) {
        var log = new NightLog(null);
        for (var s = 0; s < minutes * 60; s += 2) {
            log.Add(new LiveGuideStep(T0.AddSeconds(s), 0.3, -0.2, 120, -40));
        }
        return log;
    }

    private static string Key(int minutes) => $"{T0.AddMinutes(minutes).ToUnixTimeMilliseconds()}";

    [Test]
    public void Each_destination_is_asked_and_sent_on_its_own() {
        var log = Filled();
        var now = T0.AddMinutes(25);
        log.CloudHas([]);
        Assert.Multiple(() => {
            Assert.That(log.KnowsCloud, Is.True);
            Assert.That(log.Knows(NightLog.Firebase), Is.True);
            Assert.That(log.Knows(NightLog.Hub), Is.False);
            Assert.That(log.DueBlocks(now, "arcsec", destination: NightLog.Hub), Is.Null, "the hub hasn't said what it holds");
        });

        // Firebase takes both finished blocks; the hub is still down.
        var toFirebase = log.DueBlocks(now, "arcsec")!;
        log.Sent(toFirebase);
        Assert.That(log.DueBlocks(now, "arcsec"), Is.Null);

        // The hub comes up holding the first block already: it gets only the second, and Firebase nothing again.
        log.CloudHas([Key(0)], NightLog.Hub);
        var toHub = log.DueBlocks(now, "arcsec", destination: NightLog.Hub, removeOld: false)!;
        Assert.That(toHub.Select(p => p.Key), Is.EqualTo(new[] { Key(10) }));
        Assert.That(toHub[Key(10)]!.ToJsonString(), Is.EqualTo(toFirebase[Key(10)]!.ToJsonString()), "the same block, byte for byte");
        Assert.That(log.DueBlocks(now, "arcsec"), Is.Null, "nothing is sent to Firebase twice because the hub was behind");

        // Not acknowledged yet: still due for the hub. Acknowledged: done.
        Assert.That(log.DueBlocks(now, "arcsec", destination: NightLog.Hub, removeOld: false), Is.Not.Null);
        log.Sent(toHub, NightLog.Hub);
        Assert.That(log.DueBlocks(now, "arcsec", destination: NightLog.Hub, removeOld: false), Is.Null);
    }

    [Test]
    public void One_destination_down_never_holds_the_other_back() {
        var log = Filled(45);
        var now = T0.AddMinutes(45);
        log.CloudHas([], NightLog.Hub);
        // Firebase never answers (lane down all night): the hub still gets every block, six at most per message.
        var sent = new List<string>();
        while (log.DueBlocks(now, "arcsec", destination: NightLog.Hub, removeOld: false) is { } update) {
            sent.AddRange(update.Select(p => p.Key));
            log.Sent(update, NightLog.Hub);
        }
        Assert.That(sent, Is.EqualTo(new[] { Key(0), Key(10), Key(20), Key(30) }));
        Assert.That(log.KnowsCloud, Is.False);

        // And the other way round.
        log.Forget(NightLog.Hub);
        log.CloudHas([]);
        Assert.That(log.DueBlocks(now, "arcsec")!.Count, Is.EqualTo(4));
        Assert.That(log.DueBlocks(now, "arcsec", destination: NightLog.Hub), Is.Null);
    }

    [Test]
    public void The_hub_is_never_sent_the_nulls_that_delete_old_blocks() {
        var log = Filled();
        var old = $"{T0.AddHours(-40).ToUnixTimeMilliseconds()}";
        log.CloudHas([old]);
        log.CloudHas([old], NightLog.Hub);
        var now = T0.AddMinutes(25);
        var toFirebase = log.DueBlocks(now, "arcsec")!;
        var toHub = log.DueBlocks(now, "arcsec", destination: NightLog.Hub, removeOld: false)!;
        Assert.Multiple(() => {
            Assert.That(toFirebase.ContainsKey(old) && toFirebase[old] is null, "Firebase: the plugin removes blocks after 36 hours");
            Assert.That(toHub.ContainsKey(old), Is.False, "the hub prunes itself");
            Assert.That(toHub.All(p => p.Value is not null));
            Assert.That(toHub.Count, Is.EqualTo(2));
        });
    }

    [Test]
    public void A_hub_that_lost_its_blocks_gets_them_again() {
        var log = Filled();
        var now = T0.AddMinutes(25);
        log.CloudHas([], NightLog.Hub);
        log.Sent(log.DueBlocks(now, "arcsec", destination: NightLog.Hub, removeOld: false)!, NightLog.Hub);
        Assert.That(log.DueBlocks(now, "arcsec", destination: NightLog.Hub, removeOld: false), Is.Null);
        // After a reconnect the hub is asked again; a replaced hub says it holds nothing.
        log.CloudHas([], NightLog.Hub);
        Assert.That(log.DueBlocks(now, "arcsec", destination: NightLog.Hub, removeOld: false)!.Count, Is.EqualTo(2));
    }
}

/// <summary>The hub's copy of the outbox: tracked apart from what goes to ingest.</summary>
public class OutboxDestinationTests {
    private string root = null!;

    [SetUp]
    public void SetUp() => root = Path.Combine(Path.GetTempPath(), "nm-dest-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown() {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Test]
    public void Every_item_is_copied_and_each_destination_is_emptied_by_its_own_acknowledgement() {
        var outbox = new DurableOutbox(root);
        var hub = outbox.AddDestination("hub", () => true);
        var added = 0;
        hub.Added += () => added++;
        outbox.Enqueue(OutboxTests.Event("e1"));
        outbox.Enqueue(OutboxTests.Event("e2"));
        outbox.Enqueue(new CommandResultItem { Id = "r1", Timestamp = DateTimeOffset.UnixEpoch, CommandId = "c1", CommandType = "ping", Outcome = "executed" });

        var copies = hub.Peek(10);
        Assert.Multiple(() => {
            Assert.That(added, Is.EqualTo(3));
            Assert.That(copies.Select(c => (c.Id, c.Kind)), Is.EqualTo(new[] { ("e1", "event"), ("e2", "event"), ("r1", "commandResult") }));
            Assert.That(JsonNode.Parse(copies[2].Json)!["commandId"]!.GetValue<string>(), Is.EqualTo("c1"), "the item as ingest takes it");
            Assert.That(JsonNode.Parse(copies[2].Json)!["type"]!.GetValue<string>(), Is.EqualTo("commandResult"));
        });

        // Ingest delivers everything: the hub's copies stay until the hub says so.
        outbox.Complete(outbox.Peek(10, long.MaxValue));
        Assert.That((outbox.Count, hub.Count), Is.EqualTo((0, 3)));

        // The hub acknowledges one: nothing else moves.
        Assert.That(hub.Complete("e2"), Is.True);
        Assert.That(hub.Complete("e2"), Is.False, "an acknowledgement twice (a duplicate) is harmless");
        Assert.That(hub.Peek(10).Select(c => c.Id), Is.EqualTo(new[] { "e1", "r1" }));
    }

    [Test]
    public void The_hub_acknowledging_first_leaves_ingest_untouched() {
        var outbox = new DurableOutbox(root);
        var hub = outbox.AddDestination("hub", () => true);
        outbox.Enqueue(OutboxTests.Event("e1"), [1, 2, 3]);
        hub.Complete("e1");
        var entry = outbox.Peek(10, long.MaxValue).Single();
        Assert.That(entry.Item.Id, Is.EqualTo("e1"));
        Assert.That(entry.BlobPath, Is.Not.Null, "its picture is still there for ingest");
        Assert.That(hub.Count, Is.EqualTo(0));
    }

    [Test]
    public void Nothing_is_copied_while_the_destination_is_off_and_copies_survive_a_restart() {
        var on = false;
        var outbox = new DurableOutbox(root);
        var hub = outbox.AddDestination("hub", () => on);
        outbox.Enqueue(OutboxTests.Event("e1"));
        on = true;
        outbox.Enqueue(OutboxTests.Event("e2"));
        outbox.Enqueue(OutboxTests.Event("e3"));
        Assert.That(outbox.Count, Is.EqualTo(3));
        Assert.That(hub.Peek(10).Select(c => c.Id), Is.EqualTo(new[] { "e2", "e3" }));
        Assert.That(outbox.AddDestination("hub", () => false), Is.SameAs(hub), "asked again: the same queue");

        var again = new DurableOutbox(root).AddDestination("hub", () => true);
        Assert.That(again.Peek(10).Select(c => c.Id), Is.EqualTo(new[] { "e2", "e3" }), "NINA restarted: still waiting for the hub, in order");
        again.Add("e4", "event", "{}");
        Assert.That(again.Peek(10).Select(c => c.Id), Is.EqualTo(new[] { "e2", "e3", "e4" }));
        again.Clear();
        Assert.That(again.Count, Is.EqualTo(0));
        Assert.That(new DurableOutbox(root).Count, Is.EqualTo(3), "clearing the hub's copies never touches ingest's");
    }

    [Test]
    public void A_destination_that_cannot_take_an_item_never_stops_ingest_getting_it() {
        var outbox = new DurableOutbox(root);
        var throwing = outbox.AddDestination("hub", () => throw new InvalidOperationException("boom"));
        Assert.DoesNotThrow(() => outbox.Enqueue(OutboxTests.Event("e1")));
        Assert.That((outbox.Count, throwing.Count), Is.EqualTo((1, 0)));

        var small = new DestinationQueue("hub2", Path.Combine(root, "small"), maxItems: 10, maxRecordBytes: 50);
        Assert.Multiple(() => {
            Assert.That(small.Add("big", "event", new string('x', 51)), Is.False, "too large for the hub: not copied");
            Assert.That(small.TooLarge, Is.EqualTo(1));
            Assert.That(small.Add("has space", "event", "{}"), Is.False, "an id the hub would refuse");
            Assert.That(small.Add("ok", "bad-kind", "{}"), Is.False);
            Assert.That(small.Add("ok", "event", "{}"), Is.True);
            Assert.That(small.Add("ok", "event", "{}"), Is.True, "the same id twice is one record");
            Assert.That(small.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public void It_is_bounded_and_the_oldest_copies_go_first() {
        var queue = new DestinationQueue("hub", Path.Combine(root, "q"), maxItems: 3);
        for (var i = 0; i < 5; i++) queue.Add($"e{i}", "event", "{}");
        Assert.Multiple(() => {
            Assert.That(queue.Peek(10).Select(c => c.Id), Is.EqualTo(new[] { "e2", "e3", "e4" }));
            Assert.That(queue.Evicted, Is.EqualTo(2));
            Assert.That(Directory.GetFiles(Path.Combine(root, "q")), Has.Length.EqualTo(3), "no file left behind");
        });
    }

    [Test]
    public void Peek_skips_what_is_on_its_way_and_set_aside_keeps_the_file_for_support() {
        var queue = new DestinationQueue("hub", Path.Combine(root, "q"));
        for (var i = 0; i < 4; i++) queue.Add($"e{i}", "event", $$"""{"n":{{i}}}""");
        Assert.That(queue.Peek(2, id => id is "e0" or "e2").Select(c => c.Id), Is.EqualTo(new[] { "e1", "e3" }));

        Assert.That(queue.SetAside("e1"), Is.True);
        Assert.Multiple(() => {
            Assert.That(queue.Contains("e1"), Is.False);
            Assert.That(queue.SetAsideCount, Is.EqualTo(1));
            Assert.That(Directory.GetFiles(queue.SetAsideDirectory).Single(), Does.EndWith("-event-e1.json"));
            Assert.That(queue.Peek(10).Select(c => c.Id), Is.EqualTo(new[] { "e0", "e2", "e3" }));
        });
    }
}

/// <summary>A command runs once, whichever way (and however often) it arrives.</summary>
public class CommandOnceTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 21, 0, 0, TimeSpan.Zero);
    private string root = null!;

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-once-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    internal sealed class CountingExecutor : ICommandExecutor {
        public int Parks;
        public Func<Task>? WhileParking { get; set; }
        public Task AbortSequenceAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopGuidingAsync(CancellationToken token) => Task.CompletedTask;
        public async Task ParkMountAsync(CancellationToken token) {
            Interlocked.Increment(ref Parks);
            if (WhileParking is { } during) await during();
        }
        public Task CloseDomeAsync(CancellationToken token) => Task.CompletedTask;
        public Task WarmCameraAsync(CancellationToken token) => Task.CompletedTask;
        public bool IsAvailable(string commandType) => true;
        public bool MountConfirmedParked() => true;
    }

    internal static RemoteCommand Park(string id, DateTimeOffset now, int ttlSeconds = 300) => new() {
        Id = id, Type = CommandTypes.ParkMount, RigId = "Main", IssuedAt = now, ExpiresAt = now.AddSeconds(ttlSeconds), IssuedBy = "ann@example.org",
    };

    private string IdsPath => Path.Combine(root, "processed-commands.txt");

    [Test]
    public async Task The_same_id_from_the_check_in_and_from_the_hub_runs_once() {
        var executor = new CountingExecutor();
        var time = new FakeTimeProvider(Now);
        var processor = new CommandProcessor(executor, () => new HashSet<string> { CommandTypes.ParkMount }, IdsPath, time);
        var gate = new TaskCompletionSource();
        executor.WhileParking = () => gate.Task;

        // Both copies arrive while the first is still parking.
        var fromIngest = processor.ProcessAsync([Park("c1", Now)], default);
        var fromHub = processor.ProcessAsync([Park("c1", Now)], default);
        var again = processor.ProcessAsync([Park("c1", Now)], default);
        Assert.That(processor.Seen("c1"), Is.True);
        gate.SetResult();
        var results = (await Task.WhenAll(fromIngest, fromHub, again)).SelectMany(r => r).ToList();

        Assert.Multiple(() => {
            Assert.That(executor.Parks, Is.EqualTo(1));
            Assert.That(results.Single().Outcome, Is.EqualTo(CommandOutcomes.Executed), "one result, reported once");
            Assert.That(results.Single().CommandId, Is.EqualTo("c1"));
        });
    }

    [Test]
    public async Task The_id_is_on_disk_before_the_command_runs_so_a_restart_half_way_never_runs_it_again() {
        await Task.Yield();
        var executor = new CountingExecutor();
        string[]? onDiskWhileRunning = null;
        using var dying = new CancellationTokenSource();
        executor.WhileParking = () => {
            onDiskWhileRunning = File.ReadAllLines(IdsPath);
            // NINA stops here: the processor never gets to the end of the command.
            dying.Cancel();
            throw new OperationCanceledException(dying.Token);
        };
        var time = new FakeTimeProvider(Now);
        var processor = new CommandProcessor(executor, () => new HashSet<string> { CommandTypes.ParkMount }, IdsPath, time);
        Assert.ThrowsAsync<OperationCanceledException>(async () => await processor.ProcessAsync([Park("c1", Now)], dying.Token));
        Assert.That(onDiskWhileRunning, Is.EqualTo(new[] { "c1" }));

        // After the restart the hub (which never got the acknowledgement) sends it again.
        var afterRestart = new CommandProcessor(executor, () => new HashSet<string> { CommandTypes.ParkMount }, IdsPath, time);
        var results = await afterRestart.ProcessAsync([Park("c1", Now)], default);
        // Not run again, and not left unanswered either: interrupted, outcome unknown (F2).
        Assert.That(results.Select(r => (r.CommandId, r.Outcome, r.Interrupted)), Is.EqualTo(new[] { ("c1", CommandOutcomes.Failed, (bool?)true) }));
        Assert.That(executor.Parks, Is.EqualTo(1));
        Assert.That(afterRestart.Seen("c1"), Is.True);
        Assert.That(afterRestart.Seen("c2"), Is.False);
    }

    [Test]
    public async Task An_expired_command_is_reported_expired_and_never_run_even_when_it_comes_again() {
        var executor = new CountingExecutor();
        var time = new FakeTimeProvider(Now);
        var processor = new CommandProcessor(executor, () => new HashSet<string> { CommandTypes.ParkMount }, IdsPath, time);
        time.Advance(TimeSpan.FromSeconds(301));
        var first = await processor.ProcessAsync([Park("late", Now)], default);
        var second = await processor.ProcessAsync([Park("late", Now)], default);
        Assert.Multiple(() => {
            Assert.That(first.Single().Outcome, Is.EqualTo(CommandOutcomes.Expired));
            Assert.That(second, Is.Empty, "reported once");
            Assert.That(executor.Parks, Is.EqualTo(0));
        });
    }
}

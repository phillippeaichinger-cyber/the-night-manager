using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NightManager.Core.Contracts;
using NightManager.Core.Live;

namespace NightManager.Core.Tests;

public class SnapshotSignatureTests {
    private static ObservatorySnapshot Snap(double temp, double alt, string? filter = "Ha") => new() {
        Camera = new CameraState { Connected = true, Temperature = temp, CoolerPower = 41.3 },
        Mount = new MountState { Connected = true, Altitude = alt, Azimuth = 181.2, RightAscension = 5.5912, Declination = 22.01 },
        FilterWheel = new FilterWheelState { Connected = true, CurrentFilter = filter },
    };

    [Test]
    public void Ticking_values_do_not_change_it() {
        Assert.That(SnapshotSignature.Compute(Snap(-10.02, 41.3)), Is.EqualTo(SnapshotSignature.Compute(Snap(-9.97, 43.8))));
    }

    [Test]
    public void Changes_a_person_would_notice_do() {
        var baseline = SnapshotSignature.Compute(Snap(-10, 41));
        Assert.That(SnapshotSignature.Compute(Snap(-10, 41, "OIII")), Is.Not.EqualTo(baseline));
        Assert.That(SnapshotSignature.Compute(Snap(-5, 41)), Is.Not.EqualTo(baseline));
    }
}

public class LiveTelemetryTests {
    private static readonly DateTimeOffset Now = new(2026, 10, 13, 21, 0, 0, TimeSpan.Zero);

    private static ObservatorySnapshot Snap(double temp) => new() {
        Camera = new CameraState { Connected = true, State = "exposing", Temperature = temp },
        Guider = new GuiderState { Connected = true, State = "guiding", RmsTotal = 0.61 },
    };

    [Test]
    public void Sends_everything_first_then_only_what_changed() {
        var telemetry = new LiveTelemetry();
        var first = telemetry.NextUpdate(Snap(-10), Now, TimeSpan.FromSeconds(10))!;
        Assert.That(first.ContainsKey("cam") && first.ContainsKey("gd") && first.ContainsKey("t"));

        Assert.That(telemetry.NextUpdate(Snap(-10), Now.AddSeconds(1), TimeSpan.FromSeconds(10)), Is.Null, "nothing new, keep-alive not due");

        var second = telemetry.NextUpdate(Snap(-9.5), Now.AddSeconds(2), TimeSpan.FromSeconds(10))!;
        Assert.That(second.ContainsKey("cam"), Is.True);
        Assert.That(second.ContainsKey("gd"), Is.False);

        var keepAlive = telemetry.NextUpdate(Snap(-9.5), Now.AddSeconds(13), TimeSpan.FromSeconds(10))!;
        Assert.That(keepAlive.Select(p => p.Key), Is.EqualTo(new[] { "t" }));
    }

    [Test]
    public void Carries_the_guide_steps_since_the_last_send() {
        var telemetry = new LiveTelemetry();
        telemetry.NextUpdate(Snap(-10), Now, TimeSpan.FromSeconds(10));
        telemetry.AddGuideStep(new LiveGuideStep(Now.AddSeconds(1), 0.31, -0.12));
        telemetry.AddGuideStep(new LiveGuideStep(Now.AddSeconds(3), -0.2, 0.05));
        var update = telemetry.NextUpdate(Snap(-10), Now.AddSeconds(4), TimeSpan.FromSeconds(10))!;
        Assert.That(update["gs"]!.AsArray(), Has.Count.EqualTo(2));
        Assert.That(update["gs"]![0]![1]!.GetValue<double>(), Is.EqualTo(0.31));
    }

    [Test]
    public void Guiding_rms_wobble_and_step_count_wait_for_the_step_batch() {
        static ObservatorySnapshot Guiding(double rms, int steps, string state = "guiding") => new() {
            Guider = new GuiderState { Connected = true, State = state, RmsTotal = rms, RmsRa = rms * 0.7, RmsDec = rms * 0.7, RmsSteps = steps },
        };
        var telemetry = new LiveTelemetry();
        telemetry.NextUpdate(Guiding(0.61, 40), Now, TimeSpan.FromSeconds(10));
        Assert.Multiple(() => {
            Assert.That(telemetry.HasSectionChanges(Guiding(0.62, 41)), Is.False, "one more step, RMS a hair different");
            Assert.That(telemetry.HasSectionChanges(Guiding(0.70, 42)), Is.True, "the RMS really moved");
            Assert.That(telemetry.HasSectionChanges(Guiding(0.61, 41, "settling")), Is.True, "something else changed");
        });
        // The exact numbers still go with the next send.
        var update = telemetry.NextUpdate(Guiding(0.62, 41), Now.AddSeconds(2), TimeSpan.FromSeconds(10))!;
        Assert.That(update["gd"]!["rms"]!.GetValue<double>(), Is.EqualTo(0.62));
    }

    [Test]
    public void After_a_reset_everything_goes_again() {
        var telemetry = new LiveTelemetry();
        telemetry.NextUpdate(Snap(-10), Now, TimeSpan.FromSeconds(10));
        telemetry.Reset();
        Assert.That(telemetry.NextUpdate(Snap(-10), Now.AddSeconds(1), TimeSpan.FromSeconds(10))!.ContainsKey("cam"), Is.True);
    }

    private static string Dz(params (DateTimeOffset From, DateTimeOffset To)[] periods) =>
        "[" + string.Join(",", periods.Select(p => $"[{p.From.ToUnixTimeMilliseconds()},{p.To.ToUnixTimeMilliseconds()}]")) + "]";

    [Test]
    public void A_dither_appears_in_the_guider_section_and_drops_out_after_fifteen_minutes() {
        var log = new NightLog(null);
        var telemetry = new LiveTelemetry { RecentDithers = now => log.RecentDithers(now) };
        var keepAlive = TimeSpan.FromSeconds(10);

        var first = telemetry.NextUpdate(Snap(-10), Now, keepAlive)!;
        Assert.That(first["gd"]!.AsObject().ContainsKey("dz"), Is.False, "no dithers: the key is left out");

        var from = Now.AddSeconds(60);
        var to = Now.AddSeconds(75);
        log.Dithered(from, to);
        Assert.That(telemetry.HasSectionChanges(Snap(-10), Now.AddSeconds(76)), Is.True, "a new dither is a change worth sending now");
        var after = telemetry.NextUpdate(Snap(-10), Now.AddSeconds(76), keepAlive)!;
        Assert.Multiple(() => {
            Assert.That(after["gd"]!["dz"]!.ToJsonString(), Is.EqualTo(Dz((from, to))));
            Assert.That(after["gd"]!["st"]!.GetValue<string>(), Is.EqualTo("guiding"), "the rest of the section is as before");
            Assert.That(after["gd"]!["rms"]!.GetValue<double>(), Is.EqualTo(0.61));
        });

        Assert.That(telemetry.HasSectionChanges(Snap(-10), Now.AddSeconds(78)), Is.False);
        Assert.That(telemetry.NextUpdate(Snap(-10), Now.AddSeconds(78), keepAlive), Is.Null, "the same dithers are not sent again");

        // Still there one second before fifteen minutes after it ended; gone one second after.
        Assert.That(telemetry.HasSectionChanges(Snap(-10), to.AddMinutes(15).AddSeconds(-1)), Is.False);
        Assert.That(telemetry.HasSectionChanges(Snap(-10), to.AddMinutes(15).AddSeconds(1)), Is.True);
        var later = telemetry.NextUpdate(Snap(-10), to.AddMinutes(15).AddSeconds(1), keepAlive)!;
        Assert.That(later.ContainsKey("gd"), Is.True, "the section goes again, now without the old dither");
        Assert.That(later["gd"]!.AsObject().ContainsKey("dz"), Is.False);
    }

    [Test]
    public void At_most_ten_dithers_go_the_newest_ones_oldest_first() {
        var log = new NightLog(null);
        var telemetry = new LiveTelemetry { RecentDithers = now => log.RecentDithers(now) };
        var all = Enumerable.Range(0, 12).Select(i => (From: Now.AddSeconds(i * 30), To: Now.AddSeconds(i * 30 + 12))).ToArray();
        foreach (var (from, to) in all) {
            log.Dithered(from, to);
        }
        var update = telemetry.NextUpdate(Snap(-10), Now.AddMinutes(7), TimeSpan.FromSeconds(10))!;
        Assert.Multiple(() => {
            Assert.That(update["gd"]!["dz"]!.ToJsonString(), Is.EqualTo(Dz(all[2..])), "the two oldest are left out");
            Assert.That(update["gd"]!.ToJsonString().Length, Is.LessThan(1000), "far below the hub's 16 KB a section");
        });
    }

    [Test]
    public void A_full_update_carries_the_dithers_and_none_go_while_guide_data_is_off() {
        var log = new NightLog(null);
        var on = true;
        var telemetry = new LiveTelemetry { RecentDithers = now => on ? log.RecentDithers(now) : null };
        log.Dithered(Now.AddSeconds(-40), Now.AddSeconds(-25));
        telemetry.NextUpdate(Snap(-10), Now, TimeSpan.FromSeconds(10));

        telemetry.Reset(); // someone new started watching
        var full = telemetry.NextUpdate(Snap(-10), Now.AddSeconds(1), TimeSpan.FromSeconds(10))!;
        Assert.That(full["gd"]!["dz"]!.ToJsonString(), Is.EqualTo(Dz((Now.AddSeconds(-40), Now.AddSeconds(-25)))));

        on = false;
        var off = telemetry.NextUpdate(Snap(-10), Now.AddSeconds(2), TimeSpan.FromSeconds(10))!;
        Assert.That(off["gd"]!.AsObject().ContainsKey("dz"), Is.False);

        // No guider connected: no section, so no dithers either.
        on = true;
        var gone = telemetry.NextUpdate(Snap(-10) with { Guider = null }, Now.AddSeconds(3), TimeSpan.FromSeconds(10))!;
        Assert.That(gone.ContainsKey("gd") && gone["gd"] is null, Is.True);
    }
}

public class LiveLinkTests {
    private sealed class FakeFirebase : HttpMessageHandler {
        public readonly List<(string Method, string Url, string Body)> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
            Requests.Add((request.Method.Method, request.RequestUri!.ToString(), body));
            var url = request.RequestUri!.ToString();
            if (url.Contains("signInWithCustomToken")) {
                return Json("""{"idToken":"id-1","refreshToken":"refresh-1","expiresIn":"3600"}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    /// <summary>Signs in, and answers every database request with one status (a list refused by the rules).</summary>
    private sealed class RefusingFirebase(HttpStatusCode status) : HttpMessageHandler {
        public int SignIns;
        public int Lists;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
            var url = request.RequestUri!.ToString();
            if (url.Contains("signInWithCustomToken")) {
                SignIns++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"idToken":"id-1","refreshToken":"refresh-1","expiresIn":"3600"}""", Encoding.UTF8, "application/json") });
            }
            if (request.Method == HttpMethod.Get && url.Contains("/night/")) Lists++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("""{"error":"Permission denied"}""", Encoding.UTF8, "application/json") });
        }
    }

    private static LiveLink Refused(RefusingFirebase firebase, HubLinkTests.RecordingLog log) {
        var link = new LiveLink(_ => Task.FromResult<LiveSession?>(new LiveSession { CustomToken = "custom", DatabaseUrl = "https://db.example.firebasedatabase.app", ApiKey = "key" }), log, firebase);
        typeof(LiveLink).GetProperty(nameof(LiveLink.ObservatoryId))!.SetValue(link, "obs1");
        typeof(LiveLink).GetProperty(nameof(LiveLink.RigId))!.SetValue(link, "rig1");
        return link;
    }

    [Test]
    public async Task A_refused_night_list_is_said_once_as_a_warning_and_gives_no_list() {
        var firebase = new RefusingFirebase(HttpStatusCode.Unauthorized);
        var log = new HubLinkTests.RecordingLog();
        using var link = Refused(firebase, log);

        for (var i = 0; i < 3; i++) {
            Assert.That(await link.NightKeysAsync(CancellationToken.None), Is.Null, "no list: the caller backs off as for any failure");
        }

        Assert.That(firebase.Lists, Is.EqualTo(3));
        var warnings = log.Lines.Where(l => l.Level == "Warning").ToList();
        Assert.That(warnings, Has.Count.EqualTo(1), "once for the lane, however often it is refused");
        Assert.That(warnings[0].Message, Does.Contain("night's guiding can't be sent").And.Contain("HTTP 401"));
        Assert.That(firebase.SignIns, Is.EqualTo(3), "401 may be a stale token: a new one each time, as before");
    }

    [Test]
    public async Task A_forbidden_night_list_keeps_its_token() {
        var firebase = new RefusingFirebase(HttpStatusCode.Forbidden);
        var log = new HubLinkTests.RecordingLog();
        using var link = Refused(firebase, log);

        Assert.That(await link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(await link.NightKeysAsync(CancellationToken.None), Is.Null);

        Assert.That(firebase.SignIns, Is.EqualTo(1), "the rules refused it: signing in again changes nothing");
        Assert.That(log.Lines.Count(l => l.Level == "Warning"), Is.EqualTo(1));
        Assert.That(log.Lines.Single(l => l.Level == "Warning").Message, Does.Contain("HTTP 403"));
    }

    private static LiveLink Link(FakeFirebase firebase, Func<int>? onSession = null) => new(_ => {
        onSession?.Invoke();
        return Task.FromResult<LiveSession?>(new LiveSession { CustomToken = "custom", DatabaseUrl = "https://db.example.firebasedatabase.app", ApiKey = "key" });
    }, handler: firebase);

    [Test]
    public void Knows_when_someone_is_watching() {
        using var link = Link(new FakeFirebase());
        var changes = new List<bool>();
        link.WatchedChanged += (_, watched) => changes.Add(watched);

        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/","data":null}"""));
        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/uid-1","data":{"at":1}}"""));
        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/uid-2","data":{"at":2}}"""));
        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/uid-1/at","data":3}"""));
        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/uid-1","data":null}"""));
        Assert.That(link.IsWatched, Is.True);
        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/uid-2","data":null}"""));

        Assert.That(changes, Is.EqualTo(new[] { true, false }));
        Assert.That(link.IsWatched, Is.False);
    }

    [Test]
    public void Each_new_phone_counts_as_joining_but_a_touch_does_not() {
        using var link = Link(new FakeFirebase());
        var joined = 0;
        link.WatcherJoined += (_, _) => joined++;

        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/","data":{"uid-1":{"at":1}}}"""));
        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/uid-1/at","data":3}"""));
        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/uid-2","data":{"at":2}}"""));
        link.OnWatchersEvent("put", JsonNode.Parse("""{"path":"/uid-2","data":{"at":5}}"""));

        Assert.That(joined, Is.EqualTo(2), "uid-1 at start, uid-2 later; re-announcing or touching isn't joining");
    }

    [Test]
    public void Only_new_nudges_count() {
        using var link = Link(new FakeFirebase());
        var nudges = 0;
        link.Nudged += (_, _) => nudges++;
        var old = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds();
        link.OnNudgeEvent("put", JsonNode.Parse($$$"""{"path":"/","data":{"at":{{{old}}},"reason":"command"}}"""));
        Assert.That(nudges, Is.Zero, "the last nudge from hours ago isn't news");
        link.OnNudgeEvent("put", JsonNode.Parse($$$"""{"path":"/","data":{"at":{{{old + 5000}}},"reason":"command"}}"""));
        Assert.That(nudges, Is.EqualTo(1));
    }

    /// <summary>Firebase as seen through a router that drops the connection without closing it: each stream sends its
    /// first event, then nothing more, ever.</summary>
    private sealed class SilentStreams : HttpMessageHandler {
        public int Streams;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
            var url = request.RequestUri!.ToString();
            if (url.Contains("signInWithCustomToken")) {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"idToken":"id-1","refreshToken":"refresh-1","expiresIn":"3600"}""", Encoding.UTF8, "application/json") });
            }
            Interlocked.Increment(ref Streams);
            var first = Encoding.UTF8.GetBytes("event: put\ndata: {\"path\":\"/\",\"data\":null}\n\n");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream(first)) });
        }
    }

    /// <summary>Gives its bytes, then waits for ever (until the read is cancelled).</summary>
    private sealed class HangingStream(byte[] first) : Stream {
        private int at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) {
            if (at < first.Length) {
                var n = Math.Min(buffer.Length, first.Length - at);
                first.AsMemory(at, n).CopyTo(buffer);
                at += n;
                return n;
            }
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Test]
    public async Task A_stream_gone_silent_is_opened_again() {
        var firebase = new SilentStreams();
        using var link = new LiveLink(_ => Task.FromResult<LiveSession?>(new LiveSession { CustomToken = "custom", DatabaseUrl = "https://db.example.firebasedatabase.app", ApiKey = "key" }), handler: firebase) {
            StreamIdleLimit = TimeSpan.FromMilliseconds(300),
        };
        using var stop = new CancellationTokenSource();
        var run = link.RunAsync("obs1", "rig1", stop.Token);
        var until = DateTime.UtcNow.AddSeconds(15);
        while (Volatile.Read(ref firebase.Streams) < 4 && DateTime.UtcNow < until) {
            await Task.Delay(50);
        }
        stop.Cancel();
        await run;
        Assert.That(firebase.Streams, Is.GreaterThanOrEqualTo(4), "both streams (watchers, nudge) dropped after the silence and opened again");
    }

    [Test]
    public async Task Signs_in_with_the_custom_token_and_publishes_quietly() {
        var firebase = new FakeFirebase();
        var sessions = 0;
        using var link = Link(firebase, () => ++sessions);
        typeof(LiveLink).GetProperty(nameof(LiveLink.ObservatoryId))!.SetValue(link, "obs1");
        typeof(LiveLink).GetProperty(nameof(LiveLink.RigId))!.SetValue(link, "rig1");

        Assert.That(await link.PublishAsync(new JsonObject { ["t"] = 1 }, CancellationToken.None), Is.True);
        Assert.That(await link.PublishAsync(new JsonObject { ["t"] = 2 }, CancellationToken.None), Is.True);

        Assert.That(sessions, Is.EqualTo(1), "the token is reused");
        var patches = firebase.Requests.Where(r => r.Method == "PATCH").ToList();
        Assert.That(patches, Has.Count.EqualTo(2));
        Assert.That(patches[0].Url, Does.StartWith("https://db.example.firebasedatabase.app/live/obs1/rig1.json?auth=id-1&print=silent"));
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Live;
using NightManager.Core.Logging;
using NightManager.Core.Outbox;
using NightManager.Core.Security;
using NightManager.Core.Sync;

namespace NightManager.HubSoak;

public sealed record RemoteOptions {
    /// <summary>The state file written by backend/functions/scripts/hub-e2e-dev.ts setup (test accounts, credential).</summary>
    public required string StateFile { get; init; }
    public double Minutes { get; init; } = 12;
    public required string Output { get; init; }
    /// <summary>Minutes in at which <see cref="RestartCommand"/> runs (the hub restarted from outside); null: never.</summary>
    public double? RestartAtMinutes { get; init; }
    public string? RestartCommand { get; init; }
    public int Seed { get; init; } = 11;
    public Action<string> Say { get; init; } = Console.WriteLine;
}

/// <summary>
/// DEV ONLY. The end-to-end proof against the real dev servers: a simulated rig driven through the plugin's own
/// <see cref="SyncEngine"/> (signed check-ins to https://dev-api.ninanightagent.com) and <see cref="HubLink"/> (the
/// address the check-in answer gives, wss://hub-dev.ninanightagent.com), a test phone (<see cref="TestWatcher"/>) signed
/// in as the test owner with a real dev Firebase ID token, commands issued through the normal API, an outsider and a
/// forged signature refused. Everything belongs to throwaway accounts made by hub-e2e-dev.ts, which also deletes them.
/// </summary>
public static class Remote {
    public const string DevApi = "https://dev-api.ninanightagent.com";
    public const string DevHubHost = "hub-dev.ninanightagent.com";

    private sealed record Account(string Email, string Password, string Uid);
    private sealed record State(string Api, string ObservatoryId, string RigId, string Credential, string WebKey, Account Owner, Account Outsider);

    public static async Task<int> RunAsync(RemoteOptions o, CancellationToken token) {
        var say = o.Say;
        var state = JsonSerializer.Deserialize<State>(File.ReadAllText(o.StateFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        if (state.Api.TrimEnd('/') != DevApi) throw new InvalidOperationException($"Refusing {state.Api}: dev only ({DevApi}).");
        if (!ApiCredential.TryParse(state.Credential, out var credential) || credential is null) throw new InvalidOperationException("No usable credential in the state file.");
        Directory.CreateDirectory(o.Output);
        var work = Path.Combine(o.Output, "work");
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        var failures = new List<string>();
        void Check(bool ok, string what) {
            say((ok ? "PASS  " : "FAIL  ") + what);
            if (!ok) failures.Add(what);
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var tokens = new ConcurrentDictionary<string, (string Token, DateTimeOffset At)>();
        string IdToken(Account a) {
            if (tokens.TryGetValue(a.Email, out var t) && DateTimeOffset.UtcNow - t.At < TimeSpan.FromMinutes(45)) return t.Token;
            var body = JsonSerializer.Serialize(new { email = a.Email, password = a.Password, returnSecureToken = true });
            using var res = http.PostAsync($"https://identitytoolkit.googleapis.com/v1/accounts:signInWithPassword?key={state.WebKey}", new StringContent(body, Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
            var json = JsonNode.Parse(res.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
            var fresh = json["idToken"]?.GetValue<string>() ?? throw new InvalidOperationException($"Sign-in failed for the test account ({(int)res.StatusCode}).");
            tokens[a.Email] = (fresh, DateTimeOffset.UtcNow);
            return fresh;
        }

        // MARK: The rig: the plugin's sync engine and outbox, against the dev API.
        var log = new FileLog(Path.Combine(o.Output, "rig.log"));
        var transport = new HttpApiTransport(new Uri(DevApi + "/"), "NightManager-NINA/2.5.0.0 (NINA 3.2.0.9001; hub e2e test)");
        var outbox = new DurableOutbox(Path.Combine(work, "outbox"));
        var hubQueue = outbox.AddDestination("hub", () => true);
        ClientInfo Client() => new() {
            RigId = state.RigId, RigName = "ZZ hub e2e rig", SetupId = state.RigId, SetupName = "ZZ hub e2e", RigRole = "main",
            PluginVersion = "2.5.0.0", NinaVersion = "3.2.0.9001", MachineName = "ZZ-HUB-E2E", AllowedCommands = [CommandTypes.Ping],
            // No "live": this rig gets commands in every check-in answer (and from the hub), so both paths deliver each one.
            Capabilities = ["hub", "nightBlocks"],
        };
        var sync = new SyncEngine(outbox, transport, () => credential, Client, new SyncOptions(), log: log);
        var night = new NightLog(null);
        var processor = new CommandProcessor(new NoEquipment(), () => new HashSet<string> { CommandTypes.Ping }, Path.Combine(work, "processed-commands.txt"));
        var results = new ConcurrentBag<CommandResultItem>();
        var arrivals = new ConcurrentDictionary<string, ConcurrentBag<(string Path, DateTimeOffset At)>>(StringComparer.Ordinal);
        var enqueued = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        void Enqueue(IngestItem item) {
            enqueued[item.Id] = HubMessages.KindOf(NightManager.Core.Json.NmJson.Serialize<IngestItem>(item)) ?? "?";
            sync.Enqueue(item);
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        void Run(RemoteCommand command, string path) {
            arrivals.GetOrAdd(command.Id, _ => []).Add((path, DateTimeOffset.UtcNow));
            _ = Task.Run(async () => {
                foreach (var result in await processor.ProcessAsync([command], stop.Token)) {
                    results.Add(result);
                    Enqueue(result);
                    sync.Wake();
                }
            });
        }
        sync.CommandsReceived += (_, commands) => {
            foreach (var c in commands) Run(c, "check-in");
        };
        var syncTask = Task.Run(() => sync.RunAsync(stop.Token));

        // MARK: Refusals first: a forged signature, and someone who isn't a member.
        var hubBase = new Uri($"wss://{DevHubHost}");
        var forgedStatus = await ForgedUpgradeAsync(hubBase, state.RigId, credential.KeyId);
        Check(forgedStatus == HttpStatusCode.Unauthorized, $"a forged rig signature is refused before the upgrade (HTTP {(int?)forgedStatus})");
        await using (var outsider = new TestWatcher(hubBase, () => IdToken(state.Outsider), state.ObservatoryId, state.RigId)) {
            outsider.Start();
            await outsider.WaitAsync(() => outsider.Errors.Count > 0 || outsider.Subscribed, 15);
            var refusal = outsider.Errors.FirstOrDefault()?["code"]?.GetValue<string>();
            Check(!outsider.Subscribed && refusal == "forbidden", $"a signed-in non-member cannot subscribe to the test rig (answer: {refusal ?? "none"}, subscribed: {outsider.Subscribed})");
        }

        // MARK: The switch in the check-in answer (the first check-in goes once the engine has a snapshot, as in NINA).
        var sim = new RigSimulator(o.Seed, DateTimeOffset.UtcNow, unsafeSpell: false);
        var first = sim.Next(DateTimeOffset.UtcNow).Snapshot;
        sync.UpdateSnapshot(first, SnapshotSignature.Compute(first));
        sync.Wake();
        var switchWait = Stopwatch.StartNew();
        while (!sync.Hub.Enabled && switchWait.Elapsed < TimeSpan.FromSeconds(90)) {
            await Task.Delay(500, token);
            if (switchWait.Elapsed.TotalSeconds % 10 < 0.5) sync.Wake();
        }
        Check(sync.Hub.Enabled && sync.Hub.Url?.Host == DevHubHost, $"the check-in answer switched the hub on: {sync.Hub.Mode} {sync.Hub.Url} (after {switchWait.Elapsed.TotalSeconds:0.0} s)");
        if (!sync.Hub.Enabled) {
            say($"ingest status: {sync.Status.State}, last error: {sync.Status.LastError}");
            return Finish(1);
        }

        say($"ingest: {sync.Status.State} {sync.Status.LastError}");
        ObservatorySnapshot? current = first;
        var link = new HubLink(new HubLinkOptions {
            HubUrl = sync.Hub.Url!, RigId = state.RigId, Credential = () => credential,
            Snapshot = () => Volatile.Read(ref current), NightLog = () => night, Records = hubQueue,
            OnCommand = command => {
                Run(command, "hub");
                return true;
            },
        }, log: log);

        var reference = new LiveCapture("firebase");
        var hubCapture = new LiveCapture("hub");
        reference.JournalTo(Path.Combine(o.Output, "firebase.jsonl"));
        hubCapture.JournalTo(Path.Combine(o.Output, "hub.jsonl"));
        var firebase = new LivePublisher(new CaptureSink(reference)) {
            KeepAlive = TimeSpan.FromSeconds(10), StepBatch = TimeSpan.FromSeconds(2), History = now => night.Recent(now, TimeSpan.FromMinutes(15)),
        };
        firebase.RequestFull();

        await using var phone = new TestWatcher(hubBase, () => IdToken(state.Owner), state.ObservatoryId, state.RigId, hubCapture);
        phone.Start();
        var linkTask = Task.Run(() => link.RunAsync(stop.Token));
        Check(await phone.WaitAsync(() => phone.Subscribed, 15), "the test phone (the owner, real dev ID token) subscribed through Cloudflare");

        // MARK: Streaming.
        var started = DateTimeOffset.UtcNow;
        var end = started.AddMinutes(o.Minutes);
        var restartAt = o.RestartAtMinutes is { } m && o.RestartCommand is not null ? started.AddMinutes(m) : (DateTimeOffset?)null;
        var commandTimes = new Queue<double>(new[] { 1.5, 4.0, 8.0, 10.5 }.Where(x => x < o.Minutes - 1));
        var issued = new List<(string Id, DateTimeOffset At)>();
        DateTimeOffset tickAt = DateTimeOffset.MinValue, sampleAt = started, statusAt = started.AddSeconds(60);
        DateTimeOffset? restartedAt = null;
        var gapsBeforeRestart = 0;
        var lateAt = started.AddMinutes(Math.Min(3, o.Minutes / 2));
        int? lateBackfill = null;
        say($"Streaming {o.Minutes:0.#} min as rig {state.RigId} of observatory {state.ObservatoryId}{(restartAt is null ? "" : $", hub restart at {o.RestartAtMinutes:0.#} min")}. Output: {o.Output}");
        while (DateTimeOffset.UtcNow < end && !token.IsCancellationRequested) {
            var now = DateTimeOffset.UtcNow;
            foreach (var step in sim.GuideSteps(now)) {
                night.Add(step);
                firebase.AddGuideStep(step);
                link.AddGuideStep(step);
            }
            if (now - tickAt >= TimeSpan.FromSeconds(1)) {
                tickAt = now;
                var tick = sim.Next(now);
                Volatile.Write(ref current, tick.Snapshot);
                sync.UpdateSnapshot(tick.Snapshot, SnapshotSignature.Compute(tick.Snapshot));
                if (tick.Dither is { } dither) night.Dithered(dither.From, dither.To);
                foreach (var item in tick.Items) Enqueue(item);
                await firebase.PublishAsync(tick.Snapshot, now, stop.Token);
            }
            if (now >= sampleAt && current is not null) {
                sampleAt = now.AddMinutes(1);
                night.AddSample(now, NightLog.SampleFrom(current));
            }
            if (commandTimes.Count > 0 && now >= started.AddMinutes(commandTimes.Peek())) {
                commandTimes.Dequeue();
                var id = await IssueCommandAsync(http, state, IdToken(state.Owner));
                Check(id is not null, $"command {id ?? "?"} issued through the API as the owner");
                if (id is not null) issued.Add((id, DateTimeOffset.UtcNow));
            }
            if (lateBackfill is null && now >= lateAt) {
                // A second phone opening the app mid-night: its first state must carry the last 15 minutes of steps.
                await using var late = new TestWatcher(hubBase, () => IdToken(state.Owner), state.ObservatoryId, state.RigId);
                late.Start();
                await late.WaitAsync(() => late.States > 0, 15);
                lateBackfill = (late.Telemetry.FirstOrDefault(t => t["t"]?.GetValue<string>() == "state")?["d"]?["gh"] as JsonArray)?.Count ?? 0;
                say($"[{(now - started).TotalMinutes:0.0} min] a second phone joined: its state carried {lateBackfill} guide steps; the rig's night log has {night.Recent(now, TimeSpan.FromMinutes(15)).Count}");
            }
            if (restartAt is { } at && now >= at) {
                restartAt = null;
                gapsBeforeRestart = phone.Gaps;
                restartedAt = now;
                say($"[{(now - started).TotalMinutes:0.0} min] restarting the hub: {o.RestartCommand}");
                using var p = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", o.RestartCommand!]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
                await p.WaitForExitAsync(token);
                say($"  restart command exited {p.ExitCode}");
                // While the rig is away from the hub: the hub holds this one, the check-in delivers it, and the hub sends
                // it again when the rig is back. The plugin must run it once.
                var held = await IssueCommandAsync(http, state, IdToken(state.Owner));
                Check(held is not null, $"command {held ?? "?"} issued while the rig reconnects to the hub");
                if (held is not null) issued.Add((held, DateTimeOffset.UtcNow));
                sync.Wake();
            }
            if (now >= statusAt) {
                statusAt = now.AddSeconds(60);
                var s = link.Stats;
                say($"[{(now - started).TotalMinutes:0.0} min] hub link: connects {s.Connects}, sent {s.TelemetrySent}, records acked {s.RecordsAcked}/{enqueued.Count}, night blocks {s.NightBlocksAcked}, commands {s.CommandsReceived}; phone: tel {phone.Tels}, states {phone.States}, gaps {phone.Gaps}, connections {phone.Connections}; ingest: {sync.Status.State}, {sync.Status.PendingItems} waiting");
            }
            await Task.Delay(100, token);
        }

        // MARK: Settle: the last results and records through both paths.
        say("Settling ...");
        var settle = Stopwatch.StartNew();
        while (settle.Elapsed < TimeSpan.FromSeconds(90) && (hubQueue.Count > 0 || sync.Status.PendingItems > 0 || results.Count < issued.Count)) {
            sync.Wake();
            await Task.Delay(1000, token);
        }
        await Task.Delay(3000, token);
        var loopEnd = DateTimeOffset.UtcNow;

        var expectedBlocks = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
        night.CloudHas([], "expected");
        while (night.DueBlocks(loopEnd, "arcsec", NightLog.MaxBlocksPerSend, "expected", removeOld: false) is { } due) {
            foreach (var (key, value) in due) expectedBlocks[key] = value!.DeepClone();
            night.Sent(due, "expected");
        }
        // The link sends finished blocks every 30 s: give a block that ended just before the stop time to arrive.
        var hubBlocks = await phone.NightBlocksAsync();
        for (var tries = 0; tries < 30 && !expectedBlocks.Keys.All(hubBlocks.ContainsKey); tries++) {
            await Task.Delay(3000, token);
            hubBlocks = await phone.NightBlocksAsync();
        }
        var stored = await phone.StoredRecordsAsync();
        var stats = link.Stats;
        reference.Close();
        hubCapture.Close();
        var compared = LiveComparer.Compare(reference, hubCapture);

        // MARK: Checks
        var minutes = (loopEnd - started).TotalMinutes;
        Check(minutes >= 10, $"streamed {minutes:0.0} minutes");
        Check(phone.TelBeforeState == 0, $"the phone never got an update before the rig's state ({phone.TelBeforeState})");
        Check(phone.Gaps == 0, $"no sequence gaps at the phone ({phone.Gaps}; {gapsBeforeRestart} before the restart)");
        Check(compared.FinalStateEqual, "the phone's final state equals the Firebase-format state: " + string.Join("; ", compared.FinalDifferences.Take(3)));
        Check(compared.StepsMissingOnHub == 0, $"every guide step reached the phone ({compared.StepsMissingOnHub} missing of {compared.ReferenceSteps}; backfill on join included)");
        var backfill = phone.Telemetry.Where(t => t["t"]?.GetValue<string>() == "state").Select(t => (t["d"]?["gh"] as JsonArray)?.Count ?? 0).ToList();
        Check(lateBackfill > 0, $"guide backfill: a phone joining mid-stream got {lateBackfill} steps in its first state (the test phone's states: {string.Join(", ", backfill)})");
        if (restartedAt is not null) {
            Check(stats.Connects >= 2 && phone.Connections >= 2 && phone.Epochs >= 2, $"after the hub restart the rig reconnected ({stats.Connects} connects) and the phone too ({phone.Connections} connections, {phone.Epochs} hub epochs)");
            var after = phone.Telemetry.Where(t => t["t"]?.GetValue<string>() == "tel").Count();
            Check(phone.Online == true && after > 0, "the phone has the rig online again after the restart");
        }
        foreach (var (id, _) in issued) {
            var n = results.Count(r => r.CommandId == id);
            var paths = arrivals.TryGetValue(id, out var a) ? a.Select(x => x.Path).OrderBy(x => x).ToList() : [];
            Check(n == 1, $"command {id} ran once ({n} results) though it arrived {paths.Count} times: {string.Join(", ", paths)}");
            var st = phone.CommandStatuses.Where(c => c["id"]?.GetValue<string>() == id).Select(c => c["st"]?.GetValue<string>()).ToList();
            Check(st.Contains("done"), $"the phone saw command {id} go {string.Join(" > ", st)}");
        }
        Check(stats.RecordsSetAside == 0 && hubQueue.Count == 0, $"every record reached the hub ({stats.RecordsAcked} acked, {hubQueue.Count} waiting, {stats.RecordsSetAside} set aside)");
        Check(sync.Status.PendingItems == 0, $"every record reached ingest ({sync.Status.PendingItems} waiting)");
        var storedIds = stored.Select(r => r["id"]!.GetValue<string>()).ToList();
        Check(storedIds.Count == storedIds.Distinct().Count() && storedIds.ToHashSet().SetEquals(enqueued.Keys), $"the hub holds each queued record exactly once ({storedIds.Distinct().Count()} of {enqueued.Count})");
        foreach (var (key, block) in expectedBlocks) {
            var same = hubBlocks.TryGetValue(key, out var held) && JsonNode.DeepEquals(JsonNode.Parse(held.ToJsonString()), JsonNode.Parse(block.ToJsonString()));
            if (!same) {
                File.WriteAllText(Path.Combine(o.Output, $"block-{key}-expected.json"), block.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.WriteAllText(Path.Combine(o.Output, $"block-{key}-hub.json"), held?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "null");
            }
            Check(same, $"night block {key} on the hub equals the night log's");
        }
        var twice = arrivals.Count(a => a.Value.Count >= 2 && a.Value.Select(x => x.Path).Distinct().Count() == 2);
        Check(twice >= 1, $"{twice} command(s) arrived by both paths (check-in and hub) and still ran once");
        Check(expectedBlocks.Count > 0, $"{expectedBlocks.Count} finished ten-minute block(s) to compare");

        var lat = phone.Latencies.OrderBy(x => x).ToList();
        double Pct(double p) => lat.Count == 0 ? double.NaN : lat[Math.Min(lat.Count - 1, (int)Math.Floor(p * (lat.Count - 1)))];
        var numbers = new JsonObject {
            ["minutes"] = Math.Round(minutes, 2), ["observatoryId"] = state.ObservatoryId, ["rigId"] = state.RigId, ["hubUrl"] = sync.Hub.Url!.ToString(),
            ["linkConnects"] = stats.Connects, ["telemetrySent"] = stats.TelemetrySent, ["fullSnapshots"] = stats.FullSnapshotsSent, ["resyncs"] = stats.Resyncs, ["hubErrors"] = stats.Errors,
            ["phoneTels"] = phone.Tels, ["phoneStates"] = phone.States, ["phoneGaps"] = phone.Gaps, ["phoneConnections"] = phone.Connections, ["hubEpochs"] = phone.Epochs,
            ["latencySamples"] = lat.Count, ["latencyMedianMs"] = Pct(0.5), ["latencyP95Ms"] = Pct(0.95), ["latencyMaxMs"] = lat.Count == 0 ? double.NaN : lat[^1],
            ["records"] = enqueued.Count, ["recordsAckedByHub"] = stats.RecordsAcked, ["recordsDuplicateAcks"] = stats.RecordsDuplicate, ["recordsOnHub"] = storedIds.Count,
            ["lateJoinBackfillSteps"] = lateBackfill, ["nightBlocksExpected"] = expectedBlocks.Count, ["nightBlocksOnHub"] = hubBlocks.Count,
            ["commands"] = new JsonArray(issued.Select(c => (JsonNode)new JsonObject {
                ["id"] = c.Id, ["results"] = results.Count(r => r.CommandId == c.Id),
                ["arrived"] = new JsonArray((arrivals.TryGetValue(c.Id, out var a) ? a.OrderBy(x => x.At).Select(x => (JsonNode)$"{x.Path} +{(x.At - c.At).TotalSeconds:0.0}s") : []).ToArray()),
            }).ToArray()),
            ["sectionValuesMissingOnHub"] = compared.ValuesMissingOnHub, ["guideStepsFirebase"] = compared.ReferenceSteps, ["guideStepsHub"] = compared.HubSteps,
            ["failures"] = new JsonArray(failures.Select(f => (JsonNode)f).ToArray()),
        };
        File.WriteAllText(Path.Combine(o.Output, "report.json"), numbers.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(o.Output, "records.json"), new JsonObject(enqueued.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))).ToJsonString());
        say($"latency rig -> hub -> phone through Cloudflare: median {Pct(0.5):0} ms, p95 {Pct(0.95):0} ms, worst {(lat.Count == 0 ? double.NaN : lat[^1]):0} ms ({lat.Count} updates)");
        say(compared.Describe());

        // As NINA closing: everything flushed to ingest, the link closed.
        stop.Cancel();
        try {
            await Task.WhenAll(linkTask, syncTask).WaitAsync(TimeSpan.FromSeconds(5));
        } catch (Exception) {
        }
        for (var i = 0; i < 3 && sync.Status.PendingItems > 0; i++) {
            using var t = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await sync.FlushOnceAsync(t.Token); } catch (Exception) { }
        }
        log.Dispose();
        transport.Dispose();
        try { Directory.Delete(work, recursive: true); } catch (Exception) { }
        return Finish(failures.Count == 0 ? 0 : 1);

        int Finish(int code) {
            say(code == 0 ? "E2E PASSED" : $"E2E FAILED ({failures.Count}): " + string.Join(" | ", failures));
            return code;
        }
    }

    /// <summary>The rig's upgrade signed with a secret that isn't the credential's: the hub must answer 401, not a socket.</summary>
    private static async Task<HttpStatusCode?> ForgedUpgradeAsync(Uri hub, string rigId, string keyId) {
        using var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        var timestamp = NightManager.Core.Json.Timestamps.Format(DateTimeOffset.UtcNow);
        var path = "/rig/" + rigId;
        ws.Options.SetRequestHeader("x-nm-key", keyId);
        ws.Options.SetRequestHeader("x-nm-timestamp", timestamp);
        ws.Options.SetRequestHeader("x-nm-signature", RequestSigner.ComputeSignature(Convert.ToHexString(Guid.NewGuid().ToByteArray()), "GET", path, timestamp, []));
        try {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(new Uri(hub, path + "?v=1"), cancel.Token);
            return HttpStatusCode.SwitchingProtocols;
        } catch (WebSocketException) {
            return ws.HttpStatusCode;
        }
    }

    private static async Task<string?> IssueCommandAsync(HttpClient http, State state, string idToken) {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{DevApi}/v2/observatories/{state.ObservatoryId}/commands") {
            Content = new StringContent(JsonSerializer.Serialize(new { type = CommandTypes.Ping, rigId = state.RigId }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", idToken);
        using var res = await http.SendAsync(request);
        var text = await res.Content.ReadAsStringAsync();
        return res.StatusCode == HttpStatusCode.Created ? JsonNode.Parse(text)?["commandId"]?.GetValue<string>() : null;
    }

    private sealed class NoEquipment : ICommandExecutor {
        public Task AbortSequenceAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopGuidingAsync(CancellationToken token) => Task.CompletedTask;
        public Task ParkMountAsync(CancellationToken token) => Task.CompletedTask;
        public Task CloseDomeAsync(CancellationToken token) => Task.CompletedTask;
        public Task WarmCameraAsync(CancellationToken token) => Task.CompletedTask;
        public bool IsAvailable(string commandType) => commandType == CommandTypes.Ping;
        public bool MountConfirmedParked() => false;
    }

    private sealed class FileLog(string path) : INmLog, IDisposable {
        private readonly StreamWriter writer = new(path, append: false) { AutoFlush = true };
        private void Write(string level, string message) {
            lock (writer) writer.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {level,-7} {message}");
        }
        public void Debug(string message) => Write("DEBUG", message);
        public void Info(string message) => Write("INFO", message);
        public void Warning(string message) => Write("WARNING", message);
        public void Error(string message, Exception? exception = null) => Write("ERROR", message + (exception is null ? "" : " " + exception.Message));
        public void Dispose() {
            lock (writer) writer.Dispose();
        }
    }
}

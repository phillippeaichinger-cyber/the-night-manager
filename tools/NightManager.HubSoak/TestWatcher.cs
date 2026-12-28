using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace NightManager.HubSoak;

/// <summary>
/// A phone's end of the hub, for tests: signs in with a token, subscribes to one rig and follows the protocol's
/// phone rules (PROTOCOL.md §7): the first message about the rig must be its <c>state</c>, every <c>tel</c> must be
/// the next sequence number (a gap is counted and answered with <c>get</c>), a <c>state</c> replaces what is kept.
/// Reconnects by itself (a hub restart) and subscribes again. Everything it saw is kept for the test to look at.
/// </summary>
public sealed class TestWatcher : IAsyncDisposable {
    private readonly Uri hub;
    private readonly Func<string> token;
    private readonly string observatory;
    private readonly string rig;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> answers = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private readonly List<JsonObject> records = [];
    private readonly List<JsonObject> commandStatuses = [];
    private readonly List<JsonObject> presence = [];
    private readonly List<JsonObject> telemetry = [];
    private readonly List<JsonObject> errors = [];
    private readonly List<double> latencies = [];
    private ClientWebSocket? socket;
    private Task? loop;
    private long? lastSeq;
    private long? epoch;
    private bool haveState;
    private int rid;

    public TestWatcher(Uri hub, Func<string> token, string observatory, string rig, LiveCapture? capture = null) {
        this.hub = hub;
        this.token = token;
        this.observatory = observatory;
        this.rig = rig;
        Capture = capture ?? new LiveCapture("hub");
    }

    /// <summary>The merged view a phone would hold.</summary>
    public LiveCapture Capture { get; }

    public int Connections { get; private set; }
    public int States { get; private set; }
    public int Tels { get; private set; }
    public int FullTels { get; private set; }
    /// <summary>A <c>tel</c> whose sequence number was not the last one plus one (within one hub epoch).</summary>
    public int Gaps { get; private set; }
    /// <summary>A <c>tel</c> that arrived before the rig's <c>state</c> (must never happen).</summary>
    public int TelBeforeState { get; private set; }
    public int Epochs { get; private set; }
    public long? LastSeq { get { lock (gate) return lastSeq; } }
    public bool? Online { get; private set; }
    public int WatchersSeen { get; private set; }
    public bool Subscribed { get; private set; }

    public IReadOnlyList<JsonObject> Records { get { lock (gate) return records.ToList(); } }
    public IReadOnlyList<JsonObject> CommandStatuses { get { lock (gate) return commandStatuses.ToList(); } }
    public IReadOnlyList<JsonObject> Presence { get { lock (gate) return presence.ToList(); } }
    /// <summary>Every <c>err</c> and <c>sub.end</c> the hub sent (an outsider's refused <c>sub</c> lands here).</summary>
    public IReadOnlyList<JsonObject> Errors { get { lock (gate) return errors.ToList(); } }
    /// <summary>
    /// For each applied <c>tel</c>: arrival time here minus the rig's own clock in <c>d.t</c>, in ms. Meaningful when the
    /// rig runs on this machine (one clock): the rig-to-phone latency through the hub and everything in front of it.
    /// </summary>
    public IReadOnlyList<double> Latencies { get { lock (gate) return latencies.ToList(); } }
    /// <summary>Every <c>state</c> and <c>tel</c> about the rig, in the order received.</summary>
    public IReadOnlyList<JsonObject> Telemetry { get { lock (gate) return telemetry.ToList(); } }

    public void Start() => loop ??= Task.Run(RunAsync);

    public async Task<bool> WaitAsync(Func<bool> condition, double seconds = 10) {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until) {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    private async Task RunAsync() {
        while (!lifetime.IsCancellationRequested) {
            try {
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Authorization", "Bearer " + token());
                await ws.ConnectAsync(new Uri(hub, "/watch?v=1"), lifetime.Token);
                socket = ws;
                Connections++;
                lock (gate) {
                    haveState = false;
                    lastSeq = null;
                }
                await SendAsync(new JsonObject { ["t"] = "sub", ["obs"] = observatory, ["rigs"] = new JsonArray(rig), ["rid"] = "sub" });
                var buffer = new byte[64 * 1024];
                while (ws.State == WebSocketState.Open) {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult part;
                    do {
                        part = await ws.ReceiveAsync(buffer, lifetime.Token);
                        if (part.MessageType == WebSocketMessageType.Close) break;
                        message.Write(buffer, 0, part.Count);
                    } while (!part.EndOfMessage);
                    if (part.MessageType == WebSocketMessageType.Close) break;
                    if (JsonNode.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)) is JsonObject json) {
                        Handle(json);
                    }
                }
            } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) {
                return;
            } catch (Exception) {
                // The hub went away: try again shortly.
            }
            socket = null;
            Subscribed = false;
            try {
                await Task.Delay(300, lifetime.Token);
            } catch (OperationCanceledException) {
                return;
            }
        }
    }

    private void Handle(JsonObject message) {
        var type = message["t"]?.GetValue<string>();
        if (message["rid"] is JsonValue r && r.TryGetValue<string>(out var answered) && answers.TryRemove(answered, out var waiter)) {
            waiter.TrySetResult(message);
        }
        if (type == "sub.ok") {
            Subscribed = true;
            return;
        }
        if (type is "err" or "sub.end") {
            lock (gate) errors.Add(message);
            return;
        }
        if (message["rig"] is JsonValue about && about.TryGetValue<string>(out var which) && which != rig) {
            return;
        }
        switch (type) {
            case "state":
                lock (gate) {
                    States++;
                    var ep = message["ep"]!.GetValue<long>();
                    if (epoch != ep) {
                        epoch = ep;
                        Epochs++;
                    }
                    lastSeq = message["seq"]!.GetValue<long>();
                    haveState = true;
                    Online = message["online"]?.GetValue<bool>();
                    WatchersSeen = message["watchers"]?.GetValue<int>() ?? WatchersSeen;
                    telemetry.Add(message);
                }
                Capture.FromHub(message);
                break;
            case "tel":
                bool apply;
                lock (gate) {
                    Tels++;
                    var seq = message["seq"]!.GetValue<long>();
                    if (!haveState) {
                        TelBeforeState++;
                        apply = false;
                    } else if (seq != lastSeq + 1) {
                        Gaps++;
                        apply = false;
                        haveState = false;
                        _ = SendAsync(new JsonObject { ["t"] = "get", ["obs"] = observatory, ["rig"] = rig });
                    } else {
                        lastSeq = seq;
                        apply = true;
                        if (message["d"]?["t"] is JsonValue rigTime && rigTime.TryGetValue<long>(out var sentMs)) {
                            latencies.Add(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentMs);
                        }
                        if (message["full"] is not null) FullTels++;
                        telemetry.Add(message);
                    }
                }
                if (apply) Capture.FromHub(message);
                break;
            case "rec":
                lock (gate) records.Add(message);
                break;
            case "cmd.st":
                lock (gate) commandStatuses.Add(message);
                break;
            case "presence":
                lock (gate) presence.Add(message);
                Online = message["online"]?.GetValue<bool>();
                break;
        }
    }

    public async Task SendAsync(JsonObject message) {
        if (socket is not { State: WebSocketState.Open } ws) {
            return;
        }
        await sendGate.WaitAsync(lifetime.Token);
        try {
            await ws.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, lifetime.Token);
        } catch (Exception) {
        } finally {
            sendGate.Release();
        }
    }

    private async Task<JsonObject?> AskAsync(JsonObject message, double seconds = 10) {
        var id = "q" + Interlocked.Increment(ref rid);
        message["rid"] = id;
        var waiter = answers.GetOrAdd(id, _ => new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously));
        await SendAsync(message);
        var done = await Task.WhenAny(waiter.Task, Task.Delay(TimeSpan.FromSeconds(seconds)));
        answers.TryRemove(id, out _);
        return done == waiter.Task ? waiter.Task.Result : null;
    }

    /// <summary>Every night block the hub holds for the rig (paged with <c>night.get</c>): key → block.</summary>
    public async Task<SortedDictionary<string, JsonNode>> NightBlocksAsync() {
        var all = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
        string? after = null;
        for (var page = 0; page < 200; page++) {
            var ask = new JsonObject { ["t"] = "night.get", ["obs"] = observatory, ["rig"] = rig, ["limit"] = 36 };
            if (after is not null) ask["after"] = after;
            if (await AskAsync(ask) is not { } answer || answer["blocks"] is not JsonObject blocks) break;
            foreach (var (key, value) in blocks) all[key] = value!.DeepClone();
            if (answer["more"]?.GetValue<bool>() != true) break;
            after = answer["next"]?.GetValue<string>();
        }
        return all;
    }

    /// <summary>Every record the hub stored for the rig (paged with <c>rec.get</c>), oldest first: <c>{n, id, k, d}</c>.</summary>
    public async Task<List<JsonObject>> StoredRecordsAsync() {
        var all = new List<JsonObject>();
        long after = 0;
        for (var page = 0; page < 1000; page++) {
            if (await AskAsync(new JsonObject { ["t"] = "rec.get", ["obs"] = observatory, ["rig"] = rig, ["after"] = after, ["limit"] = 500 }) is not { } answer || answer["items"] is not JsonArray items) break;
            all.AddRange(items.Select(i => (JsonObject)i!.DeepClone()));
            if (answer["more"]?.GetValue<bool>() != true) break;
            after = answer["next"]!.GetValue<long>();
        }
        return all;
    }

    public async ValueTask DisposeAsync() {
        lifetime.Cancel();
        try {
            socket?.Abort();
            if (loop is not null) await loop.WaitAsync(TimeSpan.FromSeconds(3));
        } catch (Exception) {
        }
        lifetime.Dispose();
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using NightManager.Core.Contracts;
using NightManager.Core.Logging;
using NightManager.Core.Outbox;
using NightManager.Core.Security;

namespace NightManager.Core.Live;

/// <summary>What <see cref="HubLink"/> needs from its host, and its timings (tests shorten them).</summary>
public sealed record HubLinkOptions {
    /// <summary>The hub's address (<see cref="HubAddress.Base"/>): <c>wss://host[/prefix]</c>.</summary>
    public required Uri HubUrl { get; init; }
    public required string RigId { get; init; }
    /// <summary>The observatory credential that signs <c>/v2/ingest</c>: it signs the socket too (no other secret).</summary>
    public required Func<ApiCredential?> Credential { get; init; }
    /// <summary>The rig's latest state (null until the first one is known).</summary>
    public required Func<ObservatorySnapshot?> Snapshot { get; init; }

    /// <summary>Live updates may go (NINA's "Live updates" tick, the owner's switch in the app, "Send data"). False: no socket at all.</summary>
    public Func<bool> Allowed { get; init; } = () => true;
    /// <summary>Guide steps may go ("Live guide graph"). False: no steps, no backfill, no night blocks.</summary>
    public Func<bool> GuidingAllowed { get; init; } = () => true;
    /// <summary>A slow or metered connection: an update every 5 s, every 15 s while no phone watches.</summary>
    public Func<bool> LowBandwidth { get; init; } = () => false;
    public Func<NightLog?> NightLog { get; init; } = () => null;
    /// <summary>"arcsec" or "px", as the night blocks are labelled.</summary>
    public Func<string> GuideUnit { get; init; } = () => "arcsec";
    /// <summary>The hub's copy of the outbox (null: no records go to the hub).</summary>
    public DestinationQueue? Records { get; init; }
    /// <summary>
    /// A command arrived. True once it is safely taken (queued for the executor, which runs each id once): the hub is
    /// then told "received". Must return quickly; never runs the command itself on this thread.
    /// </summary>
    public Func<RemoteCommand, bool>? OnCommand { get; init; }

    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan LowBandwidthTick { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan LowBandwidthUnwatchedTick { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan HistoryOnConnect { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan NightSendEvery { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan NightSendBackoffMax { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan NightAnswerTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>A record with no acknowledgement for this long is sent again (PROTOCOL.md §9).</summary>
    public TimeSpan RecordResendAfter { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Records a second, and in a burst: well inside the hub's 10 messages a second for everything.</summary>
    public double RecordsPerSecond { get; init; } = 6;
    public double RecordBurst { get; init; } = 30;
    /// <summary>Records sent and not yet acknowledged (the hub takes 512).</summary>
    public int RecordsInFlight { get; init; } = 64;
    public TimeSpan PingEvery { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Nothing from the hub for this long: the socket is dead, open another.</summary>
    public TimeSpan IdleLimit { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>While the link is switched off or refused, look again this often (no network involved).</summary>
    public TimeSpan GatePoll { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>One line in the log this often at most, connected or not.</summary>
    public TimeSpan SummaryEvery { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>Counters since the link started (the dual-send comparison reads them; the log's summary line prints them).</summary>
public sealed record HubLinkStats {
    public long ConnectAttempts { get; init; }
    public long Connects { get; init; }
    public long TelemetrySent { get; init; }
    public long FullSnapshotsSent { get; init; }
    public long TelemetryFailed { get; init; }
    public long RecordsSent { get; init; }
    public long RecordsAcked { get; init; }
    public long RecordsDuplicate { get; init; }
    public long RecordsSetAside { get; init; }
    public long RecordErrors { get; init; }
    public long NightBlocksAcked { get; init; }
    public long CommandsReceived { get; init; }
    public long CommandsAcked { get; init; }
    public long Errors { get; init; }
    public long Resyncs { get; init; }
}

/// <summary>
/// The plugin's end of the hub: one WebSocket to <c>/rig/{rigId}</c> for as long as the
/// plugin runs and live data is allowed, signed with the observatory credential. Over it go the full state on every
/// connect (with the last 15 minutes of guide steps), then changes at most once a second whether or not anyone
/// watches; finished night blocks; a copy of every outbox record (kept until the hub acknowledges it); and commands
/// come back. During dual-send all of this is extra: Firebase and <c>/v2/ingest</c> work as before whatever happens
/// here. Nothing here ever runs on NINA's threads, telemetry is never queued (the latest wins), and a hub that is
/// down costs one log line when it goes, one when it's back and a summary every ten minutes.
/// </summary>
public sealed class HubLink : ILiveSink {
    private readonly HubLinkOptions options;
    private readonly IHubConnector connector;
    private readonly TimeProvider time;
    private readonly INmLog log;
    private readonly HubBackoff backoff;
    private readonly LivePublisher publisher;
    private readonly object stateGate = new();
    /// <summary>Records the hub refused as they are, by id: (the code, how often in a row).</summary>
    private readonly ConcurrentDictionary<string, (string Code, int Count)> strikes = new(StringComparer.Ordinal);

    private volatile Session? current;
    private volatile int watchers;
    private volatile bool retryRequested;
    private volatile TaskCompletionSource wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>The credential the hub said no to (HTTP 400 or 403): nothing is tried until it changes.</summary>
    private string? refusedKey;

    // Log state: one line on loss, one on recovery, a summary at most every SummaryEvery.
    private bool everConnected;
    private bool gatedLogged;
    private DateTimeOffset? downSince;
    private DateTimeOffset connectedSince;
    private int failedTries;
    private string? lastProblem;
    private DateTimeOffset nextSummary;
    private DateTimeOffset nextOddityLog = DateTimeOffset.MinValue;

    private long connectAttempts, connects, telemetrySent, fullSent, telemetryFailed, recordsSent, recordsAcked, recordsDuplicate, recordsSetAside,
        recordErrors, nightBlocksAcked, commandsReceived, commandsAcked, errors, resyncs;

    public HubLink(HubLinkOptions options, IHubConnector? connector = null, TimeProvider? time = null, INmLog? log = null, Func<double>? random = null) {
        this.options = options;
        this.connector = connector ?? new WebSocketHubConnector();
        this.time = time ?? TimeProvider.System;
        this.log = log ?? NullLog.Instance;
        backoff = new HubBackoff(random);
        publisher = new LivePublisher(this) {
            KeepAlive = options.KeepAlive,
            MinInterval = () => !options.LowBandwidth() ? TimeSpan.Zero : watchers == 0 ? options.LowBandwidthUnwatchedTick : options.LowBandwidthTick,
            GuideSteps = options.GuidingAllowed,
            History = now => options.GuidingAllowed() && options.NightLog() is { } night ? night.Recent(now, options.HistoryOnConnect) : null,
            Dithers = now => options.GuidingAllowed() && options.NightLog() is { } night ? night.RecentDithers(now) : null,
        };
        if (options.Records is { } records) {
            records.Added += Wake;
        }
    }

    /// <summary>The socket is open and the hub said hello.</summary>
    public bool IsConnected => current?.Ready == true;

    /// <summary>Phones watching this rig through the hub, as it last said (advisory: sending never depends on it).</summary>
    public int Watchers => watchers;

    /// <summary>This destination's own telemetry state (apart from the Firebase lane's and the Local link's).</summary>
    public LiveTelemetry Telemetry => publisher.Telemetry;

    public HubLinkStats Stats => new() {
        ConnectAttempts = Interlocked.Read(ref connectAttempts), Connects = Interlocked.Read(ref connects),
        TelemetrySent = Interlocked.Read(ref telemetrySent), FullSnapshotsSent = Interlocked.Read(ref fullSent), TelemetryFailed = Interlocked.Read(ref telemetryFailed),
        RecordsSent = Interlocked.Read(ref recordsSent), RecordsAcked = Interlocked.Read(ref recordsAcked), RecordsDuplicate = Interlocked.Read(ref recordsDuplicate),
        RecordsSetAside = Interlocked.Read(ref recordsSetAside), RecordErrors = Interlocked.Read(ref recordErrors), NightBlocksAcked = Interlocked.Read(ref nightBlocksAcked),
        CommandsReceived = Interlocked.Read(ref commandsReceived), CommandsAcked = Interlocked.Read(ref commandsAcked), Errors = Interlocked.Read(ref errors),
        Resyncs = Interlocked.Read(ref resyncs),
    };

    /// <summary>
    /// A guide step for the hub's stream. Taken only while connected (after a reconnect the full state's backfill
    /// covers the gap) and while guide steps are allowed. Safe from NINA's guider thread: it only queues.
    /// </summary>
    public void AddGuideStep(LiveGuideStep step) {
        if (current?.Steps == true && options.GuidingAllowed()) {
            publisher.AddGuideStep(step);
        }
    }

    /// <summary>Something changed (paired again, the plugin updated its settings): try a refused connection once more.</summary>
    public void Retry() {
        retryRequested = true;
    }

    private void Wake() => wake.TrySetResult();

    /// <summary>Runs until cancelled: connects, serves, reconnects by the protocol's rule. Never throws.</summary>
    public async Task RunAsync(CancellationToken token) {
        nextSummary = time.GetUtcNow() + options.SummaryEvery;
        try {
            if (!HubAddress.ValidRigId(options.RigId)) {
                log.Warning($"Hub link off: the rig id \"{options.RigId}\" isn't one the hub takes.");
                return;
            }
            while (!token.IsCancellationRequested) {
                TimeSpan wait;
                try {
                    wait = await OnceAsync(token).ConfigureAwait(false);
                } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    break;
                } catch (Exception ex) {
                    // Nothing may escape into the host: treat it as a failed try.
                    NoteDown($"unexpected error: {ex.Message}");
                    wait = backoff.AfterFailure();
                }
                MaybeSummary(time.GetUtcNow());
                if (wait > TimeSpan.Zero) {
                    await Task.Delay(wait, time, token).ConfigureAwait(false);
                }
            }
        } catch (OperationCanceledException) {
        } finally {
            current = null;
            if (options.Records is { } records) {
                records.Added -= Wake;
            }
        }
    }

    /// <summary>One round: wait while switched off, or connect and serve until the socket ends. Returns how long to wait.</summary>
    private async Task<TimeSpan> OnceAsync(CancellationToken token) {
        if (!options.Allowed()) {
            if (!gatedLogged) {
                gatedLogged = true;
                log.Info("Hub link off: live updates are switched off for this rig (NINA's options or the app). No connection is made.");
            }
            downSince = null;
            return options.GatePoll;
        }
        var credential = options.Credential();
        if (credential is null) {
            return options.GatePoll * 5; // not paired (yet)
        }
        if (refusedKey is not null) {
            if (refusedKey == credential.KeyId && !retryRequested) {
                return options.GatePoll * 5;
            }
            refusedKey = null;
        }
        retryRequested = false;
        if (gatedLogged) {
            gatedLogged = false;
            log.Info("Hub link: live updates are on again; connecting.");
        }

        var uri = HubAddress.Rig(options.HubUrl, options.RigId);
        var headers = RequestSigner.Sign(credential, "GET", uri.AbsolutePath, ReadOnlySpan<byte>.Empty, time.GetUtcNow());
        Interlocked.Increment(ref connectAttempts);
        IHubSocket socket;
        try {
            using var timeout = new CancellationTokenSource(options.ConnectTimeout, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            socket = await connector.ConnectAsync(uri, headers, linked.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (HubRefusedException refused) {
            return OnRefused(refused.Status, credential);
        } catch (Exception ex) {
            NoteDown(ex is OperationCanceledException ? "the hub didn't answer in time" : $"can't reach the hub ({ex.Message})");
            return backoff.AfterFailure();
        }

        using (socket) {
            var session = new Session(this, socket);
            return await session.RunAsync(token).ConfigureAwait(false);
        }
    }

    private TimeSpan OnRefused(int status, ApiCredential credential) {
        switch (status) {
            case 400:
            case 403:
                // PROTOCOL.md §12.4: no retry until something changes (an update, pairing again).
                refusedKey = credential.KeyId;
                downSince ??= time.GetUtcNow();
                log.Warning(status == 400
                    ? "Hub link stopped: the hub doesn't speak this plugin's protocol version (HTTP 400). Live data and records keep going the usual way; update the plugin."
                    : "Hub link stopped: the hub says this PC's pairing isn't for this rig (HTTP 403). Live data and records keep going the usual way; it is tried again after pairing again.");
                return options.GatePoll;
            case 401:
                NoteDown("the hub refused this PC's signature (HTTP 401): check the PC's clock; pair again if it lasts");
                return backoff.AtCap();
            default:
                NoteDown($"the hub is not taking connections (HTTP {status})");
                return backoff.AfterFailure();
        }
    }

    // MARK: ILiveSink (the publisher's telemetry goes out through the open session)

    async Task<bool> ILiveSink.SendAsync(JsonObject update, bool full, CancellationToken token) {
        var session = current;
        if (session is null || !await session.SendAsync(HubMessages.Tel(update, full), token).ConfigureAwait(false)) {
            Interlocked.Increment(ref telemetryFailed);
            return false;
        }
        Interlocked.Increment(ref telemetrySent);
        if (full) {
            Interlocked.Increment(ref fullSent);
        }
        return true;
    }

    // MARK: Log (one line on loss, one on recovery, a summary at most every ten minutes)

    private void NoteConnected(int watching) {
        lock (stateGate) {
            Connected(watching);
        }
    }

    private void NoteDown(string problem, bool expected = false) {
        lock (stateGate) {
            Down(problem, expected);
        }
    }

    private void MaybeSummary(DateTimeOffset now) {
        lock (stateGate) {
            Summary(now);
        }
    }

    private void Connected(int watching) {
        var now = time.GetUtcNow();
        Interlocked.Increment(ref connects);
        if (!everConnected) {
            log.Info($"Hub link connected to {options.HubUrl.Host} for rig {options.RigId}: live data, night blocks and records also go through the hub ({watching} watching).");
        } else {
            log.Info($"Hub link back after {Span(now - (downSince ?? now))} ({failedTries + 1} {(failedTries == 0 ? "try" : "tries")}).");
        }
        everConnected = true;
        downSince = null;
        failedTries = 0;
        lastProblem = null;
        connectedSince = now;
        nextSummary = now + options.SummaryEvery;
    }

    private void Down(string problem, bool expected) {
        var now = time.GetUtcNow();
        lastProblem = problem;
        if (downSince is null) {
            downSince = now;
            failedTries = 0;
            nextSummary = now + options.SummaryEvery;
            var line = $"Hub link {(everConnected ? "lost" : "not connected")}: {problem}. Nothing is held up: live data and records keep going the usual way. Trying again.";
            if (expected) log.Info(line); else log.Warning(line);
        } else {
            failedTries++;
            log.Debug($"Hub link still down: {problem}");
        }
    }

    private void Summary(DateTimeOffset now) {
        if (now < nextSummary) {
            return;
        }
        nextSummary = now + options.SummaryEvery;
        var s = Stats;
        var waiting = options.Records?.Count ?? 0;
        if (IsConnected) {
            log.Info($"Hub link healthy: connected {Span(now - connectedSince)}, {s.TelemetrySent} updates sent, {s.RecordsAcked} records acknowledged ({waiting} waiting), "
                + $"{s.NightBlocksAcked} night blocks, {s.CommandsReceived} commands, {Math.Max(0, s.Connects - 1)} reconnects, {watchers} watching.");
        } else if (downSince is { } since && refusedKey is null) {
            log.Info($"Hub link still down after {Span(now - since)} ({failedTries + 1} tries; last: {lastProblem ?? "unknown"}). {waiting} records are waiting for it; nothing else is affected.");
        }
    }

    /// <summary>Things that point at a bug (an error code from the hub, a refused record): one line in ten minutes at most.</summary>
    private void Oddity(string message) {
        var now = time.GetUtcNow();
        bool loud;
        lock (stateGate) {
            loud = now >= nextOddityLog;
            if (loud) {
                nextOddityLog = now + options.SummaryEvery;
            }
        }
        if (loud) log.Warning(message); else log.Debug(message);
    }

    private static string Span(TimeSpan span) =>
        span.TotalSeconds < 90 ? $"{Math.Max(0, Math.Round(span.TotalSeconds))} s"
        : span.TotalMinutes < 90 ? $"{Math.Round(span.TotalMinutes)} min"
        : $"{span.TotalHours.ToString("0.#", CultureInfo.InvariantCulture)} h";

    // MARK: One connection

    private enum EndKind { Stopping, SwitchedOff, Closed, Idle, SendFailed, ReceiveFailed, NoHello }

    private sealed record End(EndKind Kind, string? Detail = null, int? CloseCode = null);

    /// <summary>One open socket, from hello to close.</summary>
    private sealed class Session {
        private readonly HubLink link;
        private readonly HubLinkOptions options;
        private readonly IHubSocket socket;
        private readonly TimeProvider time;
        private readonly SemaphoreSlim sendGate = new(1, 1);
        private readonly CancellationTokenSource lifetime = new();
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<string, DateTimeOffset> inFlight = new(StringComparer.Ordinal);
        private readonly object nightGate = new();

        private End? end;
        private long lastReceivedTicks;
        private DateTimeOffset startedAt;
        private DateTimeOffset lastPing;
        private (long RetryMs, long JitterMs)? bye;

        // Night blocks.
        private bool nightKnown;
        private DateTimeOffset nightAskAt = DateTimeOffset.MinValue;
        private DateTimeOffset nextNightSend = DateTimeOffset.MinValue;
        private TimeSpan nightEvery;
        private (string Rid, JsonObject Update, DateTimeOffset At)? nightPending;
        private int nightRefusals;
        private int rid;
        private int blocksPerMessage = Live.NightLog.MaxBlocksPerSend;

        // Records: a small token bucket so a long catch-up never trips the hub's rate limit.
        private double recordTokens;
        private DateTimeOffset tokensAt;

        public Session(HubLink link, IHubSocket socket) {
            this.link = link;
            this.socket = socket;
            options = link.options;
            time = link.time;
            nightEvery = options.NightSendEvery;
            recordTokens = options.RecordBurst;
        }

        /// <summary>The hub said hello: telemetry may go.</summary>
        public bool Ready { get; private set; }

        /// <summary>Guide steps are being taken for this connection (from just before its backfill is read).</summary>
        public bool Steps { get; private set; }

        private DateTimeOffset LastReceived {
            get => new(Interlocked.Read(ref lastReceivedTicks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref lastReceivedTicks, value.UtcTicks);
        }

        private void Finish(EndKind kind, string? detail = null, int? closeCode = null) {
            if (Interlocked.CompareExchange(ref end, new End(kind, detail, closeCode), null) is null) {
                ended.TrySetResult();
            }
        }

        public async Task<TimeSpan> RunAsync(CancellationToken token) {
            startedAt = time.GetUtcNow();
            LastReceived = startedAt;
            lastPing = startedAt;
            tokensAt = startedAt;
            Task reader = Task.CompletedTask, ticker = Task.CompletedTask;
            using var stopping = token.Register(() => Finish(EndKind.Stopping));
            try {
                if (await HelloAsync(token).ConfigureAwait(false)) {
                    link.current = this;
                    // Steps from now on are kept; the full state's backfill (read at the first tick) covers what came before.
                    Steps = true;
                    Ready = true;
                    link.publisher.RequestFull();
                    reader = Task.Run(ReadLoopAsync);
                    ticker = Task.Run(TickLoopAsync);
                }
                await ended.Task.ConfigureAwait(false);
            } finally {
                Ready = false;
                Steps = false;
                link.current = null;
                if (end?.Kind is EndKind.Stopping or EndKind.SwitchedOff) {
                    await GoodbyeAsync(reader).ConfigureAwait(false);
                }
                lifetime.Cancel();
                socket.Abort();
                try {
                    await Task.WhenAll(reader, ticker).ConfigureAwait(false);
                } catch (Exception) {
                    // Both loops end by themselves once the socket is gone.
                }
                lifetime.Dispose();
            }
            return After(token);
        }

        /// <summary>What the end of this connection means for the log and for the next try.</summary>
        private TimeSpan After(CancellationToken token) {
            var lasted = time.GetUtcNow() - startedAt;
            var e = end ?? new End(EndKind.ReceiveFailed);
            switch (e.Kind) {
                case EndKind.Stopping:
                    token.ThrowIfCancellationRequested();
                    return TimeSpan.Zero;
                case EndKind.SwitchedOff:
                    return TimeSpan.Zero; // the next round sees the switch and says so once
                case EndKind.NoHello:
                    link.NoteDown(e.Detail ?? "the hub didn't say hello");
                    return link.backoff.AfterFailure();
                case EndKind.Closed when bye is not null || e.CloseCode == 1012:
                    link.NoteDown("the hub is restarting", expected: true);
                    return bye is { } b ? link.backoff.AfterBye(b.RetryMs, b.JitterMs) : link.backoff.AfterDrop(lasted);
                case EndKind.Closed when e.CloseCode == 4409:
                    link.NoteDown("another connection for this rig took over (is a second NINA using this profile?)");
                    return link.backoff.AfterReplaced();
                case EndKind.Closed when e.CloseCode is 4429 or 4401:
                    link.NoteDown($"the hub closed the connection ({e.CloseCode} {e.Detail})");
                    return link.backoff.AtCap();
                case EndKind.Closed:
                    link.NoteDown($"the hub closed the connection ({e.CloseCode} {e.Detail})".Replace(" )", ")"));
                    return link.backoff.AfterDrop(lasted);
                case EndKind.Idle:
                    link.NoteDown($"nothing heard from the hub for {options.IdleLimit.TotalSeconds:0} s");
                    return link.backoff.AfterDrop(lasted);
                default:
                    link.NoteDown(e.Detail ?? "the connection dropped");
                    return link.backoff.AfterDrop(lasted);
            }
        }

        private async Task<bool> HelloAsync(CancellationToken token) {
            try {
                using var timeout = new CancellationTokenSource(options.HelloTimeout, time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, timeout.Token, token);
                var frame = await socket.ReceiveAsync(linked.Token).ConfigureAwait(false);
                if (frame.IsClose) {
                    Finish(EndKind.Closed, frame.CloseReason, frame.CloseCode);
                    return false;
                }
                if (HubMessage.Parse(frame.Text!) is not { Type: "hello" } hello) {
                    Finish(EndKind.NoHello, "the hub's first message wasn't hello");
                    return false;
                }
                LastReceived = time.GetUtcNow();
                link.watchers = (int)Math.Max(0, hello.Number("watchers") ?? 0);
                if (hello.Body["limits"] is JsonObject limits) {
                    if (limits["blocks_per_msg"] is JsonValue perMessage && perMessage.TryGetValue<int>(out var blocks) && blocks > 0) {
                        blocksPerMessage = Math.Min(Live.NightLog.MaxBlocksPerSend, blocks);
                    }
                    if (options.Records is { } records && limits["rec"] is JsonValue rec && rec.TryGetValue<int>(out var recordBytes) && recordBytes > 0) {
                        records.MaxRecordBytes = recordBytes;
                    }
                }
                link.NoteConnected(link.watchers);
                return true;
            } catch (Exception ex) {
                if (end is null) {
                    Finish(EndKind.NoHello, ex is OperationCanceledException ? "the hub didn't say hello in time" : $"the connection dropped before hello ({ex.Message})");
                }
                return false;
            }
        }

        /// <summary>A normal close (NINA closing, live updates switched off): two seconds at most, then the socket goes anyway.</summary>
        private async Task GoodbyeAsync(Task reader) {
            try {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), time);
                await sendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                try {
                    await socket.CloseAsync(timeout.Token).ConfigureAwait(false);
                } finally {
                    sendGate.Release();
                }
                // The hub answers with its own close, which ends the reader.
                await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(2), time, timeout.Token)).ConfigureAwait(false);
            } catch (Exception) {
                // Best effort.
            }
        }

        public async Task<bool> SendAsync(string text, CancellationToken token) {
            if (end is not null) {
                return false;
            }
            try {
                using var timeout = new CancellationTokenSource(options.SendTimeout, time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, timeout.Token, token);
                await sendGate.WaitAsync(linked.Token).ConfigureAwait(false);
                try {
                    await socket.SendAsync(text, linked.Token).ConfigureAwait(false);
                    return true;
                } finally {
                    sendGate.Release();
                }
            } catch (Exception ex) {
                // A write that fails or takes ten seconds: the socket is done. What the hub holds is then out of step
                // with what was "sent", so the next connection starts from a full state.
                Finish(EndKind.SendFailed, ex is OperationCanceledException ? "the hub stopped taking data" : $"the connection dropped ({ex.Message})");
                return false;
            }
        }

        private async Task ReadLoopAsync() {
            try {
                while (end is null) {
                    var frame = await socket.ReceiveAsync(lifetime.Token).ConfigureAwait(false);
                    LastReceived = time.GetUtcNow();
                    if (frame.IsClose) {
                        Finish(EndKind.Closed, frame.CloseReason, frame.CloseCode);
                        return;
                    }
                    try {
                        Handle(frame.Text!);
                    } catch (Exception ex) {
                        link.Oddity($"Hub link: a message from the hub could not be handled ({ex.Message}).");
                    }
                }
            } catch (Exception ex) {
                Finish(EndKind.ReceiveFailed, ex is OperationCanceledException ? "the connection was closed" : $"the connection dropped ({ex.Message})");
            }
        }

        private async Task TickLoopAsync() {
            try {
                var nextTick = time.GetUtcNow();
                while (end is null) {
                    var now = time.GetUtcNow();
                    if (now >= nextTick) {
                        nextTick = now + options.Tick;
                        await ChoresAsync(now).ConfigureAwait(false);
                    }
                    if (end is not null) {
                        return;
                    }
                    await PumpRecordsAsync(time.GetUtcNow()).ConfigureAwait(false);
                    var wait = nextTick - time.GetUtcNow();
                    if (wait > TimeSpan.Zero) {
                        // A new record wakes the loop early (a command's result shouldn't wait a second).
                        var signal = link.wake;
                        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        var first = await Task.WhenAny(Task.Delay(wait, time, waiting.Token), signal.Task).ConfigureAwait(false);
                        waiting.Cancel();
                        if (first == signal.Task) {
                            Interlocked.CompareExchange(ref link.wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), signal);
                        }
                        lifetime.Token.ThrowIfCancellationRequested();
                    }
                }
            } catch (OperationCanceledException) {
            } catch (Exception ex) {
                Finish(EndKind.SendFailed, $"unexpected error ({ex.Message})");
            }
        }

        /// <summary>Once a tick: the switch, a dead hub, our ping, telemetry (latest wins), night blocks, the log's summary.</summary>
        private async Task ChoresAsync(DateTimeOffset now) {
            if (!options.Allowed()) {
                Finish(EndKind.SwitchedOff);
                return;
            }
            if (now - LastReceived > options.IdleLimit) {
                Finish(EndKind.Idle);
                return;
            }
            if (now - lastPing >= options.PingEvery) {
                lastPing = now;
                if (!await SendAsync(HubMessages.Ping, lifetime.Token).ConfigureAwait(false)) {
                    return;
                }
            }
            if (options.Snapshot() is { } snapshot) {
                // Sequential: while one update is being written no other is built, so a slow socket skips ticks
                // instead of queueing them.
                await link.publisher.PublishAsync(snapshot, now, lifetime.Token).ConfigureAwait(false);
                if (end is not null) {
                    return;
                }
            }
            await NightAsync(now).ConfigureAwait(false);
            link.MaybeSummary(now);
        }

        // MARK: Night blocks (per destination: what the hub holds is tracked apart from what Firebase holds)

        private async Task NightAsync(DateTimeOffset now) {
            if (options.NightLog() is not { } night || !options.GuidingAllowed()) {
                return;
            }
            string? message = null;
            lock (nightGate) {
                if (!nightKnown) {
                    // After every connect: ask which blocks the hub holds (it may have been restored or replaced).
                    if (now >= nightAskAt) {
                        nightAskAt = now + options.NightSendEvery;
                        var oldest = Live.NightLog.BlockStart(Live.NightLog.Ms(now - Live.NightLog.CloudKeep)) - 1;
                        message = HubMessages.NightHave(oldest, "h" + ++rid);
                    }
                } else {
                    if (nightPending is { } pending && now - pending.At > options.NightAnswerTimeout) {
                        nightPending = null;
                        NightFailed(now);
                    }
                    if (nightPending is null && now >= nextNightSend) {
                        nextNightSend = now + nightEvery;
                        if (night.DueBlocks(now, options.GuideUnit(), blocksPerMessage, Live.NightLog.Hub, removeOld: false) is { } update) {
                            var id = "n" + ++rid;
                            nightPending = (id, update, now);
                            message = HubMessages.Night(update, id);
                        } else {
                            nightEvery = options.NightSendEvery;
                        }
                    }
                }
            }
            if (message is not null) {
                await SendAsync(message, lifetime.Token).ConfigureAwait(false);
            }
        }

        private void NightFailed(DateTimeOffset now) {
            var doubled = nightEvery + nightEvery;
            nightEvery = doubled > options.NightSendBackoffMax ? options.NightSendBackoffMax : doubled;
            nextNightSend = now + nightEvery;
        }

        // MARK: Records (kept in the hub's own queue until the hub says it stored them)

        private async Task PumpRecordsAsync(DateTimeOffset now) {
            if (options.Records is not { } records || records.Count == 0) {
                return;
            }
            recordTokens = Math.Min(options.RecordBurst, recordTokens + Math.Max(0, (now - tokensAt).TotalSeconds) * options.RecordsPerSecond);
            tokensAt = now;
            // Sent and still waiting for the ack: left alone for RecordResendAfter, then sent again.
            bool Waiting(string id) => inFlight.TryGetValue(id, out var at) && now - at < options.RecordResendAfter;
            var room = Math.Min((int)recordTokens, options.RecordsInFlight - inFlight.Count(p => now - p.Value < options.RecordResendAfter));
            if (room <= 0) {
                return;
            }
            foreach (var record in records.Peek(room, Waiting)) {
                if (end is not null) {
                    return;
                }
                recordTokens -= 1;
                inFlight[record.Id] = now;
                if (!await SendAsync(HubMessages.Rec(record.Id, record.Kind, record.Json), lifetime.Token).ConfigureAwait(false)) {
                    return;
                }
                Interlocked.Increment(ref link.recordsSent);
            }
        }

        // MARK: Messages from the hub

        private void Handle(string text) {
            if (HubMessage.Parse(text) is not { } message) {
                return;
            }
            var now = time.GetUtcNow();
            switch (message.Type) {
                case "watchers":
                    link.watchers = (int)Math.Max(0, message.Number("n") ?? 0);
                    break;
                case "ack":
                    if (message.Id is { } acked) {
                        inFlight.TryRemove(acked, out _);
                        link.strikes.TryRemove(acked, out _);
                        if (options.Records?.Complete(acked) == true) {
                            Interlocked.Increment(ref link.recordsAcked);
                            if (message.Flag("dup")) {
                                Interlocked.Increment(ref link.recordsDuplicate);
                            }
                        }
                    }
                    break;
                case "night.keys":
                    if (options.NightLog() is { } known) {
                        known.CloudHas(message.Keys(), Live.NightLog.Hub);
                        lock (nightGate) {
                            nightKnown = true;
                            nextNightSend = now;
                        }
                    }
                    break;
                case "night.ack":
                    NightAcked(message, now);
                    break;
                case "cmd":
                    Command(message);
                    break;
                case "resync":
                    Interlocked.Increment(ref link.resyncs);
                    link.publisher.RequestFull();
                    break;
                case "err":
                    Error(message, now);
                    break;
                case "bye":
                    bye = (message.Number("retry_ms") ?? 1000, message.Number("jitter_ms") ?? 0);
                    break;
                // "hello" again, "pong" and anything newer than this build: nothing to do (any message counts as life).
            }
        }

        private void NightAcked(HubMessage message, DateTimeOffset now) {
            if (options.NightLog() is not { } night) {
                return;
            }
            var stored = new JsonObject();
            var whole = false;
            lock (nightGate) {
                if (nightPending is { } pending && (message.Rid is null || message.Rid == pending.Rid)) {
                    foreach (var key in message.Keys()) {
                        if (pending.Update.ContainsKey(key)) {
                            stored[key] = true;
                        }
                    }
                    whole = stored.Count >= blocksPerMessage;
                    nightPending = null;
                    nightRefusals = 0;
                    nightEvery = options.NightSendEvery;
                    // A full message went: there is probably more to catch up on, so don't wait half a minute.
                    nextNightSend = whole ? now : now + nightEvery;
                }
            }
            if (stored.Count > 0) {
                night.Sent(stored, Live.NightLog.Hub);
                Interlocked.Add(ref link.nightBlocksAcked, stored.Count);
            }
        }

        private void Command(HubMessage message) {
            Interlocked.Increment(ref link.commandsReceived);
            var command = message.Command();
            var id = command?.Id ?? message.Id;
            if (id is null) {
                return;
            }
            // Off the reader: the host queues the command for its executor (which runs each id once, whichever way it
            // came), and only then is the hub told "received". Until then the hub keeps it and sends it again.
            _ = Task.Run(async () => {
                try {
                    bool taken;
                    if (command is null) {
                        // Unreadable: it can never run. Taken off the hub's hands so it isn't sent every five seconds.
                        link.Oddity($"Hub link: command {id} could not be read and was not run.");
                        taken = true;
                    } else {
                        taken = options.OnCommand?.Invoke(command) == true;
                    }
                    if (taken && await SendAsync(HubMessages.CmdAck(id), lifetime.Token).ConfigureAwait(false)) {
                        Interlocked.Increment(ref link.commandsAcked);
                    }
                } catch (Exception ex) {
                    link.Oddity($"Hub link: command {id} could not be taken ({ex.Message}).");
                }
            });
        }

        private void Error(HubMessage message, DateTimeOffset now) {
            Interlocked.Increment(ref link.errors);
            var code = message.Code ?? "unknown";
            var about = message.Re;
            if (code == "need_full") {
                Interlocked.Increment(ref link.resyncs);
                link.publisher.RequestFull();
                return;
            }
            if (about == "rec" && message.Id is { } id) {
                Interlocked.Increment(ref link.recordErrors);
                if (code is "store_failed" or "busy" or "rate_limited" or "unavailable") {
                    inFlight[id] = now; // kept; sent again after the usual wait
                    return;
                }
                // bad_payload, too_large, or a code this build doesn't know: it will never be taken as it is.
                var strike = link.strikes.AddOrUpdate(id, (code, 1), (_, was) => was.Code == code ? (code, was.Count + 1) : (code, 1));
                if (strike.Count >= 3) {
                    link.strikes.TryRemove(id, out _);
                    inFlight.TryRemove(id, out _);
                    if (options.Records?.SetAside(id) == true) {
                        Interlocked.Increment(ref link.recordsSetAside);
                        link.Oddity($"Hub link: the hub refused record {id} three times ({code}: {message.Text("msg")}); its hub copy was set aside in {options.Records.SetAsideDirectory}. The server still gets it the usual way.");
                    }
                } else {
                    inFlight[id] = now;
                }
                return;
            }
            if (about is "night" or "night.have") {
                lock (nightGate) {
                    if (about == "night" && nightPending is { } pending) {
                        nightPending = null;
                        if (code is "bad_payload" or "too_large" && ++nightRefusals >= 3) {
                            // The same blocks refused three times: they would block every later block. Counted as
                            // held, so the night carries on (Firebase and the 14-day copy still have them).
                            nightRefusals = 0;
                            options.NightLog()?.Sent(pending.Update, Live.NightLog.Hub);
                            link.Oddity($"Hub link: the hub refused night blocks {string.Join(", ", pending.Update.Select(p => p.Key))} three times ({code}: {message.Text("msg")}); skipped for the hub.");
                        }
                    }
                    NightFailed(now);
                }
                return;
            }
            link.Oddity($"Hub link: the hub answered \"{code}\" to {about ?? "a message"} ({message.Text("msg")}).");
        }
    }
}

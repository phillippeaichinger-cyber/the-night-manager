using System.Collections.Concurrent;
using System.Threading.Channels;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Logging;
using NightManager.Core.Outbox;
using NightManager.Core.Security;

namespace NightManager.Core.Sync;

public enum SyncState {
    /// <summary>No credential yet: the user still has to pair.</summary>
    NotPaired,
    Connecting,
    Online,
    /// <summary>Backend unreachable; data is queued on disk and will be sent later.</summary>
    Offline,
    /// <summary>The credential was revoked or is invalid. Re-pairing is required.</summary>
    Unauthorized
}

public sealed record SyncStatus(
    SyncState State,
    DateTimeOffset? LastSuccess,
    string? LastError,
    int PendingItems,
    string? ObservatoryName);

public sealed record SyncOptions {
    /// <summary>Snapshot sent at least this often while connected, even when nothing changed.</summary>
    public TimeSpan Heartbeat { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Minimum spacing between flushes, so bursts of events share one request.</summary>
    public TimeSpan MinFlushInterval { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>A status-only change waits this long: readings that wobble (mount drifting, wind, power box) must not make a check-in every few seconds. Frames, alerts and command results carry the status with them at once; the live lane is exact while someone watches.</summary>
    public TimeSpan MinSnapshotInterval { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(5);
    public int MaxItemsPerBatch { get; init; } = 200;
    public long MaxBatchBytes { get; init; } = 512 * 1024;
}

/// <summary>What became of one queued item: on the server, or why it never will be (null while still queued).</summary>
public sealed record ItemDelivery(bool Delivered, string? Problem);

public enum FlushOutcome {
    NothingToSend,
    Sent,
    NotPaired,
    TransientFailure,
    Unauthorized,
    Rejected,
    /// <summary>The server failed on a batch (500): the next try sends a smaller one, after the usual backoff.</summary>
    Narrowing,
    /// <summary>One item the server kept failing on was moved out of the queue; the rest carry on at once.</summary>
    SetAside
}

/// <summary>
/// Moves data from the durable outbox (plus the latest coalesced snapshot) to the backend.
/// One signed batch per flush; thumbnails uploaded to signed URLs from the response;
/// remote commands arrive piggy-backed on every response.
/// </summary>
public sealed class SyncEngine {
    private readonly DurableOutbox outbox;
    private readonly IApiTransport transport;
    private readonly TimeProvider time;
    private readonly Func<ApiCredential?> credentialProvider;
    private readonly Func<ClientInfo> clientInfo;
    private readonly SyncOptions options;
    private readonly INmLog log;
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly object gate = new();
    private readonly Random jitter = new();

    private ObservatorySnapshot? latestSnapshot;
    private string? latestSignature;
    private long snapshotVersion;
    private long sentSnapshotVersion;
    private DateTimeOffset lastSnapshotSent = DateTimeOffset.MinValue;
    private DateTimeOffset lastFlush = DateTimeOffset.MinValue;
    private int consecutiveFailures;
    private TimeSpan? retryAfter;
    private SyncStatus status;

    // Poison-batch guard: a batch the server fails on (500) is halved until one item is left; that item is set aside
    // only after a status-only probe proved the server healthy, so an outage never throws good items away.
    private int batchLimit;
    /// <summary>Counts account changes (<see cref="ForgetAccount"/>): an answer from before one is not applied after it.</summary>
    private int accountEpoch;
    private string? suspectId;
    private int suspectFailures;
    private bool probeDue;
    private bool probeOk;

    /// <summary>Times one item may fail alone (with the server proven healthy in between) before it is set aside.</summary>
    public const int SetAsideAfterFailures = 3;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ItemDelivery>> watched = new(StringComparer.Ordinal);

    public SyncEngine(
        DurableOutbox outbox,
        IApiTransport transport,
        Func<ApiCredential?> credentialProvider,
        Func<ClientInfo> clientInfo,
        SyncOptions? options = null,
        TimeProvider? time = null,
        INmLog? log = null) {
        this.outbox = outbox;
        this.transport = transport;
        this.credentialProvider = credentialProvider;
        this.clientInfo = clientInfo;
        this.options = options ?? new SyncOptions();
        this.time = time ?? TimeProvider.System;
        this.log = log ?? NullLog.Instance;
        Heartbeat = this.options.Heartbeat;
        batchLimit = this.options.MaxItemsPerBatch;
        status = new SyncStatus(credentialProvider() is null ? SyncState.NotPaired : SyncState.Connecting, null, null, outbox.Count, null);
    }

    public event EventHandler<SyncStatus>? StatusChanged;

    public event EventHandler<IReadOnlyList<RemoteCommand>>? CommandsReceived;

    /// <summary>The server answered a batch: carries the owner's support ID and the newest plugin (null from older servers).</summary>
    public event EventHandler<IngestResponse>? Answered;

    /// <summary>A side-car picture finished uploading (item id, success). Camera alerts wait for this before notifying.</summary>
    public event EventHandler<(string ItemId, bool Success)>? BlobUploaded;

    /// <summary>The observatory's plan includes cameras, as the backend last said (null until it has answered).</summary>
    public bool? CamerasAllowed { get; private set; }

    /// <summary>Optional data the owner switched off in the app (empty until the backend has answered).</summary>
    public IReadOnlySet<string> DataOff { get; private set; } = new HashSet<string>();

    /// <summary>The observatory's member-removal count, as the backend last said (null: not yet / older backend).</summary>
    public int? LocalLinkEpoch { get; private set; }

    /// <summary>
    /// The hub switch as the backend last said (<see cref="Live.HubSwitch.Resolve"/>): off until an answer turns it on,
    /// and off again as soon as an answer comes without it.
    /// </summary>
    public Live.HubSwitch Hub { get; private set; } = Live.HubSwitch.Off;

    /// <summary>The backend has answered at least once, so <see cref="DataOff"/> is known.</summary>
    public bool DataOffKnown { get; private set; }

    public SyncStatus Status {
        get {
            lock (gate) {
                return status;
            }
        }
    }

    public TimeSpan Heartbeat { get; private set; }

    /// <summary>The observatory this PC is paired to, as the backend last confirmed it.</summary>
    public string? ObservatoryId { get; private set; }

    /// <summary>
    /// Replace the latest observatory state. Cheap; only the newest snapshot is ever sent. With a signature (see
    /// <see cref="Live.SnapshotSignature"/>) it only counts as a change when what matters changed: values that tick
    /// (temperatures, mount position) then ride along with the next heartbeat instead of causing a send.
    /// </summary>
    public void UpdateSnapshot(ObservatorySnapshot snapshot, string? signature = null) {
        bool changed;
        lock (gate) {
            latestSnapshot = snapshot;
            changed = signature is null || signature != latestSignature;
            latestSignature = signature;
            if (changed) {
                snapshotVersion++;
            }
        }

        if (changed) {
            Wake();
        }
    }

    /// <summary>Asked before each send: whether to look for waiting commands. Null = always (old behaviour).</summary>
    public Func<bool>? CheckCommands { get; set; }

    /// <summary>
    /// Asked before queueing: false while the owner has switched sending off ("Send data"), so nothing piles up on
    /// disk. Before, weeks of events queued while it was off and all reached the phone at once when it went back on.
    /// Null = always accept.
    /// </summary>
    public Func<bool>? Accepting { get; set; }

    /// <summary>Changes with every change of account: work begun under one number is not the next account's.</summary>
    public int AccountEpoch {
        get {
            lock (gate) {
                return accountEpoch;
            }
        }
    }

    /// <summary>
    /// The <see cref="AccountEpoch"/> the answer being handed out belongs to. Read it inside
    /// <see cref="CommandsReceived"/>, before anything is awaited.
    /// </summary>
    public int AnswerEpoch { get; private set; }

    /// <summary>
    /// The account is about to change: from now on nothing the old account's server still answers is applied.
    /// <see cref="ForgetAccount"/> follows, once the files are deleted.
    /// </summary>
    public void BeginAccountChange() {
        lock (gate) {
            accountEpoch++;
        }
    }

    /// <summary>Persist an item for delivery. Safe to call from any thread. Dropped while <see cref="Accepting"/> says no.</summary>
    public void Enqueue(IngestItem item, ReadOnlySpan<byte> thumbnail = default) => EnqueueFor(AccountEpoch, item, thumbnail);

    /// <summary>As <see cref="Enqueue"/>, for work begun under <paramref name="epoch"/>: dropped when the account has changed since.</summary>
    public void EnqueueFor(int epoch, IngestItem item, ReadOnlySpan<byte> thumbnail = default) {
        if (Accepting?.Invoke() == false || epoch != AccountEpoch) {
            return;
        }
        // Not paired: nothing is kept for an account this PC is not linked to (it would go to whichever comes next).
        if (credentialProvider() is null) {
            return;
        }
        outbox.Enqueue(item, thumbnail);
        bool accountChanged;
        lock (gate) {
            accountChanged = epoch != accountEpoch;
        }
        if (accountChanged) {
            // The account changed between the check and the add: this item was the old account's, and the queue was
            // emptied before it arrived. It is taken back, so it cannot go with the new key.
            outbox.Discard(item.Id);
            return;
        }
        Wake();
    }

    /// <summary>
    /// Tells when an item reaches the server (or is refused). Call before <see cref="Enqueue"/>; the task never
    /// fails, it stays open while the item waits in the queue (pair with a timeout).
    /// </summary>
    public Task<ItemDelivery> Watch(string itemId) =>
        watched.GetOrAdd(itemId, _ => new TaskCompletionSource<ItemDelivery>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>Stops watching an item (the caller gave up waiting).</summary>
    public void Unwatch(string itemId) => watched.TryRemove(itemId, out _);

    private void Settle(IReadOnlyList<OutboxEntry> entries, ItemDelivery fate) {
        if (watched.IsEmpty) {
            return;
        }
        foreach (var entry in entries) {
            if (watched.TryRemove(entry.Item.Id, out var waiter)) {
                waiter.TrySetResult(fate);
            }
        }
    }

    /// <summary>
    /// The account changed (unpaired, or paired with another observatory): everything waiting is deleted, and what
    /// the old account's server said is forgotten (its observatory id and name, hub address, link count, switches),
    /// so the live lane and the hub link wait for the first check-in under the new key. An answer still on its way
    /// from the old account is ignored when it arrives.
    /// </summary>
    /// <remarks>Quick, whatever the size of the queue: its folders are renamed aside, not emptied. Call
    /// <see cref="PurgeForgotten"/> afterwards, off NINA's own thread, to delete them.</remarks>
    /// <returns>True when the queue was put aside; false when it is held instead (a folder could not be renamed):
    /// nothing from it is sent and nothing is queued until <see cref="PurgeForgotten"/> returns 0.</returns>
    public bool ForgetAccount() {
        SyncStatus updated;
        bool clean;
        // Asked before this object's lock is taken: callers hold the key's lock, and the key is never asked for
        // while holding this one (one lock order everywhere).
        var paired = credentialProvider() is not null;
        lock (gate) {
            accountEpoch++;
            clean = outbox.Forget();
            ObservatoryId = null;
            LocalLinkEpoch = null;
            Hub = Live.HubSwitch.Off;
            CamerasAllowed = null;
            DataOff = new HashSet<string>();
            DataOffKnown = false;
            Heartbeat = options.Heartbeat;
            consecutiveFailures = 0;
            retryAfter = null;
            batchLimit = options.MaxItemsPerBatch;
            suspectId = null;
            suspectFailures = 0;
            probeDue = false;
            probeOk = false;
            // The current state is sent again in full to whoever is paired next.
            sentSnapshotVersion = -1;
            lastSnapshotSent = DateTimeOffset.MinValue;
            status = updated = new SyncStatus(paired ? SyncState.Connecting : SyncState.NotPaired, null, null, 0, null);
        }
        foreach (var id in watched.Keys.ToList()) {
            if (watched.TryRemove(id, out var waiter)) {
                waiter.TrySetResult(new ItemDelivery(false, "Not sent: this PC was unpaired or paired with another account."));
            }
        }
        StatusChanged?.Invoke(this, updated);
        return clean;
    }

    /// <summary>
    /// Deletes what <see cref="ForgetAccount"/> put aside, and ends the hold on the queue once its folders are
    /// empty. Returns the files that could not be deleted yet (0: all gone, the queue works again).
    /// </summary>
    public int PurgeForgotten() => outbox.Purge();

    /// <summary>The queue is held after a change of account: old items could not be removed yet, so nothing is sent from it.</summary>
    public bool QueueHeld => outbox.Held;

    /// <summary>Call after pairing or credential changes to retry immediately.</summary>
    public void CredentialsChanged() {
        lock (gate) {
            consecutiveFailures = 0;
            retryAfter = null;
        }

        SetStatus(credentialProvider() is null ? SyncState.NotPaired : SyncState.Connecting, null);
        Wake();
    }

    /// <summary>Ask for an immediate flush (e.g. after a command, so the app sees the result quickly).</summary>
    public void Wake() => wake.Writer.TryWrite(true);

    public async Task RunAsync(CancellationToken token) {
        while (!token.IsCancellationRequested) {
            FlushOutcome outcome;

            try {
                outcome = await FlushOnceAsync(token).ConfigureAwait(false);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                break;
            } catch (Exception ex) {
                log.Error("Night Manager sync loop error", ex);
                outcome = FlushOutcome.TransientFailure;
            }

            var delay = DelayAfter(outcome);

            try {
                await WaitAsync(delay, outcome, token).ConfigureAwait(false);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                break;
            }
        }
    }

    /// <summary>
    /// How long the loop waits after a flush. A narrowing step follows a 500 like any other failure: it counts toward
    /// the backoff, so a real server outage isn't hit harder than a dead network while the batch is being halved.
    /// </summary>
    internal TimeSpan DelayAfter(FlushOutcome outcome) => outcome switch {
        FlushOutcome.Sent when outbox.Count > 0 => options.MinFlushInterval,
        FlushOutcome.SetAside => options.MinFlushInterval,
        FlushOutcome.TransientFailure or FlushOutcome.Narrowing => NextBackoff(),
        FlushOutcome.Unauthorized or FlushOutcome.NotPaired => TimeSpan.FromMinutes(10),
        _ => Heartbeat
    };

    private string? lastClockNotice;

    /// <summary>The plain words for a PC clock that's off by this much (null when it isn't noticeably off).</summary>
    public static string? ClockMessage(TimeSpan? offset) {
        if (offset is not { } o || o.Duration() < HttpApiTransport.NoticeableOffset) {
            return null;
        }

        var minutes = (int)Math.Round(o.Duration().TotalMinutes);
        return $"Your PC's clock is {minutes} minute{(minutes == 1 ? "" : "s")} off. Night Manager corrected for it, but please fix the Windows time settings.";
    }

    /// <summary>Says the clock message in the NINA log once per new offset, and gives it for the status line.</summary>
    private string? NoteClock(TimeSpan? offset) {
        var message = ClockMessage(offset);
        if (message is not null && message != lastClockNotice) {
            log.Warning($"Night Manager: {message}");
        }

        lastClockNotice = message;
        return message;
    }

    /// <summary>One send attempt. Public for tests and for "send now" actions.</summary>
    public async Task<FlushOutcome> FlushOnceAsync(CancellationToken token) {
        // The account counter first, then the key: a key read after a change of account can never be paired with a
        // counter from after it, so an answer is only ever applied to the account its request was counted under.
        int epoch;
        lock (gate) {
            epoch = accountEpoch;
        }

        var credential = credentialProvider();

        if (credential is null) {
            SetStatus(SyncState.NotPaired, null);
            return FlushOutcome.NotPaired;
        }

        var now = time.GetUtcNow();
        var probing = probeDue;
        var narrowing = batchLimit < options.MaxItemsPerBatch;
        var entries = probing ? [] : outbox.Peek(Math.Min(options.MaxItemsPerBatch, batchLimit), options.MaxBatchBytes);
        // While hunting for an item the server fails on, the status stays out of the batch (it would muddle the
        // search); the probe is the status alone.
        if (narrowing && !probing && entries.Count == 0) {
            // Queue drained while still sending small batches: back to normal, heartbeats included.
            lock (gate) {
                batchLimit = options.MaxItemsPerBatch;
            }
            narrowing = false;
        }
        var (snapshotItem, version) = probing ? TakeSnapshotNow(now) : narrowing ? (null, 0) : TakeSnapshotIfDue(now, entries.Count > 0);

        if (probing && snapshotItem is null) {
            // Nothing to probe with yet: treat the server as unproven.
            probeDue = false;
            probeOk = false;
            entries = outbox.Peek(1, options.MaxBatchBytes);
        }

        if (entries.Count == 0 && snapshotItem is null) {
            return FlushOutcome.NothingToSend;
        }

        var items = new List<IngestItem>(entries.Count + 1);
        items.AddRange(entries.Select(e => e.Item));

        if (snapshotItem is not null) {
            items.Add(snapshotItem);
        }

        var batch = new IngestBatch {
            BatchId = NewId(),
            SentAt = now,
            Client = clientInfo(),
            Items = items,
            CheckCommands = CheckCommands?.Invoke()
        };

        lastFlush = now;
        var result = await transport.PostJsonAsync(ApiPaths.Ingest, NmJson.Serialize(batch), credential, token).ConfigureAwait(false);

        lock (gate) {
            if (epoch != accountEpoch) {
                // The account changed while this was on its way: the answer is the old account's. Nothing of it is
                // kept (its observatory id above all), and what was sent is already gone from the queue.
                return FlushOutcome.NothingToSend;
            }
        }

        if (result.IsSuccess) {
            var response = TryParse(result.Body);
            await UploadThumbnailsAsync(entries, response, token).ConfigureAwait(false);

            lock (gate) {
                if (epoch != accountEpoch) {
                    // The account changed while the pictures went up: as above, nothing of the old answer is applied,
                    // its commands above all.
                    return FlushOutcome.NothingToSend;
                }
                if (probing) {
                    probeDue = false;
                    probeOk = true;
                } else if (entries.Count > 0) {
                    batchLimit = Math.Min(options.MaxItemsPerBatch, batchLimit * 2);
                    if (suspectId is not null && entries.Any(e => e.Item.Id == suspectId)) {
                        suspectId = null;
                        suspectFailures = 0;
                        probeOk = false;
                    }
                }

                if (snapshotItem is not null) {
                    sentSnapshotVersion = version;
                    lastSnapshotSent = now;
                }

                consecutiveFailures = 0;
                retryAfter = null;

                if (response?.ObservatoryId is { Length: > 0 } observatoryId) {
                    ObservatoryId = observatoryId;
                }

                if (response?.HeartbeatSeconds is int heartbeat && heartbeat >= 10) {
                    Heartbeat = TimeSpan.FromSeconds(heartbeat);
                }

                if (response?.Cameras is bool cameras) {
                    CamerasAllowed = cameras;
                }

                if (response is not null) {
                    DataOff = new HashSet<string>(response.DataOff ?? []);
                    DataOffKnown = true;
                    LocalLinkEpoch = response.LocalLinkEpoch ?? LocalLinkEpoch;
                    Hub = Live.HubSwitch.Resolve(response.Hub);
                }
            }

            outbox.Complete(entries);
            SetStatus(SyncState.Online, response?.RigLocked == true ? RigLockedMessage : NoteClock(result.ClockCorrection), now, response?.ObservatoryName);
            Settle(entries, response?.RigLocked == true ? new ItemDelivery(false, RigLockedMessage) : new ItemDelivery(true, null));

            if (response is { Commands.Count: > 0 }) {
                AnswerEpoch = epoch;
                CommandsReceived?.Invoke(this, response.Commands);
            }

            if (response is not null && epoch == AccountEpoch) {
                Answered?.Invoke(this, response);
            }

            return FlushOutcome.Sent;
        }

        if (result.ClockSkew) {
            // Still refused for the time after signing again with the server's: a clock problem, never "pair again" (A2).
            const string message = "Your PC's clock is off, and the Night Manager server didn't accept its time even after correcting for it. Please fix the Windows time settings.";
            log.Warning($"Night Manager: {message}");
            SetStatus(SyncState.Offline, message);
            return FlushOutcome.TransientFailure;
        }

        if (result.IsUnauthorized) {
            log.Warning($"Night Manager credential rejected ({result.StatusCode}). Re-pair the observatory.");
            SetStatus(SyncState.Unauthorized, "This observatory is no longer linked. Pair again from the Night Manager options.");
            return FlushOutcome.Unauthorized;
        }

        if (StatusCodes.IsBadRequest(result.StatusCode)) {
            // Never let one malformed item wedge the queue forever.
            log.Error($"Night Manager backend rejected a batch of {entries.Count} items ({result.StatusCode}): {Truncate(result.Body)}. Items dropped.");
            outbox.Complete(entries);
            SetStatus(SyncState.Online, $"Some data was rejected by the server ({result.StatusCode}).");
            Settle(entries, new ItemDelivery(false, $"The Night Manager server refused it ({result.StatusCode}): {Truncate(result.Body)}"));
            return FlushOutcome.Rejected;
        }

        if (result.StatusCode == 500) {
            var guarded = OnServerError(entries, probing);
            if (guarded == FlushOutcome.Narrowing) {
                // Still a failure: counted, so the next try waits as long as after any other 500.
                lock (gate) {
                    consecutiveFailures++;
                    retryAfter = result.RetryAfter;
                }
            }
            if (guarded is not null) {
                return guarded.Value;
            }
        }

        lock (gate) {
            consecutiveFailures++;
            retryAfter = result.RetryAfter;
        }

        var error = result.Error ?? $"HTTP {result.StatusCode}";
        log.Debug($"Night Manager sync failed: {error}");
        SetStatus(SyncState.Offline, error);
        return FlushOutcome.TransientFailure;
    }

    /// <summary>
    /// A 500 means the server failed while handling the batch: a bad item can do that every time, which used to block
    /// the queue for weeks. Null = treat as an ordinary transient failure (back off).
    /// </summary>
    private FlushOutcome? OnServerError(IReadOnlyList<OutboxEntry> entries, bool probing) {
        if (probing || entries.Count == 0) {
            // The status alone failed too: the server is unwell, not one item. Start the item's count again.
            lock (gate) {
                probeDue = false;
                probeOk = false;
                suspectFailures = 0;
            }
            return null;
        }

        if (entries.Count > 1) {
            lock (gate) {
                batchLimit = Math.Max(1, entries.Count / 2);
            }
            log.Debug($"Night Manager: the server failed on a batch of {entries.Count}; trying {batchLimit} at a time.");
            SetStatus(SyncState.Offline, "The server couldn't take the last batch; sending in smaller pieces.");
            return FlushOutcome.Narrowing;
        }

        var entry = entries[0];
        bool setAside, probe;
        lock (gate) {
            if (suspectId != entry.Item.Id) {
                suspectId = entry.Item.Id;
                suspectFailures = 0;
                probeOk = false;
            }
            suspectFailures++;
            setAside = suspectFailures >= SetAsideAfterFailures && probeOk;
            probe = !setAside && suspectFailures >= SetAsideAfterFailures - 1 && !probeOk;
            if (probe) {
                probeDue = true;
            }
            if (setAside) {
                suspectId = null;
                suspectFailures = 0;
                probeOk = false;
                batchLimit = options.MaxItemsPerBatch;
            }
        }

        if (!setAside) {
            SetStatus(SyncState.Offline, "The server couldn't take one queued item; checking before trying again.");
            return probe || suspectFailures < SetAsideAfterFailures ? FlushOutcome.Narrowing : null;
        }

        outbox.SetAside(entry);
        log.Warning($"Night Manager: the server failed {SetAsideAfterFailures} times on one queued {entry.Item.GetType().Name} ({entry.Item.Id}) while answering everything else; it was set aside in {outbox.SetAsideDirectory} so the rest can be delivered.");
        Settle([entry], new ItemDelivery(false, "The Night Manager server failed on it repeatedly, so it was set aside."));
        SetStatus(SyncState.Online, null);
        return FlushOutcome.SetAside;
    }

    /// <summary>The latest status as an item, whether or not it changed (the health probe).</summary>
    private (SnapshotItem? Item, long Version) TakeSnapshotNow(DateTimeOffset now) {
        lock (gate) {
            return latestSnapshot is null
                ? (null, 0)
                : (new SnapshotItem { Id = NewId(), Timestamp = now, Snapshot = latestSnapshot, Signature = latestSignature }, snapshotVersion);
        }
    }

    private (SnapshotItem? Item, long Version) TakeSnapshotIfDue(DateTimeOffset now, bool hasOtherItems) {
        lock (gate) {
            if (latestSnapshot is null) {
                return (null, 0);
            }

            var changed = snapshotVersion != sentSnapshotVersion;
            var heartbeatDue = now - lastSnapshotSent >= Heartbeat;
            var changeDue = changed && now - lastSnapshotSent >= options.MinSnapshotInterval;

            // Ride along with other items whenever state changed, otherwise respect the pacing.
            if (heartbeatDue || changeDue || (changed && hasOtherItems)) {
                return (new SnapshotItem { Id = NewId(), Timestamp = now, Snapshot = latestSnapshot, Signature = latestSignature }, snapshotVersion);
            }

            return (null, 0);
        }
    }

    private async Task UploadThumbnailsAsync(IReadOnlyList<OutboxEntry> entries, IngestResponse? response, CancellationToken token) {
        if (response is null || response.Uploads.Count == 0) {
            return;
        }

        foreach (var upload in response.Uploads) {
            // A zoom answer has several pictures in one side-car file, each with its own link ("<item>#<key>").
            var (zoomItemId, zoomKey) = Analysis.CloudZoom.SplitUploadId(upload.ItemId);
            if (zoomKey is not null) {
                if (entries.FirstOrDefault(e => e.Item.Id == zoomItemId) is { BlobPath: { } pack, Item: ZoomTilesItem zoom }) {
                    await UploadZoomPictureAsync(upload, zoom, zoomKey, pack, token).ConfigureAwait(false);
                }
                continue;
            }
            var entry = entries.FirstOrDefault(e => e.Item.Id == upload.ItemId);

            if (entry?.BlobPath is null || entry.Item is not (FrameItem or CameraFrameItem or RecordingItem or BestSubFullItem or NightLogItem)) {
                continue;
            }

            var contentType = entry.Item switch {
                FrameItem frame => frame.Thumbnail?.ContentType ?? "image/jpeg",
                CameraFrameItem camera => camera.ContentType,
                RecordingItem or NightLogItem => "application/gzip",
                _ => "image/jpeg",
            };
            var label = entry.Item switch {
                FrameItem f => f.FileName,
                RecordingItem r => $"flight recording \"{r.Title}\"",
                BestSubFullItem b => $"full-size best sub of {b.Night}",
                NightLogItem n => $"night log {n.Night}",
                _ => $"camera {((CameraFrameItem)entry.Item).Name}",
            };
            var result = await transport.UploadBlobAsync(upload, entry.BlobPath, contentType, token).ConfigureAwait(false);

            if (!result.IsSuccess && result.IsTransient) {
                // One quick retry; thumbnails are nice-to-have and the metadata is already delivered.
                result = await transport.UploadBlobAsync(upload, entry.BlobPath, contentType, token).ConfigureAwait(false);
            }

            if (!result.IsSuccess) {
                log.Warning($"Picture upload failed for {label}: {result.Error ?? "HTTP " + result.StatusCode}");
            }

            BlobUploaded?.Invoke(this, (upload.ItemId, result.IsSuccess));
        }
    }

    /// <summary>
    /// One picture of a zoom answer: its bytes are cut from the side-car file and sent to its link, once. A link that
    /// has expired or refuses is not tried again: the phone simply doesn't get that tile and asks anew.
    /// </summary>
    private async Task UploadZoomPictureAsync(BlobUpload upload, ZoomTilesItem zoom, string key, string packPath, CancellationToken token) {
        var part = $"{packPath}.{Guid.NewGuid():N}.part";
        var ok = false;
        try {
            if (Analysis.ZoomPack.Find(zoom, key) is not { } where) return;
            var bytes = new byte[where.Length];
            await using (var pack = File.OpenRead(packPath)) {
                if (pack.Length < where.Offset + where.Length) return;
                pack.Seek(where.Offset, SeekOrigin.Begin);
                await pack.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            }
            await File.WriteAllBytesAsync(part, bytes, token).ConfigureAwait(false);
            var result = await transport.UploadBlobAsync(upload, part, "image/jpeg", token).ConfigureAwait(false);
            ok = result.IsSuccess;
            if (!ok) log.Warning($"Picture upload failed for zoom tile {key}: {result.Error ?? "HTTP " + result.StatusCode}");
        } catch (IOException ex) {
            log.Warning($"Picture upload failed for zoom tile {key}: {ex.Message}");
        } finally {
            try { File.Delete(part); } catch (IOException) { }
            BlobUploaded?.Invoke(this, (upload.ItemId, ok));
        }
    }

    private TimeSpan NextBackoff() {
        lock (gate) {
            if (retryAfter is { } serverDelay && serverDelay > TimeSpan.Zero) {
                return serverDelay < options.MaxBackoff ? serverDelay : options.MaxBackoff;
            }

            var exponent = Math.Min(consecutiveFailures, 10);
            var seconds = Math.Min(options.MaxBackoff.TotalSeconds, 2 * Math.Pow(2, exponent - 1));
            // ±20% jitter so a fleet of observatories doesn't reconnect in lockstep after an outage.
            seconds *= 0.8 + (jitter.NextDouble() * 0.4);
            return TimeSpan.FromSeconds(Math.Max(1, seconds));
        }
    }

    private async Task WaitAsync(TimeSpan delay, FlushOutcome outcome, CancellationToken token) {
        if (outcome is FlushOutcome.TransientFailure or FlushOutcome.Narrowing) {
            // New data must not cut a backoff short; it is safely queued on disk meanwhile.
            // Only a credential change (handled by resetting the failure count) shortens it next time.
            await Task.Delay(delay, time, token).ConfigureAwait(false);
            return;
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var delayTask = Task.Delay(delay, time, delayCts.Token);
        var wakeTask = wake.Reader.WaitToReadAsync(delayCts.Token).AsTask();

        try {
            var completed = await Task.WhenAny(delayTask, wakeTask).ConfigureAwait(false);

            if (completed == wakeTask) {
                wake.Reader.TryRead(out _);
                // Batch bursts: never flush more often than the minimum interval.
                var sinceLast = time.GetUtcNow() - lastFlush;

                if (sinceLast < options.MinFlushInterval) {
                    await Task.Delay(options.MinFlushInterval - sinceLast, time, token).ConfigureAwait(false);
                }
            }
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
        } finally {
            delayCts.Cancel();
        }
    }

    private void SetStatus(SyncState state, string? error, DateTimeOffset? success = null, string? observatoryName = null) {
        SyncStatus updated;

        lock (gate) {
            updated = status with {
                State = state,
                LastError = error,
                LastSuccess = success ?? status.LastSuccess,
                PendingItems = outbox.Count,
                ObservatoryName = observatoryName ?? status.ObservatoryName
            };

            if (updated == status) {
                return;
            }

            status = updated;
        }

        StatusChanged?.Invoke(this, updated);
    }

    private static IngestResponse? TryParse(string? body) {
        if (string.IsNullOrWhiteSpace(body)) {
            return null;
        }

        try {
            return NmJson.Deserialize<IngestResponse>(body);
        } catch (System.Text.Json.JsonException) {
            return null;
        }
    }

    private static string Truncate(string? text) => text is null ? string.Empty : text.Length <= 300 ? text : text[..300];

    public const string RigLockedMessage = "This rig is beyond your plan's rig limit, so its data is not being stored. Upgrade in The Night Manager app to include it.";

    public static string NewId() => Guid.NewGuid().ToString("N");
}

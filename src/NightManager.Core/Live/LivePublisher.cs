using System.Text.Json.Nodes;
using NightManager.Core.Contracts;

namespace NightManager.Core.Live;

/// <summary>
/// Somewhere live updates go: the Realtime Database (<see cref="LiveLink"/>), phones on the home network
/// (<see cref="LocalLink.LocalLinkServer"/>) or the hub (<see cref="HubLink"/>). An update is today's live JSON:
/// changed sections, <c>gs</c>, <c>t</c>.
/// </summary>
public interface ILiveSink {
    /// <summary>
    /// Sends one update; false when it didn't go (nothing is retried: the next update is newer). <paramref name="full"/>:
    /// this update carries every section (and <c>gh</c>): the hub replaces its state with it, the others merge it.
    /// </summary>
    Task<bool> SendAsync(JsonObject update, bool full, CancellationToken token);
}

public enum LivePublishResult {
    /// <summary>The previous update is still being sent: this tick is skipped (latest wins, nothing queues up).</summary>
    Busy,
    /// <summary>Too soon (low bandwidth, or only guide steps to send).</summary>
    Paced,
    /// <summary>Nothing changed and the keep-alive isn't due.</summary>
    Nothing,
    Sent,
    Failed
}

/// <summary>
/// One live destination's sender: its own <see cref="LiveTelemetry"/> (what was sent there is tracked apart from the
/// other destinations), and the rules every destination shares: never two sends at once, a full update when asked
/// (with the recent guide steps), low-bandwidth pacing, guide steps alone waiting for a batch.
/// </summary>
public sealed class LivePublisher {
    private readonly ILiveSink sink;
    private int busy;
    private volatile bool fullDue;
    private DateTimeOffset lastSent = DateTimeOffset.MinValue;

    public LivePublisher(ILiveSink sink) {
        this.sink = sink;
    }

    /// <summary>This destination's own record of what it was sent.</summary>
    public LiveTelemetry Telemetry { get; } = new();

    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>With no section changed, guide steps wait this long since the last send (zero: they go with every tick).</summary>
    public TimeSpan StepBatch { get; init; } = TimeSpan.Zero;

    /// <summary>The least time between sends right now (zero: every tick). A full update is never held back.</summary>
    public Func<TimeSpan>? MinInterval { get; init; }

    /// <summary>The recent guide steps for a full update (<c>gh</c>); null when guide steps are switched off.</summary>
    public Func<DateTimeOffset, JsonArray?>? History { get; init; }

    /// <summary>The recent dithers for the guider section's <c>dz</c> (<see cref="LiveTelemetry.RecentDithers"/>); null while guide data is off.</summary>
    public Func<DateTimeOffset, IReadOnlyList<(long From, long To)>?>? Dithers {
        get => Telemetry.RecentDithers;
        init => Telemetry.RecentDithers = value;
    }

    /// <summary>Guide steps may go. False: steps already buffered are dropped, not sent.</summary>
    public Func<bool>? GuideSteps { get; init; }

    /// <summary>
    /// Adds a destination's own fields (the Local link's <c>lf</c> and whole state). Gets the update (null when
    /// nothing else is due), the snapshot, whether the update is full, and the time; returns what to send (or null).
    /// </summary>
    public Func<JsonObject?, ObservatorySnapshot, bool, DateTimeOffset, JsonObject?>? Extras { get; init; }

    public bool Busy => Volatile.Read(ref busy) == 1;

    public bool FullDue => fullDue;

    /// <summary>The next update carries everything (someone joined; the hub connected or asked to resync).</summary>
    public void RequestFull() => fullDue = true;

    public void AddGuideStep(LiveGuideStep step) => Telemetry.AddGuideStep(step);

    public async Task<LivePublishResult> PublishAsync(ObservatorySnapshot snapshot, DateTimeOffset now, CancellationToken token) {
        if (Interlocked.Exchange(ref busy, 1) == 1) {
            return LivePublishResult.Busy;
        }
        try {
            var full = fullDue;
            if (!full && MinInterval?.Invoke() is { } least && least > TimeSpan.Zero && now - lastSent < least) {
                return LivePublishResult.Paced;
            }
            if (!full && StepBatch > TimeSpan.Zero && now - lastSent < StepBatch && !Telemetry.HasSectionChanges(snapshot, now)) {
                return LivePublishResult.Paced; // only guide steps (or nothing) to send: wait for the next one
            }
            if (full) {
                fullDue = false;
                Telemetry.Reset(); // every section, not only what changed
            }
            if (GuideSteps?.Invoke() == false) {
                Telemetry.DropGuideSteps();
            }
            var update = Telemetry.NextUpdate(snapshot, now, KeepAlive);
            if (full && History?.Invoke(now) is { } history) {
                update ??= new JsonObject { ["t"] = now.ToUnixTimeMilliseconds() };
                update["gh"] = history;
            }
            if (Extras is { } extras) {
                update = extras(update, snapshot, full, now);
            }
            if (update is null) {
                return LivePublishResult.Nothing;
            }
            lastSent = now;
            if (await sink.SendAsync(update, full, token).ConfigureAwait(false)) {
                return LivePublishResult.Sent;
            }

            // Not delivered (A1): the telemetry already counts these values as sent, so an unchanged "Safe" would never
            // go again and the phone would keep showing the old value. Forget what was sent: the next update carries
            // every section, changed or not.
            Telemetry.Reset();
            return LivePublishResult.Failed;
        } finally {
            Volatile.Write(ref busy, 0);
        }
    }
}

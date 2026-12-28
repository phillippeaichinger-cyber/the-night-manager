namespace NightManager.Core.Live;

/// <summary>
/// When to connect to the hub again (hub PROTOCOL.md §12). After a drop: a random 1–5 s. Each failure doubles the
/// ceiling (5, 10, 20, 40, 60 s) and the wait is a random time below it (full jitter), so a fleet of observatories
/// never comes back in step. A connection that lasted 30 s starts the ceiling again.
/// </summary>
public sealed class HubBackoff {
    public static readonly TimeSpan FirstCeiling = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan Cap = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(30);
    /// <summary>A hub's "bye" may ask for a wait; never believed beyond this.</summary>
    public static readonly TimeSpan LongestBye = TimeSpan.FromMinutes(5);

    private readonly Func<double> random;
    private TimeSpan ceiling = FirstCeiling;

    /// <param name="random">Uniform in [0, 1). Tests pass a fixed sequence.</param>
    public HubBackoff(Func<double>? random = null) {
        this.random = random ?? Random.Shared.NextDouble;
    }

    /// <summary>The ceiling the next failure waits below.</summary>
    public TimeSpan Ceiling => ceiling;

    /// <summary>A connection attempt failed (no network, refused, HTTP 503, no hello).</summary>
    public TimeSpan AfterFailure() {
        var wait = ceiling * random();
        ceiling = ceiling * 2 > Cap ? Cap : ceiling * 2;
        return wait;
    }

    /// <summary>
    /// An open connection dropped. One that had lasted is followed by a random 1–5 s; one that died young counts as a
    /// failure (so a hub that accepts and drops at once isn't hammered), but never under a second.
    /// </summary>
    public TimeSpan AfterDrop(TimeSpan lasted) {
        if (lasted >= StableAfter) {
            ceiling = FirstCeiling;
            return TimeSpan.FromSeconds(1 + 4 * random());
        }
        var wait = AfterFailure();
        return wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait;
    }

    /// <summary>The hub said "bye" (it is restarting): its delay plus a random part of its jitter, at least a second.</summary>
    public TimeSpan AfterBye(long retryMs, long jitterMs) {
        ceiling = FirstCeiling;
        var wait = TimeSpan.FromMilliseconds(Math.Max(0, retryMs) + Math.Max(0, jitterMs) * random());
        if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
        return wait > LongestBye ? LongestBye : wait;
    }

    /// <summary>HTTP 401 (the PC's clock may be wrong, or the pairing is gone), a rate-limit close (4429): the full ceiling.</summary>
    public TimeSpan AtCap() {
        ceiling = Cap;
        return Cap;
    }

    /// <summary>Close 4409: another connection of this rig took over. Not at once: a minute, and up to a minute more.</summary>
    public TimeSpan AfterReplaced() {
        ceiling = Cap;
        return Cap + Cap * random();
    }
}

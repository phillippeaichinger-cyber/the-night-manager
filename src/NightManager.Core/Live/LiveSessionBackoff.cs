namespace NightManager.Core.Live;

/// <summary>
/// When the live lane may ask the server for a new session (<c>POST /v2/live/session</c>) again. Every caller (the
/// watchers and nudge streams, the night log) shares one, so a failure is followed by one request after the wait,
/// not one per caller a fraction of a second apart.
/// <list type="bullet">
/// <item>Refused (429, the rig's hourly allowance is used up): the server's Retry-After when it sends one (at most an
/// hour) plus up to 30 s at random, so rigs refused in the same window don't all come back at the same second when it
/// ends; otherwise 30 s doubling up to 15 minutes, each plus up to a quarter more at random.</item>
/// <item>Any other failure (no network, server error, no session in the answer): 2 s doubling up to 2 minutes, the
/// streams' own reconnect pace.</item>
/// </list>
/// A session that arrives resets both.
/// </summary>
public sealed class LiveSessionBackoff {
    public static readonly TimeSpan RefusedFirst = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RefusedCap = TimeSpan.FromMinutes(15);
    /// <summary>A Retry-After is never believed beyond this (the random spread comes on top).</summary>
    public static readonly TimeSpan LongestRetryAfter = TimeSpan.FromHours(1);
    /// <summary>The most added at random to a Retry-After: never earlier than the server said, at most this later.</summary>
    public static readonly TimeSpan RetryAfterSpread = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FailedFirst = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan FailedCap = TimeSpan.FromMinutes(2);

    private readonly Func<double> random;
    private TimeSpan refusedStep = RefusedFirst;
    private TimeSpan failedStep = FailedFirst;

    /// <param name="random">Uniform in [0, 1). Tests pass a fixed value.</param>
    public LiveSessionBackoff(Func<double>? random = null) {
        this.random = random ?? Random.Shared.NextDouble;
    }

    /// <summary>No new session is asked for before this.</summary>
    public DateTimeOffset NotBefore { get; private set; } = DateTimeOffset.MinValue;

    /// <summary>The last answer was a refusal (429), and no session has arrived since.</summary>
    public bool Refusing { get; private set; }

    public bool MayAsk(DateTimeOffset now) => now >= NotBefore;

    /// <summary>The server refused (429). Returns the wait before the next request.</summary>
    public TimeSpan Refused(DateTimeOffset now, TimeSpan? retryAfter) {
        TimeSpan wait;
        if (retryAfter is { } asked && asked > TimeSpan.Zero) {
            wait = (asked > LongestRetryAfter ? LongestRetryAfter : asked) + RetryAfterSpread * random();
        } else {
            wait = refusedStep + refusedStep * (0.25 * random());
            refusedStep = refusedStep * 2 > RefusedCap ? RefusedCap : refusedStep * 2;
        }
        Refusing = true;
        NotBefore = now + wait;
        return wait;
    }

    /// <summary>Any other failure. Returns the wait before the next request.</summary>
    public TimeSpan Failed(DateTimeOffset now) {
        var wait = failedStep;
        failedStep = failedStep * 2 > FailedCap ? FailedCap : failedStep * 2;
        NotBefore = now + wait;
        return wait;
    }

    /// <summary>A session arrived: the next failure starts from the beginning.</summary>
    public void Succeeded() {
        refusedStep = RefusedFirst;
        failedStep = FailedFirst;
        Refusing = false;
        NotBefore = DateTimeOffset.MinValue;
    }
}

namespace NightManager.Core.LocalLink;

/// <summary>
/// Restarts something a little while after it was last asked for (the network changed: wait for it to settle), and
/// never after it was cancelled. A restart that is waiting when <see cref="Cancel"/> is called does not run; one whose
/// timer has already fired checks again under the gate, so it does not run either once the owner says it is no longer
/// active. Asking again replaces the waiting restart.
/// </summary>
public sealed class RestartDebounce : IDisposable {
    private readonly TimeSpan delay;
    private readonly Func<bool> active;
    private readonly Action restart;
    private readonly object gate;
    private Timer? pending;

    /// <param name="active">Whether the owner is running; asked when the restart is requested and again when it is due.</param>
    /// <param name="gate">The owner's own lock, held while the restart runs, so a stop cannot interleave with it.</param>
    public RestartDebounce(TimeSpan delay, Func<bool> active, Action restart, object? gate = null) {
        this.delay = delay;
        this.active = active;
        this.restart = restart;
        this.gate = gate ?? new object();
    }

    /// <summary>Whether a restart is waiting.</summary>
    public bool Pending => Volatile.Read(ref pending) is not null;

    public void Request() {
        if (!active()) {
            Cancel();
            return;
        }
        Timer? mine = null;
        // Made without a due time, so the callback can tell whether it is still the waiting one.
        mine = new Timer(_ => Fire(mine!), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Interlocked.Exchange(ref pending, mine)?.Dispose();
        try {
            mine.Change(delay, Timeout.InfiniteTimeSpan);
        } catch (ObjectDisposedException) {
            // Cancelled in between: nothing to restart.
        }
    }

    private void Fire(Timer mine) {
        lock (gate) {
            // Cancelled or replaced since it was set, or the owner stopped: do nothing.
            if (Interlocked.CompareExchange(ref pending, null, mine) != mine) {
                return;
            }
            mine.Dispose();
            if (!active()) {
                return;
            }
            restart();
        }
    }

    /// <summary>Drops a waiting restart. Safe to call at any time, from inside the restart too.</summary>
    public void Cancel() => Interlocked.Exchange(ref pending, null)?.Dispose();

    public void Dispose() => Cancel();
}

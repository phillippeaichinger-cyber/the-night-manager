namespace NightManager.Core.Commands;

/// <summary>
/// The one rule for closing a roof or dome shutter from the phone: only when the mount is connected and reports that
/// it is parked. A roll-off roof can hit a telescope that is not parked, so there is no override, and "probably
/// parked" (the park command answered, the mount has not confirmed) does not count. Every path that closes the
/// shutter asks here: the Close dome action, Safe shutdown and the hands-on dome control (closing, and parking the
/// dome, which closes the shutter on some drivers).
/// </summary>
public static class RoofGuard {
    /// <summary>Said when a close is refused.</summary>
    public const string RefusedMessage = "The mount isn't confirmed parked, so the roof was not closed. Park it first.";

    /// <summary>How Safe shutdown reports the roof step it left out.</summary>
    public const string ShutdownStepNotAttempted = "close dome (not attempted: mount not confirmed parked)";

    /// <summary>
    /// Said when parking the dome is refused. Parking a dome closes the shutter on some dome drivers, so it follows
    /// the same rule as closing it.
    /// </summary>
    public const string DomeParkRefusedMessage = "The mount isn't confirmed parked, so the dome was not parked (parking it can close the shutter). Park the mount first.";

    /// <summary>Why the dome may not be parked now, or null when it may.</summary>
    public static string? DomeParkRefusal(bool mountConfirmedParked) => mountConfirmedParked ? null : DomeParkRefusedMessage;

    /// <summary>How long a mount gets to show that it is parked after its park command answered.</summary>
    public static readonly TimeSpan ParkConfirmTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How often it is asked meanwhile.</summary>
    public static readonly TimeSpan ParkConfirmPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>True only for a connected mount that says it is at park. Unknown (no reading) is not parked.</summary>
    public static bool ConfirmedParked(bool? mountConnected, bool? atPark) => mountConnected == true && atPark == true;

    /// <summary>Why the roof may not be closed now, or null when it may.</summary>
    public static string? Refusal(bool mountConfirmedParked) => mountConfirmedParked ? null : RefusedMessage;

    /// <summary>Throws with <see cref="RefusedMessage"/> unless the mount is confirmed parked.</summary>
    public static void EnsureMayClose(bool mountConfirmedParked) {
        if (Refusal(mountConfirmedParked) is { } refusal) {
            throw new InvalidOperationException(refusal);
        }
    }

    /// <summary>
    /// Waits, without blocking a thread, until the mount shows as parked or the time is up. Returns whether it did.
    /// The reading is taken at once, then after each pause, and once more when the time is up.
    /// </summary>
    public static async Task<bool> WaitForParkAsync(Func<bool> confirmedParked, CancellationToken token, TimeSpan? timeout = null, TimeSpan? poll = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null) {
        var limit = timeout ?? ParkConfirmTimeout;
        var step = poll ?? ParkConfirmPoll;
        if (step <= TimeSpan.Zero) {
            step = ParkConfirmPoll;
        }
        delay ??= Task.Delay;
        for (var waited = TimeSpan.Zero; ; waited += step) {
            if (confirmedParked()) {
                return true;
            }
            if (waited >= limit) {
                return false;
            }
            await delay(step, token).ConfigureAwait(false);
        }
    }
}

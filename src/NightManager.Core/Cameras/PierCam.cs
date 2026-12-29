namespace NightManager.Core.Cameras;

/// <summary>
/// A request to the pier-camera helper (NightManager.PierCam.exe). ZWO pier cameras are driven from that separate
/// program, never from inside NINA: NINA's own ZWO imaging camera uses the same driver, and sharing it in one process
/// broke the imaging camera's downloads (JaxMones, 7 Nov 2026). One JSON line in, one JSON line out.
/// </summary>
public sealed record PierCamRequest {
    public string Op { get; init; } = "capture"; // "list", "open" (start the camera only) or "capture"
    public string Name { get; init; } = string.Empty;
    /// <summary>Cameras NINA has connected: never opened by the helper.</summary>
    public IReadOnlyList<string> InUse { get; init; } = [];
    public int StartMicroseconds { get; init; }
    public bool Dark { get; init; }
    public double MaxNightSeconds { get; init; } = PierExposure.DefaultMaxNightSeconds;
    public int? DayGain { get; init; }
    public int? NightGain { get; init; }
    public int Width { get; init; } = 640;
    /// <summary>Where the helper writes the processed pixels (Width × Height × Channels bytes).</summary>
    public string OutputPath { get; init; } = string.Empty;
    /// <summary>All exposures must be done within this (the imaging camera's next download is due after it).</summary>
    public int DeadlineMilliseconds { get; init; } = 30_000;
}

public sealed record PierCamReply {
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<string>? Names { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Channels { get; init; }
    public int Microseconds { get; init; }
    public int Gain { get; init; }
    /// <summary>The pier camera is open in the helper after this request (false after any failure: it was let go).</summary>
    public bool Opened { get; init; }

    public static PierCamReply Fail(string error) => new() { Ok = false, Error = Privacy.PathScrubber.Scrub(error) }; // shown in the app
}

/// <summary>What the plugin remembers about one ZWO pier camera between ticks.</summary>
public sealed record PierGuard {
    /// <summary>Open in the helper (started while the imaging camera was idle, then kept open).</summary>
    public bool CameraOpen { get; init; }
    /// <summary>When the last pier picture finished.</summary>
    public DateTimeOffset? LastPictureAt { get; init; }
    /// <summary>The imaging exposure (by its end time) the last pier picture was taken during.</summary>
    public DateTimeOffset? LastPictureDuringExposureEnding { get; init; }
    /// <summary>Set when the imaging camera failed a download just after a pier picture: no ZWO pictures until then.</summary>
    public DateTimeOffset? PausedUntil { get; init; }
}

/// <summary>
/// When a ZWO pier picture may be taken without getting in the way of the imaging camera: never while it downloads,
/// never when its exposure ends before the pier picture would be done, and not for a minute after a kit error (NINA
/// may be reconnecting the camera).
/// </summary>
public static class PierTiming {
    public static readonly TimeSpan AfterKitError = TimeSpan.FromSeconds(60);
    /// <summary>Room left around the imaging camera's download.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(6);

    /// <summary>How long a pier picture can take: up to four tries, the longest at the night cap, plus the driver.</summary>
    public static TimeSpan Budget(bool dark, double maxNightSeconds) =>
        TimeSpan.FromSeconds((dark ? Math.Max(0.5, maxNightSeconds) * 2 : 1) + 3);

    /// <summary>Why the pier camera should wait right now, or null when it may go.</summary>
    public static string? WaitReason(bool imagingConnected, string? imagingState, DateTimeOffset? exposureEndsAt,
                                     DateTimeOffset? lastKitError, DateTimeOffset now, TimeSpan budget, PierGuard? guard = null) {
        guard ??= new PierGuard { CameraOpen = true };
        if (guard.PausedUntil is { } paused && now < paused) {
            return "paused for tonight: the imaging camera failed a download just after a pier picture";
        }
        if (lastKitError is { } error && now - error < AfterKitError) {
            return "waiting a minute after an equipment problem";
        }
        if (!imagingConnected) {
            return null;
        }
        var state = imagingState?.ToLowerInvariant() ?? string.Empty;
        // ZWO: starting a camera (ASIInitCamera) "will affect the camera which is capturing" (SDK 1.41 header).
        if (!guard.CameraOpen && !IsIdle(state)) {
            return "the pier camera starts the next time the imaging camera is idle";
        }
        if (exposureEndsAt is { } current && guard.LastPictureDuringExposureEnding == current) {
            return "one pier picture per imaging exposure";
        }
        if (state.Contains("download") || state.Contains("reading")) {
            return "the imaging camera is downloading";
        }
        if (exposureEndsAt is { } end && end > now - TimeSpan.FromSeconds(30) && end - now < budget + Margin) {
            return "the imaging camera is about to download";
        }
        return null;
    }

    public static bool IsIdle(string? imagingState) {
        var state = imagingState?.ToLowerInvariant() ?? string.Empty;
        return state.Length == 0 || state.Contains("idle") || state.Contains("nostate");
    }

    /// <summary>Window in which an imaging failure is blamed on the pier picture before it.</summary>
    public static readonly TimeSpan BlameWindow = TimeSpan.FromSeconds(30);

    /// <summary>Did this imaging-camera failure come right after a pier picture? Then ZWO pier pictures stop for the night.</summary>
    public static bool FailureFollowsPicture(DateTimeOffset? lastPictureAt, DateTimeOffset failureAt) =>
        lastPictureAt is { } at && failureAt >= at - TimeSpan.FromSeconds(2) && failureAt - at <= BlameWindow;

    /// <summary>The time the helper may use, ending a margin before the imaging camera's exposure does.</summary>
    public static TimeSpan Deadline(DateTimeOffset? exposureEndsAt, DateTimeOffset now, TimeSpan budget) =>
        exposureEndsAt is { } end && end > now ? TimeSpan.FromTicks(Math.Min((end - now - Margin).Ticks, budget.Ticks)) : budget;
}

using NightManager.Core.Contracts;

namespace NightManager.Core.Recorder;

/// <summary>Kinds the recorder adds for itself (never sent as events).</summary>
public static class RecorderKinds {
    /// <summary>PHD2 lost its guide star for long enough to matter.</summary>
    public const string StarLost = "guider.starLost";
    /// <summary>NINA stopped without closing: found on the next start.</summary>
    public const string Crash = "nina.stoppedUnexpectedly";
    /// <summary>The once-a-minute copy of the buffer kept on disk for <see cref="Crash"/>.</summary>
    public const string Checkpoint = "recorder.checkpoint";
}

/// <summary>Which events are failures worth a recording. Only events the plugin already raises count.</summary>
public static class RecorderTriggers {
    /// <summary>
    /// A key for a failure ("device:camera", "unsafe", …), or null when the event isn't one. The key is what repeats
    /// are recognised by: the same key again within the repeat window adds nothing.
    /// </summary>
    public static string? Key(EventItem e) {
        if (e.Kind.StartsWith("user.", StringComparison.Ordinal) || e.Kind == EventKinds.CameraSnapshot) {
            return null;
        }
        if (e.IncidentPhase == "resolve") {
            return null;
        }
        string? Data(string name) => e.Data is not null && e.Data.TryGetValue(name, out var v) && v is not null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;
        bool Flag(string name) => e.Data is not null && e.Data.TryGetValue(name, out var v) && v is true;
        return e.Kind switch {
            EventKinds.DeviceDisconnected => e.Severity != Severity.Info ? $"device:{Data("device") ?? "?"}" : null,
            EventKinds.SequenceItemFailed => e.Severity != Severity.Info ? $"item:{Data("item") ?? e.Title}" : null,
            EventKinds.SequenceFailureBurst => e.Severity != Severity.Info ? "failures" : null,
            EventKinds.ImageSaveFailed => "save",
            EventKinds.DownloadTimeout => "download",
            EventKinds.CoolingLost => "cooling",
            EventKinds.NoFrames => e.Severity == Severity.Critical ? "noFrames" : null,
            EventKinds.GuidingDegraded => "guiding",
            EventKinds.SafetyChanged => e.Data?.TryGetValue("isSafe", out var safe) == true && safe is false ? "unsafe" : null,
            EventKinds.AutofocusFinished => Flag("failed") ? "autofocus" : null,
            EventKinds.MeridianFlipFinished => e.Data?.TryGetValue("success", out var ok) == true && ok is false ? "flip" : null,
            RecorderKinds.StarLost => "starLost",
            _ => e.Severity == Severity.Critical ? e.Kind : null,
        };
    }
}

/// <summary>
/// At most <see cref="MaxPerNight"/> recordings per rig per night, and the same failure again within
/// <see cref="RepeatWindow"/> is a repeat, not a new recording. A night runs from noon to noon (UTC), the same
/// rule the server uses for its slots, so the server can enforce the cap without reading anything.
/// </summary>
public sealed class RecorderLimiter {
    public const int MaxPerNight = 5;
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(30);

    private readonly Dictionary<string, DateTimeOffset> lastByKey = [];

    public string NightKey { get; private set; } = "";

    public int Count { get; private set; }

    /// <summary>Repeats and over-the-cap failures skipped tonight (for the next recording's notes).</summary>
    public int Skipped { get; private set; }

    public static string NightOf(DateTimeOffset now) => (now.ToUniversalTime() - TimeSpan.FromHours(12)).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Carries the night's count over a NINA restart.</summary>
    public void Restore(string nightKey, int count) {
        NightKey = nightKey;
        Count = Math.Clamp(count, 0, MaxPerNight);
    }

    /// <summary>True (with the night's slot, 1…5) when this failure gets a recording.</summary>
    public bool TryTake(string key, DateTimeOffset now, out int slot) {
        slot = 0;
        var night = NightOf(now);
        if (night != NightKey) {
            NightKey = night;
            Count = 0;
            Skipped = 0;
            lastByKey.Clear();
        }
        if (lastByKey.TryGetValue(key, out var last) && now - last < RepeatWindow) {
            lastByKey[key] = now;
            Skipped++;
            return false;
        }
        lastByKey[key] = now;
        if (Count >= MaxPerNight) {
            Skipped++;
            return false;
        }
        Count++;
        slot = Count;
        return true;
    }
}

namespace NightManager.Core.Sequencing;

/// <summary>
/// One instruction in the loaded sequence that waits for, or runs until, a time worked out from the sky (dusk, dawn,
/// sunset, meridian…): the time it holds, and the time its own source gives for the active profile right now.
/// </summary>
public sealed record TimedInstruction {
    /// <summary>The instruction's name in NINA ("Wait for time", "Loop until time").</summary>
    public required string Name { get; init; }
    /// <summary>The time source's name ("Dawn", "Nautical dusk").</summary>
    public required string Source { get; init; }
    /// <summary>The time of day the instruction holds (without its offset).</summary>
    public required TimeSpan Held { get; init; }
    /// <summary>The time of day its source gives now, for the active profile.</summary>
    public required TimeSpan Expected { get; init; }
    /// <summary>The instruction's own offset in minutes (NINA may or may not have added it to the time it holds).</summary>
    public int OffsetMinutes { get; init; }
}

/// <summary>
/// Catches a sequence whose dusk and dawn times don't belong to the profile it runs under (a user's report, 30 Nov 2026: NINA
/// opened on its "Default" profile at 0°/0°, the sequence worked its times out there, the profile was then switched
/// and the times stayed, so the night ended at 21:30). NINA works these times out when the sequence loads and doesn't
/// do it again when the profile changes; the plugin never edits the sequence, it says so.
/// </summary>
public static class NightTimesCheck {
    /// <summary>Further apart than this, a held time isn't this profile's (a few minutes of drift since loading is normal).</summary>
    public const double ToleranceMinutes = 20;

    /// <summary>The incident key: one open alert per rig, closed when the times fit again.</summary>
    public const string IncidentKey = "sequence-night-times";

    /// <summary>A profile with no location: NINA's "Default" profile sits at 0°/0°.</summary>
    public static bool NoLocation(double latitude, double longitude) => Math.Abs(latitude) < 0.01 && Math.Abs(longitude) < 0.01;

    /// <summary>Minutes between two times of day, across midnight (0–720).</summary>
    public static double MinutesApart(TimeSpan a, TimeSpan b) {
        var d = Math.Abs((a - b).TotalMinutes) % 1440;
        return Math.Min(d, 1440 - d);
    }

    /// <summary>Whether an instruction's held time isn't what its source gives for this profile (with or without its offset).</summary>
    public static bool IsStale(TimedInstruction item) {
        var plain = MinutesApart(item.Held, item.Expected);
        var withOffset = MinutesApart(item.Held, item.Expected + TimeSpan.FromMinutes(item.OffsetMinutes));
        return Math.Min(plain, withOffset) > ToleranceMinutes;
    }

    /// <summary>The alert to show, or null when the sequence's times fit the profile.</summary>
    public static (string Title, string Message)? Verdict(string? profileName, bool noLocation, IReadOnlyList<TimedInstruction> instructions) {
        var profile = string.IsNullOrWhiteSpace(profileName) ? "this profile" : $"\"{profileName.Trim()}\"";
        if (noLocation && instructions.Count > 0) {
            return ("NINA's profile has no location",
                $"{profile} is at 0°/0°, so the sequence's dusk and dawn are wrong. Choose your real profile in NINA, then load the sequence again.");
        }
        var stale = instructions.Where(IsStale).ToList();
        if (stale.Count == 0) {
            return null;
        }
        var first = stale[0];
        var more = stale.Count > 1 ? $" ({stale.Count} instructions)" : "";
        return ("Sequence has another profile's dusk and dawn",
            $"{first.Name} holds {Clock(first.Held)} for {first.Source}, but for {profile} it's {Clock(first.Expected)}{more}. " +
            "The times were worked out under another profile. Load the sequence again so NINA works them out for this one.");
    }

    private static string Clock(TimeSpan t) => $"{(int)t.TotalHours % 24:00}:{t.Minutes:00}";
}

using System.Globalization;
using NightManager.Core.Contracts;

namespace NightManager.Core.Readiness;

/// <summary>
/// What was read from Windows for the readiness check (docs/WINDOWS-CHECKS.md). Every value is null when it couldn't
/// be read on this edition of Windows or with this user's rights: the check then says "couldn't check", never guesses.
/// Nothing here is ever written back to the PC.
/// </summary>
public sealed record WindowsFacts {
    /// <summary>Windows is waiting to restart to finish installing updates.</summary>
    public bool? RestartPending { get; init; }
    /// <summary>Active hours (local clock hours 0–23): Windows doesn't restart for updates by itself inside them.</summary>
    public int? ActiveHoursStart { get; init; }
    public int? ActiveHoursEnd { get; init; }
    /// <summary>Windows adjusts the active hours itself from when the PC is used.</summary>
    public bool? ActiveHoursAutomatic { get; init; }
    /// <summary>A policy says never to restart for updates while someone is logged on.</summary>
    public bool? NoRestartWhileLoggedOn { get; init; }
    /// <summary>False: running on battery (the battery column of the power plan applies).</summary>
    public bool? OnMainsPower { get; init; }
    /// <summary>The active power plan's "sleep after", for the power source in use; 0 = never.</summary>
    public int? SleepAfterSeconds { get; init; }
    public int? HibernateAfterSeconds { get; init; }
    public int? ScreenOffAfterSeconds { get; init; }
    /// <summary>Modern Standby (S0 low power idle): the PC goes into standby when the screen turns off.</summary>
    public bool? ModernStandby { get; init; }
    public bool? UsbSelectiveSuspend { get; init; }
    /// <summary>Windows Time's source: "NTP", "NT5DS" (domain), "AllSync" or "NoSync".</summary>
    public string? TimeSyncType { get; init; }
    public bool? TimeServiceDisabled { get; init; }
    /// <summary>The PC's clock minus the server's, from the last answer the server gave; null: no answer yet.</summary>
    public TimeSpan? ClockOffset { get; init; }
}

/// <summary>Reads <see cref="WindowsFacts"/>. The real one lives in the plugin (Windows only); tests use a fake.</summary>
public interface IWindowsFactsReader {
    WindowsFacts Read();
}

public sealed record WindowsCheckInput {
    public required WindowsFacts Facts { get; init; }
    /// <summary>Tonight's dark window (astronomical dusk to dawn, or the sequence's planned start to dawn).</summary>
    public DateTimeOffset? DarkStart { get; init; }
    public DateTimeOffset? DarkEnd { get; init; }
    /// <summary>The PC's own time zone offset: active hours are on the PC's clock.</summary>
    public TimeSpan PcUtcOffset { get; init; }
}

/// <summary>
/// The Windows settings that are known to end a night: a restart for updates, sleep, USB ports powered down, a clock
/// that has drifted. Detects and explains, with the exact setting to change. Changes nothing.
/// </summary>
public static class WindowsChecks {
    public const string RestartKey = "windows.restart";
    public const string ActiveHoursKey = "windows.activeHours";
    public const string SleepKey = "windows.sleep";
    public const string HibernateKey = "windows.hibernate";
    public const string ScreenKey = "windows.screen";
    public const string UsbKey = "windows.usb";
    public const string ClockKey = "windows.clock";
    public const string SummaryKey = "windows";
    public const string UncheckedKey = "windows.unchecked";

    /// <summary>A clock this far out moves a meridian flip and a plate solve's sky position noticeably.</summary>
    public static readonly TimeSpan ClockProblem = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ClockWarning = TimeSpan.FromSeconds(5);

    private const string ActiveHoursWhere = "Settings → Windows Update → Advanced options → Active hours";
    private const string SleepWhere = "Settings → System → Power & battery → Screen, sleep & hibernate timeouts (Windows 10: Settings → System → Power & sleep)";
    private const string AdvancedPowerWhere = "Control Panel → Power Options → Change plan settings → Change advanced power settings";
    private const string ClockWhere = "Settings → Time & language → Date & time: switch on \"Set time automatically\", then press \"Sync now\"";

    public static IReadOnlyList<ReadinessItem> Evaluate(WindowsCheckInput input) {
        var f = input.Facts;
        var items = new List<ReadinessItem>();
        var fine = new List<string>();
        var unknown = new List<string>();

        // --- restart for updates, and active hours
        var outside = HoursOutside(input, f.ActiveHoursStart, f.ActiveHoursEnd);
        var covered = outside is { Count: 0 };
        var suggestion = SuggestActiveHours(input);
        if (f.RestartPending == true) {
            if (f.NoRestartWhileLoggedOn == true) {
                items.Add(Item(RestartKey, ReadinessStatus.Warning, "Windows is waiting to restart for an update",
                    "A policy on this PC stops it restarting by itself while you're logged on, so tonight should be safe. Restart it when the rig is idle: Settings → Windows Update → Restart now."));
            } else if (covered) {
                items.Add(Item(RestartKey, ReadinessStatus.Warning, "Windows is waiting to restart for an update",
                    "Active hours cover tonight, so it shouldn't restart by itself. Restart it before dark if you can: Settings → Windows Update → Restart now."));
            } else {
                var when = outside is { Count: > 0 } ? $" It could restart by itself from about {Hour(outside[0])} tonight, outside active hours ({Hour(f.ActiveHoursStart!.Value)} to {Hour(f.ActiveHoursEnd!.Value)})." : " It could restart by itself during the night.";
                items.Add(Item(RestartKey, ReadinessStatus.Problem, "Windows is waiting to restart for an update",
                    "That would close NINA mid-sequence." + when + " Restart it now, before dark: Settings → Windows Update → Restart now. Or pause updates there for a week."));
            }
        } else if (f.RestartPending is null) {
            unknown.Add("whether a restart for updates is pending");
        } else {
            fine.Add("no restart pending");
        }

        if (f.RestartPending != true || f.NoRestartWhileLoggedOn != true) {
            if (outside is null) {
                if (f.ActiveHoursStart is null || f.ActiveHoursEnd is null) unknown.Add("active hours");
            } else if (!covered && f.RestartPending != true && f.NoRestartWhileLoggedOn != true) {
                var auto = f.ActiveHoursAutomatic == true ? " Windows is setting them by itself from when the PC is used; choose \"Manually\"." : "";
                items.Add(Item(ActiveHoursKey, ReadinessStatus.Warning, "Windows active hours don't cover tonight",
                    $"Active hours are {Hour(f.ActiveHoursStart!.Value)} to {Hour(f.ActiveHoursEnd!.Value)}. Outside them Windows may restart for an update, and tonight's darkness runs past them from about {Hour(outside[0])}."
                    + $" {ActiveHoursWhere}{(suggestion is null ? "" : $": set {suggestion}")}.{auto}"));
            } else if (covered) {
                fine.Add("active hours cover tonight");
            }
        }

        // --- sleep, hibernate, screen
        var source = f.OnMainsPower == false ? "on battery" : "plugged in";
        if (f.SleepAfterSeconds is int sleep) {
            if (sleep > 0) {
                items.Add(Item(SleepKey, ReadinessStatus.Problem, $"This PC goes to sleep after {Minutes(sleep)}",
                    $"With nobody touching it, Windows puts it to sleep ({source}) and the night stops. {SleepWhere}: set sleep to Never."));
            } else {
                fine.Add("sleep is off");
            }
        } else {
            unknown.Add("the sleep setting");
        }
        if (f.HibernateAfterSeconds is int hibernate) {
            if (hibernate > 0) {
                items.Add(Item(HibernateKey, ReadinessStatus.Problem, $"This PC hibernates after {Minutes(hibernate)}",
                    $"Windows would switch it off mid-sequence ({source}). {AdvancedPowerWhere} → Sleep → Hibernate after: Never."));
            }
        } else {
            unknown.Add("the hibernate setting");
        }
        if (f.ModernStandby == true && f.ScreenOffAfterSeconds is int screen && screen > 0) {
            items.Add(Item(ScreenKey, ReadinessStatus.Warning, $"The screen turns off after {Minutes(screen)}, and this PC then goes into standby",
                $"This PC uses Modern Standby: with the screen off, Windows slows or pauses programs such as NINA. {SleepWhere}: set \"turn off my screen\" to Never ({source})."));
        } else if (f.ModernStandby is null && f.ScreenOffAfterSeconds is not null and > 0) {
            unknown.Add("whether the screen turning off puts this PC into standby");
        }

        // --- USB selective suspend
        if (f.UsbSelectiveSuspend == true) {
            items.Add(Item(UsbKey, ReadinessStatus.Warning, "USB selective suspend is on",
                $"Windows may power down a USB port it thinks is idle, and a camera, mount or focuser then drops out. {AdvancedPowerWhere} → USB settings → USB selective suspend setting: Disabled."));
        } else if (f.UsbSelectiveSuspend is null) {
            unknown.Add("USB selective suspend");
        } else {
            fine.Add("USB ports stay powered");
        }

        // --- clock
        var noSync = f.TimeServiceDisabled == true || string.Equals(f.TimeSyncType, "NoSync", StringComparison.OrdinalIgnoreCase);
        if (f.ClockOffset is { } offset && offset.Duration() >= ClockWarning) {
            var size = Span(offset.Duration());
            var way = offset > TimeSpan.Zero ? "fast" : "slow";
            items.Add(Item(ClockKey, offset.Duration() >= ClockProblem ? ReadinessStatus.Problem : ReadinessStatus.Warning,
                $"The PC's clock is {size} {way}",
                $"The mount points by the clock: plate solves land off target and the meridian flip comes at the wrong moment. {ClockWhere}."
                + (noSync ? " Windows isn't keeping the clock in step at the moment." : "")));
        } else if (noSync) {
            items.Add(Item(ClockKey, ReadinessStatus.Warning, "Windows isn't keeping the clock in step",
                $"Automatic time is off, so the clock will drift. {ClockWhere}."));
        } else if (f.ClockOffset is null) {
            unknown.Add("the clock (no answer from the server yet)");
        } else {
            fine.Add("clock in step");
        }

        if (items.Count == 0 && fine.Count > 0) {
            items.Add(Item(SummaryKey, ReadinessStatus.Ok, "Windows won't interrupt tonight", Sentence(fine)));
        }
        if (unknown.Count > 0) {
            items.Add(Item(UncheckedKey, ReadinessStatus.Tip, "Some Windows settings couldn't be checked",
                $"Couldn't check {List(unknown)} on this PC (this edition of Windows, or this user's rights). Worth a look by hand."));
        }
        return items;
    }

    /// <summary>The whole local clock hours of tonight's darkness that fall outside active hours; null when either isn't known.</summary>
    public static IReadOnlyList<int>? HoursOutside(WindowsCheckInput input, int? start, int? end) {
        if (start is not int s || end is not int e || input.DarkStart is not { } dusk || input.DarkEnd is not { } dawn || dawn <= dusk) return null;
        if (s is < 0 or > 23 || e is < 0 or > 23) return null;
        var outside = new List<int>();
        var from = dusk.ToOffset(input.PcUtcOffset);
        var until = dawn.ToOffset(input.PcUtcOffset);
        // Hour by hour from the hour dusk falls in to the hour dawn falls in (a night is never more than 24 of them).
        for (var t = new DateTimeOffset(from.Year, from.Month, from.Day, from.Hour, 0, 0, from.Offset); t < until && outside.Count < 24; t = t.AddHours(1)) {
            if (!InActiveHours(t.Hour, s, e)) outside.Add(t.Hour);
        }
        return outside;
    }

    /// <summary>Active hours run from start up to (not including) end, and may wrap midnight. Equal values mean none.</summary>
    public static bool InActiveHours(int hour, int start, int end) =>
        start == end ? false : start < end ? hour >= start && hour < end : hour >= start || hour < end;

    /// <summary>"17:00 to 08:00": hours that cover tonight's darkness (Windows allows 18 at most); null when a night is longer.</summary>
    public static string? SuggestActiveHours(WindowsCheckInput input) {
        if (input.DarkStart is not { } dusk || input.DarkEnd is not { } dawn || dawn <= dusk) return null;
        var from = dusk.ToOffset(input.PcUtcOffset);
        var until = dawn.ToOffset(input.PcUtcOffset);
        var start = from.Hour;
        var end = (until.Minute > 0 || until.Second > 0 ? until.Hour + 1 : until.Hour) % 24;
        var span = ((end - start) % 24 + 24) % 24;
        if (span == 0 || span > 18) return null;
        // An hour's margin each side where it fits.
        if (span <= 16) { start = (start + 23) % 24; end = (end + 1) % 24; }
        return $"{Hour(start)} to {Hour(end)}";
    }

    private static ReadinessItem Item(string key, string status, string title, string? detail) => new() { Key = key, Status = status, Title = title, Detail = detail };

    private static string Hour(int hour) => hour.ToString("00", CultureInfo.InvariantCulture) + ":00";

    private static string Minutes(int seconds) {
        if (seconds < 120) return seconds == 60 ? "1 minute" : $"{seconds} seconds";
        var minutes = seconds / 60;
        if (minutes < 120) return $"{minutes} minutes";
        var hours = minutes / 60.0;
        return hours == Math.Floor(hours) ? $"{hours:0} hours" : $"{hours.ToString("0.#", CultureInfo.InvariantCulture)} hours";
    }

    private static string Span(TimeSpan span) =>
        span.TotalSeconds < 90 ? $"{Math.Round(span.TotalSeconds):0} seconds"
        : span.TotalMinutes < 90 ? $"{Math.Round(span.TotalMinutes):0} minutes"
        : $"{span.TotalHours.ToString("0.#", CultureInfo.InvariantCulture)} hours";

    private static string List(IReadOnlyList<string> parts) =>
        parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];

    private static string Sentence(IReadOnlyList<string> parts) {
        var text = List(parts);
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }
}

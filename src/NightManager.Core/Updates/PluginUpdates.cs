using System.Globalization;
using NightManager.Core.Contracts;

namespace NightManager.Core.Updates;

/// <summary>
/// Support IDs and "a newer plugin is out" (docs/VERSIONS.md). The plugin says so once per new version, in a NINA
/// notice and a line in its options; nothing downloads or installs by itself.
/// </summary>
public static class PluginUpdates {
    /// <summary>How much of the release notes goes in NINA's notice.</summary>
    public const int NoticeNotesLength = 120;

    /// <summary>
    /// "2.1.8", "v2.1.8" or "2.1.8-beta" → 2.1.8.0. Missing parts count as 0, so "2.1.8" equals our own "2.1.8.0".
    /// </summary>
    public static bool TryParseVersion(string? text, out Version version) {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) {
            return false;
        }
        var trimmed = text.Trim().TrimStart('v', 'V');
        var end = 0;
        while (end < trimmed.Length && (char.IsAsciiDigit(trimmed[end]) || trimmed[end] == '.')) {
            end++;
        }
        var parts = trimmed[..end].Split('.', StringSplitOptions.None);
        if (parts.Length is < 1 or > 4) {
            return false;
        }
        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++) {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) {
                return false;
            }
        }
        version = new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
        return true;
    }

    /// <summary>
    /// The release number a build reports: the one stamped into it when that reads as a version, else the version
    /// NINA lists it under (a build made without the stamp).
    /// </summary>
    public static string ReleaseVersion(string? stamped, string listed) => TryParseVersion(stamped, out _) ? stamped!.Trim() : listed;

    /// <summary>True when <paramref name="latest"/> is a higher version than <paramref name="own"/>. Junk is never newer.</summary>
    public static bool IsNewer(string? latest, string? own) =>
        TryParseVersion(latest, out var l) && (!TryParseVersion(own, out var o) || l > o);

    /// <summary>
    /// Say it now: the latest is newer than this plugin and newer than the last one announced, so each new version
    /// is said once (not at every check-in), and a server going back to an older one says nothing.
    /// </summary>
    public static bool ShouldAnnounce(Release? latest, string own, string? lastAnnounced) =>
        latest is not null && IsNewer(latest.Version, own) && (lastAnnounced is null || IsNewer(latest.Version, lastAnnounced));

    /// <summary>"The Night Manager 2.1.8 is out: notes…", notes clipped short.</summary>
    public static string Notice(Release latest) {
        var notes = Clip(latest.Notes, NoticeNotesLength);
        return notes is null ? $"The Night Manager {latest.Version} is out." : $"The Night Manager {latest.Version} is out: {notes}";
    }

    /// <summary>Shortens text at a word break and adds "…"; null when there's nothing to say.</summary>
    public static string? Clip(string? text, int max) {
        if (string.IsNullOrWhiteSpace(text)) {
            return null;
        }
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (flat.Length <= max) {
            return flat;
        }
        var cut = flat.LastIndexOf(' ', max - 1);
        return flat[..(cut > max / 2 ? cut : max - 1)].TrimEnd(' ', ',', ';', ':', '.') + "…";
    }

    /// <summary>"NM-7K3QX9" → "NM-7K3-QX9", easier to read out. Anything else is shown as it is.</summary>
    public static string? DisplaySupportId(string? id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return null;
        }
        var trimmed = id.Trim().ToUpperInvariant();
        return trimmed.Length == 9 && trimmed.StartsWith("NM-", StringComparison.Ordinal) && trimmed.IndexOf('-', 3) < 0
            ? $"{trimmed[..6]}-{trimmed[6..]}"
            : trimmed;
    }
}

using System.Globalization;
using System.Text;

namespace NightManager.Core.Cameras;

/// <summary>What a filter lets through, for the readout-mode preference: broadband (L, R, G, B, no filter) or narrowband.</summary>
public enum FilterBand {
    Unknown,
    Broadband,
    Narrowband,
}

/// <summary>The imaging camera's readout modes as NINA reports them (any camera: QHY, Moravian, ASCOM…), in names.</summary>
public sealed record CameraReadout {
    /// <summary>Every mode the driver reports, in NINA's order (its index is the mode number). Null: none reported.</summary>
    public IReadOnlyList<string>? Modes { get; init; }
    /// <summary>The camera's mode right now. Null when the camera has only one mode (nothing to choose).</summary>
    public string? Current { get; init; }
    /// <summary>NINA's "readout mode for snapshots" (Equipment → Camera). Null with one mode.</summary>
    public string? Snapshot { get; init; }
    /// <summary>NINA's "readout mode for sequences": what tonight's lights use. Null with one mode.</summary>
    public string? Sequence { get; init; }
}

/// <summary>
/// Readout modes in words. NINA numbers a camera's modes by their place in the driver's list; the phone and the
/// readiness check only ever deal in the names, so a mode is never confused with another camera's.
/// </summary>
public static class ReadoutModes {
    /// <summary>The driver's list, tidied (blank names kept as "Mode n" so the numbers still line up). Null when empty.</summary>
    public static IReadOnlyList<string>? List(IEnumerable<string?>? modes) {
        var list = modes?.Select((m, i) => string.IsNullOrWhiteSpace(m) ? $"Mode {i}" : m.Trim()).ToList();
        return list is { Count: > 0 } ? list : null;
    }

    /// <summary>More than one mode: worth showing a choice.</summary>
    public static bool HasChoice(IReadOnlyList<string>? modes) => modes is { Count: > 1 };

    public static string? Name(IReadOnlyList<string>? modes, int index) =>
        modes is not null && index >= 0 && index < modes.Count ? modes[index] : null;

    /// <summary>A mode's number by its name (case and spaces don't matter). Null: the camera has no such mode.</summary>
    public static int? IndexOf(IReadOnlyList<string>? modes, string? name) {
        if (modes is null || string.IsNullOrWhiteSpace(name)) return null;
        var wanted = name.Trim();
        for (var i = 0; i < modes.Count; i++) {
            if (string.Equals(modes[i], wanted, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return null;
    }

    /// <summary>What the rig state says about the camera's modes. One-mode cameras list their mode but name none.</summary>
    public static CameraReadout Describe(IEnumerable<string?>? modes, int current, int snapshot, int sequence) {
        var list = List(modes);
        if (!HasChoice(list)) return new CameraReadout { Modes = list };
        return new CameraReadout {
            Modes = list, Current = Name(list, current), Snapshot = Name(list, snapshot), Sequence = Name(list, sequence),
        };
    }

    private static readonly HashSet<string> NarrowWords = new(StringComparer.Ordinal) {
        "ha", "halpha", "hb", "hbeta", "oiii", "o3", "sii", "s2", "nii", "n2", "heii", "sho", "hoo",
        "dual", "duo", "dualband", "triband", "tri", "quad", "quadband", "multiband", "narrowband", "nb", "nbz",
        "lextreme", "lultimate", "lenhance", "lsynergy", "alpt", "nbx", "uhc",
    };

    private static readonly HashSet<string> BroadWords = new(StringComparer.Ordinal) {
        "l", "lum", "luminance", "r", "g", "b", "red", "green", "blue", "rgb", "lrgb", "clear", "uvir", "uvircut", "ircut",
        "irct", "l1", "l2", "l3", "none", "nofilter", "empty", "open", "osc", "c", "cls",
    };

    /// <summary>
    /// Broadband or narrowband, from the filter's name as the user typed it in NINA ("Ha 3nm", "[OIII]", "Antlia L",
    /// "L-eXtreme"). No filter at all is broadband (a colour camera without a wheel). Anything else is unknown, and the
    /// check stays quiet about it rather than guess.
    /// </summary>
    public static FilterBand Band(string? filter) {
        if (string.IsNullOrWhiteSpace(filter)) return FilterBand.Broadband;
        var text = filter.Trim().ToLowerInvariant().Replace("α", "a").Replace("β", "b");
        var words = Words(text);
        var joined = string.Concat(words);
        // Narrowband first: "L-eNhance" and "L-eXtreme" start like a luminance filter.
        if (words.Any(NarrowWords.Contains) || NarrowWords.Contains(joined) || joined.Contains("halpha", StringComparison.Ordinal)
            || joined.Contains("oiii", StringComparison.Ordinal) || joined.Contains("dualband", StringComparison.Ordinal)
            || joined.Contains("lextreme", StringComparison.Ordinal) || joined.Contains("lenhance", StringComparison.Ordinal)
            || joined.Contains("lultimate", StringComparison.Ordinal)) {
            return FilterBand.Narrowband;
        }
        if (BroadWords.Contains(joined) || words.Any(BroadWords.Contains)) {
            return FilterBand.Broadband;
        }
        return FilterBand.Unknown;
    }

    /// <summary>Letters and digits in runs: "ha 3nm" → ["ha", "3nm"]; "[oiii]" → ["oiii"].</summary>
    private static List<string> Words(string text) {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var c in text) {
            if (char.IsLetterOrDigit(c) || c == '.') {
                current.Append(c);
            } else if (current.Length > 0) {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }

    public static string BandName(FilterBand band) => band == FilterBand.Narrowband ? "narrowband" : "broadband";
}

/// <summary>
/// The readout mode for one test shot (or loop) from the phone. NINA takes snapshots in its "readout mode for
/// snapshots" setting, so the shot sets that setting and puts the old one back afterwards.
/// </summary>
public sealed record ShotReadout {
    /// <summary>The mode number to set for the shot; null leaves NINA's setting alone.</summary>
    public short? Set { get; init; }
    /// <summary>The mode number to put back once the shot (or the whole loop) is done; null: nothing to put back.</summary>
    public short? Restore { get; init; }
    /// <summary>The mode the shot is taken in, by name (for the job's words), when one was asked for.</summary>
    public string? Name { get; init; }

    public static readonly ShotReadout None = new();

    /// <summary>
    /// The plan for a requested mode name. Throws, with the camera's own list, when it has no such mode: a shot in the
    /// wrong mode would mislead more than no shot.
    /// </summary>
    public static ShotReadout Plan(IReadOnlyList<string>? modes, string? requested, int currentSnapshotMode) {
        if (string.IsNullOrWhiteSpace(requested)) return None;
        if (!ReadoutModes.HasChoice(modes)) {
            // A one-mode camera: whatever was asked for, there's only the one.
            return None;
        }
        var index = ReadoutModes.IndexOf(modes, requested)
            ?? throw new InvalidOperationException($"The camera has no readout mode \"{requested.Trim()}\". It reports: {string.Join(", ", modes!)}.");
        if (index == currentSnapshotMode) return new ShotReadout { Name = modes![index] };
        return new ShotReadout { Set = (short)index, Restore = currentSnapshotMode is >= 0 and <= short.MaxValue ? (short)currentSnapshotMode : null, Name = modes![index] };
    }
}

/// <summary>Gain and offset for a test shot, checked against what the camera itself reports (never a fixed range).</summary>
public static class ShotLimits {
    /// <summary>A whole number in the camera's range; null when none was asked for. Throws when out of range or not settable.</summary>
    public static int? Within(double? requested, bool settable, int min, int max, string what) {
        if (requested is not double value) return null;
        if (!settable) throw new InvalidOperationException($"This camera's {what} can't be set from NINA.");
        var whole = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        if (max > min && (whole < min || whole > max)) {
            throw new InvalidOperationException($"{char.ToUpperInvariant(what[0])}{what[1..]} {whole.ToString(CultureInfo.InvariantCulture)} is outside this camera's range ({min}–{max}).");
        }
        return whole;
    }

    /// <summary>A range worth offering on the phone: settable, and the driver gave a real span.</summary>
    public static (int Min, int Max)? Range(bool settable, int min, int max) => settable && max > min ? (min, max) : null;
}

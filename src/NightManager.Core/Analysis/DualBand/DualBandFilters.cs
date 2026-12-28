using System.Text.RegularExpressions;

namespace NightManager.Core.Analysis.DualBand;

/// <summary>Whether a filter is treated as dual-band (Hα + [O III]): guessed from its name, or set by the user.</summary>
public enum DualBandMode {
    /// <summary>Guessed from the filter's name (<see cref="DualBandFilters.LooksDualBand"/>).</summary>
    Auto,
    DualBand,
    NotDualBand,
}

/// <summary>Which light frames get graded per channel (Hα and [O III]).</summary>
public static partial class DualBandFilters {
    /// <summary>
    /// Whether a colour camera's light frame through <paramref name="filter"/> is graded per channel. A frame with no
    /// filter (no filter wheel in NINA) counts when the user ticked "my colour camera has a dual-band filter in front";
    /// a named filter follows its setting, Auto guessing from the name.
    /// </summary>
    public static bool IsDualBand(string? filter, IReadOnlyDictionary<string, DualBandMode>? modes, bool fixedDualBandFilter) {
        if (string.IsNullOrWhiteSpace(filter)) {
            return fixedDualBandFilter;
        }
        var mode = ModeOf(filter, modes);
        return mode == DualBandMode.DualBand || mode == DualBandMode.Auto && LooksDualBand(filter);
    }

    /// <summary>The user's setting for a filter (names compared ignoring case and surrounding spaces); Auto when unset.</summary>
    public static DualBandMode ModeOf(string filter, IReadOnlyDictionary<string, DualBandMode>? modes) {
        if (modes is null) return DualBandMode.Auto;
        var name = filter.Trim();
        foreach (var (key, value) in modes) {
            if (string.Equals(key?.Trim(), name, StringComparison.OrdinalIgnoreCase)) return value;
        }
        return DualBandMode.Auto;
    }

    /// <summary>
    /// A guess from the name: the dual-band filters people use with colour cameras (IDAS NBZ, Optolong L-eXtreme /
    /// L-eNhance / L-Ultimate, Antlia ALP-T, Askar ColorMagic / D1 / D2, STC Duo, Radian Triad / Quad, ZWO Duo-band),
    /// anything called dual or duo band, and names that say both Hα and [O III] ("Ha-OIII", "HaO3"). Words are matched
    /// whole, ignoring case, so "Duo" matches "STC Duo" but not "Duomo".
    /// </summary>
    public static bool LooksDualBand(string? filter) {
        if (string.IsNullOrWhiteSpace(filter)) return false;
        var name = filter.Trim();
        if (Known().IsMatch(name)) return true;
        if (AskarD().IsMatch(name) && name.Contains("askar", StringComparison.OrdinalIgnoreCase)) return true;
        // Both lines in the name: "Ha-OIII", "Ha+O3", "HaOIII", "OIII/Ha", "H-alpha OIII".
        var compact = new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        var hasOiii = compact.Contains("oiii") || compact.Contains("o3");
        var hasHa = compact.Contains("halpha") || compact.Contains("hα") || HaWord().IsMatch(name)
            || compact.Contains("haoiii") || compact.Contains("hao3") || compact.Contains("oiiiha") || compact.Contains("o3ha");
        return hasOiii && hasHa;
    }

    [GeneratedRegex(@"(?<![a-z0-9])(nbz|l[-_ ]?extreme|l[-_ ]?enhance|l[-_ ]?ultimate|alp[-_ ]?t|colou?r[-_ ]?magic|duo([-_ ]?band)?|dual([-_ ]?(band|narrow[-_ ]?band|nb))?|tri[-_ ]?ad|tri[-_ ]?band|quad([-_ ]?band)?)(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Known();

    [GeneratedRegex(@"(?<![a-z0-9])d[12](?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AskarD();

    [GeneratedRegex(@"(?<![a-z])(ha|h-a|h-alpha|hα)(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HaWord();
}

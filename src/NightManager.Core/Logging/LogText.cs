namespace NightManager.Core.Logging;

/// <summary>
/// Text as it goes into NINA's log: one "[NightManager]" in front, and plain ASCII for the signs the log file does not
/// keep (a degree sign came out as a broken character, arrows were lost). Text shown on screen or sent to the phone is
/// not changed.
/// </summary>
public static class LogText {
    public const string Prefix = "[NightManager] ";

    public static string ForNina(string? message) {
        var text = Ascii(message ?? string.Empty);
        while (text.StartsWith(Prefix, StringComparison.Ordinal)) {
            text = text[Prefix.Length..];
        }
        return Prefix + text;
    }

    public static string Ascii(string text) {
        if (string.IsNullOrEmpty(text) || text.All(c => c < 128)) {
            return text;
        }
        var result = new System.Text.StringBuilder(text.Length + 8);
        foreach (var c in text) {
            result.Append(c switch {
                '\u00B0' => " deg ",
                '\u2192' or '\u203A' or '\u25B8' => ">",
                '\u2190' => "<",
                '\u2026' => "...",
                '\u2013' or '\u2014' or '\u2212' => "-",
                '\u2018' or '\u2019' => "'",
                '\u201C' or '\u201D' => "\"",
                '\u00D7' => "x",
                '\u00B1' => "+/-",
                '\u2265' => ">=",
                '\u2264' => "<=",
                '\u00A0' => " ",
                _ => c.ToString(),
            });
        }
        // "-10 °C" reads "-10 deg C", "5°" reads "5 deg".
        return result.ToString().Replace("  deg ", " deg ").Replace(" deg  ", " deg ").TrimEnd(' ') + (text.EndsWith(' ') ? " " : "");
    }
}

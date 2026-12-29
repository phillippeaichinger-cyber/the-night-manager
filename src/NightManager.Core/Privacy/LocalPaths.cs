namespace NightManager.Core.Privacy;

/// <summary>
/// What may be said about this PC's disks and files in anything that is uploaded: a drive letter ("D:"), the words
/// "Network share" for a network folder, and a file's own name. Never a folder, a volume label, a server or a share
/// name. Works on the text alone (no disk access), the same on every system.
/// </summary>
public static class LocalPaths {
    public const string NetworkShare = "Network share";

    /// <summary>A network path: "\\server\share\…", "//server/share/…" or the long form "\\?\UNC\server\share\…".</summary>
    public static bool IsNetworkPath(string? path) {
        var text = path?.Trim() ?? string.Empty;
        return text.StartsWith(@"\\", StringComparison.Ordinal) && !IsLongDrive(text) || text.StartsWith("//", StringComparison.Ordinal);
    }

    private static bool IsLongDrive(string text) =>
        text.StartsWith(@"\\?\", StringComparison.Ordinal) && text.Length >= 6 && char.IsAsciiLetter(text[4]) && text[5] == ':';

    /// <summary>
    /// Where a folder is, in the only words that leave the PC: "D:" for a folder on a drive, "Network share" for a
    /// network folder, null when it is neither (a relative path, nothing).
    /// </summary>
    public static string? DriveRoot(string? path) {
        var text = path?.Trim().Trim('"') ?? string.Empty;
        if (text.Length == 0) {
            return null;
        }
        if (IsLongDrive(text)) {
            text = text[4..];
        }
        if (IsNetworkPath(text)) {
            return NetworkShare;
        }
        return text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':' ? $"{char.ToUpperInvariant(text[0])}:" : null;
    }

    /// <summary>A drive's name for the drive list: its letter, or "Network share" for anything that is not a letter.</summary>
    public static string DriveName(string? name) => DriveRoot(name) ?? NetworkShare;

    private static readonly string[] ScriptEndings = [".exe", ".bat", ".cmd", ".ps1", ".py", ".vbs", ".js", ".sh"];

    /// <summary>
    /// The script file of a "run this" entry, without its folder and without its arguments (an argument can be a
    /// path too): <c>"C:\Tools\My Scripts\park.bat" --now D:\x</c> gives <c>park.bat</c>.
    /// </summary>
    public static string ScriptFileName(string? entry) {
        var text = entry?.Trim() ?? string.Empty;
        if (text.Length == 0) {
            return string.Empty;
        }
        string path;
        if (text[0] is '"' or '\'') {
            var end = text.IndexOf(text[0], 1);
            path = end > 1 ? text[1..end] : text.Trim(text[0]);
        } else {
            // Unquoted: the script ends at the first known ending that is followed by a space or the end; a folder
            // may hold spaces ("C:\My Tools\run.bat arg").
            var cut = -1;
            foreach (var ending in ScriptEndings) {
                for (var at = text.IndexOf(ending, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(ending, at + 1, StringComparison.OrdinalIgnoreCase)) {
                    var after = at + ending.Length;
                    if ((after == text.Length || char.IsWhiteSpace(text[after])) && (cut < 0 || after < cut)) {
                        cut = after;
                        break;
                    }
                }
            }
            if (cut > 0) {
                path = text[..cut];
            } else {
                // No known ending: up to the first space after the last folder separator.
                var slash = text.LastIndexOfAny(['\\', '/']);
                var space = text.IndexOf(' ', slash + 1);
                path = space > 0 ? text[..space] : text;
            }
        }
        path = path.TrimEnd('\\', '/');
        var name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
        // A drive or share with nothing after it is not a file name.
        return name.Length == 0 || name.EndsWith(':') ? "a script" : name;
    }
}

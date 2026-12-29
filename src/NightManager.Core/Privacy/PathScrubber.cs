using System.Text.RegularExpressions;
using NightManager.Core.Contracts;
using NightManager.Core.Recorder;

namespace NightManager.Core.Privacy;

/// <summary>
/// Takes this PC's folders and names out of text before it is uploaded (NINA log lines in a flight recording, event
/// texts and command results built from an exception or a log line). A path becomes its last part only (the file
/// name): drive paths ("C:\…", "C:/…", quoted ones with spaces), network paths ("\\server\share\…") and file://
/// addresses. The Windows user name and the PC's name become "&lt;user&gt;" and "&lt;pc&gt;" where they are what is left
/// of a path, or stand together as "PC\user" or "user@PC". They are not replaced as loose words: a PC called CAMERA
/// or a user called Light would otherwise turn "Camera disconnected" into nonsense.
/// Applied twice it changes nothing more.
/// </summary>
public static partial class PathScrubber {
    public const string User = "<user>";
    public const string Pc = "<pc>";

    // A path in quotes may have spaces anywhere; it ends at the closing quote.
    [GeneratedRegex("""(?<q>["'])(?<p>(?:\\\\\?\\)?(?:[A-Za-z]:[\\/]|\\\\[^\\/\s"']+[\\/])[^"'\r\n]*)\k<q>""")]
    private static partial Regex Quoted();

    [GeneratedRegex("""file:/{2,3}[^\s"'<>)\]]+""", RegexOptions.IgnoreCase)]
    private static partial Regex FileUri();

    // Unquoted: the last part ends at a space. A folder may have spaces only when the path's own kind of separator
    // follows it, never starting with a space and never across a file name ("x.fits because the RA/Dec…" is where the path ended): so the words
    // after a path, a date (12/01/2026) or "N/A" are not taken for folders.
    [GeneratedRegex("""(?<![A-Za-z0-9])(?:\\\\\?\\)?[A-Za-z]:(?<s>[\\/])[\\/]*(?:[^\\/:*?"<>|\r\n\s]+[\\/]+|(?!\s)(?:(?!\.[A-Za-z][A-Za-z0-9]{1,4}\s)[^\\/:*?"<>|\r\n])+\k<s>+)*[^\\/:*?"<>|\r\n\s]*""")]
    private static partial Regex Drive();

    [GeneratedRegex("""(?<![\\/:\w])\\\\[^\\/\s:*?"<>|]+[\\/]+(?:[^\\/:*?"<>|\r\n\s]+[\\/]+|(?!\s)(?:(?!\.[A-Za-z][A-Za-z0-9]{1,4}\s)[^\\/:*?"<>|\r\n])+\\+)*[^\\/:*?"<>|\r\n\s]*""")]
    private static partial Regex Unc();

    /// <summary>With this PC's own user and machine names.</summary>
    public static string? Scrub(string? text) => Scrub(text, Environment.UserName, Environment.MachineName);

    public static string? Scrub(string? text, string? userName, string? machineName) {
        if (string.IsNullOrEmpty(text)) {
            return text;
        }
        var result = text;
        // Cheap test first: almost every line has no path at all.
        if (result.Contains(":\\", StringComparison.Ordinal) || result.Contains(":/", StringComparison.Ordinal) || result.Contains("\\\\", StringComparison.Ordinal)) {
            result = Quoted().Replace(result, m => m.Groups["q"].Value + LastPart(m.Groups["p"].Value, userName, machineName) + m.Groups["q"].Value);
            result = FileUri().Replace(result, m => LastPart(Uri.UnescapeDataString(m.Value), userName, machineName));
            result = Drive().Replace(result, m => LastPart(m.Value, userName, machineName));
            result = Unc().Replace(result, m => LastPart(m.Value, userName, machineName));
        }
        return Together(result, userName, machineName);
    }

    /// <summary>The last non-empty part of a path: the file name, or the last folder of a path that ends in a separator.</summary>
    private static string LastPart(string path, string? userName, string? machineName) {
        var trimmed = path.TrimEnd('\\', '/', '.', ',', ';', ':');
        var cut = trimmed.LastIndexOfAny(['\\', '/']);
        var last = cut < 0 ? trimmed : trimmed[(cut + 1)..];
        // What followed the name in the sentence (a full stop, a comma) is kept.
        var tail = path.TrimEnd('\\', '/')[trimmed.TrimEnd('\\', '/').Length..];
        if (last.Contains(':')) {
            last = "";
        } else if (Same(last, userName)) {
            // What is left of "C:\Users\name" is the name itself.
            last = User;
        } else if (Same(last, machineName)) {
            last = Pc;
        }
        return last + tail;
    }

    private static bool Same(string text, string? name) => !string.IsNullOrWhiteSpace(name) && text.Equals(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>The two names standing together, as Windows writes an account: "PC\user" and "user@PC".</summary>
    private static string Together(string text, string? userName, string? machineName) {
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(machineName)
            || !text.Contains(userName, StringComparison.OrdinalIgnoreCase) || !text.Contains(machineName, StringComparison.OrdinalIgnoreCase)) {
            return text;
        }
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var user = Regex.Escape(userName);
        var pc = Regex.Escape(machineName);
        var result = Regex.Replace(text, $@"(?<![A-Za-z0-9\\/]){pc}\\{{1,2}}{user}(?![A-Za-z0-9])", Pc + "\\" + User, options);
        return Regex.Replace(result, $@"(?<![A-Za-z0-9]){user}@{pc}(?![A-Za-z0-9])", User + "@" + Pc, options);
    }

    /// <summary>
    /// An item on its way to the server: the texts of an event (title, message, text values of its data) and of a
    /// command result. Other items carry no free text from NINA or from an exception.
    /// </summary>
    public static IngestItem Clean(IngestItem item) => item switch {
        EventItem e => e with {
            Title = Scrub(e.Title) ?? "",
            Message = Scrub(e.Message),
            Data = e.Data is null || !e.Data.Values.Any(v => v is string) ? e.Data
                : e.Data.ToDictionary(p => p.Key, p => p.Value is string s ? Scrub(s) : p.Value),
        },
        CommandResultItem r => r with { Message = Scrub(r.Message) },
        _ => item,
    };

    /// <summary>A flight recording as it is uploaded: its log lines, events, headline and triggers.</summary>
    public static Recording Clean(Recording recording) => recording with {
        Headline = Scrub(recording.Headline) ?? "",
        Trigger = Clean(recording.Trigger),
        Also = recording.Also.Select(Clean).ToList(),
        Causes = recording.Causes.Select(c => c with { Text = Scrub(c.Text) ?? "" }).ToList(),
        Events = recording.Events.Select(e => e with { Title = Scrub(e.Title) ?? "", Msg = Scrub(e.Msg) }).ToList(),
        Log = recording.Log.Select(l => l with { Msg = Scrub(l.Msg) ?? "" }).ToList(),
    };

    private static RecordingTrigger Clean(RecordingTrigger trigger) => trigger with { Title = Scrub(trigger.Title) ?? "", Msg = Scrub(trigger.Msg) };
}

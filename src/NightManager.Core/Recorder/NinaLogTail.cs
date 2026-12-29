using System.Globalization;
using System.Text;

namespace NightManager.Core.Recorder;

/// <summary>
/// Reads the user's own NINA log file the way <c>tail -f</c> does: only the bytes added since the last read, and
/// only WARNING and ERROR lines are kept. A NINA log line is
/// <c>2026-10-03T19:20:26.9055|WARNING|File.cs|Member|20|Message</c> (local time); lines without that prefix
/// continue the line before (stack traces, multi-line messages).
/// </summary>
public sealed class NinaLogParser {
    private RecorderLogLine? pending;
    private int continued;

    /// <summary>Parses one header line, or null when it isn't one.</summary>
    public static (DateTimeOffset At, string Level, string Source, string Message)? ParseHeader(string line, TimeZoneInfo zone) {
        if (line.Length < 20 || line[4] != '-' || line[10] != 'T') {
            return null;
        }
        var parts = line.Split('|', 6);
        if (parts.Length < 6) {
            return null;
        }
        if (!DateTime.TryParseExact(parts[0], ["yyyy-MM-ddTHH:mm:ss.ffff", "yyyy-MM-ddTHH:mm:ss.fff", "yyyy-MM-ddTHH:mm:ss.fffffff", "yyyy-MM-ddTHH:mm:ss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) {
            return null;
        }
        DateTimeOffset at;
        try {
            at = new DateTimeOffset(local, zone.GetUtcOffset(local));
        } catch (ArgumentException) {
            at = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Utc));
        }
        return (at, parts[1].Trim(), parts[2].Trim(), parts[5].Trim());
    }

    /// <summary>Feeds one line; returns a finished WARNING/ERROR line when this line starts the next one.</summary>
    public RecorderLogLine? Feed(string line, TimeZoneInfo zone) {
        var header = ParseHeader(line, zone);
        if (header is null) {
            // A continuation: keep the first couple of lines of a short message ("… due to", "Script: x - "), never stack frames.
            var text = line.Trim();
            if (pending is not null && continued < 2 && text.Length > 0 && !text.StartsWith("at ", StringComparison.Ordinal)
                && !text.StartsWith("---", StringComparison.Ordinal) && pending.Msg.Length < 240) {
                pending = pending with { Msg = (pending.Msg + " " + text).Trim() };
                continued++;
            }
            return null;
        }
        var done = Flush();
        var (at, level, source, message) = header.Value;
        if (level is "ERROR" or "WARNING" or "FATAL") {
            pending = new RecorderLogLine { T = at.ToUnixTimeMilliseconds(), Level = level == "FATAL" ? "ERROR" : level, Src = source, Msg = message };
            continued = 0;
        }
        return done;
    }

    /// <summary>The line being read, finished as it stands.</summary>
    public RecorderLogLine? Flush() {
        // Folders, the Windows user name and the PC's name never leave in a log line (only the file name stays).
        var done = pending is null ? null : pending with { Msg = Privacy.PathScrubber.Scrub(pending.Msg) ?? "" };
        pending = null;
        continued = 0;
        return done;
    }
}

public sealed class NinaLogTail {
    /// <summary>Read at most this much per call: a log flooding with errors is skipped ahead, never read in full.</summary>
    public const int MaxReadBytes = 512 * 1024;
    /// <summary>On first open, start this far from the end (enough for the last ten minutes on a normal night).</summary>
    public const int InitialBytes = 256 * 1024;

    private readonly string directory;
    private readonly int processId;
    private readonly TimeZoneInfo zone;
    private readonly NinaLogParser parser = new();
    private readonly byte[] buffer = new byte[64 * 1024];
    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private readonly char[] chars = new char[Encoding.UTF8.GetMaxCharCount(64 * 1024)];
    private readonly StringBuilder partial = new();
    private string? file;
    private long position;
    private DateTimeOffset nextLook = DateTimeOffset.MinValue;

    public NinaLogTail(string directory, int processId, TimeZoneInfo? zone = null) {
        this.directory = directory;
        this.processId = processId;
        this.zone = zone ?? TimeZoneInfo.Local;
    }

    public string? File => file;

    /// <summary>
    /// The current process's log: NINA names it "date-time-version.pid-month.log", so the file with ".{pid}-" in
    /// its name; failing that, the newest one written in the last day.
    /// </summary>
    public static string? FindLog(string directory, int processId) {
        try {
            if (!Directory.Exists(directory)) {
                return null;
            }
            var logs = new DirectoryInfo(directory).GetFiles("*.log");
            var mine = logs.Where(f => f.Name.Contains($".{processId}-", StringComparison.Ordinal)).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            return (mine ?? logs.Where(f => DateTime.UtcNow - f.LastWriteTimeUtc < TimeSpan.FromDays(1)).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault())?.FullName;
        } catch (IOException) {
            return null;
        } catch (UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>The newest log other than this process's, last written after <paramref name="since"/>: the run that crashed.</summary>
    public static string? FindPrevious(string directory, int processId, DateTime sinceUtc) {
        try {
            return new DirectoryInfo(directory).GetFiles("*.log")
                .Where(f => !f.Name.Contains($".{processId}-", StringComparison.Ordinal) && f.LastWriteTimeUtc >= sinceUtc)
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        } catch (IOException) {
            return null;
        } catch (UnauthorizedAccessException) {
            return null;
        } catch (ArgumentException) {
            return null;
        }
    }

    /// <summary>The WARNING/ERROR lines in the last <paramref name="bytes"/> of a log (for a crashed run's last words).</summary>
    public static IReadOnlyList<RecorderLogLine> ReadEnd(string path, int bytes, TimeZoneInfo? zone = null) {
        var tail = new NinaLogTail(Path.GetDirectoryName(path) ?? ".", -1, zone) { file = path };
        try {
            using var stream = Open(path);
            tail.position = Math.Max(0, stream.Length - bytes);
        } catch (IOException) {
            return [];
        }
        return tail.ReadFrom(path, skipFirstLine: tail.position > 0, flush: true);
    }

    /// <summary>New WARNING/ERROR lines since the last call. Cheap when nothing changed (one file length check).</summary>
    public IReadOnlyList<RecorderLogLine> ReadNew(DateTimeOffset now) {
        if (file is null || now >= nextLook) {
            // NINA starts a new file on each run; look again now and then in case the name changes.
            var found = FindLog(directory, processId);
            nextLook = now + TimeSpan.FromMinutes(5);
            if (found is not null && found != file) {
                file = found;
                partial.Clear();
                parser.Flush();
                decoder.Reset();
                try {
                    using var stream = Open(found);
                    position = Math.Max(0, stream.Length - InitialBytes);
                } catch (IOException) {
                    file = null;
                    return [];
                }
                return ReadFrom(found, skipFirstLine: position > 0, flush: true);
            }
        }
        return file is null ? [] : ReadFrom(file, skipFirstLine: false, flush: true);
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);

    private List<RecorderLogLine> ReadFrom(string path, bool skipFirstLine, bool flush) {
        var lines = new List<RecorderLogLine>();
        try {
            using var stream = Open(path);
            var length = stream.Length;
            if (length < position) {
                // The file was replaced or truncated: start again from its end.
                position = Math.Max(0, length - InitialBytes);
                partial.Clear();
                skipFirstLine = position > 0;
            }
            if (length - position > MaxReadBytes) {
                position = length - MaxReadBytes;
                partial.Clear();
                skipFirstLine = true;
            }
            if (length == position) {
                return lines;
            }
            stream.Position = position;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
                position += read;
                var count = decoder.GetChars(buffer, 0, read, chars, 0);
                for (var i = 0; i < count; i++) {
                    var c = chars[i];
                    if (c == '\n') {
                        var line = partial.ToString().TrimEnd('\r');
                        partial.Clear();
                        if (skipFirstLine) {
                            skipFirstLine = false;
                            continue;
                        }
                        if (parser.Feed(line, zone) is { } done) {
                            lines.Add(done);
                        }
                    } else if (partial.Length < 8192) {
                        partial.Append(c);
                    }
                }
            }
            if (flush && parser.Flush() is { } last) {
                lines.Add(last);
            }
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        }
        return lines;
    }
}

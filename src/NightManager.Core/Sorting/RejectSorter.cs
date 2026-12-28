using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Sessions;

namespace NightManager.Core.Sorting;

/// <summary>A light sub of a finished night, as the PC remembers it for "Move rejected subs".</summary>
public sealed record NightSub {
    public required string FrameId { get; init; }
    public required DateTimeOffset At { get; init; }
    /// <summary>Where NINA saved it.</summary>
    public required string Path { get; init; }
    public required string Verdict { get; init; }
    public string? Target { get; init; }
    public string? Filter { get; init; }
}

/// <summary>One file that was moved, so it can be moved back.</summary>
public sealed record SubMove {
    public required string From { get; init; }
    public required string To { get; init; }
    public required DateTimeOffset At { get; init; }
    public long Bytes { get; init; }
}

/// <summary>A finished night's lights with their verdicts, and what has been moved since. One small file per night.</summary>
public sealed record NightManifest {
    public required string SessionId { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset EndedAt { get; init; }
    public IReadOnlyList<NightSub> Subs { get; init; } = [];
    /// <summary>Files in the rejected folder now (a file put back by Undo leaves this list).</summary>
    public IReadOnlyList<SubMove> Moved { get; init; } = [];

    public static NightManifest From(SessionEnded ended, DateTimeOffset now) => new() {
        SessionId = ended.Item.SessionId,
        StartedAt = ended.Item.StartedAt,
        EndedAt = ended.Item.EndedAt ?? now,
        Subs = ended.Frames
            .Where(f => FrameGrader.IsLight(f.ImageType) && !string.IsNullOrWhiteSpace(f.LocalPath))
            .Select(f => new NightSub { FrameId = f.FrameId, At = f.Timestamp, Path = f.LocalPath!, Verdict = f.Verdict, Target = f.Target, Filter = f.Filter })
            .ToList(),
    };
}

/// <summary>Keeps the last nights' manifests in a folder of the plugin's own data (never beside the images).</summary>
public sealed class NightManifestStore(string folder, int keep = 30) {
    private string PathOf(string sessionId) => Path.Combine(folder, Safe(sessionId) + ".json");

    private static string Safe(string id) => new(id.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(64).ToArray());

    public void Save(NightManifest manifest) {
        Directory.CreateDirectory(folder);
        var path = PathOf(manifest.SessionId);
        var temp = path + ".tmp";
        File.WriteAllText(temp, NmJson.Serialize(manifest));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>A night that just ended. A night with files still in the rejected folder is never forgotten.</summary>
    public void Add(NightManifest manifest) {
        Save(manifest);
        foreach (var old in new DirectoryInfo(folder).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).Skip(keep)) {
            try {
                if (NmJson.Deserialize<NightManifest>(File.ReadAllText(old.FullName)) is { Moved.Count: > 0 }) continue;
                old.Delete();
            } catch (Exception) {
                // A manifest that can't be read is left alone.
            }
        }
    }

    public NightManifest? Load(string sessionId) {
        var path = PathOf(sessionId);
        if (Safe(sessionId).Length == 0 || !File.Exists(path)) return null;
        try {
            return NmJson.Deserialize<NightManifest>(File.ReadAllText(path));
        } catch (Exception) {
            return null;
        }
    }
}

/// <summary>Target Scheduler's own grade of one sub (its database, read only): 0 pending, 1 accepted, 2 rejected.</summary>
public sealed record SchedulerGrade {
    /// <summary>The file as Target Scheduler recorded it (full path or name); null when its record has none.</summary>
    public string? FileName { get; init; }
    public required int GradingStatus { get; init; }
    /// <summary>False when the sub's project has Target Scheduler's grader switched off: it will never grade it.</summary>
    public bool GraderEnabled { get; init; } = true;
}

/// <summary>What Target Scheduler says about a night's subs.</summary>
public sealed record SchedulerGrades {
    /// <summary>Its database was there but could not be read: nobody can say who decides, so nothing is moved.</summary>
    public bool Unreadable { get; init; }
    public IReadOnlyList<SchedulerGrade> Subs { get; init; } = [];

    /// <summary>Target Scheduler is not installed, or took none of this night's subs.</summary>
    public static readonly SchedulerGrades None = new();
}

public enum SubDecision {
    /// <summary>Rejected by whoever grades it: to be moved.</summary>
    Move,
    Keep,
    /// <summary>Target Scheduler grades it and has not yet (delayed grading): left alone until it has.</summary>
    WaitingForScheduler,
}

/// <summary>
/// Who decides whether a sub is rejected. A sub Target Scheduler took and grades follows Target Scheduler's verdict
/// alone (its counts and its plan depend on it); every other sub follows the Night Manager's own grade. Only a
/// "reject" moves a file: accepted, marginal and ungraded subs never do.
/// </summary>
public static class RejectDecider {
    public static string Key(string path) => Path.GetFileName(path.Replace('\\', '/')).ToUpperInvariant();

    public static IReadOnlyDictionary<string, SubDecision> Decide(NightManifest night, SchedulerGrades scheduler) {
        // Matched by file name: Target Scheduler records the name NINA saved, the folder may be written differently.
        var graded = new Dictionary<string, SchedulerGrade>();
        foreach (var sub in scheduler.Subs.Where(s => !string.IsNullOrWhiteSpace(s.FileName))) {
            graded[Key(sub.FileName!)] = sub;
        }

        var decisions = new Dictionary<string, SubDecision>();
        foreach (var sub in night.Subs) {
            var ours = sub.Verdict == Verdicts.Reject ? SubDecision.Move : SubDecision.Keep;
            decisions[sub.FrameId] = graded.TryGetValue(Key(sub.Path), out var theirs) && theirs.GraderEnabled
                ? theirs.GradingStatus switch { 2 => SubDecision.Move, 1 => SubDecision.Keep, _ => SubDecision.WaitingForScheduler }
                : ours;
        }
        return decisions;
    }

    /// <summary>
    /// Why nothing may be decided at all, or null. Target Scheduler's records that can't be matched to files (no file
    /// name in them) mean its verdict is unknown for some subs: better to do nothing than to move a sub it accepted.
    /// </summary>
    public static string? Blocked(NightManifest night, SchedulerGrades scheduler) {
        if (scheduler.Unreadable) {
            return "Target Scheduler's database could not be read, so its grades are not known. Nothing was moved. Try again when NINA is idle.";
        }
        var graded = scheduler.Subs.Where(s => s.GraderEnabled).ToList();
        if (graded.Count > 0 && graded.Any(s => string.IsNullOrWhiteSpace(s.FileName))) {
            return "Target Scheduler graded subs of this night, but its records do not name the files, so its verdict cannot be matched to them. Nothing was moved.";
        }
        return null;
    }
}

/// <summary>One file to move.</summary>
public sealed record PlannedMove(string FrameId, string From, string To, long Bytes);

public sealed record SortPlan {
    public IReadOnlyList<PlannedMove> Moves { get; init; } = [];
    /// <summary>Rejected, but no longer where NINA saved them (moved or deleted by hand, or by Target Scheduler).</summary>
    public int Missing { get; init; }
    /// <summary>Rejected, but a file of that name is already in the rejected folder: never overwritten.</summary>
    public int Clashes { get; init; }
    /// <summary>Rejected, but the rejected folder is on another drive.</summary>
    public int OtherDrive { get; init; }
    public int WaitingForScheduler { get; init; }
    /// <summary>Subs whose verdict was Target Scheduler's.</summary>
    public int BySchedulerVerdict { get; init; }
    public int AlreadyMoved { get; init; }
    public long Bytes => Moves.Sum(m => m.Bytes);
}

public sealed record SortFailure(string Path, string Reason);

public sealed record SortResult {
    public int Done { get; init; }
    public long Bytes { get; init; }
    public IReadOnlyList<SortFailure> Failures { get; init; } = [];
    public int InUse => Failures.Count(f => f.Reason == RejectSorter.InUse);
}

/// <summary>How one file is moved: a rename on the same volume, or it fails. Never a copy, never an overwrite.</summary>
public interface IFileMover {
    void Move(string from, string to);
}

/// <summary>
/// The real mover. On Windows it asks for a plain rename (MoveFileEx without "copy allowed" and without "replace"), so
/// a destination on another volume fails instead of being copied and deleted, and an existing file is never replaced.
/// </summary>
public sealed class RenameOnlyMover : IFileMover {
    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileEx(string existing, string replacement, int flags);

    public void Move(string from, string to) {
        if (OperatingSystem.IsWindows()) {
            if (!MoveFileEx(from, to, 0)) {
                var error = Marshal.GetLastWin32Error();
                throw new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000 | error));
            }
            return;
        }
        File.Move(from, to, overwrite: false);
    }
}

/// <summary>
/// "Move rejected subs": moves a finished night's rejected subs into a folder beside them (or a pattern the user set),
/// and moves them back ("Undo"). Rules it never breaks:
/// <list type="bullet">
/// <item>it never deletes and never overwrites;</item>
/// <item>a file is renamed in place on its own drive. A rejected folder on another drive is refused, because that
/// would be a copy and a delete, which a sync tool (Syncthing) sees as a file lost and a new one found, and which can
/// be interrupted half way;</item>
/// <item>a file that is open in another program is left where it is;</item>
/// <item>every move is written to a log before the next one starts, so a crash never loses track of a file.</item>
/// </list>
/// </summary>
public sealed class RejectSorter(IFileMover? mover = null, TimeProvider? time = null) {
    public const string DefaultPattern = "rejected";
    public const string InUse = "in use by another program";
    public const string Clash = "a file of that name is already there";
    public const string Gone = "the file is no longer there";

    private readonly IFileMover mover = mover ?? new RenameOnlyMover();
    private readonly TimeProvider time = time ?? TimeProvider.System;

    /// <summary>
    /// The rejected folder for a sub. The pattern is a folder name or path, relative to the sub's own folder unless it
    /// is absolute. {night} (2026-11-12), {target} and {filter} are filled in. Empty: "rejected".
    /// </summary>
    public static string FolderFor(NightSub sub, DateTimeOffset nightStartedAt, string? pattern) {
        var text = string.IsNullOrWhiteSpace(pattern) ? DefaultPattern : pattern.Trim();
        text = text.Replace("{night}", nightStartedAt.ToLocalTime().AddHours(-12).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{target}", Clean(sub.Target, "No target"), StringComparison.OrdinalIgnoreCase)
            .Replace("{filter}", Clean(sub.Filter, "No filter"), StringComparison.OrdinalIgnoreCase);
        var own = Path.GetDirectoryName(sub.Path) ?? string.Empty;
        return Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(own, text));
    }

    private static string Clean(string? value, string fallback) {
        var bad = Path.GetInvalidFileNameChars().Concat(['\\', '/', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var clean = new string((value ?? string.Empty).Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        return clean.Length == 0 ? fallback : clean;
    }

    private static bool SameDrive(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>What "Move rejected subs" would do. Reads file sizes; changes nothing.</summary>
    public SortPlan Plan(NightManifest night, SchedulerGrades scheduler, string? pattern) {
        var decisions = RejectDecider.Decide(night, scheduler);
        var schedulerNames = scheduler.Subs.Where(s => s.GraderEnabled && !string.IsNullOrWhiteSpace(s.FileName)).Select(s => RejectDecider.Key(s.FileName!)).ToHashSet();
        var moved = night.Moved.Select(m => m.From).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moves = new List<PlannedMove>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int missing = 0, clashes = 0, otherDrive = 0, waiting = 0, byScheduler = 0, already = 0;

        foreach (var sub in night.Subs.OrderBy(s => s.At)) {
            var decision = decisions[sub.FrameId];
            if (decision == SubDecision.WaitingForScheduler) waiting++;
            if (decision != SubDecision.Move) continue;
            if (schedulerNames.Contains(RejectDecider.Key(sub.Path))) byScheduler++;
            if (moved.Contains(sub.Path)) { already++; continue; }
            var from = new FileInfo(sub.Path);
            if (!from.Exists) { missing++; continue; }
            var folder = FolderFor(sub, night.StartedAt, pattern);
            if (!SameDrive(sub.Path, folder)) { otherDrive++; continue; }
            var to = Path.Combine(folder, from.Name);
            if (string.Equals(to, from.FullName, StringComparison.OrdinalIgnoreCase)) { already++; continue; }
            if (File.Exists(to) || Directory.Exists(to) || !taken.Add(to)) { clashes++; continue; }
            moves.Add(new PlannedMove(sub.FrameId, from.FullName, to, from.Length));
        }

        return new SortPlan { Moves = moves, Missing = missing, Clashes = clashes, OtherDrive = otherDrive, WaitingForScheduler = waiting, BySchedulerVerdict = byScheduler, AlreadyMoved = already };
    }

    /// <summary>True when another program has the file open (it could still be written, read or synced).</summary>
    public static bool IsInUse(string path) {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        } catch (FileNotFoundException) {
            return false;
        } catch (IOException) {
            return true;
        } catch (UnauthorizedAccessException) {
            // Not ours to open: not safe to say it's free.
            return true;
        }
    }

    /// <summary>
    /// Moves the planned files, one at a time. Each success is handed to <paramref name="record"/> (the manifest and
    /// the log are saved there) before the next file is touched; a failure leaves that file where it was and carries
    /// on with the rest. When the record itself fails, the file is put back and the run stops there: a file is never
    /// left in the rejected folder without a record that Undo can follow.
    /// </summary>
    public SortResult Move(IReadOnlyList<PlannedMove> moves, Action<SubMove> record, CancellationToken token = default) {
        var failures = new List<SortFailure>();
        var done = 0;
        long bytes = 0;
        foreach (var move in moves) {
            if (token.IsCancellationRequested) break;
            if (TryMove(move.From, move.To, createFolder: true) is { } why) {
                failures.Add(new SortFailure(move.From, why));
                continue;
            }
            if (RecordOrPutBack(record, new SubMove { From = move.From, To = move.To, At = time.GetUtcNow(), Bytes = move.Bytes }, move.From, move.To) is { } failed) {
                failures.Add(failed);
                break;
            }
            done++;
            bytes += move.Bytes;
        }
        return new SortResult { Done = done, Bytes = bytes, Failures = failures };
    }

    /// <summary>Undo: every file still in the rejected folder goes back to where NINA saved it. Same rules.</summary>
    public SortResult Undo(IReadOnlyList<SubMove> moved, Action<SubMove> record, CancellationToken token = default) {
        var failures = new List<SortFailure>();
        var done = 0;
        long bytes = 0;
        foreach (var move in moved.Reverse()) {
            if (token.IsCancellationRequested) break;
            if (TryMove(move.To, move.From, createFolder: true) is { } why) {
                failures.Add(new SortFailure(move.To, why));
                continue;
            }
            if (RecordOrPutBack(record, move, move.To, move.From) is { } failed) {
                failures.Add(failed);
                break;
            }
            done++;
            bytes += move.Bytes;
        }
        return new SortResult { Done = done, Bytes = bytes, Failures = failures };
    }

    /// <summary>Null when recorded. Otherwise the file just renamed (<paramref name="from"/> → <paramref name="to"/>) is renamed back.</summary>
    private SortFailure? RecordOrPutBack(Action<SubMove> record, SubMove move, string from, string to) {
        try {
            record(move);
            return null;
        } catch (Exception ex) {
            try {
                mover.Move(to, from);
                return new SortFailure(from, $"the move couldn't be recorded ({ex.Message}), so the file was put back and nothing more was moved");
            } catch (Exception back) {
                return new SortFailure(to, $"the move couldn't be recorded ({ex.Message}) and the file couldn't be put back ({back.Message}): it is at {to}");
            }
        }
    }

    /// <summary>Null when moved; otherwise why not (and nothing changed).</summary>
    private string? TryMove(string from, string to, bool createFolder) {
        try {
            if (!File.Exists(from)) return Gone;
            if (File.Exists(to) || Directory.Exists(to)) return Clash;
            if (IsInUse(from)) return InUse;
            var folder = Path.GetDirectoryName(to);
            if (!SameDrive(from, to)) return "the folder is on another drive";
            if (createFolder && !string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            mover.Move(from, to);
            return null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) {
            return ex.Message;
        }
    }
}

/// <summary>The plugin's own record of every move and undo: one line of JSON each, appended, never rewritten.</summary>
public sealed class MoveLog(string path) {
    private sealed record Line(DateTimeOffset At, string Action, string SessionId, string From, string To, long Bytes, string? By);

    public void Write(string action, string sessionId, string from, string to, long bytes, string? by, DateTimeOffset at) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, NmJson.Serialize(new Line(at, action, sessionId, from, to, bytes, by)) + Environment.NewLine);
    }
}

/// <summary>
/// The whole feature as the phone's command sees it: check, move, undo, each answered in plain words. The host
/// supplies what only NINA knows (is a sequence running, what Target Scheduler graded).
/// </summary>
public sealed class RejectSortService(NightManifestStore store, MoveLog log, RejectSorter sorter, TimeProvider? time = null) {
    public const string ActionPreview = "preview";
    public const string ActionMove = "move";
    public const string ActionUndo = "undo";

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly object gate = new();

    public sealed record Host {
        /// <summary>A sequence is running in this NINA right now.</summary>
        public required bool SequenceRunning { get; init; }
        /// <summary>The session that is still open (tonight's), if any.</summary>
        public string? OpenSessionId { get; init; }
        public required Func<NightManifest, SchedulerGrades> SchedulerGrades { get; init; }
        public string? Pattern { get; init; }
        public string? By { get; init; }
    }

    /// <summary>Runs one action. Throws <see cref="InvalidOperationException"/> with the reason when nothing can or need be done.</summary>
    public string Run(string action, string? sessionId, Host host, CancellationToken token = default) {
        if (string.IsNullOrWhiteSpace(sessionId)) throw new InvalidOperationException("Which night? The app did not say.");
        if (string.Equals(sessionId, host.OpenSessionId, StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidOperationException("That night is still running. Its rejected subs can be moved once it has finished.");
        }
        lock (gate) {
            var night = store.Load(sessionId) ?? throw new InvalidOperationException(
                "This PC has no file list for that night. It keeps one for each night that finished after this version of the plugin was installed (the last 30 nights).");
            return action switch {
                ActionPreview => Preview(night, host),
                ActionMove => Move(night, host, token),
                ActionUndo => Undo(night, host, token),
                _ => throw new InvalidOperationException($"Unknown action \"{action}\". Update the Night Manager plugin."),
            };
        }
    }

    private SortPlan PlanFor(NightManifest night, Host host) {
        var grades = host.SchedulerGrades(night);
        if (RejectDecider.Blocked(night, grades) is { } blocked) throw new InvalidOperationException(blocked);
        return sorter.Plan(night, grades, host.Pattern);
    }

    private string Preview(NightManifest night, Host host) {
        var plan = PlanFor(night, host);
        var inFolder = night.Moved.Count;
        if (plan.Moves.Count == 0) {
            var none = inFolder > 0
                ? $"Nothing more to move: {Subs(inFolder)} of this night {(inFolder == 1 ? "is" : "are")} already in the rejected folder. Undo puts {(inFolder == 1 ? "it" : "them")} back."
                : "Nothing to move.";
            throw new InvalidOperationException(Join(none, Notes(plan)));
        }
        var folders = plan.Moves.Select(m => Path.GetDirectoryName(m.To)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var where = folders.Count == 1 ? folders[0] : $"{folders.Count} folders";
        return Join($"{Subs(plan.Moves.Count)} to move, {Size(plan.Bytes)}, into {where}.", Decider(plan), Notes(plan),
            host.SequenceRunning ? "A sequence is running now: wait until it has finished." : null);
    }

    private string Move(NightManifest night, Host host, CancellationToken token) {
        if (host.SequenceRunning) throw new InvalidOperationException("A sequence is running in NINA. Nothing was moved. Try again once it has finished.");
        var plan = PlanFor(night, host);
        if (plan.Moves.Count == 0) throw new InvalidOperationException(Join("Nothing to move.", Notes(plan)));
        var current = night;
        var result = sorter.Move(plan.Moves, done => {
            // The log first, then the night's own list: a file is never in the rejected folder without a record.
            log.Write("move", night.SessionId, done.From, done.To, done.Bytes, host.By, done.At);
            var next = current with { Moved = [.. current.Moved, done] };
            store.Save(next);
            current = next;
        }, token);
        if (result.Done == 0) throw new InvalidOperationException(Join("Nothing was moved.", Failures(result)));
        return Join($"Moved {Subs(result.Done)}, {Size(result.Bytes)}, into the rejected folder. Undo puts them back.", Decider(plan), Failures(result), Notes(plan));
    }

    private string Undo(NightManifest night, Host host, CancellationToken token) {
        if (host.SequenceRunning) throw new InvalidOperationException("A sequence is running in NINA. Nothing was moved back. Try again once it has finished.");
        if (night.Moved.Count == 0) throw new InvalidOperationException("Nothing to put back: no subs of this night are in the rejected folder.");
        var current = night;
        var result = sorter.Undo(night.Moved, back => {
            log.Write("undo", night.SessionId, back.To, back.From, back.Bytes, host.By, time.GetUtcNow());
            var next = current with { Moved = current.Moved.Where(m => m != back).ToList() };
            store.Save(next);
            current = next;
        }, token);
        if (result.Done == 0) throw new InvalidOperationException(Join("Nothing was moved back.", Failures(result)));
        return Join($"Put {Subs(result.Done)} back where NINA saved {(result.Done == 1 ? "it" : "them")}.", Failures(result));
    }

    private static string? Decider(SortPlan plan) =>
        plan.BySchedulerVerdict > 0 ? $"Target Scheduler's verdict was used for {Subs(plan.BySchedulerVerdict)}." : null;

    private static string? Notes(SortPlan plan) => Join(
        plan.WaitingForScheduler > 0 ? $"{Subs(plan.WaitingForScheduler)} left alone: Target Scheduler has not graded {(plan.WaitingForScheduler == 1 ? "it" : "them")} yet." : null,
        plan.Missing > 0 ? $"{Subs(plan.Missing)} no longer where NINA saved {(plan.Missing == 1 ? "it" : "them")}." : null,
        plan.Clashes > 0 ? $"{Subs(plan.Clashes)} left alone: a file of that name is already in the rejected folder." : null,
        plan.OtherDrive > 0 ? $"{Subs(plan.OtherDrive)} left alone: the rejected folder is on another drive. Files are only renamed on their own drive, never copied and deleted. Choose a folder on the same drive in NINA's options." : null);

    private static string? Failures(SortResult result) {
        if (result.Failures.Count == 0) return null;
        var other = result.Failures.Where(f => f.Reason != RejectSorter.InUse).ToList();
        return Join(
            result.InUse > 0 ? $"{Subs(result.InUse)} left where {(result.InUse == 1 ? "it is" : "they are")}: in use by another program." : null,
            other.Count > 0 ? $"{Subs(other.Count)} could not be moved ({other[0].Reason})." : null);
    }

    private static string Subs(int count) => count == 1 ? "1 sub" : $"{count} subs";

    public static string Size(long bytes) => bytes >= 1_000_000_000
        ? (bytes / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
        : Math.Max(bytes > 0 ? 1 : 0, (int)Math.Round(bytes / 1e6)).ToString(CultureInfo.InvariantCulture) + " MB";

    private static string Join(params string?[] parts) => string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
}

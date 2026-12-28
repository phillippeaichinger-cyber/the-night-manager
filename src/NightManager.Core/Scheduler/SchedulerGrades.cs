namespace NightManager.Core.Scheduler;

/// <summary>
/// Target Scheduler's own accept / reject for the night's subs, as sent with the ended session: for each sub the
/// seconds after the session's start at which Target Scheduler recorded it, and one letter in <see cref="V"/> at the
/// same index: "a" accepted, "r" rejected, "p" still pending (its delayed grading). The server pairs them with our
/// own grades by time. Nothing else of Target Scheduler's record is sent.
/// </summary>
public sealed record SchedulerGrades {
    public const int Max = 3000;

    public required IReadOnlyList<int> T { get; init; }
    public required string V { get; init; }

    /// <summary>
    /// From Target Scheduler's rows (when it acquired the sub, unix seconds; its grading status: 0 pending, 1 accepted,
    /// 2 rejected) since the session started. Null when there is nothing graded to send.
    /// </summary>
    public static SchedulerGrades? Build(IEnumerable<(long AcquiredUnix, int GradingStatus)> rows, DateTimeOffset sessionStart, DateTimeOffset sessionEnd) {
        var start = sessionStart.ToUnixTimeSeconds();
        var end = sessionEnd.ToUnixTimeSeconds() + 600;
        var kept = rows
            .Where(r => r.AcquiredUnix >= start - 60 && r.AcquiredUnix <= end && r.GradingStatus is 0 or 1 or 2)
            .OrderBy(r => r.AcquiredUnix)
            .Take(Max)
            .ToList();
        // Only pending ones (or none): nothing to compare yet.
        if (!kept.Any(r => r.GradingStatus is 1 or 2)) return null;
        return new SchedulerGrades {
            T = kept.Select(r => (int)(r.AcquiredUnix - start)).ToList(),
            V = new string(kept.Select(r => r.GradingStatus switch { 1 => 'a', 2 => 'r', _ => 'p' }).ToArray()),
        };
    }
}

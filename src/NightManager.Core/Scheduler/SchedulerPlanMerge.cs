using NightManager.Core.Contracts;

namespace NightManager.Core.Scheduler;

/// <summary>
/// Tonight's plan as the user should see it: what Target Scheduler is actually doing now (from its live
/// announcements), then its own planner's preview for the rest of the night.
/// </summary>
/// <remarks>
/// TS's preview plans from scratch at its start time and doesn't know TS is part-way through a target (a mosaic
/// panel, say), so on its own it can name a different target for "now" than the one being imaged (tester report,
/// 20 Nov 2026: imaging Sh2 240 Panel 2 while the plan said M42 then NGC 2237). The live block wins until it ends;
/// the preview is asked from that end (<see cref="PreviewStart"/>), and anything of it before then is dropped.
/// TS's last announcement outlives a stopped sequence, so there is a live block only while NINA's sequence runs.
/// </remarks>
public static class SchedulerPlanMerge {
    /// <summary>A live block whose planned end is further off than this is not trusted to start the preview from.</summary>
    private static readonly TimeSpan LongestBlock = TimeSpan.FromHours(14);

    /// <summary>When the live block (imaging or waiting) ends; null when there isn't one, or it's over.</summary>
    public static DateTimeOffset? LiveEnd(SchedulerState? live, DateTimeOffset now) {
        var end = live?.Status switch {
            SchedulerStatus.Imaging when live.TargetName is not null => live.PlannedEnd,
            SchedulerStatus.Waiting => live.WaitUntil,
            _ => null,
        };
        return end is DateTimeOffset e && e > now && e - now < LongestBlock ? e : null;
    }

    /// <summary>
    /// Where to ask TS's preview from: the end of the current block, else now. With NINA's sequence stopped there is no
    /// current block (<paramref name="sequenceRunning"/>).
    /// </summary>
    public static DateTimeOffset PreviewStart(SchedulerState? live, DateTimeOffset now, bool sequenceRunning = true) =>
        (sequenceRunning ? LiveEnd(live, now) : null) ?? now;

    /// <summary>
    /// The live block as the plan's first entry (marked <see cref="PlanEntry.Live"/>), then the preview after it.
    /// Without a live block (none announced, or NINA's sequence not running: <paramref name="sequenceRunning"/>) the
    /// preview is returned unchanged. <paramref name="projects"/>: TS's projects from its database, which give the live
    /// target's id and exposure time when the preview has no stretch for it (it is asked from the block's end).
    /// </summary>
    public static IReadOnlyList<PlanEntry> Merge(SchedulerState? live, IReadOnlyList<PlanEntry> preview, DateTimeOffset now,
        bool sequenceRunning = true, IReadOnlyList<SchedulerProject>? projects = null) {
        if (!sequenceRunning || live is null || (live.Status != SchedulerStatus.Imaging && live.Status != SchedulerStatus.Waiting)
            || (live.Status == SchedulerStatus.Imaging && live.TargetName is null)) {
            return preview;
        }

        var ordered = preview.OrderBy(p => p.Start).ToList();
        // Without a planned end, the live block lasts as long as whatever the preview has for now (or one sub).
        var end = LiveEnd(live, now)
            ?? ordered.Where(p => p.Start <= now && p.End > now).Select(p => (DateTimeOffset?)p.End).FirstOrDefault()
            ?? (live.Status == SchedulerStatus.Waiting ? null : now + TimeSpan.FromSeconds(Math.Max(live.ExposureSeconds ?? 0, 60)));
        if (end is not DateTimeOffset liveEnd) {
            return preview;
        }

        var start = live.UpdatedAt == default || live.UpdatedAt > now ? now : live.UpdatedAt;
        PlanEntry current;
        if (live.Status == SchedulerStatus.Imaging) {
            // The preview's own stretch for this target (if it agrees) carries the exposure counts and the target id.
            var same = ordered.FirstOrDefault(p => !p.Wait && p.Start < liveEnd && p.End > start
                && string.Equals(p.TargetName, live.TargetName, StringComparison.OrdinalIgnoreCase));
            // Otherwise TS's database knows the target (by project and name).
            var (target, project) = FindTarget(projects, live.ProjectName, live.TargetName!);
            var blockStart = same is not null && same.Start < start ? same.Start : start;
            current = new PlanEntry {
                Live = true,
                TargetId = same?.TargetId ?? target?.Id,
                TargetName = live.TargetName,
                ProjectName = live.ProjectName ?? same?.ProjectName ?? project?.Name,
                Start = blockStart,
                End = liveEnd,
                Exposures = same?.Exposures is { Count: > 0 } exposures ? exposures : LiveExposures(live, target, blockStart, liveEnd),
            };
        } else {
            current = new PlanEntry { Live = true, Wait = true, Start = start, End = liveEnd };
        }

        var merged = new List<PlanEntry> { current };
        foreach (var entry in ordered) {
            if (entry.End <= liveEnd) {
                continue; // TS's guess for the time the live block already covers
            }
            merged.Add(entry.Start < liveEnd ? entry with { Start = liveEnd } : entry);
        }
        return merged;
    }

    /// <summary>
    /// The live block's subs when the preview doesn't say: the filter being imaged, its exposure (TS's announcement,
    /// else the target's exposure plan for that filter), and as many subs as fit in the block. Left out rather than
    /// sent with a count of 0 when that can't be worked out.
    /// </summary>
    private static IReadOnlyList<PlanExposure> LiveExposures(SchedulerState live, SchedulerTarget? target, DateTimeOffset start, DateTimeOffset end) {
        if (live.Filter is not string filter) {
            return [];
        }
        var seconds = live.ExposureSeconds is > 0 ? live.ExposureSeconds.Value
            : target?.Exposures.FirstOrDefault(e => e.Enabled && e.ExposureSeconds > 0 && string.Equals(e.Filter, filter, StringComparison.OrdinalIgnoreCase))?.ExposureSeconds ?? 0;
        if (seconds <= 0) {
            return [];
        }
        var count = (int)Math.Floor((end - start).TotalSeconds / seconds);
        return count > 0 ? [new PlanExposure { Filter = filter, ExposureSeconds = seconds, Count = count }] : [];
    }

    /// <summary>The live target in TS's projects: in the named project, else the only target of that name.</summary>
    private static (SchedulerTarget? Target, SchedulerProject? Project) FindTarget(IReadOnlyList<SchedulerProject>? projects, string? projectName, string targetName) {
        if (projects is null) {
            return (null, null);
        }
        var named = projects.SelectMany(p => p.Targets.Where(t => string.Equals(t.Name, targetName, StringComparison.OrdinalIgnoreCase)).Select(t => (Target: t, Project: p))).ToList();
        if (projectName is not null) {
            var inProject = named.Where(n => string.Equals(n.Project.Name, projectName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (inProject.Count == 1) {
                return inProject[0];
            }
            if (inProject.Count > 1) {
                return (null, null);
            }
        }
        return named.Count == 1 ? named[0] : (null, null);
    }
}

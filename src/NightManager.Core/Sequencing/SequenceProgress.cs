namespace NightManager.Core.Sequencing;

// Loop progress that outlives NINA (docs/CONTROL.md, "Sequence progress"). NINA's Advanced Sequencer keeps which
// blocks are done and how many times each loop has gone round only in memory: a crash or a power cut loses it, and
// the restarted sequence begins again from the top. The plugin saves it as the sequence runs and puts it back before
// the sequence starts again. Everything here is plain data: the NINA side reads the tree into ProgressNodes and
// applies the RestorePlan; what to restore, and what never to, is decided here.

public static class ProgressStatus {
    public const string Created = "created";
    public const string Running = "running";
    public const string Finished = "finished";
    public const string Skipped = "skipped";
    public const string Disabled = "disabled";
    public const string Failed = "failed";

    public static bool IsDone(string? status) => status is Finished or Skipped;
}

/// <summary>One entity of the loaded sequence (a block or an instruction), as the NINA side reads it.</summary>
public sealed record ProgressNode {
    /// <summary>The .NET type's full name.</summary>
    public required string Type { get; init; }
    public string? Name { get; init; }
    public bool IsContainer { get; init; }
    public string Status { get; init; } = ProgressStatus.Created;
    /// <summary>NINA's own type (from NINA's sequencer), whose progress is known to restore cleanly; plugins' types are not.</summary>
    public bool Builtin { get; init; }
    /// <summary>The NINA side can set its status.</summary>
    public bool CanSetStatus { get; init; }
    /// <summary>A target block's target name.</summary>
    public string? Target { get; init; }
    /// <summary>Exposures taken by this instruction so far (Take Exposure's count), when it has one.</summary>
    public int? Count { get; init; }
    public bool CanSetCount { get; init; }
    public IReadOnlyList<ProgressNode> Children { get; init; } = [];
    /// <summary>The block's loop conditions that count iterations.</summary>
    public IReadOnlyList<ProgressLoop> Loops { get; init; } = [];
}

/// <summary>A condition that counts the iterations of its block ("Loop for N iterations").</summary>
public sealed record ProgressLoop {
    /// <summary>Its position among the block's conditions.</summary>
    public int Index { get; init; }
    public required string Type { get; init; }
    public int Completed { get; init; }
    public int? Iterations { get; init; }
    public bool Builtin { get; init; }
    public bool CanSet { get; init; } = true;
}

/// <summary>What's saved next to the plugin's other state (one file per rig), rewritten after every change.</summary>
public sealed record SavedSequenceProgress {
    public int SchemaVersion { get; init; } = 1;
    /// <summary>The sequence file NINA loaded (full path).</summary>
    public required string SequencePath { get; init; }
    /// <summary>SHA-256 of the file as NINA loaded it: a changed file never gets old progress.</summary>
    public required string FileHash { get; init; }
    public DateTimeOffset? FileModifiedAt { get; init; }
    public DateTimeOffset SavedAt { get; init; }
    /// <summary>Dawn of the night it was saved in: until then a restart continues the same night.</summary>
    public DateTimeOffset? NightEndsAt { get; init; }
    /// <summary>"Carry loop progress over to the next night" was on when it was saved (the Launcher reads it).</summary>
    public bool CarryOver { get; init; }
    /// <summary>The whole sequence had run to its end.</summary>
    public bool Finished { get; init; }
    public IReadOnlyList<SavedStep> Done { get; init; } = [];
    public IReadOnlyList<SavedLoop> Loops { get; init; } = [];
    public IReadOnlyList<SavedCount> Counts { get; init; } = [];
}

/// <summary>A block or instruction that had finished (or was skipped).</summary>
public sealed record SavedStep {
    public required string Key { get; init; }
    public required string Type { get; init; }
    public string? Name { get; init; }
    public string Status { get; init; } = ProgressStatus.Finished;
}

/// <summary>A loop's completed iterations. <see cref="Key"/> is the block's.</summary>
public sealed record SavedLoop {
    public required string Key { get; init; }
    public int Index { get; init; }
    public required string Type { get; init; }
    public string? Name { get; init; }
    /// <summary>The target block it's in, for "Resumed from loop 3 of 10 on M 31".</summary>
    public string? Target { get; init; }
    public int Completed { get; init; }
    public int? Iterations { get; init; }
}

/// <summary>An instruction's exposure count (what the app shows as subs done, and NINA's frame number).</summary>
public sealed record SavedCount {
    public required string Key { get; init; }
    public required string Type { get; init; }
    public string? Name { get; init; }
    public int Count { get; init; }
}

public sealed record RestoreStep(string Key, string Status);

public sealed record RestoreLoop(string Key, int Index, int Completed);

public sealed record RestoreCount(string Key, int Count);

/// <summary>What to put back into the loaded sequence, and what can't be (left alone, never guessed).</summary>
public sealed record RestorePlan {
    /// <summary>Nothing is restored, and why in plain words (the file changed, another sequence…).</summary>
    public string? Refusal { get; init; }
    public IReadOnlyList<RestoreStep> Finish { get; init; } = [];
    public IReadOnlyList<RestoreLoop> Loops { get; init; } = [];
    public IReadOnlyList<RestoreCount> Counts { get; init; } = [];
    /// <summary>"Target Scheduler Container (from a plugin)": saved progress that was left alone.</summary>
    public IReadOnlyList<string> NotRestored { get; init; } = [];
    /// <summary>"Resumed from loop 3 of 10 on M 31".</summary>
    public string? Summary { get; init; }

    public bool HasWork => Finish.Count + Loops.Count + Counts.Count > 0;

    public static RestorePlan Refused(string why) => new() { Refusal = why };
}

public static class SequenceProgressPlanner {
    public const string TargetAreaType = "NINA.Sequencer.Container.TargetAreaContainer";
    private const int MaxDepth = 32;

    /// <summary>
    /// A child's key under its parent's: its position and name, so a reordered or renamed block never matches (the
    /// file's hash already guards that; this is belt and braces).
    /// </summary>
    public static string ChildKey(string parentKey, int index, string? name) {
        var clean = (name ?? string.Empty).Replace('/', '_').Trim();
        var segment = $"{index}:{clean}";
        return parentKey.Length == 0 ? segment : parentKey + "/" + segment;
    }

    /// <summary>The loaded sequence's progress now, for saving. Null when there's nothing to key it by.</summary>
    public static SavedSequenceProgress? Capture(ProgressNode root, string? sequencePath, string? fileHash, DateTimeOffset now,
        DateTimeOffset? fileModifiedAt = null, DateTimeOffset? nightEndsAt = null, bool carryOver = false) {
        if (string.IsNullOrWhiteSpace(sequencePath) || string.IsNullOrWhiteSpace(fileHash)) return null;
        var done = new List<SavedStep>();
        var loops = new List<SavedLoop>();
        var counts = new List<SavedCount>();

        void Walk(ProgressNode node, string key, string? target, int depth) {
            if (depth > MaxDepth) return;
            target = node.Target ?? target;
            foreach (var loop in node.Loops) {
                if (loop.Completed > 0) {
                    loops.Add(new SavedLoop { Key = key, Index = loop.Index, Type = loop.Type, Name = node.Name, Target = target, Completed = loop.Completed, Iterations = loop.Iterations });
                }
            }
            for (var i = 0; i < node.Children.Count; i++) {
                var child = node.Children[i];
                var childKey = ChildKey(key, i, child.Name);
                if (ProgressStatus.IsDone(child.Status)) {
                    done.Add(new SavedStep { Key = childKey, Type = child.Type, Name = child.Name, Status = child.Status });
                }
                if (child.Count is > 0 and var count) {
                    counts.Add(new SavedCount { Key = childKey, Type = child.Type, Name = child.Name, Count = count });
                }
                Walk(child, childKey, target, depth + 1);
            }
        }

        Walk(root, string.Empty, null, 0);
        return new SavedSequenceProgress {
            SequencePath = sequencePath!, FileHash = fileHash!, FileModifiedAt = fileModifiedAt, SavedAt = now, NightEndsAt = nightEndsAt,
            CarryOver = carryOver, Finished = HasFinished(root), Done = done, Loops = loops, Counts = counts,
        };
    }

    /// <summary>Every step in every area is done (or switched off): started again, NINA would find nothing to do.</summary>
    public static bool HasFinished(ProgressNode root) {
        var steps = root.Children.Where(a => a.IsContainer).SelectMany(a => a.Children).ToList();
        return steps.Count > 0 && steps.All(s => ProgressStatus.IsDone(s.Status) || s.Status == ProgressStatus.Disabled);
    }

    /// <summary>Two saves hold the same progress (only the time differs): no need to write again.</summary>
    public static bool SameProgress(SavedSequenceProgress? a, SavedSequenceProgress? b) =>
        a is not null && b is not null && a.SequencePath == b.SequencePath && a.FileHash == b.FileHash && a.Finished == b.Finished
        && a.CarryOver == b.CarryOver && a.NightEndsAt == b.NightEndsAt
        && a.Done.SequenceEqual(b.Done) && a.Loops.SequenceEqual(b.Loops) && a.Counts.SequenceEqual(b.Counts);

    /// <summary>
    /// Same night (before the saved night's dawn) it always continues. Later only with "Carry loop progress over to the
    /// next night", and never for a sequence that had run to its end. Null: usable; otherwise why not, in words.
    /// </summary>
    public static string? Unusable(SavedSequenceProgress saved, DateTimeOffset now, bool carryOver) {
        if (SameNight(saved, now)) return null;
        if (!carryOver) return "Last night's progress isn't carried over (off in NINA → Options → Plugins → The Night Manager).";
        if (saved.Finished) return "It ran to its end last night, so it starts from the beginning.";
        return null;
    }

    /// <summary>Saved tonight: before that night's dawn (without a dawn, within 12 hours).</summary>
    public static bool SameNight(SavedSequenceProgress saved, DateTimeOffset now) =>
        saved.NightEndsAt is { } dawn ? now < dawn && now - saved.SavedAt < TimeSpan.FromHours(20) : now - saved.SavedAt < TimeSpan.FromHours(12);

    /// <summary>
    /// What to put back into the loaded sequence. Only the target area: the start area (cooling, unparking,
    /// connecting) always runs again, and so does every plain instruction that isn't inside a finished block (slew and
    /// centre, start guiding, autofocus, switch filter), so the rig is set up again before the next sub. Finished
    /// blocks stay finished, loops keep their completed iterations, exposures keep their count. Blocks, loops and
    /// instructions from plugins, and anything inside a plugin's block, are left alone and reported.
    /// </summary>
    public static RestorePlan Restore(SavedSequenceProgress saved, ProgressNode root, string? sequencePath, string? fileHash) {
        if (sequencePath is null || !SamePath(saved.SequencePath, sequencePath)) {
            return RestorePlan.Refused("The saved progress is for another sequence.");
        }
        if (fileHash is null || !string.Equals(saved.FileHash, fileHash, StringComparison.OrdinalIgnoreCase)) {
            return RestorePlan.Refused("The sequence file changed since its progress was saved, so it starts from the beginning.");
        }

        var index = Index(root);
        var notRestored = new List<string>();
        void Report(string text) {
            if (!notRestored.Contains(text)) notRestored.Add(text);
        }
        bool Usable(string key, string type, string? name, out Located found) {
            found = default;
            if (!index.TryGetValue(key, out var at) || at.Node.Type != type) {
                Report($"{Label(name, type)} (not found in the sequence)");
                return false;
            }
            if (!at.InTargetArea) return false;
            if (at.PluginBlock is { } block) {
                Report($"{Label(block.Name, block.Type)} (a plugin's block)");
                return false;
            }
            found = at;
            return true;
        }

        var finish = new List<RestoreStep>();
        foreach (var step in saved.Done.Where(s => ProgressStatus.IsDone(s.Status)).OrderBy(s => s.Key.Length)) {
            if (!Usable(step.Key, step.Type, step.Name, out var at)) continue;
            if (!at.Node.IsContainer) continue;  // runs again, on purpose (see above)
            if (finish.Any(f => IsInside(step.Key, f.Key))) continue;
            if (!at.Node.Builtin) {
                Report($"{Label(step.Name, step.Type)} (from a plugin)");
                continue;
            }
            if (!at.Node.CanSetStatus) {
                Report($"{Label(step.Name, step.Type)} (NINA doesn't allow it)");
                continue;
            }
            finish.Add(new RestoreStep(step.Key, step.Status));
        }
        bool InFinished(string key) => finish.Any(f => key == f.Key || IsInside(key, f.Key));

        var loops = new List<RestoreLoop>();
        var restoredLoops = new List<SavedLoop>();
        foreach (var loop in saved.Loops.Where(l => l.Completed > 0)) {
            if (!index.TryGetValue(loop.Key, out var at)) {
                Report($"{Label(loop.Name, loop.Type)} (not found in the sequence)");
                continue;
            }
            if (!at.InTargetArea) continue;
            if (InFinished(loop.Key)) continue;
            if (at.PluginBlock is { } block) {
                Report($"{Label(block.Name, block.Type)} (a plugin's block)");
                continue;
            }
            var condition = at.Node.Loops.FirstOrDefault(c => c.Index == loop.Index && c.Type == loop.Type);
            if (condition is null) {
                Report($"{Label(loop.Name, loop.Type)} loop (not found in the sequence)");
                continue;
            }
            if (!condition.Builtin || !at.Node.Builtin || !condition.CanSet) {
                Report($"{Label(loop.Name, at.Node.Type)}: {ShortType(loop.Type)} (from a plugin)");
                continue;
            }
            var completed = condition.Iterations is { } most ? Math.Min(loop.Completed, most) : loop.Completed;
            loops.Add(new RestoreLoop(loop.Key, loop.Index, completed));
            restoredLoops.Add(loop with { Completed = completed, Iterations = condition.Iterations ?? loop.Iterations });
        }

        var counts = new List<RestoreCount>();
        foreach (var count in saved.Counts.Where(c => c.Count > 0)) {
            if (!Usable(count.Key, count.Type, count.Name, out var at)) continue;
            if (!at.Node.Builtin || !at.Node.CanSetCount) {
                Report($"{Label(count.Name, count.Type)} (from a plugin)");
                continue;
            }
            counts.Add(new RestoreCount(count.Key, count.Count));
        }

        var plan = new RestorePlan { Finish = finish, Loops = loops, Counts = counts, NotRestored = notRestored };
        return plan with { Summary = plan.HasWork ? Summary(finish, restoredLoops, index) : null };
    }

    /// <summary>"Resumed from loop 3 of 10 on M 31": the innermost loop still going; or the finished targets.</summary>
    private static string Summary(IReadOnlyList<RestoreStep> finish, IReadOnlyList<SavedLoop> loops, IReadOnlyDictionary<string, Located> index) {
        var current = loops.OrderByDescending(l => l.Key.Count(c => c == '/')).ThenByDescending(l => l.Key).FirstOrDefault();
        if (current is not null) {
            var on = current.Target ?? current.Name;
            var where = string.IsNullOrWhiteSpace(on) ? "" : $" on {on}";
            return current.Iterations is { } total
                ? $"Resumed from loop {Math.Min(current.Completed + 1, total)} of {total}{where}"
                : $"Resumed after {current.Completed} loop{(current.Completed == 1 ? "" : "s")}{where}";
        }
        var targets = finish.Count(f => index.TryGetValue(f.Key, out var at) && at.Node.Target is not null);
        return targets > 0
            ? $"Resumed: {targets} finished target{(targets == 1 ? "" : "s")} skipped"
            : $"Resumed: {finish.Count} finished block{(finish.Count == 1 ? "" : "s")} skipped";
    }

    /// <summary>"Couldn't restore 2 items: A (from a plugin), B (a plugin's block)".</summary>
    public static string? NotRestoredText(IReadOnlyList<string> notRestored) => notRestored.Count switch {
        0 => null,
        1 => $"Couldn't restore 1 item: {notRestored[0]}. It was left as NINA loaded it.",
        var n => $"Couldn't restore {n} items: {string.Join(", ", notRestored.Take(5))}{(n > 5 ? ", …" : "")}. They were left as NINA loaded them.",
    };

    public static bool SamePath(string? a, string? b) {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        static string Clean(string p) => p.Trim().Replace('/', '\\').TrimEnd('\\');
        return string.Equals(Clean(a), Clean(b), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInside(string key, string ancestor) => key.Length > ancestor.Length && key.StartsWith(ancestor + "/", StringComparison.Ordinal);

    private static string Label(string? name, string type) => string.IsNullOrWhiteSpace(name) ? ShortType(type) : name!;

    private static string ShortType(string type) => type.Contains('.') ? type[(type.LastIndexOf('.') + 1)..] : type;

    private readonly record struct Located(ProgressNode Node, bool InTargetArea, ProgressNode? PluginBlock);

    /// <summary>Every entity by key, whether it's in the target area, and the first plugin block around it.</summary>
    private static Dictionary<string, Located> Index(ProgressNode root) {
        var found = new Dictionary<string, Located>(StringComparer.Ordinal) { [string.Empty] = new(root, false, null) };
        void Walk(ProgressNode node, string key, bool inTargets, ProgressNode? pluginBlock, int depth) {
            if (depth > MaxDepth) return;
            for (var i = 0; i < node.Children.Count; i++) {
                var child = node.Children[i];
                var childKey = ChildKey(key, i, child.Name);
                var childInTargets = inTargets || (depth == 0 && child.Type == TargetAreaType);
                found[childKey] = new Located(child, childInTargets, pluginBlock);
                var innerBlock = pluginBlock ?? (child.IsContainer && !child.Builtin ? child : null);
                Walk(child, childKey, childInTargets, innerBlock, depth + 1);
            }
        }
        Walk(root, string.Empty, false, null, 0);
        return found;
    }
}

/// <summary>
/// "Reset the sequence at dusk when it finished last night": at sunset, a loaded sequence that ran to its end before
/// tonight's sunset is put back to the top, once, and never while a sequence runs.
/// </summary>
public static class DuskReset {
    public sealed record Inputs {
        public bool Enabled { get; init; }
        public bool Running { get; init; }
        /// <summary>The loaded sequence has run to its end.</summary>
        public bool LoadedFinished { get; init; }
        /// <summary>When the plugin saw it finish (null: before NINA was started, or not seen).</summary>
        public DateTimeOffset? FinishedAt { get; init; }
        public DateTimeOffset? LastResetAt { get; init; }
        public DateTimeOffset Now { get; init; }
        /// <summary>This evening's sunset (dusk starts).</summary>
        public DateTimeOffset? Dusk { get; init; }
    }

    public static bool Due(Inputs i) =>
        i.Enabled && !i.Running && i.LoadedFinished && i.Dusk is { } dusk
        && i.Now >= dusk && i.Now - dusk < TimeSpan.FromHours(16)
        && (i.FinishedAt is null || i.FinishedAt < dusk)
        && (i.LastResetAt is null || i.LastResetAt < dusk);

    /// <summary>Dusk for the rule: sunset, else the first twilight NINA knows.</summary>
    public static DateTimeOffset? DuskOf(Contracts.NightState? night) => night?.Sunset ?? night?.NauticalDusk ?? night?.AstronomicalDusk;
}

/// <summary>
/// Notices when the sequence file NINA loaded changes on disk afterwards (edited from the phone or another PC):
/// the write time is cheap to check; the content's hash says whether it really changed.
/// </summary>
public sealed class SequenceFileWatch {
    private DateTimeOffset? seenWrite;
    private string? baselineHash;

    public string? Path { get; private set; }

    /// <summary>When the file last changed after NINA loaded it; null while it's as loaded.</summary>
    public DateTimeOffset? ChangedAt { get; private set; }

    /// <summary>A sequence was loaded (or saved somewhere else): this is what it's compared against from now on.</summary>
    public void Begin(string? path, DateTimeOffset? writtenAt, string? hash) {
        Path = string.IsNullOrWhiteSpace(path) ? null : path;
        seenWrite = writtenAt;
        baselineHash = hash;
        ChangedAt = null;
    }

    /// <summary>Looks again; true when <see cref="ChangedAt"/> changed.</summary>
    public bool Check(DateTimeOffset? writtenAt, Func<string?> hash) {
        if (Path is null || writtenAt is null || writtenAt == seenWrite) return false;
        seenWrite = writtenAt;
        var now = hash();
        if (now is null) return false;
        var before = ChangedAt;
        if (baselineHash is null) {
            baselineHash = now;
            return false;
        }
        ChangedAt = string.Equals(now, baselineHash, StringComparison.OrdinalIgnoreCase) ? null : writtenAt;
        return before != ChangedAt;
    }
}

namespace NightManager.Core.Analysis;

/// <summary>
/// One run of a polar alignment routine (NINA's Three Point Polar Alignment), as its own messages reported it: the
/// error it measured first (before anything was adjusted) and the one it measured last (where the user left it), in
/// arcminutes. An independent measurement of what the night analysis estimates from guiding drift, so the two can be
/// set side by side (docs/SCIENCE-RECORDS.md). The signs are the routine's own.
/// </summary>
public sealed record PolarAlignmentRun {
    public required DateTimeOffset At { get; init; }
    public required DateTimeOffset LastAt { get; init; }
    /// <summary>Error messages heard in the run.</summary>
    public required int Readings { get; init; }
    public double? FirstAlt { get; init; }
    public double? FirstAz { get; init; }
    public required double FirstTotal { get; init; }
    public double? LastAlt { get; init; }
    public double? LastAz { get; init; }
    public required double LastTotal { get; init; }
    /// <summary>Where the result came from: "tppa".</summary>
    public string By { get; init; } = "tppa";
}

/// <summary>
/// Collects a polar alignment routine's error messages into runs: messages less than <see cref="Gap"/> apart are one
/// run. Only listens; nothing here starts, stops or changes an alignment. Not thread-safe (lock around it).
/// </summary>
public sealed class PolarAlignmentLog {
    public static readonly TimeSpan Gap = TimeSpan.FromMinutes(5);
    public const int Kept = 4;

    private readonly List<PolarAlignmentRun> runs = [];

    /// <summary>The newest runs, oldest first (at most <see cref="Kept"/>).</summary>
    public IReadOnlyList<PolarAlignmentRun> Runs => runs;

    /// <summary>True when the last message noted began a new run (its first reading: nothing adjusted yet).</summary>
    public bool StartedRun { get; private set; }

    /// <summary>One error message (arcminutes). Returns false when it holds no usable total.</summary>
    public bool Note(DateTimeOffset at, double? altArcmin, double? azArcmin, double? totalArcmin) {
        var total = totalArcmin ?? (altArcmin is double a && azArcmin is double z ? Math.Sqrt(a * a + z * z) : (double?)null);
        StartedRun = false;
        if (total is not double t || !double.IsFinite(t) || t < 0 || t >= 3600) return false;
        static double? Tidy(double? v) => v is double d && double.IsFinite(d) ? Math.Round(d, 2) : null;
        if (runs.Count > 0 && at - runs[^1].LastAt < Gap && at >= runs[^1].At) {
            runs[^1] = runs[^1] with { LastAt = at, Readings = runs[^1].Readings + 1, LastAlt = Tidy(altArcmin), LastAz = Tidy(azArcmin), LastTotal = Math.Round(t, 2) };
            return true;
        }
        StartedRun = true;
        runs.Add(new PolarAlignmentRun {
            At = at, LastAt = at, Readings = 1, FirstAlt = Tidy(altArcmin), FirstAz = Tidy(azArcmin), FirstTotal = Math.Round(t, 2),
            LastAlt = Tidy(altArcmin), LastAz = Tidy(azArcmin), LastTotal = Math.Round(t, 2),
        });
        if (runs.Count > Kept) runs.RemoveAt(0);
        return true;
    }

    /// <summary>The runs a night that began at <paramref name="start"/> should carry: those of the 18 hours before it, and any since.</summary>
    public IReadOnlyList<PolarAlignmentRun> For(DateTimeOffset start) => runs.Where(r => r.LastAt >= start.AddHours(-18)).ToList();
}

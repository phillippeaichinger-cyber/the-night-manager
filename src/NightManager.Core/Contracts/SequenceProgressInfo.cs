namespace NightManager.Core.Contracts;

/// <summary>
/// The loaded sequence's file and saved progress, for the app (snapshot <c>sequence.progress</c>). Present whenever
/// the plugin can reset and restore sequences, so the app knows it may offer Reset sequence.
/// </summary>
public sealed record SequenceProgressInfo {
    /// <summary>"Reset the sequence at dusk when it finished last night" is ticked in NINA.</summary>
    public bool ResetAtDusk { get; init; }
    /// <summary>"Carry loop progress over to the next night" is ticked in NINA.</summary>
    public bool CarryOver { get; init; }
    /// <summary>The sequence file changed on disk (at this time) after NINA loaded it: NINA still has the old one.</summary>
    public DateTimeOffset? FileChangedAt { get; init; }
    /// <summary>"Resumed from loop 3 of 10 on M 31": saved progress was put back.</summary>
    public string? Resumed { get; init; }
    public DateTimeOffset? ResumedAt { get; init; }
    /// <summary>Saved progress that was left alone (plugins' blocks and loops), by name.</summary>
    public IReadOnlyList<string>? NotRestored { get; init; }
    /// <summary>Why saved progress wasn't used, in words ("The sequence file changed since…").</summary>
    public string? Note { get; init; }
    /// <summary>When the sequence was last reset by the plugin, and by what: "app" or "dusk".</summary>
    public DateTimeOffset? ResetAt { get; init; }
    public string? ResetBy { get; init; }
}

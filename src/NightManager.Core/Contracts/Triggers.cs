namespace NightManager.Core.Contracts;

/// <summary>
/// The running sequence's triggers for the app's "Triggers" section: which are armed, how close each one is to
/// firing, and how the recent fires went. Countdowns are sent as times (<see cref="TriggerStatus.FireAt"/>), never
/// as ticking text, so the snapshot only changes when something a person would notice changes.
/// </summary>
public sealed record TriggersState {
    /// <summary>Triggers on the running containers (and the ones they inherit), in sequence order. Empty when idle.</summary>
    public IReadOnlyList<TriggerStatus> Armed { get; init; } = [];
    /// <summary>What happened after recent fires tonight, newest first (at most <see cref="TriggerOutcome.Keep"/>).</summary>
    public IReadOnlyList<TriggerOutcome> Recent { get; init; } = [];
}

public static class TriggerKinds {
    public const string MeridianFlip = "flip";
    public const string AfterHfr = "afHfr";
    public const string AfterTime = "afTime";
    public const string AfterTemperature = "afTemp";
    public const string AfterFilter = "afFilter";
    public const string AfterExposures = "afExposures";
    public const string Dither = "dither";
    public const string CenterDrift = "centerDrift";
    public const string RestoreGuiding = "restoreGuiding";
    public const string DomeSync = "domeSync";
    public const string Reconnect = "reconnect";
    /// <summary>A trigger we don't know (another plugin's): listed by name, "armed" only.</summary>
    public const string Other = "other";
}

public sealed record TriggerStatus {
    /// <summary>One of <see cref="TriggerKinds"/>.</summary>
    public required string Kind { get; init; }
    /// <summary>The trigger's name as NINA shows it.</summary>
    public required string Name { get; init; }
    /// <summary>Its settings in words: "When HFR rises 10% (trend of 5 subs)".</summary>
    public string? Rule { get; init; }
    /// <summary>How it stands, in words, when that isn't a countdown: "HFR +7% of 10%", "3 of 5 subs".</summary>
    public string? Text { get; init; }
    /// <summary>The measured value and the value it fires at (same unit), for the progress meter.</summary>
    public double? Value { get; init; }
    public double? Threshold { get; init; }
    /// <summary>"%", "°C", "subs", "′".</summary>
    public string? Unit { get; init; }
    /// <summary>0–1 toward firing, in 5% steps (time-based triggers: the app works it out from Since and FireAt).</summary>
    public double? Progress { get; init; }
    /// <summary>Time-based triggers: when it is expected to fire (the app counts down to it).</summary>
    public DateTimeOffset? FireAt { get; init; }
    /// <summary>Meridian flip: the latest it may flip (NINA's "max minutes after meridian").</summary>
    public DateTimeOffset? FireBy { get; init; }
    /// <summary>What the countdown runs from (the last autofocus; the flip itself once it has flipped).</summary>
    public DateTimeOffset? Since { get; init; }
    /// <summary>Worked out from our own readings rather than read from NINA: the app says "about".</summary>
    public bool Estimate { get; init; }
    /// <summary>It is due (or past due): fires at the next chance NINA gets.</summary>
    public bool Due { get; init; }
    /// <summary>The flip has happened for this target already.</summary>
    public bool Done { get; init; }
}

public static class TriggerCurve {
    public const string Good = "good";
    /// <summary>The best point is at the first or last step: the true focus may lie beyond the curve.</summary>
    public const string RanOffEnd = "ranOffEnd";
    public const string FewPoints = "fewPoints";
    /// <summary>The points scatter too much around the fitted curve (R² below 0.8).</summary>
    public const string PoorFit = "poorFit";
    public const string Failed = "failed";
}

/// <summary>How one fire went.</summary>
public sealed record TriggerOutcome {
    public const int Keep = 20;

    /// <summary>flip | autofocus | centerDrift | dither</summary>
    public required string Kind { get; init; }
    public DateTimeOffset At { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    /// <summary>True: it worked; false: it failed; null: we can't tell.</summary>
    public bool? Ok { get; init; }
    /// <summary>In words, without the time (the app puts it in front): "Flip completed, guiding settled in 38 s".</summary>
    public required string Text { get; init; }
    /// <summary>PHD2's settle after the dither or flip, when PHD2 reported it.</summary>
    public double? SettleSeconds { get; init; }
    public bool? SettleOk { get; init; }
    /// <summary>Centre after drift: the drift that fired it; flip: the first solve after the flip (arcminutes).</summary>
    public double? OffsetArcmin { get; init; }
    /// <summary>Centre after drift: how far off the solve after re-centring was.</summary>
    public double? AfterArcmin { get; init; }
    /// <summary>Autofocus: the focuser position it chose, HFR of the subs before and after, curve quality.</summary>
    public int? Position { get; init; }
    public double? HfrBefore { get; init; }
    public double? HfrAfter { get; init; }
    /// <summary>"sub": HfrAfter is the first light sub after the run; "curve": the run's own best HFR.</summary>
    public string? HfrAfterFrom { get; init; }
    /// <summary>One of <see cref="TriggerCurve"/>.</summary>
    public string? Curve { get; init; }
    public string? Filter { get; init; }
    public double? DurationSeconds { get; init; }
}

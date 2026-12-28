namespace NightManager.Core.Contracts;

public static class FocusAdviceStatus {
    /// <summary>Still building the baseline: not enough nights, runs or temperature range to say anything yet.</summary>
    public const string Learning = "learning";
    public const string Ready = "ready";
}

/// <summary>
/// The focus coach's view of this rig, from every autofocus run it has seen (a baseline, not one night). Sent once a
/// night (or on request): `rigs/{rig}/advice/focus`.
/// </summary>
public sealed record FocusAdviceItem : IngestItem {
    public required string Status { get; init; }
    public int Nights { get; init; }
    public int NightsNeeded { get; init; }
    public int Runs { get; init; }
    public string? MainFilter { get; init; }
    public int MainFilterRuns { get; init; }
    public int RunsNeeded { get; init; }
    /// <summary>Temperature range covered by the main filter's runs, °C.</summary>
    public double TemperatureSpan { get; init; }
    public double SpanNeeded { get; init; }
    /// <summary>How far through learning (0–1).</summary>
    public double Progress { get; init; }
    /// <summary>Focuser steps per °C (sign: the direction focus moves as it cools is the negative of this).</summary>
    public double? Coefficient { get; init; }
    /// <summary>Steps of defocus before stars grow 5%.</summary>
    public double? ToleranceSteps { get; init; }
    /// <summary>Degrees of cooling between refocuses.</summary>
    public double? RefocusDegrees { get; init; }
    public double? TypicalNightDrop { get; init; }
    public double? RunsPerNight { get; init; }
    public double? SuggestedRunsPerNight { get; init; }
    public IReadOnlyList<FocusOffset> Offsets { get; init; } = [];
    public IReadOnlyList<FocusNight> Nightly { get; init; } = [];
    public IReadOnlyList<string> Messages { get; init; } = [];
    /// <summary>The critical focus zone from the optics, microns, full width (4.88·λ·N² at 550 nm); known from the first night.</summary>
    public double? CriticalFocusMicrons { get; init; }
    /// <summary>Half of it in focuser steps (how far focus may be off either way), when the focuser's step in microns is known.</summary>
    public double? OpticsToleranceSteps { get; init; }
    /// <summary>
    /// The main filter's focus model (<see cref="NightManager.Core.Focus.FocusModel"/>): the one fit of focus against
    /// temperature. The server stores it as the rig's focus model instead of fitting its own. While learning it
    /// carries the progress only (no slope), unless a starting value stands in.
    /// </summary>
    public FocusModelSummary? Model { get; init; }
}

public sealed record FocusModelSummary {
    public required string Filter { get; init; }
    /// <summary>Steps per °C; null while there is no line yet (the summary then only carries the progress).</summary>
    public double? Slope { get; init; }
    /// <summary>The line's level at 0 °C; with an altitude term, at the runs' usual altitude.</summary>
    public double? Intercept { get; init; }
    /// <summary>RMS of the runs about the model, steps.</summary>
    public double? ErrorSteps { get; init; }
    public double? R2 { get; init; }
    public int Runs { get; init; }
    public int Outliers { get; init; }
    public double TempMin { get; init; }
    public double TempMax { get; init; }
    /// <summary>Steps per unit of sin(altitude), when the altitude term earned its place; else null.</summary>
    public double? Altitude { get; init; }
    /// <summary>How far off the model is on nights it was not fitted to (each night left out in turn), steps.</summary>
    public double? HeldOutSteps { get; init; }
    /// <summary>The starting value's name when one pulled the slope.</summary>
    public string? Prior { get; init; }
    public FocusModelLast? Last { get; init; }
}

/// <summary>The newest run on the model's filter: the apps predict drift from it.</summary>
public sealed record FocusModelLast {
    public DateTimeOffset At { get; init; }
    public double Temperature { get; init; }
    public double Position { get; init; }
    public double? SinAltitude { get; init; }
}

public sealed record FocusOffset {
    public required string Filter { get; init; }
    /// <summary>Steps from the main filter at the same temperature.</summary>
    public double Steps { get; init; }
    public int Runs { get; init; }
}

public sealed record FocusNight {
    /// <summary>The evening's date (yyyy-MM-dd).</summary>
    public required string Date { get; init; }
    public int Runs { get; init; }
    public double TemperatureDrop { get; init; }
    public double? Hfr { get; init; }
    /// <summary>How far focus sat from the baseline line that night (steps): a jump means something moved.</summary>
    public double? Residual { get; init; }
}

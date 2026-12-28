namespace NightManager.Core.Contracts;

public static class SubLengthStatus {
    /// <summary>Read noise still adds noticeably: longer subs (or a higher gain) would give a cleaner stack.</summary>
    public const string TooShort = "tooShort";
    /// <summary>Within the target: the sky's own noise already drowns the read noise.</summary>
    public const string Good = "good";
    /// <summary>Well past what's needed: shorter subs lose almost nothing and risk less per sub.</summary>
    public const string LongerThanNeeded = "longerThanNeeded";
    /// <summary>Longer would help with read noise, but guiding or rejected subs say it's not worth the risk.</summary>
    public const string LimitedByGuiding = "limitedByGuiding";
    /// <summary>Longer would help with read noise, but too many of the brightest stars would clip. Apps from before it show the summary.</summary>
    public const string LimitedBySaturation = "limitedBySaturation";
    /// <summary>No read noise measured yet at this gain (needs a bias, dark flat or short dark from NINA).</summary>
    public const string NeedsCalibration = "needsCalibration";
}

/// <summary>Where a setting's read noise figure comes from.</summary>
public static class ReadNoiseSources {
    /// <summary>The difference of two frames at the same setting: the sensor's fixed pattern cancels.</summary>
    public const string Pair = "pair";
    /// <summary>Single frames (one bias only, or measured before pairs existed): the fixed pattern counts as noise, so less exact.</summary>
    public const string Single = "single";
    /// <summary>
    /// Not this rig's at all: the median of other rigs with the same camera model at this gain (the server's fleet
    /// tables). The lowest confidence; used only until the rig has one frame of its own at the setting.
    /// </summary>
    public const string Typical = "typical";
}

/// <summary>
/// How long each filter's subs should be on this rig, by Dr Robin Glover's method: expose until the sky's own noise
/// drowns the camera's read noise (here: read noise adds no more than the allowed share), and no longer than guiding
/// and the rejected-sub rate make sensible. Measured from the rig's own subs, sent once a night (or on request).
/// </summary>
public sealed record ExposureAdviceItem : IngestItem {
    /// <summary>The allowed extra noise from read noise, in percent (5 by default).</summary>
    public double AllowedNoisePercent { get; init; } = 5;
    /// <summary>Arcseconds per pixel, when the focal length and pixel size are known.</summary>
    public double? ImageScale { get; init; }
    public IReadOnlyList<FilterAdvice> Filters { get; init; } = [];
    /// <summary>What the mount's guiding has sustained this year (or the last 12 months), when there's enough record.</summary>
    public GuidingRecordSummary? Guiding { get; init; }
}

public sealed record GuidingRecordSummary {
    public double MedianRms { get; init; }
    public int Subs { get; init; }
    public int Nights { get; init; }
    /// <summary>"year" or "12 months".</summary>
    public required string Period { get; init; }
    public double SpikesPerHour { get; init; }
    /// <summary>For apps from before <see cref="Joined"/>: the longest length at which no more than 1 sub in 10 is spoiled, as far as
    /// the record can say (poor nights left out); null when that is never reached. The advice itself no longer uses it.</summary>
    public double? MaxSeconds { get; init; }
    /// <summary>The guiding RMS (arcsec) above which a sub counts as spoiled (see <see cref="ThresholdFrom"/>).</summary>
    public double? Threshold { get; init; }
    /// <summary>"stars": the RMS at which this rig's stars are 15 % bigger than perfect guiding would give, from its own fit of
    /// star size against guiding. "rule": 1.5 × the median, or the image scale when larger (no star sizes to fit).</summary>
    public string? ThresholdFrom { get; init; }
    /// <summary>How much bigger the usual guiding makes the stars than perfect guiding would (0.04 = 4 %).</summary>
    public double? StarGrowth { get; init; }
    /// <summary>The rig's star size with guiding taken out (HFR, arcseconds).</summary>
    public double? Seeing { get; init; }
    /// <summary>The k in star size² = seeing² + k·RMS², and whether it is this rig's own fit (else the theory's 0.69).</summary>
    public double? SwellK { get; init; }
    public bool? SwellFitted { get; init; }
    /// <summary>The sub length the record mostly holds, seconds.</summary>
    public double? TypicalSeconds { get; init; }
    /// <summary>How the loss grows with length between one and two usual sub lengths: 0 not at all, 1 in proportion.</summary>
    public double? Persistence { get; init; }
    /// <summary>What longer subs would have lost, from joining consecutive subs of the usual length: the usual length first.</summary>
    public IReadOnlyList<GuidingJoinedRecord>? Joined { get; init; }
    /// <summary>Subs over the threshold, all nights counted.</summary>
    public int? Spoiled { get; init; }
    /// <summary>Nights poor from start to finish, left out of the estimate.</summary>
    public int? BadNights { get; init; }
    /// <summary>What actually happened at each sub length used often enough (20+ subs), shortest first.</summary>
    public IReadOnlyList<GuidingLengthRecord>? ByLength { get; init; }
}

/// <summary>Subs of the usual length joined into blocks this long: the share whose joint RMS is over the threshold.</summary>
public sealed record GuidingJoinedRecord {
    public double Seconds { get; init; }
    public double Loss { get; init; }
    public int Blocks { get; init; }
}

public sealed record GuidingLengthRecord {
    public double Seconds { get; init; }
    public int Subs { get; init; }
    public int Spoiled { get; init; }
    public int Nights { get; init; }
}

public sealed record FilterAdvice {
    public required string Filter { get; init; }
    /// <summary>Bandwidth in nm (from the filter chosen in the app), when known.</summary>
    public double? BandwidthNm { get; init; }
    public required string Status { get; init; }
    /// <summary>The sub length used most recently, seconds.</summary>
    public double CurrentSeconds { get; init; }
    public int? Gain { get; init; }
    public int Subs { get; init; }
    /// <summary>How much read noise adds to each sub's noise at the current length, percent. Null without calibration.</summary>
    public double? ReadNoisePercent { get; init; }
    /// <summary>The shortest sub that keeps read noise within the allowed share, seconds.</summary>
    public double? MinimumSeconds { get; init; }
    /// <summary>The suggestion, rounded to a sensible length.</summary>
    public double? SuggestedSeconds { get; init; }
    /// <summary>Median guiding RMS (arcsec) over the image scale: above 0.5–1 longer subs get riskier.</summary>
    public double? GuidingRatio { get; init; }
    /// <summary>The share of subs of the suggested length that guiding would spoil, from the mount's record (0–1).</summary>
    public double? GuidingLoss { get; init; }
    /// <summary>Share of rejected subs at the current length (0–1).</summary>
    public double? RejectRate { get; init; }
    /// <summary>Predicted from another filter's sky and the bandwidths, not measured with this one.</summary>
    public bool Predicted { get; init; }
    /// <summary>A predicted filter's <see cref="MinimumSeconds"/> as a range: bandwidth alone leaves this much open.</summary>
    public double? MinimumLowSeconds { get; init; }
    public double? MinimumHighSeconds { get; init; }
    /// <summary>The share (0–1) of the brightest stars (the brightest tenth) whose cores clip at the current length; null: not counted.</summary>
    public double? SaturatedShare { get; init; }
    /// <summary>The same at the suggested length (null when that is shorter: a clipped core doesn't say by how much).</summary>
    public double? SaturatedShareSuggested { get; init; }
    /// <summary>The suggestion was held back because of clipped stars.</summary>
    public bool? SaturationLimited { get; init; }
    /// <summary>One or two sentences in plain words.</summary>
    public required string Summary { get; init; }
    /// <summary>No read noise measured yet at this camera setting: single bias frames (or dark flats, or short darks) are needed.</summary>
    public bool ReadNoiseNeeded { get; init; }
    /// <summary>Subs still to take with this filter at this length before the advice is ready, when that's what it waits for.</summary>
    public int? SubsNeeded { get; init; }
    /// <summary>The camera setting the advice is for, in words ("gain 135, offset 56, bin 1"): calibration frames must match it.</summary>
    public string? Setting { get; init; }
    /// <summary>
    /// Where the read noise behind this advice comes from (<see cref="ReadNoiseSources"/>): "pair", or "single" when
    /// only single frames have been measured (less exact; the summary says so), or "typical" when it is other rigs'
    /// median for this camera because this rig has measured none (the summary says so). Absent without read noise.
    /// </summary>
    public string? ReadNoiseSource { get; init; }
}

using System.Text.Json.Serialization;

namespace NightManager.Core.Contracts;

/// <summary>
/// One unit of data sent to the backend. Every item has a globally unique id so the
/// backend can de-duplicate retries (ingest is idempotent per item id).
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SnapshotItem), "snapshot")]
[JsonDerivedType(typeof(EventItem), "event")]
[JsonDerivedType(typeof(FrameItem), "frame")]
[JsonDerivedType(typeof(SessionItem), "session")]
[JsonDerivedType(typeof(CommandResultItem), "commandResult")]
[JsonDerivedType(typeof(SchedulerPlanItem), "schedulerPlan")]
[JsonDerivedType(typeof(SequenceExportItem), "sequenceExport")]
[JsonDerivedType(typeof(SequencerCatalogItem), "sequencerCatalog")]
[JsonDerivedType(typeof(SequenceTreeItem), "sequenceTree")]
[JsonDerivedType(typeof(SchedulerForecastItem), "schedulerForecast")]
[JsonDerivedType(typeof(CameraFrameItem), "cameraFrame")]
[JsonDerivedType(typeof(HistoryImportItem), "historyImport")]
[JsonDerivedType(typeof(ExposureAdviceItem), "exposureAdvice")]
[JsonDerivedType(typeof(FocusAdviceItem), "focusAdvice")]
[JsonDerivedType(typeof(RecordingItem), "recording")]
[JsonDerivedType(typeof(BestSubFullItem), "bestSubFull")]
[JsonDerivedType(typeof(NightLogItem), "nightLog")]
[JsonDerivedType(typeof(ZoomTilesItem), "zoomTiles")]
public abstract record IngestItem {
    public required string Id { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
}

public sealed record SnapshotItem : IngestItem {
    public required ObservatorySnapshot Snapshot { get; init; }
    /// <summary>Hash of what matters (no ticking values): the backend rewrites the rig's state only when it changes.</summary>
    public string? Signature { get; init; }
}

public static class Severity {
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Critical = "critical";
}

/// <summary>A discrete thing that happened. Drives the night timeline, alerts and the AI report.</summary>
public sealed record EventItem : IngestItem {
    /// <summary>One of <see cref="EventKinds"/>.</summary>
    public required string Kind { get; init; }
    public string Severity { get; init; } = Contracts.Severity.Info;
    public required string Title { get; init; }
    public string? Message { get; init; }
    public string? SessionId { get; init; }
    /// <summary>
    /// Groups the open/resolve pair of an incident (e.g. "clouds", "guiding-lost").
    /// The backend raises one alert per open incident and closes it on resolve.
    /// </summary>
    public string? IncidentKey { get; init; }
    /// <summary>open | resolve | null for one-off events.</summary>
    public string? IncidentPhase { get; init; }
    public IReadOnlyDictionary<string, object?>? Data { get; init; }
}

public static class EventKinds {
    public const string PluginStarted = "plugin.started";
    public const string PluginStopping = "plugin.stopping";
    public const string DeviceConnected = "device.connected";
    public const string DeviceDisconnected = "device.disconnected";
    public const string SequenceStarted = "sequence.started";
    public const string SequenceFinished = "sequence.finished";
    /// <summary>The sequence's dusk/dawn don't fit the active profile (an incident: open while they don't).</summary>
    public const string SequenceNightTimes = "sequence.nightTimes";
    public const string SequenceItemFailed = "sequence.itemFailed";
    public const string TargetChanged = "sequence.targetChanged";
    public const string FilterChanged = "filter.changed";
    public const string MeridianFlipStarted = "mount.flipStarted";
    public const string MeridianFlipFinished = "mount.flipFinished";
    public const string MountSlewed = "mount.slewed";
    public const string MountParked = "mount.parked";
    public const string MountUnparked = "mount.unparked";
    public const string GuidingStarted = "guider.started";
    public const string GuidingStopped = "guider.stopped";
    public const string Dithered = "guider.dithered";
    public const string AutofocusStarted = "focus.autofocusStarted";
    public const string AutofocusFinished = "focus.autofocusFinished";
    /// <summary>Is the rig ready for tonight (data: the <see cref="ReadinessReport"/> and whether to notify).</summary>
    public const string ReadinessReport = "readiness.report";
    public const string SafetyChanged = "safety.changed";
    public const string DomeOpened = "dome.opened";
    public const string DomeClosed = "dome.closed";
    public const string ImageSaveFailed = "image.saveFailed";
    public const string DownloadTimeout = "camera.downloadTimeout";
    public const string UserNotification = "user.notification";
    /// <summary>Several instructions failed in quick succession: one summary instead of many alerts.</summary>
    public const string SequenceFailureBurst = "sequence.failureBurst";
    /// <summary>A failed instruction succeeded on a later attempt (timeline only).</summary>
    public const string SequenceItemRecovered = "sequence.itemRecovered";
    /// <summary>"Ask my phone" / "Wait for go from phone": a question with buttons.</summary>
    public const string UserQuestion = "user.question";
    public const string UserAnswered = "user.answered";
    /// <summary>"Wake me up": repeated critical alarm until acknowledged.</summary>
    public const string UserAlarm = "user.alarm";
    public const string UserImage = "user.image";
    public const string UserProgress = "user.progress";
    public const string UserNote = "user.note";
    public const string UserTrackStart = "user.trackStart";
    public const string SequencePaused = "sequence.paused";
    public const string SequenceResumed = "sequence.resumed";
    public const string FinishRequested = "sequence.finishRequested";
    // Incidents detected by Night Watch (open/resolve pairs).
    public const string Clouds = "watch.clouds";
    public const string FocusDrift = "watch.focusDrift";
    public const string DewRisk = "watch.dewRisk";
    public const string GuidingDegraded = "watch.guidingDegraded";
    public const string CoolingLost = "watch.coolingLost";
    public const string NoFrames = "watch.noFrames";
    public const string CoolingSlow = "watch.coolingSlow";
    /// <summary>The camera reached its cooling set point (one-off, notifies the user).</summary>
    public const string CameraCooled = "camera.cooled";
    // Target Scheduler.
    public const string SchedulerWaiting = "scheduler.waiting";
    public const string SchedulerTargetComplete = "scheduler.targetComplete";
    public const string SchedulerStopped = "scheduler.stopped";
    /// <summary>An observatory camera's picture taken because of a kit error (sent once the picture is uploaded).</summary>
    public const string CameraSnapshot = "camera.snapshot";
}

/// <summary>
/// A still from an observatory camera (Pro). The picture goes to the one slot the camera has in the cloud,
/// replacing the previous one: there is never a history. Kilobytes, not megabytes (see CameraPolicy).
/// </summary>
/// <summary>
/// The night's full-size best sub (2048 px), sent only when a phone asked for it (the bestSubFull command). The
/// picture is a side-car blob: the server answers with a signed upload link to best/{obs}/{setup}/{night}.jpg.
/// </summary>
public sealed record BestSubFullItem : IngestItem {
    /// <summary>The night, as the server names it ("2026-11-07").</summary>
    public required string Night { get; init; }
    public string? FrameId { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required long Bytes { get; init; }
}

/// <summary>
/// The answer to a zoomTiles command (docs/CLOUD-ZOOM.md §4): the frame's tile grid and each picture about to be
/// uploaded, with its exact size. The pictures are one side-car file (Analysis.ZoomPack); the server answers with one
/// upload link per picture it grants, named "&lt;item id&gt;#&lt;level&gt;-&lt;col&gt;-&lt;row&gt;" or "#overview".
/// </summary>
public sealed record ZoomTilesItem : IngestItem {
    public required int V { get; init; }
    /// <summary>The zoomTiles command's id.</summary>
    public required string RequestId { get; init; }
    public string? FrameId { get; init; }
    public string? Night { get; init; }
    /// <summary>The picture the tiles are cut from, in its own pixels.</summary>
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int TileSize { get; init; }
    public required int Levels { get; init; }
    public required string StretchId { get; init; }
    public ZoomOverviewInfo? Overview { get; init; }
    public IReadOnlyList<ZoomTileInfo> Tiles { get; init; } = [];
}

public sealed record ZoomOverviewInfo {
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required long Bytes { get; init; }
}

public sealed record ZoomTileInfo {
    public required int Level { get; init; }
    public required int Col { get; init; }
    public required int Row { get; init; }
    public required long Bytes { get; init; }
}

public sealed record CameraFrameItem : IngestItem {
    public required string CameraId { get; init; }
    public required string Name { get; init; }
    /// <summary>watch | schedule | alert</summary>
    public required string Reason { get; init; }
    /// <summary>The kit error behind an alert picture.</summary>
    public string? Cause { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required long Bytes { get; init; }
    public string ContentType { get; init; } = "image/jpeg";
}

/// <summary>The sequence loaded in NINA as a plan, plus the user's target templates (for the phone's builder).</summary>
public sealed record SequenceExportItem : IngestItem {
    public string? Title { get; init; }
    public bool Running { get; init; }
    public required SequencePlan Plan { get; init; }
    public IReadOnlyList<string> Templates { get; init; } = [];
}

/// <summary>One saved image, with quality metrics and the Night Manager grade.</summary>
public sealed record FrameItem : IngestItem {
    public string? SessionId { get; init; }
    /// <summary>Tilt, field curvature and collimation measured from this light frame's stars (Pro in the app).</summary>
    public NightManager.Core.Analysis.Optics.OpticsReport? Optics { get; init; }
    public required string FileName { get; init; }
    /// <summary>LIGHT | DARK | FLAT | BIAS | DARKFLAT | SNAPSHOT</summary>
    public string? ImageType { get; init; }
    public string? Target { get; init; }
    public string? Filter { get; init; }
    public double? ExposureSeconds { get; init; }
    public int? Gain { get; init; }
    public int? Offset { get; init; }
    public string? Binning { get; init; }
    public double? CameraTemperature { get; init; }
    public double? Hfr { get; init; }
    public double? HfrStdDev { get; init; }
    public int? Stars { get; init; }
    /// <summary>
    /// Median star FWHM (pixels) and eccentricity: NINA's when its star detector measures them (3.3+, e.g. Hocus Focus),
    /// otherwise the plugin's own measurement (<see cref="NightManager.Core.Analysis.Optics.StarShape"/>), on every light frame.
    /// </summary>
    public double? Fwhm { get; init; }
    /// <summary><see cref="Fwhm"/> in arcseconds, when the image scale is known.</summary>
    public double? FwhmArcsec { get; init; }
    public double? Eccentricity { get; init; }
    public double? Median { get; init; }
    public double? Mean { get; init; }
    public double? StdDev { get; init; }
    /// <summary>The frame's brightness histogram with its clipped and saturated shares (docs/HISTOGRAM.md). Absent when not measured.</summary>
    public NightManager.Core.Analysis.FrameHistogram? Hist { get; init; }
    public double? GuidingRmsTotal { get; init; }
    public double? GuidingRmsRa { get; init; }
    public double? GuidingRmsDec { get; init; }
    public double? Altitude { get; init; }
    public double? Airmass { get; init; }
    public double? RotatorAngle { get; init; }
    public int? FocuserPosition { get; init; }
    public double? FocuserTemperature { get; init; }
    public FrameGrade? Grade { get; init; }
    public ThumbnailInfo? Thumbnail { get; init; }
    /// <summary>
    /// A colour camera's light frame through a dual-band filter, measured and graded per channel (Hα from the red
    /// pixels, [O III] from the greens and blue). Absent for every other frame. <see cref="Grade"/> is then the worse
    /// of the two trusted channel grades.
    /// </summary>
    public DualBandReport? DualBand { get; init; }

    // SNR outlook inputs (light frames only; each absent when unknown). See docs/SNR-OUTLOOK.md §2 and FrameSnrInputs.
    /// <summary>The sequence target's right ascension, J2000, degrees (DSO container / Target Scheduler target).</summary>
    public double? Ra { get; init; }
    /// <summary>The sequence target's declination, J2000, degrees.</summary>
    public double? Dec { get; init; }
    /// <summary>
    /// Robust background noise of the sub, ADU, 1σ: the exposure advisor's measurement (<c>SubSample.NoiseAdu</c>), taken
    /// on the sub's own pixels at full resolution (never downsampled), so per pixel of the sub as saved: with camera
    /// binning that is a binned pixel, matching <see cref="ReadNoiseAdu"/>, which is per setting including the bin.
    /// </summary>
    public double? BgNoise { get; init; }
    /// <summary>Read noise for this sub's setting (gain|offset|bin|readout), ADU, from bias / dark flat / short darks, when known.</summary>
    public double? ReadNoiseAdu { get; init; }
    /// <summary>The camera's readout mode by name, when it has one (read noise differs between modes).</summary>
    public string? ReadoutMode { get; init; }
    /// <summary>Median background-subtracted flux of the measured stars, ADU (each star's aperture summed).</summary>
    public double? StarFlux { get; init; }
    /// <summary>
    /// The target field's reference stars' typical flux in this sub, ADU (<see cref="NightManager.Core.Analysis.Optics.FieldFlux"/>):
    /// the same stars in every sub of the field, so it follows transparency where <see cref="StarFlux"/> cannot. Only
    /// comparable between subs with the same <see cref="FieldFluxRef"/>. Absent when the field's stars weren't found.
    /// </summary>
    public double? FieldFlux { get; init; }
    /// <summary>Reference stars the figure comes from.</summary>
    public int? FieldFluxStars { get; init; }
    /// <summary>The reference star list's id on this PC; a new list (new framing, optics changed, PC replaced) has a new id.</summary>
    public string? FieldFluxRef { get; init; }
    /// <summary>The target's signal and noise on this light frame (docs/SNR-OUTLOOK.md §10.1). Absent when not measured.</summary>
    public FrameTargetSignal? Tgt { get; init; }
    /// <summary>
    /// Stars with a saturated core in the sub's measured patches (nine patches, not the whole frame), and every star
    /// those patches held, saturated ones included (<see cref="NightManager.Core.Analysis.Optics.StarShapeResult"/>).
    /// Absent when not measured.
    /// </summary>
    public int? SaturatedStars { get; init; }
    public int? PatchStars { get; init; }
}

/// <summary>
/// A light frame's target signal, "x16u" on a background-flattened 2×2 bin (<see cref="NightManager.Core.Analysis.TargetSignal"/>):
/// ADU per binned pixel (mean of 4), relative to <see cref="Sky"/>. On a colour (Bayer) sensor the main numbers are on the
/// superpixel (R+G1+G2+B)/4, and <see cref="Ch"/> has each colour's own plane.
/// </summary>
public sealed record FrameTargetSignal {
    /// <summary>Method version.</summary>
    public int V { get; init; } = 1;
    /// <summary>Mean signal of the blocks ranked 75–90 % (the target's faint areas).</summary>
    public required double Faint { get; init; }
    /// <summary>Mean signal of the blocks ranked 95–99 % (its bright areas).</summary>
    public required double Bright { get; init; }
    /// <summary>Background noise, 1σ per binned pixel, after flattening.</summary>
    public required double Sigma { get; init; }
    /// <summary>Background level, ADU per binned pixel.</summary>
    public required double Sky { get; init; }
    /// <summary>The bin the numbers are in (always 2).</summary>
    public int Bin { get; init; } = 2;
    /// <summary>True on a one-shot-colour (Bayer) sensor; absent on mono.</summary>
    public bool? Osc { get; init; }
    /// <summary>The Bayer pattern at the frame's pixel (0,0), the camera's offsets applied ("RGGB"); absent on mono.</summary>
    public string? Pattern { get; init; }
    /// <summary>Per colour, when the pattern is known and the frame unbinned; absent otherwise.</summary>
    public FrameTargetChannels? Ch { get; init; }
}

public sealed record FrameTargetChannels {
    public required FrameTargetChannel R { get; init; }
    public required FrameTargetChannel G { get; init; }
    public required FrameTargetChannel B { get; init; }
}

/// <summary>One colour's plane (one pixel per 2×2 cell; green the mean of the two): ADU, as <see cref="FrameTargetSignal"/>.</summary>
public sealed record FrameTargetChannel {
    public required double Faint { get; init; }
    public required double Bright { get; init; }
    public required double Sigma { get; init; }
}

/// <summary>Fills a frame report's SNR outlook inputs: light frames only, finite values only, RA from hours to degrees.</summary>
public static class FrameSnrInputs {
    public static FrameItem With(FrameItem item, double? targetRaHours, double? targetDec, double? bgNoise, double? readNoiseAdu, double? starFlux) {
        if (!NightManager.Core.Analysis.FrameGrader.IsLight(item.ImageType)) {
            return item;
        }
        double? ra = null, dec = null;
        // Target Scheduler clears its target to 0/0 between plans: that's "unknown", not a real target.
        if (targetRaHours is double h && targetDec is double d && double.IsFinite(h) && double.IsFinite(d) && d is >= -90 and <= 90 && !(h == 0 && d == 0)) {
            ra = Math.Round((h % 24 + 24) % 24 * 15, 5);
            dec = Math.Round(d, 5);
        }
        return item with {
            Ra = ra,
            Dec = dec,
            BgNoise = Positive(bgNoise, 2),
            ReadNoiseAdu = Positive(readNoiseAdu, 2),
            StarFlux = Positive(starFlux, 1),
        };
    }

    /// <summary>The frame report with its saturated-star count (light frames only; absent when not measured).</summary>
    public static FrameItem WithSaturation(FrameItem item, NightManager.Core.Analysis.Optics.StarShapeResult? shape) =>
        !NightManager.Core.Analysis.FrameGrader.IsLight(item.ImageType) || shape is null || shape.Detected <= 0 ? item
            : item with { SaturatedStars = shape.Saturated, PatchStars = shape.Detected };

    /// <summary>The frame report with its field brightness (light frames only; absent when not measured).</summary>
    public static FrameItem WithFieldFlux(FrameItem item, NightManager.Core.Analysis.Optics.FieldFluxResult? field) {
        if (!NightManager.Core.Analysis.FrameGrader.IsLight(item.ImageType) || field is null || !(field.Flux > 0) || !double.IsFinite(field.Flux)) {
            return item with { FieldFlux = null, FieldFluxStars = null, FieldFluxRef = null };
        }
        return item with { FieldFlux = Math.Round(field.Flux, 1), FieldFluxStars = field.Stars, FieldFluxRef = field.ReferenceId };
    }

    /// <summary>
    /// The frame report with <c>tgt</c> from a measurement (light frames only; absent when not measured or not finite).
    /// <paramref name="osc"/>: the sensor is a colour one (sent even when its pattern, so the per-colour planes, is unknown).
    /// </summary>
    public static FrameItem WithTarget(FrameItem item, NightManager.Core.Analysis.TargetSignalResult? measured, bool osc = false) {
        if (!NightManager.Core.Analysis.FrameGrader.IsLight(item.ImageType) || measured is null
            || !new[] { measured.Faint, measured.Bright, measured.Sigma, measured.Sky }.All(double.IsFinite) || measured.Sigma <= 0) {
            return item with { Tgt = null };
        }
        static FrameTargetChannel? Ch(NightManager.Core.Analysis.TargetSignalPlane? p) =>
            p is not null && double.IsFinite(p.Faint) && double.IsFinite(p.Bright) && double.IsFinite(p.Sigma) && p.Sigma > 0
                ? new FrameTargetChannel { Faint = Math.Round(p.Faint, 2), Bright = Math.Round(p.Bright, 2), Sigma = Math.Round(p.Sigma, 3) }
                : null;
        var (r, g, b) = (Ch(measured.R), Ch(measured.G), Ch(measured.B));
        var colour = osc || measured.Pattern is not null;
        return item with {
            Tgt = new FrameTargetSignal {
                Faint = Math.Round(measured.Faint, 2),
                Bright = Math.Round(measured.Bright, 2),
                Sigma = Math.Round(measured.Sigma, 3),
                Sky = Math.Round(measured.Sky, 1),
                Osc = colour ? true : null,
                Pattern = colour ? measured.Pattern : null,
                Ch = colour && r is not null && g is not null && b is not null ? new FrameTargetChannels { R = r, G = g, B = b } : null,
            },
        };
    }

    private static double? Positive(double? value, int digits) => value is double v && double.IsFinite(v) && v > 0 ? Math.Round(v, digits) : null;
}

/// <summary>A dual-band sub's two channels. Sizes in half-size pixels (one per 2×2 Bayer cell = 2 sensor pixels).</summary>
public sealed record DualBandReport {
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Filter { get; init; }
    /// <summary>RGGB | BGGR | GRBG | GBRG: the pattern used, offsets applied.</summary>
    public required string Bayer { get; init; }
    public required DualBandChannelReport Ha { get; init; }
    public required DualBandChannelReport Oiii { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public FrameGrade? GradeHa { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public FrameGrade? GradeOiii { get; init; }
}

public sealed record DualBandChannelReport {
    /// <summary>Median signal-to-noise of the channel's brightest stars.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? Score { get; init; }
    public int Stars { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? Hfr { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? Fwhm { get; init; }
    /// <summary>FWHM in arcseconds (a half-size pixel is twice the image scale), when the scale is known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? FwhmArcsec { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? Eccentricity { get; init; }
    public double Background { get; init; }
    public double Noise { get; init; }
    public double SnrWeight { get; init; }
    /// <summary>Strong enough to grade by; when not, <see cref="Reasons"/> says why.</summary>
    public bool Trusted { get; init; }
    public IReadOnlyList<string> Reasons { get; init; } = [];
}

public sealed record ThumbnailInfo {
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required long Bytes { get; init; }
    public string ContentType { get; init; } = "image/jpeg";
}

public static class Verdicts {
    public const string Accept = "accept";
    public const string Marginal = "marginal";
    public const string Reject = "reject";
    /// <summary>Calibration frames and frames without metrics are not graded.</summary>
    public const string NotGraded = "notGraded";
}

public sealed record FrameGrade {
    /// <summary>0 (unusable) to 100 (best frame of the night quality).</summary>
    public required int Score { get; init; }
    public required string Verdict { get; init; }
    public IReadOnlyList<string> Reasons { get; init; } = [];
    /// <summary>Baseline the frame was compared against (rolling median of good frames, same target/filter/exposure).</summary>
    public double? BaselineHfr { get; init; }
    public double? BaselineStars { get; init; }
}

public static class SessionPhases {
    public const string Started = "started";
    public const string Updated = "updated";
    public const string Ended = "ended";
}

public sealed record SessionItem : IngestItem {
    public required string SessionId { get; init; }
    public required string Phase { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    /// <summary>sequenceFinished | dawn | idle | manual | pluginStopped</summary>
    public string? EndReason { get; init; }
    public required SessionTotals Totals { get; init; }
    /// <summary>With the ended session: Target Scheduler's verdicts on the night's subs, when it graded them (docs/LABELS.md).</summary>
    public NightManager.Core.Scheduler.SchedulerGrades? SchedulerGrades { get; init; }
}

public sealed record SessionTotals {
    public int Frames { get; init; }
    public int LightFrames { get; init; }
    public int Accepted { get; init; }
    public int Marginal { get; init; }
    public int Rejected { get; init; }
    public double IntegrationSeconds { get; init; }
    public double AcceptedIntegrationSeconds { get; init; }
    public double? BestHfr { get; init; }
    public double? MedianHfr { get; init; }
    public double? MedianGuidingRms { get; init; }
    /// <summary>Median star count of the lights (a transparency hint, compared with the rig's own nights).</summary>
    public double? MedianStars { get; init; }
    public IReadOnlyList<TargetTotals> Targets { get; init; } = [];
    /// <summary>Calibration frames by kind ("flat", "dark", "bias", "darkFlat"); null when none.</summary>
    public IReadOnlyDictionary<string, int>? Calibration { get; init; }
    /// <summary>Where the dark hours went: seconds per bucket (imaging, autofocus, flip, slewing, guiding, waiting, unsafe, overhead, idle).</summary>
    public IReadOnlyDictionary<string, double>? Time { get; init; }
    /// <summary>Autofocus runs, flips and dithers this session.</summary>
    public IReadOnlyDictionary<string, int>? Counts { get; init; }
    /// <summary>Quiet guiding stretches and their uncorrected Dec drift, for polar alignment (docs/NIGHT-ANALYSIS.md).</summary>
    public NightManager.Core.Analysis.PolarDriftData? PolarDrift { get; init; }
    /// <summary>
    /// Polar alignment runs heard this night or in the hours before it (Three Point Polar Alignment's own figures):
    /// the server sets them beside its drift estimate (docs/SCIENCE-RECORDS.md). Null when none.
    /// </summary>
    public IReadOnlyList<NightManager.Core.Analysis.PolarAlignmentRun>? PolarAligned { get; init; }
}

public sealed record TargetTotals {
    public required string Target { get; init; }
    public IReadOnlyList<FilterTotals> Filters { get; init; } = [];
}

public sealed record FilterTotals {
    public required string Filter { get; init; }
    public int Frames { get; init; }
    public int Accepted { get; init; }
    public double IntegrationSeconds { get; init; }
    public double AcceptedIntegrationSeconds { get; init; }
}

public static class CommandOutcomes {
    public const string Executed = "executed";
    public const string Rejected = "rejected";
    public const string Failed = "failed";
    public const string Expired = "expired";
}

/// <summary>Reports what happened to a remote command, so the app can confirm it to the user.</summary>
public sealed record CommandResultItem : IngestItem {
    public required string CommandId { get; init; }
    public required string CommandType { get; init; }
    public required string Outcome { get; init; }
    public string? Message { get; init; }
    /// <summary>
    /// True when NINA stopped while the command ran: whether it finished is unknown. Sent with Outcome "failed", the
    /// value every server accepts; servers that know this field say "interrupted, outcome unknown" instead.
    /// </summary>
    public bool? Interrupted { get; init; }
}

/// <summary>What the server stores of an event's words; longer ones are clipped here (the server would skip them).</summary>
public static class EventText {
    public const int MaxTitle = 300;
    public const int MaxMessage = 2000;

    public static string? Clip(string? text, int max) =>
        text is null || text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
}

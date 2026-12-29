using NightManager.Core.Analysis;

namespace NightManager.Core.Contracts;

// Units used throughout API v2:
//   RA in hours (J2000), Dec/Alt/Az/angles in degrees, temperatures in °C,
//   wind speed in m/s (ASCOM convention), pressure in hPa, durations in seconds,
//   all timestamps UTC. Null always means "unknown / not reported", never zero.

/// <summary>Point-in-time state of the whole observatory. Sent coalesced: only the latest one matters.</summary>
public sealed record ObservatorySnapshot {
    /// <summary>
    /// The user's hard grading limits on this setup, as the setGradingLimits command's args (only those set); null
    /// when none is set. So the app can show what the PC holds.
    /// </summary>
    public IReadOnlyDictionary<string, string>? GradingLimits { get; init; }
    public CameraState? Camera { get; init; }
    public MountState? Mount { get; init; }
    public GuiderState? Guider { get; init; }
    public FocuserState? Focuser { get; init; }
    public FilterWheelState? FilterWheel { get; init; }
    public RotatorState? Rotator { get; init; }
    public WeatherState? Weather { get; init; }
    public SafetyState? Safety { get; init; }
    public DomeState? Dome { get; init; }
    public FlatDeviceState? FlatDevice { get; init; }
    /// <summary>Power boxes and other switches (the app's power toggles).</summary>
    public SwitchesState? Switches { get; init; }
    /// <summary>NINA's custom horizon (Options → General → Astrometry), one altitude per degree; null without one.</summary>
    public HorizonState? Horizon { get; init; }
    /// <summary>What the phone asked the equipment to do and how it's going (docs/CONTROL.md).</summary>
    public ControlState? Control { get; init; }
    public SequenceState? Sequence { get; init; }
    /// <summary>The running sequence's triggers: armed ones, how close each is to firing, how recent fires went.</summary>
    public TriggersState? Triggers { get; init; }
    /// <summary>Target Scheduler's live state, when TS is installed and has announced something.</summary>
    public SchedulerState? Scheduler { get; init; }
    /// <summary>The current (or just finished) autofocus run, for the app's live autofocus view.</summary>
    public AutofocusState? Autofocus { get; init; }
    public NightState? Night { get; init; }
    public SessionSummary? Session { get; init; }
    /// <summary>Questions, alarms, pause and finish requests from the sequence's Night Manager instructions.</summary>
    public PhoneState? Phone { get; init; }
    /// <summary>Syncthing on this PC (only the NINA instance that owns the Syncthing link reports it).</summary>
    public SyncthingState? Syncthing { get; init; }
    /// <summary>Free space where NINA saves images.</summary>
    public StorageState? Storage { get; init; }
    /// <summary>What NINA is doing right now, as its status bar shows it ("Idle", "Waiting for dark", "Slewing").</summary>
    public NinaActivity? Activity { get; init; }
    /// <summary>Tonight's latest readiness check.</summary>
    public ReadinessReport? Readiness { get; init; }
    /// <summary>Observatory cameras (only the NINA instance that owns them reports them; Pro).</summary>
    public IReadOnlyList<global::NightManager.Core.Cameras.CameraSummary>? Cameras { get; init; }
}

public static class ActivityStates {
    public const string Idle = "idle";
    public const string Imaging = "imaging";
    public const string Waiting = "waiting";
    public const string Busy = "busy";
}

/// <summary>
/// NINA's status bar, mirrored. Countdowns are sent as an end time, not as ticking text, so the app counts down
/// on its own and the snapshot only changes when NINA moves on to something else.
/// </summary>
public sealed record NinaActivity {
    /// <summary>idle | imaging | waiting | busy</summary>
    public required string State { get; init; }
    /// <summary>One line for a card: "Idle", "Waiting for dark", "Centering", "Imaging M 31".</summary>
    public required string Headline { get; init; }
    /// <summary>NINA's own words when they add something ("Sun altitude -9.4° · waiting for < -12°").</summary>
    public string? Detail { get; init; }
    /// <summary>When the current wait or step ends, when known.</summary>
    public DateTimeOffset? Until { get; init; }
    /// <summary>Progress of the current step, 0–1, in 5% steps.</summary>
    public double? Progress { get; init; }
    /// <summary>Every line of NINA's status bar.</summary>
    public IReadOnlyList<ActivityLine>? Lines { get; init; }
}

public sealed record ActivityLine {
    /// <summary>Who reports it, in NINA's words: "Sequence", "Camera", "Telescope", "Autofocus"…</summary>
    public required string Source { get; init; }
    /// <summary>The status without its ticking timer: "Waiting", "Exposing", "Settle".</summary>
    public required string Text { get; init; }
    public string? Detail { get; init; }
    public double? Progress { get; init; }
    /// <summary>Count-style progress in words, e.g. "3 / 10".</summary>
    public string? Count { get; init; }
    public DateTimeOffset? Until { get; init; }
}

public static class SyncthingStatus {
    public const string Syncing = "syncing";
    public const string Idle = "idle";
    public const string Paused = "paused";
    public const string Limited = "limited";
    /// <summary>No other device connected.</summary>
    public const string Offline = "offline";
    public const string Unreachable = "unreachable";
}

public sealed record SyncthingState {
    /// <summary>syncing | idle | paused | limited | offline | unreachable</summary>
    public required string Status { get; init; }
    public string? Version { get; init; }
    public string? Error { get; init; }
    /// <summary>Paused or limited because it's outside the upload window (not by hand).</summary>
    public bool BySchedule { get; init; }
    /// <summary>"Sync now" from the app keeps syncing until then, whatever the window says.</summary>
    public DateTimeOffset? OverrideUntil { get; init; }
    /// <summary>Paused from the app until then (the next window change).</summary>
    public DateTimeOffset? PausedUntil { get; init; }
    public SyncWindow? Window { get; init; }
    /// <summary>When the window next opens or closes.</summary>
    public DateTimeOffset? NextChange { get; init; }
    public double? UploadBytesPerSecond { get; init; }
    public double? DownloadBytesPerSecond { get; init; }
    /// <summary>The most any connected device still needs from this PC.</summary>
    public long ToUploadBytes { get; init; }
    /// <summary>What this PC still needs to receive.</summary>
    public long ToDownloadBytes { get; init; }
    public IReadOnlyList<SyncthingDevice> Devices { get; init; } = [];
    public IReadOnlyList<SyncthingFolder> Folders { get; init; } = [];
    /// <summary>The owner allowed pause / resume / window changes from the app (NINA options).</summary>
    public bool ControlAllowed { get; init; }
}

public sealed record SyncWindow {
    public bool Enabled { get; init; }
    /// <summary>Local time of the observatory PC, "HH:mm". May cross midnight (e.g. 00:00–08:00 or 22:00–06:00).</summary>
    public string Start { get; init; } = "00:00";
    public string End { get; init; } = "08:00";
    /// <summary>Outside the window: pause | limit</summary>
    public string Outside { get; init; } = "pause";
    /// <summary>Upload limit outside the window when <see cref="Outside"/> is "limit".</summary>
    public int LimitKbps { get; init; } = 1000;
}

public sealed record SyncthingDevice {
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool Connected { get; init; }
    public bool Paused { get; init; }
    /// <summary>0–100: how complete this device is with what we share.</summary>
    public double? Completion { get; init; }
    public long NeedBytes { get; init; }
    public long NeedItems { get; init; }
}

public sealed record SyncthingFolder {
    public required string Id { get; init; }
    public required string Label { get; init; }
    /// <summary>Syncthing's folder state: idle, scanning, syncing, sync-waiting, error…</summary>
    public string? State { get; init; }
    public bool Paused { get; init; }
    public long GlobalBytes { get; init; }
    public long NeedBytes { get; init; }
    public int Errors { get; init; }
}

public sealed record StorageState {
    /// <summary>Where NINA saves images, as a drive letter ("D:") or "Network share": never the folder itself.</summary>
    public required string Path { get; init; }
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }
    /// <summary>Bytes NINA saved since the session started (to estimate nights left).</summary>
    public long SessionBytes { get; init; }
    /// <summary>Every drive on the imaging PC (local disks and mapped network drives).</summary>
    public IReadOnlyList<DriveSpace> Drives { get; init; } = [];
}

public sealed record DriveSpace {
    /// <summary>A drive letter ("C:") or "Network share": never a volume label, a server or a share name.</summary>
    public required string Name { get; init; }
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }
    /// <summary>NINA saves images here.</summary>
    public bool Images { get; init; }
    /// <summary>Windows is installed here.</summary>
    public bool System { get; init; }
    public bool Network { get; init; }
}

/// <summary>One disk as the PC sees it, before anything is cut for sending.</summary>
public sealed record DriveFacts {
    /// <summary>The drive as Windows names it ("D:"), or the network folder for a share with no letter.</summary>
    public required string Name { get; init; }
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }
    public bool Images { get; init; }
    public bool System { get; init; }
    public bool Network { get; init; }
}

/// <summary>Builds what is sent about storage: sizes, drive letters and which drive is which. Nothing else.</summary>
public static class StorageReport {
    public static DriveSpace Drive(DriveFacts drive) => new() {
        Name = global::NightManager.Core.Privacy.LocalPaths.DriveName(drive.Name),
        FreeBytes = drive.FreeBytes, TotalBytes = drive.TotalBytes, Images = drive.Images, System = drive.System,
        Network = drive.Network || global::NightManager.Core.Privacy.LocalPaths.IsNetworkPath(drive.Name),
    };

    /// <summary>The image drive first, then the Windows drive, then by letter.</summary>
    public static IReadOnlyList<DriveSpace> Drives(IEnumerable<DriveFacts> drives) =>
        drives.Select(Drive).OrderByDescending(d => d.Images).ThenByDescending(d => d.System).ThenBy(d => d.Name, StringComparer.Ordinal).ToList();

    public static StorageState State(string imageFolder, long freeBytes, long totalBytes, long sessionBytes, IEnumerable<DriveFacts> drives) => new() {
        Path = global::NightManager.Core.Privacy.LocalPaths.DriveRoot(imageFolder) ?? "Image drive",
        FreeBytes = freeBytes, TotalBytes = totalBytes, SessionBytes = sessionBytes, Drives = Drives(drives),
    };
}

public sealed record PhoneState {
    public bool Paused { get; init; }
    /// <summary>The sequence reached a Pause point and is holding there.</summary>
    public bool HoldingAtPause { get; init; }
    public bool FinishRequested { get; init; }
    /// <summary>
    /// The running sequence has the "Pause from my phone" trigger: Pause holds it after the sub in progress. Null:
    /// it hasn't, and Pause only acts at the next Pause point (if the sequence has one).
    /// </summary>
    public bool? PauseAfterSub { get; init; }
    /// <summary>A target block is running that "Skip this target" can skip (NINA's own targets; not Target Scheduler's).</summary>
    public bool? CanSkipTarget { get; init; }
    public IReadOnlyList<PhonePrompt> Prompts { get; init; } = [];
    public IReadOnlyList<PhoneAlarm> Alarms { get; init; } = [];
}

public sealed record PhonePrompt {
    public required string Id { get; init; }
    /// <summary>ask | go</summary>
    public required string Kind { get; init; }
    public required string Question { get; init; }
    public string? Detail { get; init; }
    public required string Yes { get; init; }
    public string? No { get; init; }
    public DateTimeOffset AskedAt { get; init; }
    public DateTimeOffset? TimeoutAt { get; init; }
    /// <summary>What happens on timeout: yes | no | go.</summary>
    public required string DefaultAnswer { get; init; }
}

public sealed record PhoneAlarm {
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Message { get; init; }
    public DateTimeOffset RaisedAt { get; init; }
}

public sealed record CameraState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    /// <summary>idle | waiting | exposing | reading | download | error | disconnected</summary>
    public string? State { get; init; }
    public double? Temperature { get; init; }
    public double? TargetTemperature { get; init; }
    public bool? CoolerOn { get; init; }
    public double? CoolerPower { get; init; }
    public int? Gain { get; init; }
    public int? Offset { get; init; }
    public int? BinX { get; init; }
    public int? BinY { get; init; }
    /// <summary>The camera's readout mode now, by name (null when it has only one mode).</summary>
    public string? ReadoutMode { get; init; }
    /// <summary>Every readout mode the camera's driver reports, in NINA's order (any make: QHY, Moravian, ASCOM…).</summary>
    public IReadOnlyList<string>? ReadoutModes { get; init; }
    /// <summary>NINA's "readout mode for snapshots" and "for sequences" (Equipment → Camera), by name; null with one mode.</summary>
    public string? SnapshotReadoutMode { get; init; }
    public string? SequenceReadoutMode { get; init; }
    /// <summary>The user's preferred modes on this setup (chosen in the app; the readiness check compares).</summary>
    public string? BroadbandReadoutMode { get; init; }
    public string? NarrowbandReadoutMode { get; init; }
    /// <summary>The gain and offset the camera accepts, from its driver (null: not settable, or no range given).</summary>
    public int? GainMin { get; init; }
    public int? GainMax { get; init; }
    public int? OffsetMin { get; init; }
    public int? OffsetMax { get; init; }
    /// <summary>The largest square binning the camera offers.</summary>
    public int? MaxBin { get; init; }
    public bool? DewHeaterOn { get; init; }
    public int? BatteryLevel { get; init; }
    /// <summary>While exposing: when this exposure began and when NINA expects it to end (drives live countdowns).</summary>
    public DateTimeOffset? ExposureStartedAt { get; init; }
    public DateTimeOffset? ExposureEndsAt { get; init; }
}

public sealed record MountState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    public double? RightAscension { get; init; }
    public double? Declination { get; init; }
    public double? Altitude { get; init; }
    public double? Azimuth { get; init; }
    public bool? Tracking { get; init; }
    public string? TrackingRate { get; init; }
    public bool? Slewing { get; init; }
    public bool? AtPark { get; init; }
    public bool? AtHome { get; init; }
    /// <summary>east | west | unknown</summary>
    public string? SideOfPier { get; init; }
    public double? HoursToMeridian { get; init; }
    public double? SiderealTime { get; init; }
}

public sealed record GuiderState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    /// <summary>guiding | idle | disconnected (NINA does not expose finer PHD2 states through the mediator).</summary>
    public string? State { get; init; }
    public double? RmsRa { get; init; }
    public double? RmsDec { get; init; }
    public double? RmsTotal { get; init; }
    public double? PeakRa { get; init; }
    public double? PeakDec { get; init; }
    public double? PixelScale { get; init; }
    /// <summary>Steps the RMS covers now, and the window it's computed over (NINA's PHD2 history size).</summary>
    public int? RmsSteps { get; init; }
    public int? RmsWindow { get; init; }
    /// <summary>"px" when NINA shows guiding in pixels (its PHD2 guider scale), else "arcsec". RMS fields stay arcseconds.</summary>
    public string? RmsUnit { get; init; }
}

public sealed record FocuserState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    public int? Position { get; init; }
    public double? Temperature { get; init; }
    public bool? Moving { get; init; }
    public bool? TempComp { get; init; }
}

public sealed record FilterWheelState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    public string? CurrentFilter { get; init; }
    public IReadOnlyList<string>? Filters { get; init; }
}

public sealed record RotatorState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    public double? Position { get; init; }
    public double? MechanicalPosition { get; init; }
    public bool? Moving { get; init; }
}

public sealed record WeatherState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    public double? Temperature { get; init; }
    public double? Humidity { get; init; }
    public double? DewPoint { get; init; }
    public double? Pressure { get; init; }
    public double? WindSpeed { get; init; }
    public double? WindGust { get; init; }
    public double? WindDirection { get; init; }
    public double? CloudCover { get; init; }
    public double? RainRate { get; init; }
    public double? SkyBrightness { get; init; }
    public double? SkyQuality { get; init; }
    public double? SkyTemperature { get; init; }
}

public sealed record SafetyState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    public bool? IsSafe { get; init; }
}

public sealed record DomeState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    /// <summary>open | closed | opening | closing | error | unknown</summary>
    public string? Shutter { get; init; }
    public double? Azimuth { get; init; }
    public bool? Slewing { get; init; }
    public bool? AtPark { get; init; }
    public bool? FollowingScope { get; init; }
}

public sealed record FlatDeviceState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    public string? CoverState { get; init; }
    public bool? LightOn { get; init; }
    public int? Brightness { get; init; }
}

public sealed record SequenceState {
    public bool Running { get; init; }
    public string? Title { get; init; }
    public string? TargetName { get; init; }
    /// <summary>Target coordinates from the running target container (not the mount position).</summary>
    public double? TargetRightAscension { get; init; }
    public double? TargetDeclination { get; init; }
    public IReadOnlyList<string>? RunningItems { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>A wait instruction is running (Wait for time / altitude / safe…): what it waits for, in words.</summary>
    public string? Waiting { get; init; }
    /// <summary>When the wait is expected to end, when NINA can tell.</summary>
    public DateTimeOffset? WaitingUntil { get; init; }
    /// <summary>
    /// The targets in the loaded Advanced Sequence with their exposures done vs planned: tonight's plan for
    /// people who don't use Target Scheduler. Sent while a sequence is loaded, running or not.
    /// </summary>
    public IReadOnlyList<SequenceTarget>? Targets { get; init; }
    /// <summary>"Allow starting the sequence from the app" is ticked in NINA (the app offers Start sequence).</summary>
    public bool? StartAllowed { get; init; }
    /// <summary>The Advanced Sequencer has instructions loaded (something to start).</summary>
    public bool? Loaded { get; init; }
    /// <summary>Saved sequence files in NINA's default sequence folder, newest first (the app's Start sequence picker).</summary>
    public IReadOnlyList<SequenceFile>? Files { get; init; }
    /// <summary>File changed on disk, resumed progress, resets (see <see cref="SequenceProgressInfo"/>).</summary>
    public SequenceProgressInfo? Progress { get; init; }
}

/// <summary>A saved Advanced Sequence in NINA's default sequence folder.</summary>
public sealed record SequenceFile {
    /// <summary>The file's name without ".json".</summary>
    public required string Name { get; init; }
    /// <summary>Relative to the sequence folder (what sequence.start takes as "file").</summary>
    public required string Path { get; init; }
    public DateTimeOffset ModifiedAt { get; init; }
}

public static class SequenceTargetStatus {
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Done = "done";
    public const string Skipped = "skipped";
}

public sealed record SequenceTarget {
    public required string Name { get; init; }
    public double? RightAscension { get; init; }
    public double? Declination { get; init; }
    /// <summary>pending | running | done | skipped</summary>
    public required string Status { get; init; }
    public IReadOnlyList<SequenceExposure> Exposures { get; init; } = [];
}

public sealed record SequenceExposure {
    public string? Filter { get; init; }
    public double Seconds { get; init; }
    /// <summary>LIGHT, FLAT, DARK…</summary>
    public string? ImageType { get; init; }
    public int Done { get; init; }
    /// <summary>Null when the loop has no fixed count (e.g. loops until a time or altitude).</summary>
    public int? Planned { get; init; }
}

/// <summary>Ephemeris for the observatory's current night, computed by NINA from the profile location.</summary>
public sealed record NightState {
    public DateTimeOffset? Sunset { get; init; }
    public DateTimeOffset? NauticalDusk { get; init; }
    public DateTimeOffset? AstronomicalDusk { get; init; }
    public DateTimeOffset? AstronomicalDawn { get; init; }
    public DateTimeOffset? NauticalDawn { get; init; }
    public DateTimeOffset? Sunrise { get; init; }
    public double? MoonIllumination { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    /// <summary>Height above sea level in metres, from the profile (the Guard's Sun sums).</summary>
    public double? Elevation { get; init; }
    /// <summary>The observatory PC's current offset from UTC in minutes (includes daylight saving), for local times in reports.</summary>
    public int? UtcOffsetMinutes { get; init; }
}

public sealed record SessionSummary {
    public required string Id { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    /// <summary>Light subs taken tonight (calibration frames are counted apart, in <see cref="Calibration"/>).</summary>
    public int Frames { get; init; }
    /// <summary>Light subs kept: everything not rejected (graded good or marginal, or not graded yet).</summary>
    public int Accepted { get; init; }
    public int Rejected { get; init; }
    /// <summary>Usable integration: the kept light subs' exposure time.</summary>
    public double IntegrationSeconds { get; init; }
    /// <summary>Calibration frames taken tonight by kind ("flat", "dark", "bias", "darkFlat"); null when none.</summary>
    public IReadOnlyDictionary<string, int>? Calibration { get; init; }
    /// <summary>The latest light frame, for at-a-glance quality (Live Activity, cards).</summary>
    public LastFrame? Last { get; init; }
}

public sealed record LastFrame {
    public DateTimeOffset At { get; init; }
    public string? Filter { get; init; }
    public double ExposureSeconds { get; init; }
    public double? Hfr { get; init; }
    public int Score { get; init; }
    public required string Verdict { get; init; }
}

public static class AutofocusStatus {
    public const string Running = "running";
    public const string Finished = "finished";
    public const string Failed = "failed";
}

/// <summary>An autofocus run as the app shows it: live while running, the full curve and fit when finished.</summary>
public sealed record AutofocusState {
    /// <summary>running | finished | failed</summary>
    public required string Status { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    /// <summary>e.g. "NINA" or "Hocus Focus".</summary>
    public string? Engine { get; init; }
    public string? Filter { get; init; }
    public double? Temperature { get; init; }
    public int? FocuserPosition { get; init; }
    /// <summary>Measured points, sorted by position (live for NINA's autofocus; from the report otherwise).</summary>
    public IReadOnlyList<FocusPoint> Points { get; init; } = [];
    /// <summary>Focuser moves seen so far (progress when points aren't available live).</summary>
    public int Steps { get; init; }
    public FocusPoint? Final { get; init; }
    public double? FinalHfr { get; init; }
    public FocusPoint? Previous { get; init; }
    public FocusFit? Fit { get; init; }
    public double? DurationSeconds { get; init; }
    /// <summary>Tilt and curvature from this run's per-region V-curves (when the run gave enough).</summary>
    public NightManager.Core.Analysis.Optics.SensorFocusReport? Sensor { get; init; }
}

/// <summary>A switch hub (power ports, dew heaters): every switch, the writable ones settable from the phone.</summary>
public sealed record SwitchesState {
    public bool Connected { get; init; }
    public string? Name { get; init; }
    public IReadOnlyList<SwitchItem> Items { get; init; } = [];
    /// <summary>
    /// True when the owner's plan has no Power box ports: <see cref="Items"/> then holds only the ports that are on
    /// (switching one off is always allowed), no readings. Null otherwise.
    /// </summary>
    public bool? Locked { get; init; }
}

public sealed record SwitchItem {
    /// <summary>NINA's switch id (what <c>switch.set</c> takes).</summary>
    public int Index { get; init; }
    public required string Name { get; init; }
    public double? Value { get; init; }
    public bool Writable { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public double? Step { get; init; }
    /// <summary>boolean (an on/off port), variable (a dew heater's PWM, an adjustable output) or gauge (a reading); see Power.PowerPorts.</summary>
    public string? Kind { get; init; }
    /// <summary>A reading's unit as its name suggests (V, A, W, °C, %, Ah, Wh); "%" for a 0–100 port.</summary>
    public string? Unit { get; init; }
    /// <summary>What cutting this port's power may break ("This port may power the mount…"), shown before a power-cycle.</summary>
    public string? Caution { get; init; }
}

/// <summary>The phone's hands-on control: the job running now, the last outcome, live polar alignment.</summary>
public sealed record ControlState {
    /// <summary>The action running now (mount.slew, focuser.autofocus, camera.loop…), null when idle.</summary>
    public string? Action { get; init; }
    /// <summary>What it says on the phone: "Slewing to M31", "Looping 5 s, Ha".</summary>
    public string? Job { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>How the last job ended (shown once on the phone).</summary>
    public string? LastAction { get; init; }
    public string? LastResult { get; init; }
    public bool? LastFailed { get; init; }
    public DateTimeOffset? LastAt { get; init; }
    public PolarState? Polar { get; init; }
    /// <summary>A job of several steps (connecting every device): the one being worked on now, 1-based.</summary>
    public int? Step { get; init; }
    /// <summary>How many steps the job has.</summary>
    public int? Steps { get; init; }
    /// <summary>What the current step is about, in words: "Focuser".</summary>
    public string? StepName { get; init; }
    /// <summary>How each device of the last connect / disconnect went (failures say why).</summary>
    public IReadOnlyList<DeviceOutcome>? LastDevices { get; init; }
}

/// <summary>One device's part in connecting or disconnecting the equipment.</summary>
public sealed record DeviceOutcome {
    /// <summary>The id connect takes: camera, filters, focuser, rotator, mount, guider, flat, dome, switch, weather, safety.</summary>
    public required string Device { get; init; }
    /// <summary>In words: "Filter wheel".</summary>
    public required string Name { get; init; }
    public bool Ok { get; init; }
    /// <summary>Why it failed, in words ("didn't answer within 30 s", the driver's own message).</summary>
    public string? Reason { get; init; }
}

/// <summary>Three Point Polar Alignment, as its messages report it (arcminutes).</summary>
public sealed record PolarState {
    public bool Running { get; init; }
    public bool Paused { get; init; }
    public double? AzimuthArcmin { get; init; }
    public double? AltitudeArcmin { get; init; }
    public double? TotalArcmin { get; init; }
    public double? ToleranceArcmin { get; init; }
    public string? Progress { get; init; }
    public DateTimeOffset? At { get; init; }
}

/// <summary>The local horizon NINA uses: the file's name and its altitude (degrees) at azimuth 0, 1, … 359.</summary>
public sealed record HorizonState {
    public string? Name { get; init; }
    public IReadOnlyList<double> Alt { get; init; } = [];
}

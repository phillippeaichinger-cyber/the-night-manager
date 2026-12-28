using System.Text.Json;
using NightManager.Core.Analysis;
using NightManager.Core.Commands;
using NightManager.Core.Json;

namespace NightManager.Core.Settings;

/// <summary>
/// Settings shared by every NINA instance on this PC (one PC = one observatory): where the
/// service is and which installation this is. Stored at the root of the data folder. The
/// credential is stored next to it, encrypted by the host, and is shared by all instances too.
/// </summary>
public sealed record InstallationSettings {
    /// <summary>
    /// The live channel's API: every <c>/v2/</c> call of the normal build. Our live router, which leads to our EU servers
    /// or back to the live Firebase project (ops/cloudflare/router, wrangler.live.toml). From plugin 2.5 (Dec 2026).
    /// </summary>
    public const string LiveServiceUrl = "https://api.ninanightagent.com";
    /// <summary>
    /// The live project's Firebase Hosting address: the live API's address until December 2026, and what live
    /// installations from before then have saved. The plugin never builds page links itself (the server sends them).
    /// </summary>
    public const string LiveSiteUrl = "https://nightmanager-77ad3.web.app";
    /// <summary>
    /// The dev channel's API: every <c>/v2/</c> call of the dev build (check-ins, pairing, commands, the live session,
    /// upload and download links).
    /// </summary>
    public const string DevServiceUrl = "https://dev-api.ninanightagent.com";
    /// <summary>
    /// The dev channel's website: the pairing and install pages and the downloads. The plugin never builds these
    /// links itself (the server sends them: the pairing page, the update's zip), so nothing here calls it. It was
    /// also the dev API's address until December 2026, and is what dev installations from before then have saved.
    /// </summary>
    public const string DevSiteUrl = "https://nightmanager-dev.web.app";
#if NM_DEV_CHANNEL
    public const string DefaultServiceUrl = DevServiceUrl;
    public const bool IsDevChannel = true;
#else
    public const string DefaultServiceUrl = LiveServiceUrl;
    public const bool IsDevChannel = false;
#endif

    public int SchemaVersion { get; init; } = 1;
    public string ServiceUrl { get; init; } = DefaultServiceUrl;
    /// <summary>Stable id of this PC installation, used for pairing. Generated once.</summary>
    public string InstallationId { get; init; } = Guid.NewGuid().ToString("N");
    /// <summary>Syncthing on this PC: one per PC, shared by every NINA instance.</summary>
    public SyncthingSettings Syncthing { get; init; } = new();

    /// <summary>Observatory cameras: one owner per PC, like Syncthing. Passwords are stored separately, encrypted.</summary>
    public IReadOnlyList<global::NightManager.Core.Cameras.CameraSettings> Cameras { get; init; } = [];

    /// <summary>Starting NINA when this PC's user logs on, with the app's startup plan: one Launcher per PC.</summary>
    public Startup.LauncherSettings Launcher { get; init; } = new();

    /// <summary>
    /// A remote observatory (a hosted pier, a site away from home): the phone is never on this PC's network, so the
    /// local Wi-Fi link stays off and doesn't even listen. Everything goes through the server.
    /// </summary>
    public bool RemoteObservatory { get; init; }

    /// <summary>A slow or metered connection (satellite, mobile): live updates every 5 s instead of every second.</summary>
    public bool LowBandwidth { get; init; }

    /// <summary>The observatory owner's support ID, as the server last said: shown in the options even offline.</summary>
    public string? SupportId { get; init; }

    /// <summary>The newest plugin, as the server last said: the "Version x is out" line in the options.</summary>
    public Contracts.Release? LatestPlugin { get; init; }

    /// <summary>The last plugin version NINA's notice was shown for: each new one is said once per PC.</summary>
    public string? AnnouncedPluginVersion { get; init; }

    /// <summary>
    /// The server this build talks to. A valid custom address (the emulators on localhost) is kept; the other
    /// channel's server is swapped for this one, so installing the dev plugin moves a PC to the dev server and
    /// installing the normal plugin moves it back. (Each server has its own pairings: pair once on each.)
    /// The dev channel's old address (its website, <see cref="DevSiteUrl"/>) counts as the dev server: a dev
    /// installation that saved it moves to <see cref="DevServiceUrl"/> by itself, keeping its pairing (the same
    /// server answers at both). The same for live: <see cref="LiveSiteUrl"/> counts as the live server.
    /// </summary>
    public static string ChannelServiceUrl(string? url) {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !(uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback)) {
            return DefaultServiceUrl;
        }
        var trimmed = url!.TrimEnd('/');
        bool Is(string address) => string.Equals(trimmed, address, StringComparison.OrdinalIgnoreCase);
        var swapped = Is(LiveServiceUrl) || Is(LiveSiteUrl) || Is(DevServiceUrl) || Is(DevSiteUrl);
        return swapped ? DefaultServiceUrl : trimmed;
    }

    public static InstallationSettings Load(string path) => SettingsFile.Load(path, () => new InstallationSettings()).Normalized();

    public void Save(string path) => SettingsFile.Save(path, this);

    public InstallationSettings Normalized() => this with {
        ServiceUrl = ChannelServiceUrl(ServiceUrl),
        InstallationId = string.IsNullOrWhiteSpace(InstallationId) ? Guid.NewGuid().ToString("N") : InstallationId,
        Syncthing = (Syncthing ?? new SyncthingSettings()).Normalized(),
        Cameras = (Cameras ?? []).Select(c => c.Normalized()).GroupBy(c => c.Id).Select(g => g.First()).Take(8).ToList(),
        Launcher = (Launcher ?? new Startup.LauncherSettings()).Normalized(),
    };
}

public sealed record SyncthingSettings {
    public bool Enabled { get; init; }
    public string Url { get; init; } = "http://127.0.0.1:8384";
    /// <summary>Empty: read from Syncthing's own config.xml on this PC.</summary>
    public string ApiKey { get; init; } = string.Empty;
    /// <summary>Let the app pause / resume Syncthing and change the upload window.</summary>
    public bool AllowRemoteControl { get; init; } = true;
    public Contracts.SyncWindow Window { get; init; } = new();
    /// <summary>Devices the window applies to (names or ids). Empty: every other device.</summary>
    public IReadOnlyList<string> Devices { get; init; } = [];

    public SyncthingSettings Normalized() => this with {
        Url = Uri.TryCreate(Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? Url.TrimEnd('/') : "http://127.0.0.1:8384",
        ApiKey = ApiKey?.Trim() ?? string.Empty,
        Window = Window is null ? new() : Window with {
            Start = Syncthing.SyncSchedule.ParseTime(Window.Start) is { } s ? s.ToString(@"hh\:mm") : "00:00",
            End = Syncthing.SyncSchedule.ParseTime(Window.End) is { } e ? e.ToString(@"hh\:mm") : "08:00",
            Outside = Window.Outside == "limit" ? "limit" : "pause",
            LimitKbps = Math.Clamp(Window.LimitKbps, 10, 1_000_000),
        },
        Devices = (Devices ?? []).Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim()).Distinct().ToList(),
    };
}

/// <summary>
/// Optional data, each of which can be switched off in NINA (this rig's options) or by the owner in the app (the whole
/// observatory). Off means it is never collected or sent; the backend also drops it. Status, equipment, weather,
/// safety, alerts, sessions and remote control are the core and always on. Names match the backend's DATA_FEATURES.
/// </summary>
public static class DataFeatures {
    /// <summary>Each sub's figures and grade (the subs list, reports, Year in Review).</summary>
    public const string Frames = "frames";
    public const string Thumbnails = "thumbnails";
    public const string Optics = "optics";
    /// <summary>Second-by-second updates while the app is open (otherwise the app shows each check-in).</summary>
    public const string Live = "live";
    /// <summary>Every guide step for the live guiding graph (RMS still arrives with each check-in).</summary>
    public const string Guiding = "guiding";
    /// <summary>Target Scheduler's projects, plan, forecast and history.</summary>
    public const string Scheduler = "scheduler";
    /// <summary>The loaded sequence and NINA's sequencer catalog, for building plans on the phone.</summary>
    public const string Sequence = "sequence";
    public const string Cameras = "cameras";
    /// <summary>Flight recordings: the 11 minutes around a failure, sent once per failure.</summary>
    public const string Recorder = "recorder";
    /// <summary>
    /// The research copy of this rig's focus and optics measurements, filed under a random code. A NINA untick only:
    /// it goes in the check-in's list of what is off, and the server then stops the copy and deletes what it holds.
    /// </summary>
    public const string Research = "research";
}

/// <summary>
/// How a rig relates to its mount. A <b>main</b> rig is a setup of its own and controls the mount
/// and dome; a <b>linked</b> rig is an additional optical path on a main rig's mount (e.g. the second
/// scope of a twin setup run by its own NINA instance).
/// </summary>
public enum RigRole {
    Main,
    Linked
}

/// <summary>
/// Settings of one rig (one NINA profile). Several NINA instances on one PC, e.g. four scopes on
/// one or four mounts, each have their own rig settings, so remote actions can be allowed only on
/// the instance that actually controls the mount or dome.
/// </summary>
public sealed record RigSettings {
    public int SchemaVersion { get; init; } = 1;
    public bool Enabled { get; init; } = true;
    /// <summary>Send each sub's figures and grade. Off: alerts and the night's totals still work, but no list of subs.</summary>
    public bool SendSubReports { get; init; } = true;
    public bool UploadThumbnails { get; init; } = true;
    /// <summary>Long edge in pixels: 600 px (~30 KB) looks the same on a phone and keeps the cloud relay cheap.</summary>
    public int ThumbnailMaxDimension { get; init; } = 600;
    public int ThumbnailQuality { get; init; } = 78;
    /// <summary>Send file names (not paths) with frame metadata. Off = names are replaced by a frame number.</summary>
    public bool SendFileNames { get; init; } = true;
    /// <summary>Measure tilt, field curvature and collimation from every light frame's stars (about half a second each).</summary>
    public bool OpticsAnalysis { get; init; } = true;
    /// <summary>Second-by-second updates while someone has the app open.</summary>
    public bool LiveUpdates { get; init; } = true;
    /// <summary>Every guide step for the app's live guiding graph.</summary>
    public bool LiveGuideGraph { get; init; } = true;
    /// <summary>Send Target Scheduler's projects, plan, forecast and history.</summary>
    public bool ShareTargetScheduler { get; init; } = true;
    /// <summary>
    /// This rig's focus and optics measurements may be copied into the research data (ticked unless you untick it; a
    /// settings file from before this switch reads as ticked).
    /// </summary>
    public bool ShareResearchData { get; init; } = true;
    /// <summary>Where the calibration library is, if not under NINA's image folder (searched for bias frames and dark flats).</summary>
    public string? CalibrationFolder { get; init; }
    /// <summary>Bandwidth (nm) of each NINA filter, as chosen in the app: labels the sub-length advice and predicts filters not imaged yet.</summary>
    public IReadOnlyDictionary<string, double> FilterBandwidths { get; init; } = new Dictionary<string, double>();
    /// <summary>The camera readout mode (by name) the user prefers for broadband filters (L, R, G, B, no filter): the readiness check warns when NINA's differs.</summary>
    public string? BroadbandReadoutMode { get; init; }
    /// <summary>The same for narrowband filters (Hα, [O III], [S II], dual-band).</summary>
    public string? NarrowbandReadoutMode { get; init; }
    /// <summary>How far one focuser step moves the focus, in microns (optional): tilt and curvature are then shown in microns too.</summary>
    public double? FocuserStepMicrons { get; init; }
    public GradingSensitivity GradingSensitivity { get; init; } = GradingSensitivity.Normal;
    /// <summary>The user's hard limits for this setup's subs, as chosen in the app (none by default): a sub over one is rejected.</summary>
    public GradingLimits GradingLimits { get; init; } = new();
    /// <summary>A sub during which the guide star was lost is rejected.</summary>
    public bool GradingLostStar { get; init; } = true;
    /// <summary>
    /// The grader's sanity rules (guiding against the image scale, eccentricity). Off until checked against graded subs;
    /// no tick in NINA yet: set in the rig's settings file.
    /// </summary>
    public bool GradingSanityRules { get; init; }
    /// <summary>
    /// Per NINA filter (by name): whether a colour camera's subs through it are graded per channel, Hα and [O III].
    /// Filters not listed are Auto (guessed from the name: NBZ, L-eXtreme, ALP-T, Duo, ...).
    /// </summary>
    public IReadOnlyDictionary<string, Analysis.DualBand.DualBandMode> DualBandFilters { get; init; } = new Dictionary<string, Analysis.DualBand.DualBandMode>();
    /// <summary>No filter wheel: the colour camera has a dual-band filter in front, so every light frame is graded per channel.</summary>
    public bool FixedDualBandFilter { get; init; }
    public bool WriteCullList { get; init; } = true;
    /// <summary>
    /// Where "Move rejected subs" puts them: a folder name or path, relative to each sub's own folder ({night},
    /// {target} and {filter} are filled in). Empty: a folder called "rejected" beside the subs.
    /// </summary>
    public string? RejectedFolderPattern { get; init; }
    public double? GuidingAlertArcsec { get; init; } = 2.0;
    /// <summary>Notify when the camera reaches its cooling set point.</summary>
    public bool NotifyCameraCooled { get; init; } = true;

    /// <summary>Push a notification when an autofocus run starts (tap to watch the curve).</summary>
    public bool NotifyAutofocus { get; init; } = true;

    /// <summary>Plans built on the phone may be added to this NINA's sequence or library.</summary>
    public bool AllowPlansFromApp { get; init; } = true;

    /// <summary>The phone may start the Advanced Sequence after loading a plan (off unless you tick it).</summary>
    public bool AllowStartFromApp { get; init; }
    /// <summary>At sunset, an Advanced Sequence that ran to its end last night is reset, ready to run again (never while one runs).</summary>
    public bool ResetSequenceAtDusk { get; init; }
    /// <summary>Saved loop progress is kept for the next night (off: it's only used to continue the same night).</summary>
    public bool CarryLoopProgress { get; init; }
    public IReadOnlyList<string> AllowedCommands { get; init; } = CommandProcessor.DefaultAllowed.ToList();
    public RigRole Role { get; init; } = RigRole.Main;
    /// <summary>Main rigs: the setup's display name (defaults to the NINA profile name).</summary>
    public string? SetupName { get; init; }
    /// <summary>Linked rigs: the rig id (NINA profile id) of the main rig whose mount this path rides on.</summary>
    public string? MainRigId { get; init; }

    /// <summary>The optional data switched off in these settings (see <see cref="DataFeatures"/>).</summary>
    public IReadOnlyList<string> DataOff() {
        var off = new List<string>();
        if (!SendSubReports) off.Add(DataFeatures.Frames);
        if (!UploadThumbnails) off.Add(DataFeatures.Thumbnails);
        if (!OpticsAnalysis) off.Add(DataFeatures.Optics);
        if (!LiveUpdates) off.Add(DataFeatures.Live);
        if (!LiveGuideGraph) off.Add(DataFeatures.Guiding);
        if (!ShareTargetScheduler) off.Add(DataFeatures.Scheduler);
        if (!AllowPlansFromApp) off.Add(DataFeatures.Sequence);
        if (!ShareResearchData) off.Add(DataFeatures.Research);
        return off;
    }

    /// <summary>Loads the rig's settings; a new rig starts from <paramref name="seedPath"/> (e.g. pre-rig settings) when present.</summary>
    public static RigSettings Load(string path, string? seedPath = null) {
        var factory = () => seedPath is not null && File.Exists(seedPath) ? SettingsFile.Load(seedPath, () => new RigSettings()) : new RigSettings();
        return SettingsFile.Load(path, factory).Normalized();
    }

    public void Save(string path) => SettingsFile.Save(path, this);

    public RigSettings Normalized() => this with {
        ThumbnailMaxDimension = Math.Clamp(ThumbnailMaxDimension, 256, 600),
        ThumbnailQuality = Math.Clamp(ThumbnailQuality, 50, 95),
        AllowedCommands = (AllowedCommands ?? []).Distinct().ToList(),
        SetupName = string.IsNullOrWhiteSpace(SetupName) ? null : SetupName.Trim(),
        GradingLimits = (GradingLimits ?? new GradingLimits()).Normalized(),
        MainRigId = Role == RigRole.Linked && !string.IsNullOrWhiteSpace(MainRigId) ? MainRigId : null
    };
}

internal static class SettingsFile {
    private static readonly JsonSerializerOptions Indented = new(NmJson.Options) { WriteIndented = true };

    public static T Load<T>(string path, Func<T> createDefault) where T : class {
        try {
            if (File.Exists(path) && NmJson.Deserialize<T>(File.ReadAllText(path)) is { } loaded) {
                return loaded;
            }
        } catch (Exception) {
            // Corrupt settings: keep a copy for support and fall back to defaults.
            try {
                File.Copy(path, path + ".corrupt", overwrite: true);
            } catch (IOException) {
            }
        }

        var created = createDefault();
        Save(path, created);
        return created;
    }

    public static void Save<T>(string path, T value) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Indented));
        File.Move(temporary, path, overwrite: true);
    }
}

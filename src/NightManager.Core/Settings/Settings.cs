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

    /// <summary>
    /// The local Wi-Fi link: phones on this PC's own network connect straight to it. Off until ticked. It listens only
    /// when this is true, the PC is paired and <see cref="RemoteObservatory"/> is off (<see cref="LocalLinkWanted"/>).
    /// Null only for a settings file from before the tick existed, until the plugin has decided it once for that PC
    /// (<see cref="WithLocalLinkDecided"/>): the link used to run without a tick, so a paired PC keeps it.
    /// </summary>
    public bool? LocalLinkEnabled { get; init; } = false;

    /// <summary>
    /// Let an Observatory Guard wake this PC: sends this PC's network card addresses (MAC and LAN addresses) to the
    /// server, which is how the Guard knows what to wake and watch. Off until ticked; a settings file from before the
    /// tick existed keeps what it had (they were always sent), see <see cref="Load"/>.
    /// </summary>
    public bool GuardWakeEnabled { get; init; }

    /// <summary>Whether the PC's network card addresses go to the server: for a Guard, or because the local link is on.</summary>
    public bool SendsPcNetwork(bool localLinkWanted) => GuardWakeEnabled || localLinkWanted;

    /// <summary>Whether the local link may listen at all: ticked, paired, not a remote site, and this rig not paused.</summary>
    public bool LocalLinkWanted(bool paired, bool rigEnabled = true) => LocalLinkEnabled == true && paired && !RemoteObservatory && rigEnabled;

    /// <summary>
    /// Decides the tick once for a file from before it existed: on when the PC is paired and not a remote site (the
    /// link was running there), otherwise off. A file that already has the tick, and a new one, are left as they are.
    /// </summary>
    public InstallationSettings WithLocalLinkDecided(bool paired) =>
        LocalLinkEnabled is null ? this with { LocalLinkEnabled = paired && !RemoteObservatory } : this;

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

    /// <summary>
    /// Loads this PC's settings. A file written before "Allow control from the app" (Syncthing) existed, or before it
    /// was off by default, has no such key or has the value its owner left: a missing key reads as it used to (on),
    /// so nobody who relied on it loses it. A new file gets the new default (off).
    /// </summary>
    public static InstallationSettings Load(string path) {
        var raw = SettingsFile.Raw(path);
        var loaded = SettingsFile.Load(path, () => new InstallationSettings());
        if (raw is not null && !SettingsFile.Has(SettingsFile.Child(raw, nameof(Syncthing)), nameof(SyncthingSettings.AllowRemoteControl))) {
            loaded = loaded with { Syncthing = (loaded.Syncthing ?? new SyncthingSettings()) with { AllowRemoteControl = true } };
        }
        // The Guard's tick: missing from a file that already existed reads as it used to be (the addresses were sent).
        if (raw is not null && !SettingsFile.Has(raw, nameof(GuardWakeEnabled))) {
            loaded = loaded with { GuardWakeEnabled = true };
        }
        // The local link's tick: missing from a file that already existed means "not decided yet" (see the property).
        if (raw is not null && !SettingsFile.Has(raw, nameof(LocalLinkEnabled))) {
            loaded = loaded with { LocalLinkEnabled = null };
        }
        return loaded.Normalized();
    }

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
    /// <summary>Syncthing's API key as the user gave it (pasted, or copied in by the options button). Empty: Syncthing isn't asked anything.</summary>
    public string ApiKey { get; init; } = string.Empty;
    /// <summary>
    /// Let the app pause / resume Syncthing and change the upload window. Off until ticked; a settings file from
    /// before that keeps what it had (see <see cref="InstallationSettings.Load"/>).
    /// </summary>
    public bool AllowRemoteControl { get; init; }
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
    /// <summary>
    /// 2 since remote actions became opt-in: on a new rig nothing the phone can do to NINA is allowed until ticked.
    /// A file of version 1 (or with no version) is from before and keeps what it allowed (<see cref="Load"/>).
    /// </summary>
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public bool Enabled { get; init; } = true;
    /// <summary>Send each sub's figures and grade. Off: alerts and the night's totals still work, but no list of subs.</summary>
    public bool SendSubReports { get; init; } = true;
    public bool UploadThumbnails { get; init; } = true;
    /// <summary>Long edge in pixels: 600 px (~30 KB) looks the same on a phone and keeps the cloud relay cheap.</summary>
    public int ThumbnailMaxDimension { get; init; } = 600;
    public int ThumbnailQuality { get; init; } = 78;
    /// <summary>Send file names (not paths) with frame metadata. Off = names are replaced by a frame number.</summary>
    public bool SendFileNames { get; init; } = true;
    /// <summary>
    /// NINA's warning and error log lines go into a failure report (flight recording). Off: no log line is kept for
    /// one or sent; the rest of the report (figures, events, devices) still goes. A settings file from before this
    /// switch reads as ticked.
    /// </summary>
    public bool SendNinaLogLines { get; init; } = true;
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

    /// <summary>Plans built on the phone may be added to this NINA's sequence or library. Off until ticked.</summary>
    public bool AllowPlansFromApp { get; init; }

    /// <summary>
    /// "Pause and finish from the phone": pause, resume, finish the night, and answering or acknowledging the
    /// sequence's own phone instructions (<see cref="Contracts.CommandTypes.PhoneControl"/>). Off until ticked; before this
    /// tick existed these were always allowed, so a settings file from then reads as ticked.
    /// </summary>
    public bool AllowPhoneControl { get; init; }

    /// <summary>
    /// This rig's settings came from before remote actions were opt-in and its owner has not yet been shown what the
    /// phone can still do here (<see cref="RemoteAccess.UpgradeNotice"/>). Cleared once shown.
    /// </summary>
    public bool UpgradeNoticeOwed { get; init; }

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

    /// <summary>What a rig allowed by default before remote actions were opt-in: used only for keys missing from an old file.</summary>
    internal static readonly IReadOnlyList<string> LegacyDefaultAllowed = [Contracts.CommandTypes.Ping, Contracts.CommandTypes.AbortSequence];

    /// <summary>
    /// Loads the rig's settings; a new rig starts from <paramref name="seedPath"/> (e.g. pre-rig settings) when present.
    /// <para>
    /// Remote actions are opt-in from schema 2. The file is written in full, so a choice and a default look the same
    /// in it; what can be told apart is a file from before (version 1 or none) and a new one:
    /// </para>
    /// <list type="bullet">
    /// <item>A file from before keeps every value it has. A key it lacks takes the default of its day (abort allowed,
    /// plans from the app on), never the new one. Pause, resume and finish, which had no tick then and always worked,
    /// are ticked. The owner is owed one notice of what the phone can do. It is saved as version 2.</item>
    /// <item>A new rig (no file, and no rig settings in the seed) gets the new defaults: nothing remote allowed.</item>
    /// </list>
    /// </summary>
    public static RigSettings Load(string path, string? seedPath = null) {
        // Looked at before deserialising: afterwards a missing key and a default can't be told apart.
        var raw = SettingsFile.Raw(path);
        if (raw is null && !File.Exists(path) && seedPath is not null && SettingsFile.Raw(seedPath) is { } seed && HasRigKeys(seed)) {
            raw = seed; // the first, single-rig build kept the rig's settings in the PC's file
        }
        var before = raw is not null && SettingsFile.Version(raw) < CurrentSchemaVersion;

        var factory = () => seedPath is not null && File.Exists(seedPath) ? SettingsFile.Load(seedPath, () => new RigSettings()) : new RigSettings();
        var loaded = SettingsFile.Load(path, factory);
        var upgraded = before ? loaded with {
            SchemaVersion = CurrentSchemaVersion,
            AllowedCommands = SettingsFile.Has(raw, nameof(AllowedCommands)) ? loaded.AllowedCommands : LegacyDefaultAllowed,
            AllowPlansFromApp = !SettingsFile.Has(raw, nameof(AllowPlansFromApp)) || loaded.AllowPlansFromApp,
            AllowPhoneControl = !SettingsFile.Has(raw, nameof(AllowPhoneControl)) || loaded.AllowPhoneControl,
            UpgradeNoticeOwed = true,
        } : loaded with { SchemaVersion = CurrentSchemaVersion }; // a seed that is only the PC's file carries its own version
        upgraded = upgraded.Normalized();
        if (before || loaded.SchemaVersion != CurrentSchemaVersion) {
            upgraded.Save(path);
        }
        return upgraded;
    }

    /// <summary>The PC's settings file holds rig settings too only when it comes from the first, single-rig build.</summary>
    private static bool HasRigKeys(System.Text.Json.Nodes.JsonObject raw) =>
        RigOnlyKeys.Any(key => SettingsFile.Has(raw, key));

    private static readonly IReadOnlyList<string> RigOnlyKeys = typeof(RigSettings).GetProperties().Select(p => p.Name)
        .Except(typeof(InstallationSettings).GetProperties().Select(p => p.Name), StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Everything the phone may ask of this rig that needs a tick, as command types: the ticked actions, plus pause,
    /// resume, finish and answers when <see cref="AllowPhoneControl"/> is on, plus the plan commands when
    /// <see cref="AllowPlansFromApp"/> is on. The command gate uses this, and it is what the server is told.
    /// </summary>
    public IReadOnlySet<string> EffectiveAllowedCommands() {
        var set = new HashSet<string>(AllowedCommands ?? [], StringComparer.Ordinal);
        if (AllowPhoneControl) set.UnionWith(Contracts.CommandTypes.PhoneControl); else set.ExceptWith(Contracts.CommandTypes.PhoneControl);
        if (AllowPlansFromApp) set.UnionWith(Contracts.CommandTypes.Plans); else set.ExceptWith(Contracts.CommandTypes.Plans);
        return set;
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

    /// <summary>The file as written, for telling a missing key from a default. Null when there is no file or it can't be read.</summary>
    public static System.Text.Json.Nodes.JsonObject? Raw(string path) {
        try {
            return File.Exists(path) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject : null;
        } catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>Whether the file has this property (names are matched as the reader does: any letter case).</summary>
    public static bool Has(System.Text.Json.Nodes.JsonObject? raw, string property) =>
        raw is not null && raw.Any(p => string.Equals(p.Key, property, StringComparison.OrdinalIgnoreCase) && p.Value is not null);

    public static System.Text.Json.Nodes.JsonObject? Child(System.Text.Json.Nodes.JsonObject? raw, string property) =>
        raw?.FirstOrDefault(p => string.Equals(p.Key, property, StringComparison.OrdinalIgnoreCase)).Value as System.Text.Json.Nodes.JsonObject;

    /// <summary>The file's schema version; a file without one is from the first builds (1).</summary>
    public static int Version(System.Text.Json.Nodes.JsonObject raw) {
        var node = raw.FirstOrDefault(p => string.Equals(p.Key, "schemaVersion", StringComparison.OrdinalIgnoreCase)).Value;
        try {
            return node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<int>(out var version) ? version : 1;
        } catch (Exception) {
            return 1;
        }
    }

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

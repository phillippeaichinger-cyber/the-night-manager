using NightManager.Core.Json;
using NightManager.Core.Sync;

namespace NightManager.Core.Startup;

/// <summary>
/// Written by the plugin inside each NINA every half minute (<c>rigs/&lt;profile id&gt;/heartbeat.json</c>): the
/// Launcher's watcher reads it to tell which process is which rig, whether the plugin is still alive and talking to
/// the server, and what the rig was doing the last time it could say (docs/RESTART-NINA.md).
/// </summary>
public sealed record NinaHeartbeat {
    public const string FileName = "heartbeat.json";

    public required string ProfileId { get; init; }
    public string? Name { get; init; }
    /// <summary>NINA's process id: how one of two NINA instances on a PC is told from the other.</summary>
    public int Pid { get; init; }
    public DateTimeOffset At { get; init; }
    /// <summary>When the server last answered this plugin; null: not since NINA started.</summary>
    public DateTimeOffset? ServerOkAt { get; init; }
    public bool SequenceRunning { get; init; }
    /// <summary>The loaded sequence's file, when it has one (what NINA is reopened with).</summary>
    public string? SequencePath { get; init; }
    /// <summary>The safety monitor's last word; null: none connected.</summary>
    public bool? Safe { get; init; }
    public DateTimeOffset? SafeAt { get; init; }
    /// <summary>Tonight's astronomical dawn: no sequence is resumed after it.</summary>
    public DateTimeOffset? NightEndsAt { get; init; }
    /// <summary>NINA closed in the normal way (the plugin's last beat): a missing process isn't a crash.</summary>
    public bool Closed { get; init; }

    public static string PathIn(string rigDirectory) => Path.Combine(rigDirectory, FileName);

    /// <summary>
    /// What the plugin writes as <see cref="ServerOkAt"/>. Off means off: with "Send data" switched off, or the
    /// credential revoked or never paired, the plugin isn't trying to reach the server, so null is written and the
    /// watcher doesn't read the rig as "not talking to the server" (and doesn't call the server for help every 20 s).
    /// </summary>
    public static DateTimeOffset? ServerOkFor(bool sendingOn, SyncState? state, DateTimeOffset? lastOk) =>
        sendingOn && state is not (SyncState.Unauthorized or SyncState.NotPaired) ? lastOk : null;

    public static NinaHeartbeat? Load(string rigDirectory) {
        try {
            var path = PathIn(rigDirectory);
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return NmJson.Deserialize<NinaHeartbeat>(reader.ReadToEnd());
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>Replaces the file in one step, so the watcher never reads half of it.</summary>
    public void Save(string rigDirectory) {
        Directory.CreateDirectory(rigDirectory);
        var path = PathIn(rigDirectory);
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temporary, NmJson.Serialize(this));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Every rig's heartbeat on this PC (<c>root\rigs\*\heartbeat.json</c>).</summary>
    public static IReadOnlyList<NinaHeartbeat> LoadAll(string root) {
        var rigs = Path.Combine(root, "rigs");
        if (!Directory.Exists(rigs)) return [];
        var found = new List<NinaHeartbeat>();
        foreach (var directory in Directory.GetDirectories(rigs)) {
            if (Load(directory) is { ProfileId.Length: > 0 } beat) found.Add(beat);
        }
        return found;
    }
}

/// <summary>What the plugin did with the sequence after a restart from the phone (<c>rigs/&lt;id&gt;/restart-result.json</c>).</summary>
public sealed record RestartResult {
    public const string FileName = "restart-result.json";

    public required string RestartId { get; init; }
    public bool Resumed { get; init; }
    public string? Message { get; init; }
    public DateTimeOffset At { get; init; }

    public static RestartResult? Load(string rigDirectory) {
        try {
            var path = Path.Combine(rigDirectory, FileName);
            return File.Exists(path) ? NmJson.Deserialize<RestartResult>(File.ReadAllText(path)) : null;
        } catch (Exception) {
            return null;
        }
    }

    public void Save(string rigDirectory) {
        Directory.CreateDirectory(rigDirectory);
        var path = Path.Combine(rigDirectory, FileName);
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temporary, NmJson.Serialize(this));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>One NINA process as Windows sees it.</summary>
public sealed record NinaProcess {
    public required int Pid { get; init; }
    /// <summary>From its command line (<c>--profileid</c>); null for a NINA opened by hand.</summary>
    public string? ProfileId { get; init; }
    /// <summary>Its window answers Windows (false: "Not responding").</summary>
    public bool Responding { get; init; } = true;
}

/// <summary>What the watcher needs from Windows, on top of what the Launcher already uses.</summary>
public interface INinaProcessHost : ILauncherHost {
    /// <summary>Every NINA.exe running now.</summary>
    IReadOnlyList<NinaProcess> Processes();
    /// <summary>Asks this one process to close the way its window's close button does. False: it has no window to ask.</summary>
    bool RequestClose(int pid);
    /// <summary>Ends this one process at once, without asking it. False: Windows refused.</summary>
    bool Kill(int pid);
}

public static class WatchStates {
    /// <summary>Running, answering Windows, the plugin alive and talking to the server.</summary>
    public const string Healthy = "healthy";
    /// <summary>NINA's window doesn't answer Windows.</summary>
    public const string NotResponding = "notResponding";
    /// <summary>NINA runs but its plugin has stopped writing its heartbeat.</summary>
    public const string Silent = "silent";
    /// <summary>The plugin is alive but the server hasn't answered it for a while (often the internet, not NINA).</summary>
    public const string NoServer = "noServer";
    /// <summary>The process is gone and NINA never said it was closing.</summary>
    public const string Crashed = "crashed";
    /// <summary>NINA was closed normally.</summary>
    public const string Closed = "closed";

    /// <summary>The states in which the watcher asks the server whether someone wants NINA restarted.</summary>
    public static bool NeedsHelp(string state) => state is NotResponding or Silent or NoServer or Crashed;
}

/// <summary>One rig as the watcher sees it.</summary>
public sealed record InstanceHealth {
    public required string ProfileId { get; init; }
    public string? Name { get; init; }
    public required string State { get; init; }
    public int? Pid { get; init; }
    public bool SequenceRunning { get; init; }
}

/// <summary>
/// Tells each rig's state from the plugin's heartbeat file and the process list. Pure: no Windows calls here.
/// </summary>
public static class NinaHealth {
    /// <summary>The plugin writes every 30 s; three missed beats is silence.</summary>
    public static readonly TimeSpan HeartbeatStale = TimeSpan.FromSeconds(100);
    /// <summary>An idle plugin checks in every two minutes at the slowest; this long (three missed) without an answer is "not talking to the server".</summary>
    public static readonly TimeSpan ServerStale = TimeSpan.FromMinutes(6);
    /// <summary>A crash older than this is yesterday's news: nobody is asked about it any more.</summary>
    public static readonly TimeSpan CrashRelevant = TimeSpan.FromHours(14);

    /// <param name="notRespondingSince">When each process was first seen not answering (pid → time), kept by the caller.</param>
    public static IReadOnlyList<InstanceHealth> Evaluate(IReadOnlyList<NinaHeartbeat> heartbeats, IReadOnlyList<NinaProcess> processes,
        DateTimeOffset now, DateTimeOffset bootedAt, IReadOnlyDictionary<int, DateTimeOffset>? notRespondingSince = null) {
        var result = new List<InstanceHealth>();
        foreach (var beat in heartbeats) {
            var process = ProcessOf(beat, processes);
            string state;
            if (process is null) {
                // Not running. A crash only when the plugin never said goodbye, since this boot, and recently.
                if (beat.Closed || beat.At < bootedAt || now - beat.At > CrashRelevant) continue;
                state = WatchStates.Crashed;
            } else if (!process.Responding && (notRespondingSince is null || !notRespondingSince.TryGetValue(process.Pid, out var since) || now - since >= TimeSpan.FromSeconds(20))) {
                state = WatchStates.NotResponding;
            } else if (process.Pid == beat.Pid && now - beat.At > HeartbeatStale) {
                state = WatchStates.Silent;
            } else if (process.Pid != beat.Pid) {
                // A new NINA whose plugin hasn't written yet (it is still starting): give it the benefit of the doubt.
                state = WatchStates.Healthy;
            } else if (beat.ServerOkAt is { } ok ? now - ok > ServerStale : false) {
                state = WatchStates.NoServer;
            } else {
                state = WatchStates.Healthy;
            }
            result.Add(new InstanceHealth {
                ProfileId = beat.ProfileId, Name = beat.Name, State = state, Pid = process?.Pid,
                SequenceRunning = beat.SequenceRunning && process is not null && process.Pid == beat.Pid,
            });
        }
        return result;
    }

    /// <summary>
    /// The one process that is this rig's NINA: the pid its plugin wrote, else the one opened with its profile id.
    /// Never a guess: with two NINA instances on a PC the wrong one must not be touched.
    /// </summary>
    public static NinaProcess? ProcessOf(NinaHeartbeat? beat, IReadOnlyList<NinaProcess> processes, string? profileId = null) {
        var id = beat?.ProfileId ?? profileId;
        if (beat is not null && processes.FirstOrDefault(p => p.Pid == beat.Pid) is { } byPid
            && (byPid.ProfileId is null || string.Equals(byPid.ProfileId, id, StringComparison.OrdinalIgnoreCase))) {
            return byPid;
        }
        var byProfile = processes.Where(p => p.ProfileId is not null && string.Equals(p.ProfileId, id, StringComparison.OrdinalIgnoreCase)).ToList();
        return byProfile.Count == 1 ? byProfile[0] : null;
    }
}

/// <summary>A restart someone asked for on the phone, as the server hands it to the watcher.</summary>
public sealed record RestartRequest {
    public required string Id { get; init; }
    public required string ProfileId { get; init; }
    /// <summary>The second, separate confirmation: NINA didn't close when asked, end it anyway.</summary>
    public bool Force { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

public static class RestartPhases {
    public const string Closing = "closing";
    public const string NotClosing = "notClosing";
    public const string Closed = "closed";
    public const string Starting = "starting";
    public const string PluginBack = "pluginBack";
    public const string Resumed = "resumed";
    public const string NotResumed = "notResumed";
    public const string Failed = "failed";
    public const string Refused = "refused";

    public static bool IsFinal(string phase) => phase is Resumed or NotResumed or Failed or Refused;
}

/// <summary>One step of a restart, sent to the server for the app to show.</summary>
public sealed record RestartProgress {
    public required string Id { get; init; }
    public required string ProfileId { get; init; }
    public required string Phase { get; init; }
    public string? Message { get; init; }
}

/// <summary>The watcher's check-in (<c>POST /v2/launcher/watch</c>): only sent when something is wrong or asked.</summary>
public sealed record WatchReport {
    public string WatcherVersion { get; init; } = string.Empty;
    public bool AllowRestart { get; init; }
    public IReadOnlyList<InstanceHealth> Instances { get; init; } = [];
    public RestartProgress? Restart { get; init; }
}

public sealed record WatchResponse {
    public RestartRequest? Request { get; init; }
}

using NightManager.Core.Logging;
using NightManager.Core.Sequencing;

namespace NightManager.Core.Startup;

/// <summary>
/// Closes one NINA instance and opens it again with the same profile, because someone asked from the phone
/// (docs/RESTART-NINA.md has the rules). Never runs by itself: only for a request the server handed over, once.
/// <list type="number">
/// <item>NINA is asked to close the normal way, and given time.</item>
/// <item>If it doesn't, nothing more happens until a second, separate "force close" arrives for the same request.</item>
/// <item>NINA is started with <c>--profileid</c> and the sequence file it had. The sequence is never started from
/// here: where resuming is allowed, a note is left and the plugin starts it after checking the safety monitor.</item>
/// </list>
/// Only the process that belongs to the rig asked for is touched (twin rigs run two NINA instances on one PC).
/// </summary>
public sealed class NinaRestarter {
    /// <summary>How long a NINA that answers Windows gets to close (it disconnects its equipment first).</summary>
    public static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(120);
    /// <summary>A NINA that doesn't answer Windows gets less: it's unlikely to hear the request at all.</summary>
    public static readonly TimeSpan CloseWaitHung = TimeSpan.FromSeconds(45);
    /// <summary>How long the "force close" offer stays open before the request is dropped and NINA left alone.</summary>
    public static readonly TimeSpan ForceWait = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PluginWait = TimeSpan.FromMinutes(4);
    public static readonly TimeSpan ResumeWait = TimeSpan.FromMinutes(8);
    /// <summary>The safety monitor's last word counts when it was said this close to the plugin's last heartbeat.</summary>
    public static readonly TimeSpan SafetyFresh = TimeSpan.FromMinutes(15);

    private readonly INinaProcessHost host;
    private readonly string root;
    private readonly INmLog log;

    public NinaRestarter(INinaProcessHost host, string root, INmLog? log = null) {
        this.host = host;
        this.root = root;
        this.log = log ?? NullLog.Instance;
    }

    public sealed record Inputs {
        public required RestartRequest Request { get; init; }
        public required LauncherSettings Settings { get; init; }
        public required StartupInventory Inventory { get; init; }
    }

    /// <summary>Whether the sequence is started again after the restart, and when not, why not (said in the app).</summary>
    public sealed record ResumeDecision(bool Resume, string? SequencePath, string? Why);

    /// <summary>
    /// The same conditions the Startup feature uses for a mid-night restart, plus safety: the sequence was running at
    /// the plugin's last word, it has a file, this PC allows starting it from the app, it's still before dawn, and the
    /// safety monitor didn't say unsafe. (The plugin checks the safety monitor again, live, before it starts anything.)
    /// </summary>
    public static ResumeDecision DecideResume(NinaHeartbeat? beat, bool startAllowed, DateTimeOffset now, Func<string, bool>? fileExists = null) {
        var exists = fileExists ?? File.Exists;
        var path = beat?.SequencePath is { Length: > 0 } p && exists(p) ? p : null;
        if (beat is null) return new(false, null, "The plugin left no record of what NINA was doing, so no sequence was started.");
        if (!beat.SequenceRunning) return new(false, path, "No sequence was running, so none was started.");
        if (path is null) return new(false, null, "The sequence that was running isn't saved as a file, so NINA can't load it again. Load and start it in NINA.");
        if (!startAllowed) return new(false, path, "The sequence is loaded but not started: \"Allow starting the sequence from the app\" is off in NINA on this PC.");
        if (beat.NightEndsAt is not { } dawn) return new(false, path, "The sequence is loaded but not started: the end of tonight's darkness isn't known.");
        if (now >= dawn) return new(false, path, "The sequence is loaded but not started: the night is over.");
        if (beat.Safe == false && beat.SafeAt is { } at && beat.At - at <= SafetyFresh) {
            return new(false, path, "The sequence is loaded but not started: the safety monitor said unsafe.");
        }
        return new(true, path, null);
    }

    /// <param name="report">Sends a step to the server; its answer is the request as the server has it now (force may have arrived).</param>
    public async Task<RestartProgress> RunAsync(Inputs input, Func<RestartProgress, CancellationToken, Task<RestartRequest?>> report, CancellationToken token) {
        var request = input.Request;
        var id = request.ProfileId;
        RestartProgress Step(string phase, string? message = null) => new() { Id = request.Id, ProfileId = id, Phase = phase, Message = global::NightManager.Core.Privacy.PathScrubber.Scrub(message) }; // no folder of this PC in what is sent
        async Task<RestartProgress> Final(string phase, string message) {
            var step = Step(phase, message);
            log.Info($"Restart {request.Id}: {phase}: {message}");
            await report(step, token);
            return step;
        }

        if (!input.Settings.AllowRestart) {
            return await Final(RestartPhases.Refused, "Restarting NINA from the app is off on this PC. Tick it in NINA: Options → Plugins → The Night Manager → Startup.");
        }
        if (request.ExpiresAt is { } expires && host.Now > expires) {
            return await Final(RestartPhases.Refused, "The request reached the PC too late and was dropped. Nothing was closed.");
        }
        if (!input.Inventory.NinaFound) {
            // Never close what can't be opened again.
            return await Final(RestartPhases.Refused, "NINA wasn't found where the plugin's Startup page says it is, so it couldn't be opened again. Nothing was closed.");
        }
        var profile = input.Inventory.Profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (profile is null) {
            return await Final(RestartPhases.Refused, "That rig's NINA profile isn't on this PC. Nothing was closed.");
        }

        var rigDirectory = Path.Combine(root, "rigs", id);
        var beat = NinaHeartbeat.Load(rigDirectory);
        var processes = host.Processes();
        var process = NinaHealth.ProcessOf(beat, processes, id);
        if (process is null && processes.Any(p => p.ProfileId is null)) {
            return await Final(RestartPhases.Refused, "A NINA that was opened by hand is running, and it can't be told which rig it belongs to. Nothing was closed.");
        }

        if (process is not null) {
            var pid = process.Pid;
            log.Info($"Restart {request.Id}: asking NINA ({profile.Name}, process {pid}) to close.");
            var asked = host.RequestClose(pid);
            await report(Step(RestartPhases.Closing), token);
            var gone = asked && await WaitGoneAsync(pid, process.Responding ? CloseWait : CloseWaitHung, token);
            if (!gone) {
                gone = await WaitForForceAsync(request, pid, report, Step, token);
                if (!gone) {
                    return await Final(RestartPhases.Failed, Alive(pid)
                        ? "NINA didn't close and nobody chose to force it, so it was left as it is."
                        : "NINA couldn't be closed.");
                }
            }
            await report(Step(RestartPhases.Closed), token);
            // Drivers and COM servers let go of the equipment a moment after the process ends.
            await host.Delay(TimeSpan.FromSeconds(5), token);
        } else {
            await report(Step(RestartPhases.Closed, "NINA wasn't running."), token);
        }

        var allowed = input.Inventory.SequenceStartAllowed.Contains(id, StringComparer.OrdinalIgnoreCase);
        var resume = DecideResume(beat, allowed, host.Now);
        List<string> arguments = ["--profileid", id];
        if (resume.SequencePath is { } sequence) arguments.AddRange(["--sequencefile", sequence]);
        TryDelete(Path.Combine(rigDirectory, RestartResult.FileName));
        if (resume.Resume) {
            try {
                // Never "--runsequence": the plugin puts the loop progress back, checks the safety monitor, then starts.
                SequenceProgressStore.WriteStartAfterRestore(rigDirectory,
                    new StartAfterRestore { SequencePath = resume.SequencePath!, At = host.Now, Resuming = true, RestartId = request.Id });
            } catch (Exception ex) {
                resume = new(false, resume.SequencePath, $"The sequence is loaded but not started: the note for the plugin couldn't be written ({Privacy.PathScrubber.Scrub(ex.Message)}).");
            }
        }

        var startedAt = host.Now;
        log.Info($"Restart {request.Id}: starting NINA with {profile.Name}: {LaunchPlanner.CommandLine(arguments)}");
        await report(Step(RestartPhases.Starting), token);
        if (!host.Start(input.Inventory.NinaPath, arguments)) {
            return await Final(RestartPhases.Failed, "NINA was closed, but Windows couldn't start it again.");
        }

        var oldPid = beat?.Pid ?? 0;
        var deadline = host.Now + PluginWait;
        var back = false;
        while (host.Now < deadline) {
            await host.Delay(TimeSpan.FromSeconds(5), token);
            var now = NinaHeartbeat.Load(rigDirectory);
            var running = host.Processes();
            if (host.Now - startedAt >= TimeSpan.FromSeconds(20) && NinaHealth.ProcessOf(now, running, id) is null && !running.Any(p => p.ProfileId is null)) {
                return await Final(RestartPhases.Failed, "NINA started but closed again straight away.");
            }
            if (now is { Closed: false } fresh && fresh.At >= startedAt && (fresh.Pid != oldPid || process is null) && running.Any(p => p.Pid == fresh.Pid)) {
                back = true;
                break;
            }
        }
        if (!back) {
            return await Final(RestartPhases.Failed, "NINA was started, but the Night Manager plugin hasn't come back yet. Look at the PC.");
        }
        await report(Step(RestartPhases.PluginBack), token);
        if (!resume.Resume) {
            return await Final(RestartPhases.NotResumed, resume.Why ?? "The sequence wasn't started.");
        }

        deadline = host.Now + ResumeWait;
        while (host.Now < deadline) {
            await host.Delay(TimeSpan.FromSeconds(5), token);
            if (RestartResult.Load(rigDirectory) is { } result && result.RestartId == request.Id) {
                return await Final(result.Resumed ? RestartPhases.Resumed : RestartPhases.NotResumed,
                    result.Message ?? (result.Resumed ? "The sequence is running again." : "The sequence wasn't started."));
            }
        }
        return await Final(RestartPhases.NotResumed, "NINA is back, but the plugin didn't say whether the sequence started. Look at the app's status for this rig.");
    }

    private bool Alive(int pid) => host.Processes().Any(p => p.Pid == pid);

    private async Task<bool> WaitGoneAsync(int pid, TimeSpan wait, CancellationToken token) {
        var deadline = host.Now + wait;
        while (host.Now < deadline) {
            await host.Delay(TimeSpan.FromSeconds(2), token);
            if (!Alive(pid)) return true;
        }
        return !Alive(pid);
    }

    /// <summary>
    /// NINA didn't close. Says so, then waits for the user's second, separate confirmation for this same request. Only
    /// then is the process ended. If NINA closes by itself meanwhile (someone answered its question), that will do.
    /// </summary>
    private async Task<bool> WaitForForceAsync(RestartRequest request, int pid, Func<RestartProgress, CancellationToken, Task<RestartRequest?>> report,
        Func<string, string?, RestartProgress> step, CancellationToken token) {
        log.Warning($"Restart {request.Id}: NINA (process {pid}) didn't close when asked.");
        var waiting = step(RestartPhases.NotClosing, "NINA didn't close when asked. It may be frozen, or asking a question on its own screen.");
        var deadline = host.Now + ForceWait;
        while (host.Now < deadline) {
            var current = await report(waiting, token);
            if (!Alive(pid)) return true;
            if (current is { Force: true } forced && forced.Id == request.Id) {
                log.Warning($"Restart {request.Id}: force close confirmed on the phone; ending process {pid}.");
                if (!host.Kill(pid)) return false;
                return await WaitGoneAsync(pid, TimeSpan.FromSeconds(20), token);
            }
            await host.Delay(TimeSpan.FromSeconds(5), token);
        }
        return !Alive(pid);
    }

    private static void TryDelete(string path) {
        try {
            if (File.Exists(path)) File.Delete(path);
        } catch (Exception) {
        }
    }
}

/// <summary>
/// The plugin's half of the safety rule after a restart from the phone: with a safety monitor chosen in the NINA
/// profile, the sequence is started only once that monitor is connected and says safe.
/// </summary>
public static class RestartResume {
    public enum Verdict {
        /// <summary>Start the sequence.</summary>
        Start,
        /// <summary>The safety monitor isn't connected yet: connect it (it moves nothing), then ask again.</summary>
        ConnectSafetyFirst,
        /// <summary>Don't start it.</summary>
        Refuse,
    }

    public static (Verdict Verdict, string? Why) Decide(bool safetyChosen, bool connected, bool? isSafe, bool connectTried) {
        if (!safetyChosen && !connected) return (Verdict.Start, null);
        if (connected) {
            return isSafe == true ? (Verdict.Start, null)
                : (Verdict.Refuse, isSafe == false
                    ? "NINA is back with the sequence loaded, but it wasn't started: the safety monitor says unsafe. Start it from the app when it's safe."
                    : "NINA is back with the sequence loaded, but it wasn't started: the safety monitor gave no reading.");
        }
        return connectTried
            ? (Verdict.Refuse, "NINA is back with the sequence loaded, but it wasn't started: the safety monitor couldn't be connected, so there is no telling whether it's safe.")
            : (Verdict.ConnectSafetyFirst, null);
    }
}

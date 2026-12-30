using NightManager.Core.Contracts;
using NightManager.Core.Plans;
using NightManager.Core.Readiness;
using NightManager.Core.Sequencing;
using NightManager.Core.Startup;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using System.Diagnostics;
using System.IO;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The plugin's side of three things:
    /// <list type="bullet">
    /// <item>Restart NINA from the phone (docs/RESTART-NINA.md): the heartbeat file the Launcher's watcher reads, passing
    /// a request on while NINA still listens, and starting the sequence again afterwards, only when it's safe.</item>
    /// <item>The owner's plan (docs/PRO-GATES.md §6): the flags from each ingest answer, kept on disk, applied to commands
    /// sent straight from a phone, to loop progress and the dusk reset, and to the port list in the live state.</item>
    /// <item>"Pause after this sub" and "Skip this target".</item>
    /// </list>
    /// </summary>
    public sealed partial class NightManagerService {
        private static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan SafetyConnectWait = TimeSpan.FromSeconds(60);

        private readonly DateTimeOffset processStartedAt = DateTimeOffset.UtcNow;
        private PlanFeatures planFeatures = PlanFeatures.Unknown;
        private DateTimeOffset lastHeartbeat = DateTimeOffset.MinValue;
        private DateTimeOffset? serverOkAt;
        private TimeSpan? clockOffset;
        private bool? lastSafe;
        private DateTimeOffset? lastSafeAt;
        private DateTimeOffset lastWatcherCheck = DateTimeOffset.MinValue;
        private Task<bool> safetyConnect;
        private DateTimeOffset safetyConnectStarted;

        private string FeaturesPath => Path.Combine(RootDirectory, PlanFeatures.FileName);

        /// <summary>The owner's plan as last heard (every flag counts as included until the server says otherwise).</summary>
        public PlanFeatures PlanFeatures => planFeatures;

        private void StartPlanFeatures() {
            planFeatures = PlanFeatures.Load(FeaturesPath);
            if (commands is not null) commands.PlanRefusal = command => PlanGate.RefusalForLocal(command, planFeatures);
        }

        /// <summary>
        /// The account changed: limits for a sub are set in the old account's app, so they go. The grading choices made
        /// in NINA's options stay.
        /// </summary>
        private void ForgetGradingLimits() {
            try {
                if (Settings is { GradingLimits.IsEmpty: false }) {
                    Settings = Settings with { GradingLimits = new() };
                    Settings.Save(SettingsPath);
                }
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Could not remove the old account's limits from the settings file: {ex.Message}");
            }
            lock (analysisGate) {
                if (grader is not null) grader.Limits = Settings.GradingLimits;
            }
        }

        /// <summary>Every ingest answer: the plan flags (saved when they change), and how far the PC's clock is from the server's.</summary>
        private void NoteServerAnswer(IngestResponse answer) {
            var now = DateTimeOffset.UtcNow;
            serverOkAt = now;
            if (answer.ServerTime is { } server) clockOffset = now - server;
            if (answer.Features is not { } flags) return;
            // The account changed (here or in another NINA) and this instance hasn't followed yet: these are the old account's.
            if (account?.RigIsBehind(dataDirectory) == true) return;
            var before = planFeatures;
            var after = before.With(flags, now);
            planFeatures = after;
            // Written when a flag changes, and once a day so the file says the flags are still current.
            if (!after.SameFlags(before) || before.ReceivedAt is not { } at || now - at > TimeSpan.FromHours(24)) {
                try {
                    after.Save(FeaturesPath);
                } catch (Exception ex) {
                    NinaLog.Instance.Debug($"Plan flags not saved: {ex.Message}");
                }
                if (!after.SameFlags(before)) {
                    NinaLog.Instance.Info("Plan: " + string.Join(", ", after.Flags.OrderBy(f => f.Key).Select(f => $"{f.Key} {(f.Value ? "on" : "off")}")));
                    PushSnapshot();
                }
            }
        }

        // MARK: Heartbeat for the Launcher's watcher

        /// <summary>First thing each tick, before anything that waits for NINA's own thread: a frozen NINA stops the beat.</summary>
        private void TickHeartbeat(DateTimeOffset now) {
            if (lastSnapshot?.Safety is { Connected: true, IsSafe: { } safe }) {
                lastSafe = safe;
                lastSafeAt = now;
            }
            if (now - lastHeartbeat < HeartbeatEvery || dataDirectory is null) return;
            lastHeartbeat = now;
            WriteHeartbeat(now, closed: false);
            if (now - lastWatcherCheck >= TimeSpan.FromMinutes(launcherUpdatePending ? 1 : 5)) {
                lastWatcherCheck = now;
                if (launcherUpdatePending) ApplyLauncher();
                EnsureWatcher();
            }
        }

        private void WriteHeartbeat(DateTimeOffset now, bool closed) {
            try {
                string path;
                lock (progressGate) path = progressPath;
                new NinaHeartbeat {
                    ProfileId = RigId, Name = RigName, Pid = Environment.ProcessId, At = now, ServerOkAt = NinaHeartbeat.ServerOkFor(Settings.Enabled, sync?.Status.State, serverOkAt ?? sync?.Status.LastSuccess),
                    SequenceRunning = !closed && sequenceState.Running, SequencePath = path,
                    Safe = lastSafe, SafeAt = lastSafeAt,
                    NightEndsAt = nightState?.AstronomicalDawn ?? nightState?.NauticalDawn ?? nightState?.Sunrise,
                    Closed = closed,
                }.Save(dataDirectory);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Heartbeat not written: {ex.Message}");
            }
        }

        /// <summary>NINA is closing the normal way: the watcher must not take the missing process for a crash.</summary>
        private void StopHeartbeat() {
            if (dataDirectory is not null) WriteHeartbeat(DateTimeOffset.UtcNow, closed: true);
        }

        /// <summary>Starts the Launcher's watcher when restarting from the app is allowed on this PC and it isn't running.</summary>
        private void EnsureWatcher() {
            try {
                if (!LauncherSettings.AllowRestart || !File.Exists(LauncherExe)) return;
                if (Process.GetProcessesByName(Path.GetFileNameWithoutExtension(LauncherExeName)).Length > 0) return;
                Process.Start(new ProcessStartInfo(LauncherExe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = LauncherDirectory, ArgumentList = { "--watch" } });
                NinaLog.Instance.Info("Startup: the Launcher's watcher was started (restart NINA from the app).");
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Startup: the watcher couldn't be started: {ex.Message}");
            }
        }

        /// <summary>
        /// A restart request reached NINA because NINA is still listening. The plugin restarts nothing: it tells the
        /// watcher to ask the server now, and the watcher follows the rules.
        /// </summary>
        private string RelayRestartRequest() {
            if (!LauncherSettings.AllowRestart) {
                throw new InvalidOperationException("Restarting NINA from the app is off on this PC. Tick it in NINA: Options → Plugins → The Night Manager → Startup.");
            }
            EnsureWatcher();
            if (Process.GetProcessesByName(Path.GetFileNameWithoutExtension(LauncherExeName)).Length == 0) {
                throw new InvalidOperationException("The Night Manager Launcher isn't running on this PC, so NINA can't be restarted from here.");
            }
            Directory.CreateDirectory(LauncherDirectory);
            File.WriteAllText(Path.Combine(LauncherDirectory, NinaWatcher.WakeFileName), DateTimeOffset.UtcNow.ToString("O"));
            return "Passed to the Launcher on the PC.";
        }

        // MARK: After a restart from the phone

        /// <summary>
        /// The safety rule before the sequence is started again: true = start it, false = don't (the reason has been
        /// written for the Launcher), null = the safety monitor is still connecting, ask again next tick.
        /// </summary>
        private bool? SafeToResumeAfterRestart(StartAfterRestore note, DateTimeOffset now) {
            var info = safety.GetInfo();
            var chosen = IsChosen(profiles.ActiveProfile?.SafetyMonitorSettings?.Id);
            var tried = safetyConnect is not null && (safetyConnect.IsCompleted || now - safetyConnectStarted > SafetyConnectWait);
            var (verdict, why) = RestartResume.Decide(chosen, info?.Connected == true, info?.Connected == true ? info.IsSafe : null, tried);
            switch (verdict) {
                case RestartResume.Verdict.Start:
                    return true;
                case RestartResume.Verdict.ConnectSafetyFirst:
                    if (safetyConnect is null) {
                        safetyConnectStarted = now;
                        NinaLog.Instance.Info("Restart: connecting the safety monitor before the sequence is started again.");
                        safetyConnect = Task.Run(async () => {
                            try { return await safety.Connect().ConfigureAwait(false); } catch (Exception) { return false; }
                        });
                    }
                    return null;
                default:
                    NinaLog.Instance.Warning("Restart: " + why);
                    WriteRestartResult(note, resumed: false, why);
                    Enqueue(Event("sequence.notRestarted", Severity.Warning, "Sequence not started after the restart", why));
                    return false;
            }
        }

        private void WriteRestartResult(StartAfterRestore note, bool resumed, string message) {
            if (note?.RestartId is not { } id) return;
            try {
                new RestartResult { RestartId = id, Resumed = resumed, Message = NightManager.Core.Privacy.PathScrubber.Scrub(message), At = DateTimeOffset.UtcNow }.Save(dataDirectory);
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Restart: the outcome couldn't be written for the Launcher: {ex.Message}");
            }
        }

        // MARK: Gentler sequence commands

        /// <summary>The target block (NINA's own Deep Sky Object instruction set) the running instruction sits in.</summary>
        private IDeepSkyObjectContainer RunningTarget() {
            if (!SequencerReady() || !sequence.IsAdvancedSequenceRunning()) return null;
            foreach (var item in sequence.GetAdvancedSequencerCurrentRunningItems() ?? []) {
                var depth = 0;
                for (var c = item as ISequenceContainer ?? item?.Parent; c is not null && depth < 32; c = c.Parent, depth++) {
                    if (c is IDeepSkyObjectContainer target) return target;
                }
            }
            return null;
        }

        /// <summary>
        /// "Skip this target": NINA's own Skip on the running target block, the same as its skip button in the Advanced
        /// Sequencer. The sub in progress is abandoned, the block's remaining instructions don't run, and the sequence
        /// carries on with what comes after the block.
        /// </summary>
        private string SkipTargetFromPhone() {
            var name = OnUi(() => {
                if (!sequence.IsAdvancedSequenceRunning()) {
                    throw new InvalidOperationException("No sequence is running, so there is no target to skip.");
                }
                var target = RunningTarget() ?? throw new InvalidOperationException(
                    "The sequence isn't inside one of NINA's own target blocks right now, so there is nothing to skip. Target Scheduler chooses its targets itself: change its plan instead.");
                var title = target.Target?.TargetName is { Length: > 0 } t ? t : target.Name;
                target.Skip();
                return title;
            });
            Enqueue(Event("sequence.targetSkipped", Severity.Info, "Target skipped from the phone", name));
            PushSnapshot();
            return $"Skipping {name}. The sub in progress is dropped and the sequence moves on to what comes next.";
        }

        /// <summary>Whether the running sequence has the "Pause from my phone" trigger armed, and a target block to skip.</summary>
        private PhoneState WithGentleControls(PhoneState state) {
            try {
                if (sequenceState?.Running != true) return state;
                return state with { PauseAfterSub = armedPauseTrigger ? true : null, CanSkipTarget = canSkipTarget ? true : null };
            } catch (Exception) {
                return state;
            }
        }

        private bool armedPauseTrigger;
        private bool canSkipTarget;

        /// <summary>Once a tick, on NINA's thread: is there a pause trigger on the running containers, and a target to skip?</summary>
        private void TickGentleControls() {
            if (sequenceState?.Running != true || !SequencerReady()) {
                armedPauseTrigger = false;
                canSkipTarget = false;
                return;
            }
            (armedPauseTrigger, canSkipTarget) = OnUi(() => {
                var paused = false;
                foreach (var item in sequence.GetAdvancedSequencerCurrentRunningItems() ?? []) {
                    var depth = 0;
                    for (var c = item as ISequenceContainer ?? item?.Parent; c is not null && depth < 32 && !paused; c = c.Parent, depth++) {
                        paused = c is NINA.Sequencer.Trigger.ITriggerable t && (t.GetTriggersSnapshot() ?? []).Any(x =>
                            x is Sequencer.PauseFromPhoneTrigger && x.Status != NINA.Core.Enum.SequenceEntityStatus.DISABLED);
                    }
                }
                return (paused, RunningTarget() is not null);
            });
        }

        // MARK: Windows checks (docs/WINDOWS-CHECKS.md)

        private readonly IWindowsFactsReader windowsFacts = new WindowsFactsReader();

        /// <summary>What Windows says, with the clock's offset from the server. Never throws: unreadable values stay null.</summary>
        private IReadOnlyList<ReadinessItem> WindowsFindings(string phase, DateTimeOffset now) {
            if (phase == ReadinessPhases.AfterPowerUp) return [];
            try {
                var night = nightState;
                var dusk = night?.Sunset is null ? (DateTimeOffset?)null : PlannedStart(night);
                var dawn = night?.AstronomicalDawn ?? night?.NauticalDawn ?? night?.Sunrise;
                // Asked after dark: what is left of tonight.
                if (dusk is { } d && dawn is { } e && now > d && now < e) dusk = now;
                return WindowsChecks.Evaluate(new WindowsCheckInput {
                    Facts = windowsFacts.Read() with { ClockOffset = clockOffset },
                    DarkStart = dusk, DarkEnd = dawn, PcUtcOffset = TimeZoneInfo.Local.GetUtcOffset(now),
                });
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Windows checks failed: {ex.Message}");
                return [];
            }
        }
    }
}

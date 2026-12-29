using NightManager.Core.Contracts;
using NightManager.Core.Sequencing;
using NINA.Sequencer.Container;
using System.IO;
using System.Runtime.CompilerServices;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The loaded Advanced Sequence across nights and restarts (docs/CONTROL.md, "Sequence progress"):
    /// <list type="bullet">
    /// <item>Reset sequence from the app, and "Reset the sequence at dusk when it finished last night".</item>
    /// <item>"Sequence file changed": the file NINA loaded changed on disk afterwards (edited from the phone or another PC).</item>
    /// <item>Loop progress saved as the sequence runs and put back when the sequence is loaded again after NINA restarted
    /// (the same night, or the next with "Carry loop progress over to the next night"). After a mid-night restart the
    /// Launcher starts NINA without "--runsequence" and leaves a note; the sequence is started here once the progress
    /// is back.</item>
    /// </list>
    /// What to restore is decided in the Core (SequenceProgressPlanner); this is the glue.
    /// </summary>
    public sealed partial class NightManagerService {
        /// <summary>How long after NINA opens the Launcher's sequence may take to appear before it's started anyway.</summary>
        private static readonly TimeSpan StartAfterRestoreWait = TimeSpan.FromMinutes(4);

        private readonly object progressGate = new();
        private readonly SequenceFileWatch sequenceFileWatch = new();
        private WeakReference<ISequenceRootContainer> progressRoot;
        private string progressPath;
        private string progressHash;
        private DateTimeOffset? progressFileWrittenAt;
        private SavedSequenceProgress lastSavedProgress;
        private bool progressWasRunning;
        private bool restoreTried;
        private DateTimeOffset? progressNightEndsAt;
        private DateTimeOffset? sequenceFinishedAt;
        private DateTimeOffset? sequenceResetAt;
        private string sequenceResetBy;
        private string resumedText;
        private DateTimeOffset? resumedAt;
        private IReadOnlyList<string> notRestored;
        private string progressNote;
        private StartAfterRestore startAfterRestore;
        private DateTimeOffset startAfterRestoreDeadline;

        private string ProgressFile => SequenceProgressStore.PathIn(dataDirectory);

        /// <summary>At start: did the Launcher leave the sequence for us to restore and start?</summary>
        private void StartSequenceProgress() {
            try {
                startAfterRestore = SequenceProgressStore.TakeStartAfterRestore(dataDirectory, DateTimeOffset.UtcNow);
                if (startAfterRestore is { } note) {
                    startAfterRestoreDeadline = DateTimeOffset.UtcNow + StartAfterRestoreWait;
                    NinaLog.Instance.Info($"Sequence progress: the Launcher opened NINA with {Path.GetFileName(note.SequencePath)}; its loop progress goes back first, then it starts.");
                }
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Sequence progress: the Launcher's note couldn't be read: {ex.Message}");
            }
        }

        /// <summary>What the app shows near the sequence (always sent: it also says this plugin can reset sequences).</summary>
        // Readers take no lock: they may be on NINA's UI thread while the tick holds the lock and waits for that thread.
        // Each field is replaced whole, so the worst a reader sees is a mix of two ticks.
        private SequenceProgressInfo ProgressInfo() => new() {
            ResetAtDusk = Settings.ResetSequenceAtDusk,
            CarryOver = Settings.CarryLoopProgress,
            FileChangedAt = sequenceFileWatch.ChangedAt,
            Resumed = resumedText,
            ResumedAt = resumedAt,
            NotRestored = notRestored is { Count: > 0 } list ? list : null,
            Note = progressNote,
            ResetAt = sequenceResetAt,
            ResetBy = sequenceResetBy,
        };

        /// <summary>For NINA's options page header: a changed file, a restore, what couldn't be restored.</summary>
        public string SequenceNotice {
            get {
                var lines = new List<string>();
                if (sequenceFileWatch.ChangedAt is { } changed) {
                    lines.Add($"The sequence file \"{Path.GetFileNameWithoutExtension(sequenceFileWatch.Path)}\" changed on disk at {changed.ToLocalTime():HH:mm}, after NINA loaded it. NINA still has the version it loaded: load it again to use the changes.");
                }
                if (resumedText is { } resumed) lines.Add($"{resumed} ({resumedAt?.ToLocalTime():HH:mm}).");
                if (SequenceProgressPlanner.NotRestoredText(notRestored ?? []) is { } text) lines.Add(text);
                if (progressNote is { } note) lines.Add(note);
                return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
            }
        }

        private void TickSequenceProgress(DateTimeOffset now) {
            if (trees is null || !SequencerReady()) return;
            ISequenceRootContainer root;
            string savePath;
            try {
                (root, savePath) = OnUi(() => {
                    try {
                        return (trees.LoadedRoot(), SafeSavePath());
                    } catch (InvalidOperationException) {
                        return ((ISequenceRootContainer)null, (string)null);
                    }
                });
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Sequence progress: sequencer unavailable: {ex.Message}");
                return;
            }
            if (root is null) return;

            var running = SequenceRunningNow();
            var changed = false;
            lock (progressGate) {
                var known = progressRoot is not null && progressRoot.TryGetTarget(out var seen) && ReferenceEquals(seen, root);
                // NINA may not say where a sequence opened with "--sequencefile" came from: the Launcher's note does.
                var path = !string.IsNullOrWhiteSpace(savePath) ? savePath : known ? progressPath : startAfterRestore?.SequencePath;
                if (!known || !SequenceProgressPlanner.SamePath(path, progressPath) && !(path is null && progressPath is null)) {
                    // A sequence was loaded (or saved under another name): compare against it from now on.
                    _ = Task.Run(() => CheckNightTimes("sequence loaded"));
                    progressRoot = new WeakReference<ISequenceRootContainer>(root);
                    progressPath = path;
                    progressFileWrittenAt = SequenceProgressStore.WrittenAt(path);
                    progressHash = SequenceProgressStore.HashFile(path);
                    sequenceFileWatch.Begin(path, progressFileWrittenAt, progressHash);
                    lastSavedProgress = null;
                    resumedText = null;
                    resumedAt = null;
                    notRestored = null;
                    progressNote = null;
                    restoreTried = false;
                    progressNightEndsAt = null;
                    changed = true;
                } else if (sequenceFileWatch.Check(SequenceProgressStore.WrittenAt(path), () => SequenceProgressStore.HashFile(path))) {
                    changed = true;
                    if (sequenceFileWatch.ChangedAt is { } at) {
                        var name = Path.GetFileNameWithoutExtension(path);
                        NinaLog.Instance.Warning($"Sequence progress: {path} changed on disk at {at.ToLocalTime():HH:mm:ss}, after NINA loaded it.");
                        Enqueue(Event("sequence.fileChanged", Severity.Warning, "Sequence file changed",
                            $"\"{name}\" changed on disk at {at.ToLocalTime():HH:mm}, after NINA loaded it. NINA still has the version it loaded.",
                            new Dictionary<string, object> { ["file"] = name, ["changedAt"] = at }));
                    }
                }

                // Once per loaded sequence, as soon as it has something in it (and before anything is saved for it).
                if (!restoreTried && progressPath is not null && OnUi(trees.HasInstructions)) {
                    restoreTried = true;
                    changed = true;
                    TryRestoreLocked(root, progressPath, running, now);
                }

                if (running || progressWasRunning) {
                    SaveProgressLocked(root, running, now);
                }
                if (progressWasRunning && !running && OnUi(trees.LoadedHasFinished)) {
                    sequenceFinishedAt = now;
                }
                progressWasRunning = running;
            }

            changed |= TickStartAfterRestore(root, savePath, running, now);
            changed |= TickDuskReset(running, now);
            if (changed) {
                StatusChanged?.Invoke(this, EventArgs.Empty);
                PushSnapshot();
            }
        }

        /// <summary>Saves the progress when it changed (written atomically; nothing for a sequence not saved to a file).</summary>
        private void SaveProgressLocked(ISequenceRootContainer root, bool running, DateTimeOffset now) {
            if (progressPath is null || progressHash is null) return;
            try {
                var tree = OnUi(() => SequenceProgressKeeper.Read(root));
                // The night this run belongs to, fixed when it starts: saves after dawn (flats) don't move it to the next night.
                if (progressNightEndsAt is null || running && !progressWasRunning && now >= progressNightEndsAt) {
                    var dawn = nightState?.AstronomicalDawn ?? nightState?.NauticalDawn ?? nightState?.Sunrise;
                    progressNightEndsAt = dawn is { } d && d > now && d - now < TimeSpan.FromHours(20) ? d : now.AddHours(12);
                }
                var progress = SequenceProgressPlanner.Capture(tree, progressPath, progressHash, now, progressFileWrittenAt,
                    progressNightEndsAt, Settings.CarryLoopProgress);
                if (progress is null || SequenceProgressPlanner.SameProgress(progress, lastSavedProgress)) return;
                SequenceProgressStore.Save(ProgressFile, progress);
                lastSavedProgress = progress;
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Sequence progress not saved: {ex.Message}");
            }
        }

        /// <summary>A sequence was just loaded: put its saved progress back, when there's usable progress for this very file.</summary>
        private void TryRestoreLocked(ISequenceRootContainer root, string path, bool running, DateTimeOffset now) {
            var saved = SequenceProgressStore.Load(ProgressFile);
            if (saved is null || !SequenceProgressPlanner.SamePath(saved.SequencePath, path)) return;
            var name = Path.GetFileNameWithoutExtension(path);
            if (!planFeatures.Has(NightManager.Core.Plans.PlanFeatures.SequenceReset)) {
                // Kept on disk (an upgrade uses it at once), not put back: the sequence starts from the top, as NINA does by itself.
                progressNote = "Loop progress kept after a restart is part of Pro, so this sequence starts from the beginning.";
                NinaLog.Instance.Info($"Sequence progress for {name} not restored: not in the owner's plan.");
                return;
            }
            if (SequenceProgressPlanner.Unusable(saved, now, Settings.CarryLoopProgress) is { } why) {
                NinaLog.Instance.Info($"Sequence progress for {name} not used: {why}");
                SequenceProgressStore.Delete(ProgressFile);
                return;
            }
            if (running) {
                progressNote = $"NINA started \"{name}\" before its saved progress could be put back, so it started from the beginning.";
                NinaLog.Instance.Warning("Sequence progress: " + progressNote);
                return;
            }
            try {
                var plan = SequenceProgressPlanner.Restore(saved, OnUi(() => SequenceProgressKeeper.Read(root)), path, progressHash);
                if (plan.Refusal is { } refusal) {
                    progressNote = refusal;
                    NinaLog.Instance.Info($"Sequence progress for {name} not restored: {refusal}");
                    SequenceProgressStore.Delete(ProgressFile);
                    return;
                }
                var failed = plan.HasWork ? OnUi(() => SequenceProgressKeeper.Apply(root, plan)) : [];
                notRestored = plan.NotRestored.Concat(failed).ToList();
                if (plan.HasWork) {
                    resumedText = plan.Summary;
                    resumedAt = now;
                    lastSavedProgress = saved;
                    // Continuing the same night: it still ends at that night's dawn.
                    progressNightEndsAt = SequenceProgressPlanner.SameNight(saved, now) ? saved.NightEndsAt : null;
                    NinaLog.Instance.Info($"Sequence progress: {name}: {plan.Summary} ({plan.Finish.Count} blocks kept finished, {plan.Loops.Count} loops, {plan.Counts.Count} exposure counts).");
                }
                var left = SequenceProgressPlanner.NotRestoredText(notRestored);
                if (left is not null) NinaLog.Instance.Warning($"Sequence progress: {name}: {left}");
                if (plan.HasWork || left is not null) {
                    Enqueue(Event("sequence.resumed", left is null ? Severity.Info : Severity.Warning, plan.Summary ?? "Sequence progress not restored",
                        string.Join(" ", new[] { plan.HasWork ? $"\"{name}\" continues where it stopped." : $"\"{name}\" starts from the beginning.", left }.Where(s => s is not null)),
                        new Dictionary<string, object> { ["file"] = name, ["notRestored"] = notRestored.Count }));
                }
            } catch (Exception ex) {
                progressNote = $"The saved progress of \"{name}\" couldn't be put back ({NightManager.Core.Privacy.PathScrubber.Scrub(ex.Message)}); it starts from the beginning.";
                NinaLog.Instance.Error("Sequence progress: restore failed", ex);
            }
        }

        /// <summary>The Launcher's sequence: once it's loaded (and its progress back), start it; after a while, start whatever is loaded.</summary>
        private bool TickStartAfterRestore(ISequenceRootContainer root, string savePath, bool running, DateTimeOffset now) {
            var note = startAfterRestore;
            if (note is null) return false;
            if (running) {
                startAfterRestore = null;
                WriteRestartResult(note, resumed: true, "The sequence is running again.");
                return false;
            }
            var matches = string.IsNullOrWhiteSpace(savePath) || SequenceProgressPlanner.SamePath(savePath, note.SequencePath);
            var loaded = OnUi(trees.HasInstructions);
            if (!(loaded && matches) && now < startAfterRestoreDeadline) return false;
            startAfterRestore = null;
            if (loaded && !matches && note.RestartId is not null) {
                // After a restart from the phone only the sequence that was running is started, never whatever else is loaded.
                WriteRestartResult(note, resumed: false, "NINA is back, but a different sequence is loaded, so nothing was started.");
                return false;
            }
            if (!loaded) {
                NinaLog.Instance.Warning($"Sequence progress: {Path.GetFileName(note.SequencePath)} never appeared in the Advanced Sequencer, so nothing was started.");
                WriteRestartResult(note, resumed: false, "NINA is back, but the sequence never appeared in its Advanced Sequencer, so nothing was started.");
                return false;
            }
            if (!Settings.AllowStartFromApp) {
                NinaLog.Instance.Warning("Sequence progress: not started: \"Allow starting the sequence from the app\" is off.");
                WriteRestartResult(note, resumed: false, "NINA is back with the sequence loaded, but it wasn't started: \"Allow starting the sequence from the app\" is off in NINA on this PC.");
                return false;
            }
            if (note.RestartId is not null) {
                // Restarted from the phone: never into unsafe conditions (docs/RESTART-NINA.md).
                var safe = SafeToResumeAfterRestart(note, now);
                if (safe is null) {
                    startAfterRestore = note;  // the safety monitor is still connecting: ask again next tick
                    return false;
                }
                if (safe == false) return true;
            }
            try {
                OnUi(() => { _ = sequence.StartAdvancedSequence(true); return 0; });
                var name = Path.GetFileNameWithoutExtension(note.SequencePath);
                string resumed;
                lock (progressGate) resumed = resumedText;
                NinaLog.Instance.Info($"Sequence progress: started {name} for the Launcher{(resumed is null ? "" : ": " + resumed)}.");
                WriteRestartResult(note, resumed: true, resumed is null ? $"\"{name}\" is running again." : $"\"{name}\" is running again: {resumed}.");
                Enqueue(Event("sequence.restarted", Severity.Info,
                    note.RestartId is not null ? "Sequence restarted after NINA was restarted" : note.Resuming ? "Sequence restarted after the PC came back" : "Sequence started",
                    resumed is null ? $"\"{name}\"" : $"\"{name}\": {resumed}."));
            } catch (Exception ex) {
                NinaLog.Instance.Error("Sequence progress: the sequence couldn't be started", ex);
                WriteRestartResult(note, resumed: false, $"NINA is back with the sequence loaded, but it couldn't be started: {ex.Message}");
            }
            return true;
        }

        private bool TickDuskReset(bool running, DateTimeOffset now) {
            if (!Settings.ResetSequenceAtDusk || running || !planFeatures.Has(NightManager.Core.Plans.PlanFeatures.SequenceReset)) return false;
            DateTimeOffset? finishedAt, resetAt;
            lock (progressGate) {
                finishedAt = sequenceFinishedAt;
                resetAt = sequenceResetAt;
            }
            var inputs = new DuskReset.Inputs {
                Enabled = true, Running = running, FinishedAt = finishedAt, LastResetAt = resetAt, Now = now, Dusk = DuskReset.DuskOf(nightState),
                LoadedFinished = true,
            };
            // The cheap checks first: the tree is only looked at once it's dusk.
            if (!DuskReset.Due(inputs) || !OnUi(trees.LoadedHasFinished)) return false;
            try {
                var message = ResetLoadedSequence("dusk");
                NinaLog.Instance.Info("Sequence progress: reset at dusk: " + message);
                Enqueue(Event("sequence.reset", Severity.Info, "Sequence reset at dusk", message));
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Sequence progress: the dusk reset didn't happen: {ex.Message}");
                lock (progressGate) sequenceResetAt = now;  // once a night, even when it fails
            }
            return true;
        }

        /// <summary>Reset sequence from the app (needs the "move" tick; refused while a sequence runs).</summary>
        private string ResetSequenceFromPhone() {
            if (SequenceRunningNow()) {
                throw new InvalidOperationException("The sequence is running. Stop it first (in NINA, or with Abort sequence), then reset it.");
            }
            if (sequenceState.Loaded != true) {
                throw new InvalidOperationException("Nothing is loaded in NINA's Advanced Sequencer.");
            }
            var message = ResetLoadedSequence("app");
            Enqueue(Event("sequence.reset", Severity.Info, "Sequence reset", message));
            PushSnapshot();
            return message;
        }

        /// <summary>Every step of the loaded sequence back to not done, loops back to 0; its saved progress is forgotten.</summary>
        private string ResetLoadedSequence(string by) {
            var done = OnUi(() => {
                if (sequence.IsAdvancedSequenceRunning()) {
                    throw new InvalidOperationException("The sequence is running. Stop it first, then reset it.");
                }
                return SequenceProgressKeeper.Reset(trees.LoadedRoot());
            });
            lock (progressGate) {
                SequenceProgressStore.Delete(ProgressFile);
                lastSavedProgress = null;
                resumedText = null;
                resumedAt = null;
                notRestored = null;
                progressNote = null;
                sequenceFinishedAt = null;
                progressNightEndsAt = null;
                sequenceResetAt = DateTimeOffset.UtcNow;
                sequenceResetBy = by;
            }
            RefreshSequenceState();
            StatusChanged?.Invoke(this, EventArgs.Empty);
            var title = sequenceState.Title is { Length: > 0 } t ? $"\"{t}\"" : "The sequence";
            NinaLog.Instance.Info($"Sequence progress: {title} reset ({by}), {done} steps were done.");
            return $"{title} is back at the top: every step not done, loops at 0. Ready to start again.";
        }

        /// <summary>
        /// The session ended: without "Carry loop progress over", the saved progress goes once its night is over. (A
        /// session also ends 20 minutes after a stop; a restart later that night still continues.)
        /// </summary>
        private void SequenceProgressNightEnded() {
            if (Settings.CarryLoopProgress) return;
            lock (progressGate) {
                if (SequenceProgressStore.Load(ProgressFile) is { } saved && SequenceProgressPlanner.SameNight(saved, DateTimeOffset.UtcNow)) return;
                SequenceProgressStore.Delete(ProgressFile);
                lastSavedProgress = null;
            }
        }
    }
}

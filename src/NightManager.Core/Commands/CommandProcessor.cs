using NightManager.Core.Contracts;
using NightManager.Core.Logging;

namespace NightManager.Core.Commands;

/// <summary>Primitive actions the host (NINA adapter) can perform. Each throws on failure.</summary>
public interface ICommandExecutor {
    Task AbortSequenceAsync(CancellationToken token);

    Task StopGuidingAsync(CancellationToken token);

    Task ParkMountAsync(CancellationToken token);

    Task CloseDomeAsync(CancellationToken token);

    Task WarmCameraAsync(CancellationToken token);

    /// <summary>Which primitives have the equipment to act on right now (e.g. no dome connected).</summary>
    bool IsAvailable(string commandType);
}

/// <summary>
/// Executes remote commands safely: one at a time, each at most once, never after expiry,
/// and only when the observatory owner enabled that command type in NINA.
/// </summary>
public sealed class CommandProcessor {
    private const int RememberedIds = 500;

    private readonly ICommandExecutor executor;
    private readonly Func<IReadOnlySet<string>> allowedCommands;
    private readonly TimeProvider time;
    private readonly INmLog log;
    private readonly string? processedIdsPath;
    private readonly Func<bool> controlsMount;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly LinkedList<string> processedOrder = new();
    private readonly HashSet<string> processed = new(StringComparer.Ordinal);
    /// <summary>Commands taken but not yet answered (id → type), kept on disk next to the processed ids.</summary>
    private readonly Dictionary<string, string> running = new(StringComparer.Ordinal);
    /// <summary>Commands that were running when NINA stopped last time: answered once as interrupted.</summary>
    private readonly List<CommandResultItem> interrupted = [];

    public CommandProcessor(
        ICommandExecutor executor,
        Func<IReadOnlySet<string>> allowedCommands,
        string? processedIdsPath = null,
        TimeProvider? time = null,
        INmLog? log = null,
        Func<bool>? controlsMount = null) {
        this.executor = executor;
        this.controlsMount = controlsMount ?? (() => true);
        this.allowedCommands = allowedCommands;
        this.processedIdsPath = processedIdsPath;
        this.time = time ?? TimeProvider.System;
        this.log = log ?? NullLog.Instance;
        LoadProcessedIds();
        LoadInterrupted();
    }

    /// <summary>Said when NINA stopped while a command ran: whether it finished is unknown, and it is never run again by itself.</summary>
    public const string InterruptedMessage = "Interrupted: NINA stopped while this was running, so whether it finished is unknown. Check the PC before trying again.";

    /// <summary>
    /// The answers for commands that were running when NINA stopped (read at start-up), each given out once. The
    /// service sends them at start; <see cref="ProcessAsync"/> also puts any still waiting first in its answer.
    /// </summary>
    public IReadOnlyList<CommandResultItem> TakeInterrupted() {
        lock (interrupted) {
            var taken = interrupted.ToList();
            interrupted.Clear();
            return taken;
        }
    }

    /// <summary>Mount and dome actions belong to the main rig of a setup; linked optical paths never perform them.</summary>
    public static readonly IReadOnlySet<string> MountLevel = new HashSet<string> { CommandTypes.ParkMount, CommandTypes.CloseDome };

    /// <summary>Command types that are always permitted because they cannot affect the equipment.</summary>
    /// <summary>Syncthing commands are checked by the Syncthing settings ("allow control from the app"), not this list.</summary>
    public static readonly IReadOnlySet<string> AlwaysAllowed = new HashSet<string>(CommandTypes.PhoneControl.Concat(CommandTypes.Sync).Concat(CommandTypes.Plans)) { CommandTypes.Ping, CommandTypes.RestartNina, CommandTypes.ImportHistory, CommandTypes.CheckReadiness, CommandTypes.AdviseExposure, CommandTypes.SetFilterBandwidths, CommandTypes.SetReadoutModes, CommandTypes.AdviseFocus, CommandTypes.BestSubFull, CommandTypes.ZoomTiles, CommandTypes.OpticsChanged, CommandTypes.SetGradingLimits };

    public static IReadOnlySet<string> DefaultAllowed => new HashSet<string> { CommandTypes.Ping, CommandTypes.AbortSequence };

    /// <summary>Handles answers, acknowledgements, pause/resume and finish (the phone side of the sequence's own instructions).</summary>
    public Func<RemoteCommand, CancellationToken, Task<string>>? PhoneControl { get; set; }

    /// <summary>
    /// Hands-on equipment and movement (<see cref="CommandTypes.Equipment"/>, <see cref="CommandTypes.Move"/>). Long jobs
    /// (slews, autofocus, loops) must start in the background and return at once, so a stop or an abort sent next
    /// is never stuck behind them.
    /// </summary>
    public Func<RemoteCommand, CancellationToken, Task<string>>? EquipmentControl { get; set; }

    /// <summary>
    /// The owner's plan, for commands the server never saw (field mode: straight from a phone on the PC's Wi-Fi). Gives
    /// the reason a command is refused, or null. Commands that came through the server were checked there, against the
    /// plan as it is this minute, and are not checked again. Emergency actions are never refused (Plans.PlanGate).
    /// </summary>
    public Func<RemoteCommand, string?>? PlanRefusal { get; set; }
    /// <summary>"Move rejected subs" (<see cref="CommandTypes.SortRejects"/>): check, move, undo. Runs to the end before it answers.</summary>
    public Func<RemoteCommand, CancellationToken, Task<string>>? FileSorting { get; set; }

    /// <summary>Raised when a ping or command wants the latest state sent immediately.</summary>
    public event EventHandler? SnapshotRequested;

    /// <summary>
    /// Runs the commands one at a time and returns every answer. <paramref name="answered"/>, when given, gets each answer
    /// the moment it exists, BEFORE its command stops counting as running: the service puts it in the on-disk outbox
    /// there, so a crash later in the same batch can't lose an answer that was already known. (Without it the answers
    /// only reached the outbox after the whole batch.) Interrupted answers from the last start go to it first.
    /// </summary>
    public async Task<IReadOnlyList<CommandResultItem>> ProcessAsync(IEnumerable<RemoteCommand> commands, CancellationToken token, Action<CommandResultItem>? answered = null) {
        var results = new List<CommandResultItem>(TakeInterrupted());
        foreach (var result in results) {
            answered?.Invoke(result);
        }

        await serial.WaitAsync(token).ConfigureAwait(false);

        try {
            foreach (var command in commands.OrderBy(c => c.IssuedAt)) {
                if (!Remember(command.Id)) {
                    continue;
                }

                // On disk before it runs: a command can arrive twice (the check-in answer and the hub both deliver it,
                // and the hub sends it again until it is acknowledged). If NINA stops half-way through one, the copy
                // that comes after the restart must not run it a second time (a park or a roof close may already have
                // happened). It is marked as running too, so after a restart it is answered as interrupted rather than
                // left without an answer.
                // Running first: a crash between the two writes then leaves it running but not yet processed, and the
                // next start still answers it as interrupted (LoadInterrupted marks it processed). The other order could
                // leave it processed but not running: never run, never answered.
                running[command.Id] = command.Type;
                SaveRunning();
                SaveProcessedIds();

                var result = await ExecuteOneAsync(command, token).ConfigureAwait(false);
                results.Add(result);
                // Queued before it stops counting as running, so no crash leaves it neither answered nor interrupted.
                answered?.Invoke(result);
                // Answered: no longer running. (NINA closing mid-command throws past this and leaves it on disk.)
                running.Remove(command.Id);
                SaveRunning();
            }

            SaveProcessedIds();
        } finally {
            serial.Release();
        }

        if (results.Count > 0) {
            SnapshotRequested?.Invoke(this, EventArgs.Empty);
        }

        return results;
    }

    private async Task<CommandResultItem> ExecuteOneAsync(RemoteCommand command, CancellationToken token) {
        var now = time.GetUtcNow();

        if (now > command.ExpiresAt) {
            return Result(command, CommandOutcomes.Expired, "The command expired before the observatory received it.");
        }

        if (!CommandTypes.All.Contains(command.Type)) {
            return Result(command, CommandOutcomes.Rejected, $"Unknown command '{command.Type}'. Update the Night Manager plugin.");
        }

        if (!AlwaysAllowed.Contains(command.Type) && !allowedCommands().Contains(command.Type)) {
            return Result(command, CommandOutcomes.Rejected, "This remote action is disabled on the observatory PC (NINA → Options → Plugins → The Night Manager).");
        }

        if (PlanRefusal?.Invoke(command) is { } pro) {
            return Result(command, CommandOutcomes.Rejected, pro);
        }

        if (MountLevel.Contains(command.Type) && !controlsMount()) {
            return Result(command, CommandOutcomes.Rejected, "This rig is a linked optical path; the mount and dome are controlled by its main rig.");
        }

        log.Info($"Night Manager executing remote command {command.Type} ({command.Id}) issued by {command.IssuedBy ?? "unknown"}");

        try {
            var message = command.Type switch {
                CommandTypes.Ping => "Observatory is responding.",
                _ when CommandTypes.PhoneControl.Contains(command.Type) || CommandTypes.Sync.Contains(command.Type) || CommandTypes.Plans.Contains(command.Type)
                    || command.Type == CommandTypes.ImportHistory || command.Type == CommandTypes.RestartNina || command.Type == CommandTypes.CheckReadiness
                    || command.Type == CommandTypes.AdviseExposure || command.Type == CommandTypes.SetFilterBandwidths || command.Type == CommandTypes.SetReadoutModes
                    || command.Type == CommandTypes.AdviseFocus || command.Type == CommandTypes.BestSubFull || command.Type == CommandTypes.OpticsChanged
                    || command.Type == CommandTypes.SetGradingLimits || command.Type == CommandTypes.ZoomTiles =>
                    PhoneControl is { } handle ? await handle(command, token).ConfigureAwait(false)
                        : throw new InvalidOperationException("The Night Manager isn't ready for this yet."),
                CommandTypes.Equipment or CommandTypes.Move =>
                    EquipmentControl is { } control ? await control(command, token).ConfigureAwait(false)
                        : throw new InvalidOperationException("Equipment control isn't ready yet. Restart NINA once the plugin has updated."),
                CommandTypes.SortRejects =>
                    FileSorting is { } sorting ? await sorting(command, token).ConfigureAwait(false)
                        : throw new InvalidOperationException("Moving rejected subs isn't ready yet. Restart NINA once the plugin has updated."),
                CommandTypes.SafeShutdown => await SafeShutdownAsync(token).ConfigureAwait(false),
                _ => await RunPrimitiveAsync(command.Type, token).ConfigureAwait(false)
            };

            return Result(command, CommandOutcomes.Executed, message);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            log.Error($"Night Manager remote command {command.Type} failed", ex);
            return Result(command, CommandOutcomes.Failed, ex.Message);
        }
    }

    private async Task<string> RunPrimitiveAsync(string type, CancellationToken token) {
        if (!executor.IsAvailable(type)) {
            throw new InvalidOperationException(type switch {
                CommandTypes.StopGuiding => "No guider is connected.",
                CommandTypes.ParkMount => "No mount is connected.",
                CommandTypes.CloseDome => "No dome is connected.",
                CommandTypes.WarmCamera => "No camera is connected.",
                _ => "This action is not available right now."
            });
        }

        switch (type) {
            case CommandTypes.AbortSequence:
                await executor.AbortSequenceAsync(token).ConfigureAwait(false);
                return "Sequence aborted.";
            case CommandTypes.StopGuiding:
                await executor.StopGuidingAsync(token).ConfigureAwait(false);
                return "Guiding stopped.";
            case CommandTypes.ParkMount:
                await executor.ParkMountAsync(token).ConfigureAwait(false);
                return "Mount parked.";
            case CommandTypes.CloseDome:
                await executor.CloseDomeAsync(token).ConfigureAwait(false);
                return "Dome closed.";
            case CommandTypes.WarmCamera:
                await executor.WarmCameraAsync(token).ConfigureAwait(false);
                return "Camera warming started.";
            default:
                throw new InvalidOperationException($"Unsupported command {type}.");
        }
    }

    /// <summary>
    /// Every step is attempted even if an earlier one fails, because a half-finished shutdown
    /// (e.g. mount parked but dome left open) is worse than a best effort. Steps without
    /// equipment are skipped. Fails if any attempted step failed.
    /// </summary>
    private async Task<string> SafeShutdownAsync(CancellationToken token) {
        var steps = new (string Type, string Label, Func<CancellationToken, Task> Run)[] {
            (CommandTypes.AbortSequence, "abort sequence", executor.AbortSequenceAsync),
            (CommandTypes.StopGuiding, "stop guiding", executor.StopGuidingAsync),
            (CommandTypes.ParkMount, "park mount", executor.ParkMountAsync),
            (CommandTypes.CloseDome, "close dome", executor.CloseDomeAsync),
            (CommandTypes.WarmCamera, "warm camera", executor.WarmCameraAsync)
        };
        var done = new List<string>();
        var failed = new List<string>();

        var ownsMount = controlsMount();

        foreach (var step in steps) {
            // Linked paths leave parking and the dome to the main rig of the setup.
            if (!executor.IsAvailable(step.Type) || (MountLevel.Contains(step.Type) && !ownsMount)) {
                continue;
            }

            try {
                await step.Run(token).ConfigureAwait(false);
                done.Add(step.Label);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
            } catch (Exception ex) {
                log.Error($"Night Manager safe shutdown step '{step.Label}' failed", ex);
                failed.Add($"{step.Label} ({ex.Message})");
            }
        }

        var summary = done.Count > 0 ? "Done: " + string.Join(", ", done) + "." : "Nothing to do.";

        if (failed.Count > 0) {
            throw new InvalidOperationException(summary + " Failed: " + string.Join(", ", failed) + ".");
        }

        return summary;
    }

    private CommandResultItem Result(RemoteCommand command, string outcome, string message) => new() {
        Id = Guid.NewGuid().ToString("N"),
        Timestamp = time.GetUtcNow(),
        CommandId = command.Id,
        CommandType = command.Type,
        Outcome = outcome,
        Message = message
    };

    /// <summary>This command id was taken before (it ran, is running, or was refused): a second copy is never run.</summary>
    public bool Seen(string id) {
        lock (processed) {
            return processed.Contains(id);
        }
    }

    private bool Remember(string id) {
        lock (processed) {
            return RememberLocked(id);
        }
    }

    private bool RememberLocked(string id) {
        if (!processed.Add(id)) {
            return false;
        }

        processedOrder.AddLast(id);

        while (processedOrder.Count > RememberedIds) {
            processed.Remove(processedOrder.First!.Value);
            processedOrder.RemoveFirst();
        }

        return true;
    }

    private void LoadProcessedIds() {
        if (processedIdsPath is null || !File.Exists(processedIdsPath)) {
            return;
        }

        foreach (var id in File.ReadAllLines(processedIdsPath).Where(l => l.Length > 0)) {
            Remember(id);
        }
    }

    private string? RunningPath => processedIdsPath is null ? null : processedIdsPath + ".running";

    private void LoadInterrupted() {
        if (RunningPath is not { } path || !File.Exists(path)) {
            return;
        }

        try {
            foreach (var line in File.ReadAllLines(path).Where(l => l.Length > 0)) {
                var parts = line.Split('\t', 2);
                var (id, type) = (parts[0], parts.Length > 1 ? parts[1] : "unknown");
                // Still remembered as processed (it was saved before it ran), so a late copy never runs it again.
                Remember(id);
                log.Warning($"Night Manager remote command {type} ({id}) was interrupted when NINA stopped; reporting it as outcome unknown");
                interrupted.Add(new CommandResultItem {
                    Id = Guid.NewGuid().ToString("N"), Timestamp = time.GetUtcNow(), CommandId = id, CommandType = type,
                    Outcome = CommandOutcomes.Failed, Message = InterruptedMessage, Interrupted = true
                });
            }

            File.Delete(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            log.Warning($"Could not read interrupted commands: {ex.Message}");
        }
    }

    private void SaveRunning() {
        if (RunningPath is not { } path) {
            return;
        }

        try {
            if (running.Count == 0) {
                File.Delete(path);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, running.Select(r => $"{r.Key}\t{r.Value}"));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            log.Warning($"Could not persist running commands: {ex.Message}");
        }
    }

    private void SaveProcessedIds() {
        if (processedIdsPath is null) {
            return;
        }

        try {
            Directory.CreateDirectory(Path.GetDirectoryName(processedIdsPath)!);
            File.WriteAllLines(processedIdsPath, processedOrder);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            log.Warning($"Could not persist processed command ids: {ex.Message}");
        }
    }
}

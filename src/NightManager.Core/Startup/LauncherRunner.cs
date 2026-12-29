using NightManager.Core.Json;
using NightManager.Core.Logging;
using NightManager.Core.Security;
using NightManager.Core.Sequencing;
using NightManager.Core.Sync;

namespace NightManager.Core.Startup;

/// <summary>What the Launcher needs from Windows: NINA's processes, starting one, and waiting.</summary>
public interface ILauncherHost {
    /// <summary>Profile ids of the NINA instances running now (from their command lines).</summary>
    IReadOnlySet<string> RunningProfiles();
    /// <summary>Starts NINA with these arguments; false if Windows couldn't start it.</summary>
    bool Start(string ninaPath, IReadOnlyList<string> arguments);
    Task Delay(TimeSpan delay, CancellationToken token);
    DateTimeOffset Now { get; }
}

/// <summary>
/// Runs once when Windows logs on: says "PC up", fetches the startup plan saved in the app (or uses the last one when
/// there's no network), starts the master profile's NINA first and the others a delay apart, each with its sequence,
/// and reports every step. NINA's plugin takes over from there, as it always does.
/// </summary>
public sealed class LauncherRunner {
    public const string PlanPath = "/v2/launcher/plan";
    public const string StatusPath = "/v2/launcher/status";
    /// <summary>After a 429, never ask again sooner than this, even if the server's Retry-After is shorter.</summary>
    public static readonly TimeSpan MinRetryGap = TimeSpan.FromSeconds(5);

    private readonly ILauncherHost host;
    private readonly IApiTransport transport;
    private readonly Func<ApiCredential?> credential;
    private readonly string cachePath;
    private readonly INmLog log;
    private readonly string version;

    public LauncherRunner(ILauncherHost host, IApiTransport transport, Func<ApiCredential?> credential, string cachePath, INmLog? log = null, string version = "") {
        this.host = host;
        this.transport = transport;
        this.credential = credential;
        this.cachePath = cachePath;
        this.log = log ?? NullLog.Instance;
        this.version = version;
    }

    /// <summary>Everything the run needs from this PC, gathered by the host before it starts.</summary>
    public sealed record Inputs {
        public required LauncherSettings Settings { get; init; }
        public required StartupInventory Inventory { get; init; }
        /// <summary>Profiles whose plugin session was still open (the PC went down before the night ended).</summary>
        public IReadOnlySet<string> OpenSessions { get; init; } = new HashSet<string>();
        /// <summary>How long to keep trying to reach the backend after logon (the network may still be coming up).</summary>
        public TimeSpan NetworkWait { get; init; } = TimeSpan.FromMinutes(3);
        /// <summary>
        /// %LOCALAPPDATA%\NINA\NightManager: where each rig's saved sequence progress is (rigs/&lt;profile id&gt;). Null:
        /// NINA starts sequences itself, as before, without their progress restored first.
        /// </summary>
        public string? DataRoot { get; init; }
    }

    public sealed record Result(LauncherStatus Status, IReadOnlyList<LaunchStep> Steps, bool UsedCachedPlan);

    public async Task<Result> RunAsync(Inputs input, CancellationToken token) {
        var (response, failure) = await FetchPlanAsync(input, token);
        var usedCache = false;
        if (response is null) {
            response = LoadCache();
            usedCache = true;
            log.Warning(FallbackWarning(failure, saved: response is not null));
        } else {
            SaveCache(response);
        }
        if (response is null) {
            return new Result(new LauncherStatus { Phase = "failed", Message = NoPlanMessage(failure), LauncherVersion = version }, [], true);
        }

        if (!response.Plan.Enabled || !input.Settings.Enabled) {
            var off = new LauncherStatus { Phase = "disabled", LauncherVersion = version, Message = input.Settings.Enabled ? "Startup plan is off in the app." : "Starting NINA at logon is off on this PC." };
            await ReportAsync(off, token);
            return new Result(off, [], usedCache);
        }

        // Mid-night restart: the backend's word when it was reached; without it, the plugin's own open session.
        var resume = usedCache
            ? input.OpenSessions.Where(id => response.Rigs.FirstOrDefault(r => string.Equals(r.ProfileId, id, StringComparison.OrdinalIgnoreCase))?.NightEndsAt is { } dawn && host.Now < dawn)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : LaunchPlanner.ResumeSet(response.Rigs, host.Now);

        var steps = LaunchPlanner.Plan(new LaunchPlanner.Context {
            Plan = response.Plan,
            Profiles = input.Inventory.Profiles,
            Running = host.RunningProfiles(),
            SequenceStartAllowed = input.Inventory.SequenceStartAllowed.ToHashSet(StringComparer.OrdinalIgnoreCase),
            Resume = resume,
            DefaultDelaySeconds = input.Settings.DelaySeconds,
            // The plan names a sequence by its code (or, saved by an older version, a full path): only this PC's own list counts.
            ResolveSequence = named => SequenceCodes.Resolve(input.Inventory.Sequences, named),
            // Loop progress kept across a restart is part of the owner's plan (the flags the plugin last saved).
            RestoreFirst = input.DataRoot is not { } data || !Plans.PlanFeatures.Load(Path.Combine(data, Plans.PlanFeatures.FileName)).Has(Plans.PlanFeatures.SequenceReset)
                ? (_, _) => false
                : (profileId, sequence) => SequenceProgressStore.UsableAtLaunch(RigDirectory(data, profileId), sequence, host.Now),
        });
        var reason = steps.Any(s => s.Resuming) ? "resume" : "boot";
        var states = steps.ToDictionary(s => s.ProfileId, s => s.Skipped is null ? "waiting" : "skipped", StringComparer.OrdinalIgnoreCase);

        LauncherStatus Status(string phase, string? message = null) => new() {
            Phase = phase, Reason = reason, LauncherVersion = version, Message = message,
            Instances = steps.Select(s => new InstanceStatus {
                ProfileId = s.ProfileId, Name = s.ProfileName, State = states[s.ProfileId],
                Sequence = s.SequencePath is null ? null : Path.GetFileNameWithoutExtension(s.SequencePath), RunSequence = s.RunSequence,
                Note = s.Skipped ?? s.Note,
            }).ToList(),
        };

        if (!input.Inventory.NinaFound) {
            var missing = Status("failed", "NINA wasn't found where the plugin's Startup page says it is. Set its location in the plugin's Startup options.");
            await ReportAsync(missing, token);
            return new Result(missing, steps, usedCache);
        }

        await ReportAsync(Status("launching"), token);
        foreach (var planned in steps.Where(s => s.Skipped is null)) {
            var step = planned;
            if (step.DelayBefore > TimeSpan.Zero) await host.Delay(step.DelayBefore, token);
            states[step.ProfileId] = "starting";
            if (step.RestoreFirst && input.DataRoot is { } root && step.SequencePath is { } sequencePath) {
                // The plugin reads this as NINA opens: the loop progress goes back first, then it starts the sequence.
                try {
                    SequenceProgressStore.WriteStartAfterRestore(RigDirectory(root, step.ProfileId),
                        new StartAfterRestore { SequencePath = sequencePath, At = host.Now, Resuming = step.Resuming });
                    log.Info($"Launcher: {step.ProfileName} has saved loop progress; the plugin restores it, then starts the sequence.");
                } catch (Exception ex) {
                    log.Warning($"Launcher: couldn't leave the restore note ({ex.Message}); NINA starts the sequence from the top.");
                    step = step with { Arguments = [.. step.Arguments, "--runsequence"], RestoreFirst = false };
                }
            }
            log.Info($"Launcher: starting NINA with {step.ProfileName}: {LaunchPlanner.CommandLine(step.Arguments)}");
            if (!host.Start(input.Inventory.NinaPath, step.Arguments)) {
                states[step.ProfileId] = "failed";
                await ReportAsync(Status("launching"), token);
                continue;
            }
            // Give it a moment, then check the process is really there (a bad profile id closes NINA at once).
            await host.Delay(TimeSpan.FromSeconds(15), token);
            states[step.ProfileId] = host.RunningProfiles().Contains(step.ProfileId) ? "started" : "failed";
            await ReportAsync(Status("launching"), token);
        }

        var final = Status(states.Values.Any(v => v == "failed") ? "failed" : "started");
        await ReportAsync(final, token);
        return new Result(final, steps, usedCache);
    }

    /// <summary>
    /// "PC up" plus what's on this PC; the answer is the plan. Retries while the network comes up. A 429 (the server's
    /// hourly limit for this observatory) with a Retry-After is asked again exactly then, if that is within the boot
    /// wait (and never sooner than 5 s); otherwise the run goes straight on without a plan (the saved one, if any), rather
    /// than waiting for nothing. The failure is what the last attempt before giving up got, for the fallback's wording.
    /// </summary>
    private async Task<(LauncherPlanResponse? Plan, PlanFailure Failure)> FetchPlanAsync(Inputs input, CancellationToken token) {
        var deadline = host.Now + input.NetworkWait;
        var body = NmJson.Serialize(new { phase = "booted", inventory = input.Inventory.ForUpload(), launcherVersion = version });
        var wait = TimeSpan.FromSeconds(5);
        while (true) {
            var key = credential();
            if (key is null) { log.Warning("Launcher: this PC isn't paired."); return (null, new PlanFailure(PlanFailureKind.NotPaired)); }
            TimeSpan? serverWait = null;
            var failure = new PlanFailure(PlanFailureKind.Network);
            try {
                var result = await transport.PostJsonAsync(PlanPath, body, key, token);
                if (result.StatusCode is >= 200 and < 300 && result.Body is { Length: > 0 } text) return (NmJson.Deserialize<LauncherPlanResponse>(text), failure);
                failure = Classify(result);
                if (result.StatusCode is 401 or 403 or 404) { log.Warning($"Launcher: plan refused ({result.StatusCode})."); return (null, failure); }
                var refused = result.StatusCode == 429;
                if (refused && result.RetryAfter is { } asked && asked > TimeSpan.Zero) {
                    var gap = asked > MinRetryGap ? asked : MinRetryGap;
                    var retryAt = host.Now + gap;
                    if (retryAt > deadline) {
                        log.Info($"Launcher: the server refused the plan for now (too many requests); the next try would be at {Utc(retryAt)}, after the boot wait ends at {Utc(deadline)}: not asking again; going on without it (the saved plan, if there is one).");
                        return (null, failure);
                    }
                    log.Info($"Launcher: the server refused the plan for now (too many requests); trying again at {Utc(retryAt)}.");
                    serverWait = gap;
                }
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                log.Info($"Launcher: backend not reachable yet ({ex.Message}).");
            }
            if (serverWait is { } then) {
                await host.Delay(then, token);
                continue;
            }
            if (host.Now + wait > deadline) return (null, failure);
            await host.Delay(wait, token);
            wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 30));
        }
    }

    private enum PlanFailureKind { Network, Refused, ServerError, NoPlan, SignIn, Clock, NotPaired }

    /// <summary>Why the plan didn't come: the last attempt's outcome, and the HTTP status where there was one.</summary>
    private readonly record struct PlanFailure(PlanFailureKind Kind, int Status = 0);

    /// <summary>
    /// An answer that isn't a plan. Status 0 is the transport's "no answer at all" (no network, DNS, refused connection,
    /// timeout); every other status is the server answering.
    /// </summary>
    private static PlanFailure Classify(ApiResult result) => result.StatusCode switch {
        0 => new(PlanFailureKind.Network),
        429 => new(PlanFailureKind.Refused, 429),
        // Only a 401 carries the clock-skew mark or means the PC's sign-in itself was rejected; a 403 is an error answer.
        401 when result.ClockSkew => new(PlanFailureKind.Clock, 401),
        401 => new(PlanFailureKind.SignIn, 401),
        >= 200 and < 300 => new(PlanFailureKind.NoPlan, result.StatusCode),
        _ => new(PlanFailureKind.ServerError, result.StatusCode),
    };

    // The pairing path as NINA's options show it (Pair button; Options/Resources.xaml "Pair with the app").
    private const string PairSteps = "in NINA, Options → Plugins → The Night Manager → Pair, then type the code in The Night Manager app (Add observatory).";
    private const string PairAdvice = " Pair this PC again: " + PairSteps;

    /// <summary>What happened, as the start of a sentence, and what to do about it (empty, or a sentence with a leading space).</summary>
    private static (string What, string Advice) Explain(PlanFailure failure) => failure.Kind switch {
        PlanFailureKind.Refused => ("the server refused the plan for now", ""),
        PlanFailureKind.ServerError => ($"the server answered with an error (HTTP {failure.Status})", ""),
        PlanFailureKind.NoPlan => ($"the server answered without a plan (HTTP {failure.Status})", ""),
        PlanFailureKind.SignIn => ($"the server rejected this PC's sign-in (HTTP {failure.Status})", PairAdvice),
        PlanFailureKind.Clock => ("the server rejected this PC's sign-in because the PC's clock is off", " Correct the time in Windows' date and time settings."),
        PlanFailureKind.NotPaired => ("this PC isn't paired", " Pair it: " + PairSteps),
        _ => ("no network", ""),
    };

    private static string FallbackWarning(PlanFailure failure, bool saved) {
        if (failure.Kind == PlanFailureKind.Network) {
            return saved ? "Launcher: no network; using the last saved plan." : "Launcher: no network and no saved plan; NINA isn't started.";
        }
        var (what, advice) = Explain(failure);
        return saved ? $"Launcher: {what}; using the last saved plan.{advice}" : $"Launcher: {what} and there is no saved plan; NINA isn't started.{advice}";
    }

    /// <summary>The run's result message when there is no plan at all (NINA isn't started).</summary>
    private static string NoPlanMessage(PlanFailure failure) => failure.Kind switch {
        PlanFailureKind.Network => "No network and no saved startup plan.",
        PlanFailureKind.Refused => "The server refused the startup plan for now and there is no saved plan.",
        _ => Capitalised(Explain(failure).What) + " and there is no saved startup plan." + Explain(failure).Advice,
    };

    private static string Capitalised(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private async Task ReportAsync(LauncherStatus status, CancellationToken token) {
        var key = credential();
        if (key is null) return;
        try {
            // No folder of this PC goes with a status: every text in it is cut to file names first.
            var sent = status with {
                Message = global::NightManager.Core.Privacy.PathScrubber.Scrub(status.Message),
                Instances = status.Instances.Select(i => i with { Note = global::NightManager.Core.Privacy.PathScrubber.Scrub(i.Note) }).ToList(),
            };
            await transport.PostJsonAsync(StatusPath, NmJson.Serialize(sent), key, token);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            log.Info($"Launcher: status not sent ({ex.Message}).");
        }
    }

    private static string RigDirectory(string root, string profileId) => Path.Combine(root, "rigs", profileId);

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " UTC";

    private LauncherPlanResponse? LoadCache() {
        try {
            return File.Exists(cachePath) ? NmJson.Deserialize<LauncherPlanResponse>(File.ReadAllText(cachePath)) : null;
        } catch (Exception) {
            return null;
        }
    }

    private void SaveCache(LauncherPlanResponse response) {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            File.WriteAllText(cachePath, NmJson.Serialize(response));
        } catch (Exception ex) {
            log.Warning($"Launcher: couldn't save the plan for offline starts ({ex.Message}).");
        }
    }
}

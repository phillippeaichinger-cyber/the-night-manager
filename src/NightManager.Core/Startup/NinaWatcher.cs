using NightManager.Core.Json;
using NightManager.Core.Logging;
using NightManager.Core.Security;
using NightManager.Core.Sync;

namespace NightManager.Core.Startup;

/// <summary>
/// The Launcher's always-on part (docs/RESTART-NINA.md): every few seconds it looks at NINA's processes and the
/// plugin's heartbeat files, which costs nothing. It talks to the server only when a rig is in trouble (frozen,
/// silent, crashed) or when the plugin passes on a request, and then asks one question: does someone want this NINA
/// restarted? It never restarts anything by itself.
/// </summary>
public sealed class NinaWatcher {
    public const string WatchPath = "/v2/launcher/watch";
    /// <summary>Left in the launcher folder by the plugin when a restart request arrived through NINA: ask the server now.</summary>
    public const string WakeFileName = "watch-wake";
    /// <summary>Left by the plugin when it has a newer Launcher to install: the watcher steps aside once it's idle.</summary>
    public const string UpdateFileName = "watch-update";
    /// <summary>How often the processes and heartbeat files are looked at (local only).</summary>
    public static readonly TimeSpan LocalTick = TimeSpan.FromSeconds(10);

    private readonly INinaProcessHost host;
    private readonly IApiTransport transport;
    private readonly Func<ApiCredential?> credential;
    private readonly string root;
    private readonly Func<LauncherSettings> settings;
    private readonly Func<StartupInventory> inventory;
    private readonly INmLog log;
    private readonly string version;
    private readonly DateTimeOffset bootedAt;
    private readonly Dictionary<int, DateTimeOffset> notRespondingSince = [];
    private readonly HashSet<string> handled = new(StringComparer.Ordinal);
    private DateTimeOffset? troubleSince;
    private DateTimeOffset? lastPoll;
    private string lastStates = string.Empty;
    private bool saidHello;

    public NinaWatcher(INinaProcessHost host, IApiTransport transport, Func<ApiCredential?> credential, string root,
        Func<LauncherSettings> settings, Func<StartupInventory> inventory, DateTimeOffset bootedAt, INmLog? log = null, string version = "") {
        this.host = host;
        this.transport = transport;
        this.credential = credential;
        this.root = root;
        this.settings = settings;
        this.inventory = inventory;
        this.bootedAt = bootedAt;
        this.log = log ?? NullLog.Instance;
        this.version = version;
    }

    /// <summary>Server calls made so far (for the log, and for tests of "nothing wrong, nothing sent").</summary>
    public int Polls { get; private set; }

    /// <summary>
    /// How often the server is asked while a rig is in trouble: often at first (someone is probably looking at their
    /// phone), then less. A rig left frozen all day costs a few hundred small requests, not thousands.
    /// </summary>
    public static TimeSpan PollInterval(TimeSpan inTrouble) =>
        inTrouble < TimeSpan.FromHours(2) ? TimeSpan.FromSeconds(20)
        : inTrouble < TimeSpan.FromHours(12) ? TimeSpan.FromSeconds(60)
        : TimeSpan.FromMinutes(5);

    public async Task RunAsync(CancellationToken token) {
        log.Info("Watcher: watching NINA (it is only ever restarted when someone asks from the app).");
        while (!token.IsCancellationRequested) {
            if (!await TickAsync(token)) return;
            await host.Delay(LocalTick, token);
        }
    }

    /// <summary>One look. False: the watcher should stop (switched off on this PC, or a newer Launcher is waiting).</summary>
    public async Task<bool> TickAsync(CancellationToken token) {
        var current = settings();
        if (!current.AllowRestart) {
            log.Info("Watcher: \"Allow restarting NINA from the app\" is off on this PC; stopping.");
            return false;
        }
        if (Take(UpdateFileName)) {
            log.Info("Watcher: a newer Launcher is waiting; stopping so it can be installed.");
            return false;
        }

        var now = host.Now;
        var processes = host.Processes();
        foreach (var gone in notRespondingSince.Keys.Where(pid => !processes.Any(p => p.Pid == pid && !p.Responding)).ToList()) notRespondingSince.Remove(gone);
        foreach (var hung in processes.Where(p => !p.Responding)) notRespondingSince.TryAdd(hung.Pid, now);
        var health = NinaHealth.Evaluate(NinaHeartbeat.LoadAll(root), processes, now, bootedAt, notRespondingSince);

        var trouble = health.Any(h => WatchStates.NeedsHelp(h.State));
        troubleSince = trouble ? troubleSince ?? now : null;
        var states = string.Join(";", health.OrderBy(h => h.ProfileId).Select(h => h.ProfileId + "=" + h.State));
        var woken = Take(WakeFileName);
        var due = woken || !saidHello || states != lastStates && (trouble || lastStates.Length > 0)
            || trouble && (lastPoll is not { } last || now - last >= PollInterval(now - troubleSince!.Value));
        lastStates = states;
        if (!due) return true;

        saidHello = true;
        var request = await SendAsync(new WatchReport { WatcherVersion = version, AllowRestart = true, Instances = health }, token);
        if (request is not null && handled.Add(request.Id)) {
            var restarter = new NinaRestarter(host, root, log);
            await restarter.RunAsync(new NinaRestarter.Inputs { Request = request, Settings = settings(), Inventory = inventory() },
                (step, t) => SendAsync(new WatchReport { WatcherVersion = version, AllowRestart = true, Restart = step }, t), token);
            notRespondingSince.Clear();
            troubleSince = null;
            lastStates = string.Empty;
            saidHello = false;  // the next look reports how things stand after the restart
        }
        return true;
    }

    private async Task<RestartRequest?> SendAsync(WatchReport report, CancellationToken token) {
        lastPoll = host.Now;
        if (credential() is not { } key) return null;
        try {
            Polls++;
            var result = await transport.PostJsonAsync(WatchPath, NmJson.Serialize(report), key, token);
            if (result.IsSuccess && result.Body is { Length: > 0 } body) return NmJson.Deserialize<WatchResponse>(body)?.Request;
            if (!result.IsSuccess) log.Debug($"Watcher: the server answered {result.StatusCode}.");
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            log.Debug($"Watcher: server not reachable ({ex.Message}).");
        }
        return null;
    }

    private bool Take(string name) {
        var path = Path.Combine(root, "launcher", name);
        try {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        } catch (Exception) {
            return false;
        }
    }
}

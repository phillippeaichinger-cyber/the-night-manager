using NightManager.Core.Contracts;
using NightManager.Core.Live;
using NightManager.Core.Outbox;
using NightManager.Core.Settings;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The hub link (docs/HUB-CLIENT-PLUGIN.md): while the server has the hub switched on for this observatory, one
    /// WebSocket to the hub carries the rig's live state every second (watched or not), the night's guide blocks, a
    /// copy of every record and command result, and commands come back over it. Dual-send: Firebase and /v2/ingest go
    /// on exactly as before, and nothing of theirs waits for the hub. Off unless the server says otherwise (and always
    /// off in the normal plugin for now). Everything here runs on the thread pool, never on NINA's threads.
    /// </summary>
    public sealed partial class NightManagerService {
        private readonly object hubGate = new();
        private HubSwitch hubSwitch = HubSwitch.Off;
        private volatile HubLink hub;
        private CancellationTokenSource hubLifetime;
        /// <summary>The hub's copy of the outbox (made with the outbox; filled only while <see cref="HubWanted"/>).</summary>
        private DestinationQueue hubRecords;

        /// <summary>For the options page and support: what the hub link is doing.</summary>
        public string HubLinkStatus {
            get {
                var link = hub;
                return link is null ? "Hub link off."
                    : link.IsConnected ? $"Hub link connected ({link.Watchers} watching)."
                    : "Hub link on, not connected.";
            }
        }

        /// <summary>
        /// The hub gets data: the server switched it on, "Send data" is on, and live updates are on (NINA's "Live
        /// updates" tick and the owner's switch in the app). Otherwise there is no socket and no record is copied.
        /// </summary>
        private bool HubWanted() => hubSwitch.Enabled && Settings?.Enabled == true && DataOn(DataFeatures.Live);

        /// <summary>After each answer from the server: start, stop or move the link as its switch says.</summary>
        private void ApplyHubSwitch() {
            try {
                var wanted = sync?.Hub ?? HubSwitch.Off;
                lock (hubGate) {
                    if (!wanted.Enabled && hubRecords is { Count: > 0 } stale) {
                        stale.Clear(); // copies kept from a run when the hub was on: nothing stale goes later
                    }
                    if (wanted == hubSwitch) {
                        return;
                    }
                    var was = hubSwitch;
                    StopHubLink();
                    hubSwitch = wanted;
                    if (!wanted.Enabled) {
                        if (was.Enabled) {
                            NinaLog.Instance.Info("Hub link off: the server switched it off for this observatory.");
                        }
                        return;
                    }
                    NinaLog.Instance.Info($"Hub link on ({(wanted.Mode == HubMode.Primary ? "primary asked; this version dual-sends" : "dual-send")}): {wanted.Url}");
                    var lifetimeSource = new CancellationTokenSource();
                    var link = new HubLink(new HubLinkOptions {
                        HubUrl = wanted.Url,
                        RigId = RigId,
                        Credential = CurrentCredential,
                        Snapshot = () => lastSnapshot,
                        Allowed = HubWanted,
                        GuidingAllowed = () => DataOn(DataFeatures.Guiding),
                        LowBandwidth = () => Installation?.LowBandwidth == true,
                        NightLog = () => nightLog,
                        GuideUnit = () => collector.GuideSteps.PixelScale > 0 ? "arcsec" : "px",
                        Records = hubRecords,
                        OnCommand = OnHubCommand,
                    }, new WebSocketHubConnector($"NightManager-NINA/{PluginVersion}"), log: NinaLog.Instance);
                    hubLifetime = lifetimeSource;
                    hub = link;
                    _ = Task.Run(() => link.RunAsync(lifetimeSource.Token)).ContinueWith(_ => lifetimeSource.Dispose(), TaskScheduler.Default);
                }
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Hub link not started: {ex.Message}");
            }
        }

        /// <summary>NINA is closing, the profile changed or the plugin was switched off: the link says goodbye and goes.</summary>
        private void StopHub() {
            lock (hubGate) {
                StopHubLink();
                hubSwitch = HubSwitch.Off;
            }
        }

        private void StopHubLink() {
            hub = null;
            try {
                hubLifetime?.Cancel();
            } catch (ObjectDisposedException) {
            }
            hubLifetime = null;
        }

        /// <summary>
        /// A command came over the hub. It goes through the same executor as one from the check-in answer, which runs
        /// each command id once (the same command usually arrives both ways during dual-send), never after it expired,
        /// and its result goes out through the outbox: to the server as always, and to the hub as a record.
        /// True (the hub is told "received") once it is handed over; the work itself happens off this thread.
        /// </summary>
        private bool OnHubCommand(RemoteCommand command) {
            if (commands is null || lifetime is null || lifetime.IsCancellationRequested) {
                return false;
            }
            var epoch = sync.AccountEpoch;
            _ = Task.Run(() => RunCommands(epoch, [command]));
            return true;
        }
    }
}

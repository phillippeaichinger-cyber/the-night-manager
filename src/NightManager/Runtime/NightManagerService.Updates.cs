using NightManager.Core.Contracts;
using NightManager.Core.Settings;
using NightManager.Core.Updates;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The owner's support ID and "a newer plugin is out", from the server's answer to each batch (docs/VERSIONS.md).
    /// Kept in the PC's settings so the options show them offline; each new version is said once. Nothing installs.
    /// </summary>
    public sealed partial class NightManagerService {
        private readonly object updatesGate = new();

        /// <summary>The observatory owner's support ID as shown ("NM-7K3-QX9"); null until the server has said.</summary>
        public string SupportIdText => IsPaired ? PluginUpdates.DisplaySupportId(Installation?.SupportId) : null;

        /// <summary>As stored, for copying ("NM-7K3QX9").</summary>
        public string SupportId => IsPaired ? Installation?.SupportId : null;

        /// <summary>The newest plugin while it's newer than this one; null otherwise.</summary>
        public Release NewerPlugin => Installation?.LatestPlugin is { } latest && PluginUpdates.IsNewer(latest.Version, PluginVersion) ? latest : null;

        private void OnServerAnswered(object sender, IngestResponse answer) {
            // Whether a phone can be reached (NightManagerService.Alerts.cs): kept in memory, as it's only true now.
            // The hub switch (NightManagerService.Hub.cs): on, off or moved, as this answer says.
            ApplyHubSwitch();
            NoteAccount();
            NoteAlertReach(answer.AlertReach);
            NoteServerAnswer(answer);
            // Starting values from rigs like this one (NightManagerService.Fleet.cs): sent with some answers only.
            if (answer.Fleet is not null) fleetStart = answer.Fleet;
            try {
                var supportId = string.IsNullOrWhiteSpace(answer.SupportId) ? null : answer.SupportId.Trim();
                var latest = answer.LatestPlugin is { Version.Length: > 0 } release ? release : null;
                var known = Installation;
                // Older servers send neither: keep what we had. Most answers change nothing, so no disk at all.
                if ((supportId is null || supportId == known?.SupportId)
                    && (latest is null || latest == known?.LatestPlugin)
                    && !PluginUpdates.ShouldAnnounce(latest, PluginVersion, known?.AnnouncedPluginVersion)) {
                    return;
                }

                bool announce;
                lock (updatesGate) {
                    // Another NINA on this PC may have saved (or said it) already: decide on what's on disk.
                    var current = FreshInstallation();
                    announce = PluginUpdates.ShouldAnnounce(latest, PluginVersion, current.AnnouncedPluginVersion);
                    var merged = (current with {
                        SupportId = supportId ?? current.SupportId,
                        LatestPlugin = latest ?? current.LatestPlugin,
                        AnnouncedPluginVersion = announce ? latest.Version : current.AnnouncedPluginVersion,
                    }).Normalized();
                    merged.Save(InstallationSettingsPath);
                    Installation = merged;
                }

                if (announce) {
                    NinaLog.Instance.Info($"Plugin {latest.Version} is out (this is {PluginVersion}).");
                    NINA.Core.Utility.Notification.Notification.ShowInformation(PluginUpdates.Notice(latest));
                }
                StatusChanged?.Invoke(this, EventArgs.Empty);
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Could not keep the support ID and release: {ex.Message}");
            }
        }

        /// <summary>Unlinked: the next pairing may be someone else's, so forget whose support ID this was.</summary>
        private void ForgetSupportId() {
            try {
                lock (updatesGate) {
                    var current = FreshInstallation();
                    if (current.SupportId is null) {
                        return;
                    }
                    var merged = (current with { SupportId = null }).Normalized();
                    merged.Save(InstallationSettingsPath);
                    Installation = merged;
                }
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Could not clear the support ID: {ex.Message}");
            }
        }
    }
}

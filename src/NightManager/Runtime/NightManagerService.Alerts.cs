using NightManager.Core.Alerts;
using NightManager.Core.Contracts;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Whether a phone can get this PC's alerts, as the server says with each check-in (docs/ALERT-REACH.md), and
    /// "Send a test alert". Nothing is asked for on a timer: the state rides on the answers the plugin already gets.
    /// </summary>
    public sealed partial class NightManagerService {
        /// <summary>The server's latest word; null until it has said (not paired, offline since start, or an older server).</summary>
        public AlertReach AlertReach { get; private set; }

        /// <summary>From a check-in's answer or a test alert's: the options page hears of a change.</summary>
        public void NoteAlertReach(AlertReach reach) {
            if (reach is null || reach == AlertReach) {
                return;
            }
            AlertReach = reach;
            if (AlertReachText.For(reach) is { } warning) {
                NinaLog.Instance.Warning($"{warning.Title} ({reach.Reason ?? "no reason given"}).");
            }
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Unlinked: the next pairing may be another account's.</summary>
        private void ForgetAlertReach() => AlertReach = null;

        /// <summary>Test alerts with this PC's credential, or null when not paired.</summary>
        public AlertTestClient AlertTests() =>
            transport is not null && CurrentCredential() is { } current ? new AlertTestClient(transport, current) : null;
    }
}

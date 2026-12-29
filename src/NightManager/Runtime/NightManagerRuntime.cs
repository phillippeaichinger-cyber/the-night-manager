namespace NightManager.Plugin.Runtime {
    /// <summary>What sequence instructions may ask of the running Night Manager.</summary>
    public interface INightManagerRuntime {
        bool IsPaired { get; }

        /// <summary>
        /// Null when "Pause and finish from the phone" is ticked for this profile; otherwise the issue the instructions
        /// that wait for the phone show, so a sequence never waits for an answer that would be refused.
        /// </summary>
        string PhoneControlIssue { get; }

        void SendUserNotification(string title, string message, string severity);

        /// <summary>
        /// A message from the sequence for the phone ("Notify my phone", "Send latest image"): refused straight away when
        /// it can't reach the app at all (not paired, switched off), otherwise sent and given a few seconds to reach the
        /// server. Offline, it stays queued and goes out when the internet is back.
        /// </summary>
        Task<SendOutcome> SendToPhoneAsync(string kind, string severity, string title, string message, IReadOnlyDictionary<string, object> data, CancellationToken token);

        /// <summary>Queues any event for the app (and a push, for the kinds the backend notifies about).</summary>
        void SendEvent(string kind, string severity, string title, string message, IReadOnlyDictionary<string, object> data = null);

        /// <summary>Questions, alarms, pause and finish between the sequence and the phone.</summary>
        NightManager.Core.Sequencing.PhoneControl Phone { get; }

        /// <summary>The latest state sent to the app (for message placeholders).</summary>
        NightManager.Core.Contracts.ObservatorySnapshot CurrentSnapshot { get; }

        string RigName { get; }

        /// <summary>The newest light frame's id, for "Send latest image".</summary>
        string LatestFrameId { get; }

        int LightFramesThisSequence { get; }

        /// <summary>
        /// Ends the session once NINA's image-save queue has drained, so frames still being saved
        /// when the sequence reaches its end area are counted in tonight's session and cull list.
        /// </summary>
        Task EndSessionAsync(string reason, IProgress<string> progress, CancellationToken token);

        /// <summary>Tells the app the night is over and a shutdown may follow (no alarm when the PC goes quiet).</summary>
        void AnnounceNightEnding(string message);
    }

    /// <summary>How a message for the phone fared: on the server (pushed from there), queued, or refused and why.</summary>
    public sealed record SendOutcome(bool Delivered, bool Queued, string Problem) {
        public static SendOutcome Sent { get; } = new(true, false, null);
        public static SendOutcome Waiting(string why) => new(false, true, why);
        public static SendOutcome Refused(string why) => new(false, false, why);
    }

    /// <summary>
    /// NINA composes the plugin manifest and its sequence items in separate MEF containers, so
    /// instructions cannot import the running service. The service publishes itself here instead.
    /// </summary>
    public static class NightManagerRuntime {
        private static volatile INightManagerRuntime current;

        public static INightManagerRuntime Current {
            get => current;
            internal set => current = value;
        }
    }
}

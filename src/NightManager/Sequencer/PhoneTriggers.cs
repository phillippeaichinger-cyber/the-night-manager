using Newtonsoft.Json;
using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Sequencing;
using NightManager.Plugin.Runtime;
using NINA.Core.Model;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Validations;
using System.ComponentModel.Composition;

namespace NightManager.Plugin.Sequencer {

    /// <summary>
    /// Failures are reported automatically for the whole sequence. This trigger only changes how for its block:
    /// silence it, ignore some instructions, raise the level, or hear about every failed attempt.
    /// </summary>
    [Export(typeof(ISequenceTrigger))]
    [ExportMetadata("Name", "Failures to my phone")]
    [ExportMetadata("Description", "Failures are already sent to your phone. Put this in a block to change how: ignore instructions, set the level, or notify on every attempt.")]
    [ExportMetadata("Category", "The Night Manager")]
    [ExportMetadata("Icon", "ExclamationCircledSVG")]
    [JsonObject(MemberSerialization.OptIn)]
    public class FailuresToPhoneTrigger : SequenceTrigger {
        /// <summary>Tells the plugin which sequence this sits in, so an idle sequence's root can be found (public API).</summary>
        public override void AfterParentChanged() {
            base.AfterParentChanged();
            SequencerAccess.NoteOwnItemParent(Parent);
        }
        private bool notify = true;
        private string level = "auto";
        private string ignore = string.Empty;
        private bool everyAttempt;

        [ImportingConstructor]
        public FailuresToPhoneTrigger() {
        }

        private FailuresToPhoneTrigger(FailuresToPhoneTrigger source) : this() {
            CopyMetaData(source);
            Notify = source.Notify;
            Level = source.Level;
            Ignore = source.Ignore;
            EveryAttempt = source.EveryAttempt;
        }

        public static IReadOnlyList<string> Levels { get; } = ["auto", Severity.Info, Severity.Warning, Severity.Critical];

        [JsonProperty] public bool Notify { get => notify; set { notify = value; RaisePropertyChanged(); } }
        [JsonProperty] public string Level { get => level; set { level = Levels.Contains(value) ? value : "auto"; RaisePropertyChanged(); } }
        /// <summary>Comma-separated instruction names (or parts) that never notify.</summary>
        [JsonProperty] public string Ignore { get => ignore; set { ignore = value ?? string.Empty; RaisePropertyChanged(); } }
        [JsonProperty] public bool EveryAttempt { get => everyAttempt; set { everyAttempt = value; RaisePropertyChanged(); } }

        public FailurePolicy ToPolicy() => new() {
            Notify = Notify,
            Level = Level == "auto" ? null : Level,
            Ignore = Ignore.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            EveryAttempt = EveryAttempt,
        };

        // Never runs anything itself: the failure watch reads its settings.
        public override bool ShouldTrigger(ISequenceItem previousItem, ISequenceItem nextItem) => false;

        public override Task Execute(ISequenceContainer context, IProgress<ApplicationStatus> progress, CancellationToken token) => Task.CompletedTask;

        public override object Clone() => new FailuresToPhoneTrigger(this);

        public override string ToString() => $"Category: {Category}, Item: {nameof(FailuresToPhoneTrigger)}, Notify: {Notify}, Level: {Level}";
    }

    /// <summary>
    /// "Pause after this sub": put in a sequence (its global triggers, or a target's), it holds the sequence between
    /// two instructions once Pause was tapped in the app, until Resume. NINA runs triggers between instructions, so
    /// the exposure in progress finishes and is saved first. Nothing is stopped: the mount tracks, guiding and
    /// cooling carry on. Without this trigger, Pause only acts at the next Pause point.
    /// </summary>
    [Export(typeof(ISequenceTrigger))]
    [ExportMetadata("Name", "Pause from my phone")]
    [ExportMetadata("Description", "When you tap Pause in the app, the sequence holds after the instruction in progress (the sub being taken is finished first) until you tap Resume. Tracking, guiding and cooling carry on.")]
    [ExportMetadata("Category", "The Night Manager")]
    [ExportMetadata("Icon", "PauseSVG")]
    [JsonObject(MemberSerialization.OptIn)]
    public class PauseFromPhoneTrigger : SequenceTrigger, IValidatable {
        private int maxWaitMinutes;

        // The phone's Pause/Finish is refused unless its tick is on: say so here instead of waiting for nothing.
        private IList<string> issues = new List<string>();

        public IList<string> Issues {
            get => issues;
            set {
                issues = value;
                RaisePropertyChanged();
            }
        }

        public bool Validate() {
            var off = NightManagerRuntime.Current is { IsPaired: true } runtime ? runtime.PhoneControlIssue : null;
            Issues = off is null ? new List<string>() : new List<string> { off };
            // An issue to read, not a reason to refuse (the same as the phone instructions).
            return true;
        }

        public override void AfterParentChanged() {
            base.AfterParentChanged();
            SequencerAccess.NoteOwnItemParent(Parent);
            Validate();
        }

        [ImportingConstructor]
        public PauseFromPhoneTrigger() {
        }

        private PauseFromPhoneTrigger(PauseFromPhoneTrigger source) : this() {
            CopyMetaData(source);
            MaxWaitMinutes = source.MaxWaitMinutes;
        }

        /// <summary>Carry on by itself after this long (0: hold until resumed).</summary>
        [JsonProperty] public int MaxWaitMinutes { get => maxWaitMinutes; set { maxWaitMinutes = Math.Clamp(value, 0, 24 * 60); RaisePropertyChanged(); } }

        public override bool ShouldTrigger(ISequenceItem previousItem, ISequenceItem nextItem) => NightManagerRuntime.Current?.Phone.Paused == true;

        public override async Task Execute(ISequenceContainer context, IProgress<ApplicationStatus> progress, CancellationToken token) {
            var runtime = NightManagerRuntime.Current;
            if (runtime is null || !runtime.Phone.Paused) {
                return;
            }
            runtime.SendEvent(EventKinds.SequencePaused, Severity.Info, "Paused from the phone", "The sequence is holding between two instructions. Tap Resume in the app to carry on.");
            progress?.Report(new ApplicationStatus { Status = "Paused from the phone" });
            await runtime.Phone.HoldIfPausedAsync(MaxWaitMinutes > 0 ? TimeSpan.FromMinutes(MaxWaitMinutes) : null, token);
            runtime.SendEvent(EventKinds.SequenceResumed, Severity.Info, "Sequence resumed", null);
        }

        public override object Clone() => new PauseFromPhoneTrigger(this);

        public override string ToString() => $"Category: {Category}, Item: {nameof(PauseFromPhoneTrigger)}, MaxWaitMinutes: {MaxWaitMinutes}";
    }

    /// <summary>A quiet progress push every N light frames and/or every N minutes.</summary>
    [Export(typeof(ISequenceTrigger))]
    [ExportMetadata("Name", "Progress to my phone")]
    [ExportMetadata("Description", "Sends a quiet progress notification every N subs and/or every N minutes.")]
    [ExportMetadata("Category", "The Night Manager")]
    [ExportMetadata("Icon", "HFRHistorySVG")]
    [JsonObject(MemberSerialization.OptIn)]
    public class ProgressToPhoneTrigger : SequenceTrigger {
        /// <summary>Tells the plugin which sequence this sits in, so an idle sequence's root can be found (public API).</summary>
        public override void AfterParentChanged() {
            base.AfterParentChanged();
            SequencerAccess.NoteOwnItemParent(Parent);
        }
        private int everySubs = 10;
        private int everyMinutes;
        private string message = "{target}: {accepted}/{subs} subs, {usable} usable, HFR {hfr}";
        private int lastFrames;
        private DateTimeOffset lastSent = DateTimeOffset.UtcNow;

        [ImportingConstructor]
        public ProgressToPhoneTrigger() {
        }

        private ProgressToPhoneTrigger(ProgressToPhoneTrigger source) : this() {
            CopyMetaData(source);
            EverySubs = source.EverySubs;
            EveryMinutes = source.EveryMinutes;
            Message = source.Message;
        }

        [JsonProperty] public int EverySubs { get => everySubs; set { everySubs = Math.Clamp(value, 0, 1000); RaisePropertyChanged(); } }
        [JsonProperty] public int EveryMinutes { get => everyMinutes; set { everyMinutes = Math.Clamp(value, 0, 24 * 60); RaisePropertyChanged(); } }
        [JsonProperty] public string Message { get => message; set { message = value; RaisePropertyChanged(); } }

        public static string PlaceholderHelp => "Placeholders: " + MessageTokens.Help;

        public override void SequenceBlockInitialize() {
            lastFrames = NightManagerRuntime.Current?.LightFramesThisSequence ?? 0;
            lastSent = DateTimeOffset.UtcNow;
            base.SequenceBlockInitialize();
        }

        public override bool ShouldTrigger(ISequenceItem previousItem, ISequenceItem nextItem) {
            var frames = NightManagerRuntime.Current?.LightFramesThisSequence ?? 0;
            var bySubs = EverySubs > 0 && frames - lastFrames >= EverySubs;
            var byTime = EveryMinutes > 0 && DateTimeOffset.UtcNow - lastSent >= TimeSpan.FromMinutes(EveryMinutes);
            return bySubs || byTime;
        }

        public override Task Execute(ISequenceContainer context, IProgress<ApplicationStatus> progress, CancellationToken token) {
            var runtime = NightManagerRuntime.Current;
            lastFrames = runtime?.LightFramesThisSequence ?? 0;
            lastSent = DateTimeOffset.UtcNow;
            runtime?.SendEvent(EventKinds.UserProgress, Severity.Info, "Progress",
                MessageTokens.Resolve(Message, runtime.CurrentSnapshot, runtime.RigName));
            return Task.CompletedTask;
        }

        public override object Clone() => new ProgressToPhoneTrigger(this);

        public override string ToString() => $"Category: {Category}, Item: {nameof(ProgressToPhoneTrigger)}, EverySubs: {EverySubs}, EveryMinutes: {EveryMinutes}";
    }

    /// <summary>
    /// Keeps a loop going until you tap "Finish night" in the app. Unlike aborting, the rest of the sequence
    /// (park, warm, close) still runs. The current instruction finishes first.
    /// </summary>
    [Export(typeof(ISequenceCondition))]
    [ExportMetadata("Name", "Loop until finished from phone")]
    [ExportMetadata("Description", "Loops until you tap \"Finish night\" in the app. The end-of-sequence steps (park, warm, close) still run, unlike Abort.")]
    [ExportMetadata("Category", "The Night Manager")]
    [ExportMetadata("Icon", "LoopSVG")]
    [JsonObject(MemberSerialization.OptIn)]
    public class LoopUntilFinishedFromPhoneCondition : SequenceCondition, IValidatable {
        // The phone's Pause/Finish is refused unless its tick is on: say so here instead of waiting for nothing.
        private IList<string> issues = new List<string>();

        public IList<string> Issues {
            get => issues;
            set {
                issues = value;
                RaisePropertyChanged();
            }
        }

        public bool Validate() {
            var off = NightManagerRuntime.Current is { IsPaired: true } runtime ? runtime.PhoneControlIssue : null;
            Issues = off is null ? new List<string>() : new List<string> { off };
            // An issue to read, not a reason to refuse (the same as the phone instructions).
            return true;
        }

        public override void AfterParentChanged() {
            base.AfterParentChanged();
            SequencerAccess.NoteOwnItemParent(Parent);
            Validate();
        }

        [ImportingConstructor]
        public LoopUntilFinishedFromPhoneCondition() {
        }

        private LoopUntilFinishedFromPhoneCondition(LoopUntilFinishedFromPhoneCondition source) : this() {
            CopyMetaData(source);
        }

        public override bool Check(ISequenceItem previousItem, ISequenceItem nextItem) =>
            NightManagerRuntime.Current?.Phone.FinishRequested != true;

        public override object Clone() => new LoopUntilFinishedFromPhoneCondition(this);

        public override string ToString() => $"Category: {Category}, Item: {nameof(LoopUntilFinishedFromPhoneCondition)}";
    }
}

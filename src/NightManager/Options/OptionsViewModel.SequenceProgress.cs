using CommunityToolkit.Mvvm.ComponentModel;

namespace NightManager.Plugin.Options {
    /// <summary>The loaded sequence across nights: reset at dusk, loop progress kept, and what happened to it.</summary>
    public sealed partial class OptionsViewModel {
        [ObservableProperty]
        private bool resetSequenceAtDusk;

        [ObservableProperty]
        private bool carryLoopProgress;

        /// <summary>A changed sequence file, a restore, what couldn't be restored; null when there's nothing to say.</summary>
        [ObservableProperty]
        private string sequenceNotice;

        partial void OnResetSequenceAtDuskChanged(bool value) => Apply(s => s with { ResetSequenceAtDusk = value });

        partial void OnCarryLoopProgressChanged(bool value) => Apply(s => s with { CarryLoopProgress = value });

        /// <summary>Called from Refresh, inside its "don't apply" block.</summary>
        private void LoadSequenceProgressSettings(NightManager.Core.Settings.RigSettings settings) {
            ResetSequenceAtDusk = settings.ResetSequenceAtDusk;
            CarryLoopProgress = settings.CarryLoopProgress;
        }

        private void RefreshSequenceNotice() => SequenceNotice = service.SequenceNotice;
    }
}

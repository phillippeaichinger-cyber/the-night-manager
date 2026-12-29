using CommunityToolkit.Mvvm.ComponentModel;
using NightManager.Core.Analysis.DualBand;
using NightManager.Core.Settings;
using System.Collections.ObjectModel;

namespace NightManager.Plugin.Options {
    /// <summary>One of NINA's filters on the options page: whether colour subs through it are graded per channel.</summary>
    public sealed partial class DualBandFilterRow : ObservableObject {
        public static IReadOnlyList<string> ModeLabels { get; } = ["Auto (from the name)", "Dual-band", "Not dual-band"];

        private readonly Action<DualBandFilterRow> changed;

        public DualBandFilterRow(string name, DualBandMode mode, Action<DualBandFilterRow> changed) {
            Name = name;
            modeIndex = (int)mode;
            this.changed = changed;
        }

        public string Name { get; }

        public DualBandMode Mode => (DualBandMode)Math.Clamp(ModeIndex, 0, 2);

        /// <summary>What Auto makes of the name.</summary>
        public string Hint => Mode == DualBandMode.Auto
            ? DualBandFilters.LooksDualBand(Name) ? "Auto: looks like a dual-band filter, graded per channel." : "Auto: not dual-band by its name."
            : null;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(Hint))]
        private int modeIndex;

        partial void OnModeIndexChanged(int value) => changed?.Invoke(this);
    }

    /// <summary>Dual-band grading: which filters, and a colour camera with a fixed dual-band filter (no wheel).</summary>
    public sealed partial class OptionsViewModel {
        public ObservableCollection<DualBandFilterRow> DualBandFilterRows { get; } = [];

        [ObservableProperty]
        private bool fixedDualBandFilter;

        public bool HasProfileFilters => DualBandFilterRows.Count > 0;

        /// <summary>The row lists one choice per filter of the NINA profile: with none, it says why there is nothing to choose.</summary>
        public string NoProfileFiltersNote => HasProfileFilters ? string.Empty
            : "This NINA profile has no filters in its filter wheel list (Options > Equipment > Filter wheel), so there is nothing to choose here. Add the filters there, or use the tick below for a filter fixed in front of the camera.";

        partial void OnFixedDualBandFilterChanged(bool value) => Apply(s => s with { FixedDualBandFilter = value });

        private void LoadDualBandSettings(RigSettings settings) {
            FixedDualBandFilter = settings.FixedDualBandFilter;
            var names = service.ProfileFilterNames();
            // Filters set earlier but no longer in the profile stay listed, so a setting never silently disappears.
            var all = names.Concat(settings.DualBandFilters.Keys.Where(k => !names.Contains(k, StringComparer.OrdinalIgnoreCase))).ToList();
            var current = DualBandFilterRows.Select(r => (r.Name, r.Mode)).ToList();
            var wanted = all.Select(n => (n, DualBandFilters.ModeOf(n, settings.DualBandFilters))).ToList();
            if (current.SequenceEqual(wanted)) {
                return;
            }
            DualBandFilterRows.Clear();
            foreach (var (name, mode) in wanted) {
                DualBandFilterRows.Add(new DualBandFilterRow(name, mode, OnDualBandFilterChanged));
            }
            OnPropertyChanged(nameof(HasProfileFilters));
            OnPropertyChanged(nameof(NoProfileFiltersNote));
        }

        private void OnDualBandFilterChanged(DualBandFilterRow row) => Apply(s => {
            var modes = s.DualBandFilters
                .Where(kv => !string.Equals(kv.Key, row.Name, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            // Auto is the default: only real choices are stored.
            if (row.Mode != DualBandMode.Auto) {
                modes[row.Name] = row.Mode;
            }
            return s with { DualBandFilters = modes };
        });
    }
}

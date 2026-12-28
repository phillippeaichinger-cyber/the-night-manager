using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.Trigger;
using System.Globalization;
using System.Reflection;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The app's "Triggers" section: the triggers armed on the running containers (and inherited from their parents),
    /// how close each is to firing, and how the recent fires went. The sums live in <see cref="TriggerTracker"/>;
    /// here NINA's triggers are read through the sequencer's public interfaces and PHD2's settles are heard.
    /// </summary>
    public sealed partial class NightManagerService {
        private static readonly HashSet<string> TriggerPropertiesSkipped = [
            "Name", "Description", "Category", "Icon", "Parent", "Issues", "ShowMenu", "Status", "AllowMultiplePerSet", "IsExpanded",
        ];

        private readonly TriggerTracker triggerTracker = new();
        private Phd2EventListener phd2;

        private TriggersState TriggersFor(ObservatorySnapshot snapshot) {
            try {
                var armed = snapshot.Sequence?.Running == true ? ArmedTriggers() : null;
                return triggerTracker.Build(DateTimeOffset.UtcNow, armed, new TriggerContext {
                    MountConnected = snapshot.Mount?.Connected == true,
                    HoursToMeridian = snapshot.Mount?.HoursToMeridian,
                    FocuserTemperature = snapshot.Focuser?.Connected == true ? snapshot.Focuser.Temperature : null,
                    CurrentFilter = snapshot.FilterWheel?.CurrentFilter,
                    GuiderConnected = snapshot.Guider?.Connected == true,
                    GuiderState = snapshot.Guider?.State,
                });
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Trigger status unavailable: {ex.Message}");
                return null;
            }
        }

        /// <summary>Every enabled trigger on the containers the running items sit in, outermost first.</summary>
        private IReadOnlyList<ArmedTrigger> ArmedTriggers() {
            IReadOnlyCollection<ISequenceItem> items;
            try {
                if (!SequencerReady()) {
                    return null;
                }
                items = sequence.IsAdvancedSequenceRunning() ? sequence.GetAdvancedSequencerCurrentRunningItems()
                    : ClassicRoot() is { } classic ? SequenceReader.RunningItems(classic) : null;
            } catch (Exception) {
                return null;
            }
            var containers = new List<ISequenceContainer>();
            foreach (var item in items ?? []) {
                var chain = new List<ISequenceContainer>();
                for (var c = item as ISequenceContainer ?? item?.Parent; c is not null && chain.Count < 32; c = c.Parent) {
                    chain.Add(c);
                }
                chain.Reverse();
                foreach (var c in chain.Where(c => !containers.Contains(c))) {
                    containers.Add(c);
                }
            }
            var seen = new HashSet<ISequenceTrigger>();
            var armed = new List<ArmedTrigger>();
            foreach (var container in containers.OfType<ITriggerable>()) {
                foreach (var trigger in container.GetTriggersSnapshot() ?? []) {
                    if (trigger is null || !seen.Add(trigger) || trigger.Status == NINA.Core.Enum.SequenceEntityStatus.DISABLED || armed.Count >= 30) {
                        continue;
                    }
                    armed.Add(new ArmedTrigger {
                        Type = trigger.GetType().FullName ?? trigger.GetType().Name,
                        Name = trigger.Name ?? trigger.GetType().Name,
                        Settings = TriggerSettings(trigger),
                    });
                }
            }
            return armed;
        }

        /// <summary>A trigger's simple public properties as invariant text (settings and NINA's own counters).</summary>
        private static Dictionary<string, string> TriggerSettings(object trigger) {
            var settings = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in trigger.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
                if (!property.CanRead || property.GetIndexParameters().Length > 0 || TriggerPropertiesSkipped.Contains(property.Name)) {
                    continue;
                }
                var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                if (type != typeof(string) && !type.IsPrimitive && !type.IsEnum) {
                    continue;
                }
                try {
                    if (property.GetValue(trigger) is { } value && Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 and < 200 } text) {
                        settings[property.Name] = text;
                    }
                } catch (Exception) {
                    // A property that throws when read is just skipped.
                }
            }
            return settings;
        }

        // MARK: Guiding RMS as NINA shows it

        /// <summary>NINA's guiding graph window (PHD2 history size, 100 by default) and unit, from the active profile.</summary>
        private void TickGuidingSettings() {
            var settings = profiles.ActiveProfile?.GuiderSettings;
            if (settings is null) {
                return;
            }
            collector.GuideSteps.HistorySize = settings.PHD2HistorySize;
            collector.GuideUnit = settings.PHD2GuiderScale.ToString().Contains("PIXEL", StringComparison.OrdinalIgnoreCase) ? "px" : "arcsec";
        }

        // MARK: PHD2's settles

        /// <summary>Listens to PHD2's event server while the guider is PHD2 (read-only; nothing is sent to PHD2).</summary>
        private void TickPhd2() {
            if (lifetime is null || lifetime.IsCancellationRequested) {
                return;
            }
            if (phd2 is null || phd2.Stopped) {
                phd2 = new Phd2EventListener(
                    () => {
                        var guider = lastSnapshot?.Guider;
                        var settings = profiles.ActiveProfile?.GuiderSettings;
                        if (guider?.Connected != true || guider.Name?.Contains("PHD", StringComparison.OrdinalIgnoreCase) != true || settings is null) {
                            return null;
                        }
                        var host = string.IsNullOrWhiteSpace(settings.PHD2ServerUrl) ? "localhost" : settings.PHD2ServerUrl.Trim();
                        return (host, settings.PHD2ServerPort > 0 ? settings.PHD2ServerPort : 4400);
                    },
                    settle => {
                        triggerTracker.OnSettle(settle);
                        var since = settle.Seconds is double seconds ? settle.DoneAt - TimeSpan.FromSeconds(seconds) : (DateTimeOffset?)null;
                        collector.GuideSteps.Settled(settle.DoneAt, since);
                        nightLog?.Dithered(since ?? settle.DoneAt, settle.DoneAt);
                        PushSnapshot();
                    },
                    RecordStar,
                    began => collector.GuideSteps.DitherStarted(began));
                phd2.Start(lifetime.Token);
            }
        }
    }
}

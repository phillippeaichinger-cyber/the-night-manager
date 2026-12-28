using NightManager.Core.Contracts;
using NightManager.Core.Sequencing;
using NINA.Sequencer.Container;
using NINA.Sequencer.Utility.DateTimeProvider;
using System.Collections;
using System.Reflection;

namespace NightManager.Plugin.Runtime {
    /// <summary>
    /// The sequence's dusk and dawn against the profile it runs under (Core's <see cref="NightTimesCheck"/>): checked
    /// when a sequence starts, when the profile changes and when another sequence is loaded. An open alert while they
    /// don't fit, closed when they do again. Read only: the sequence is never changed.
    /// </summary>
    public sealed partial class NightManagerService {
        private readonly object nightTimesGate = new();
        /// <summary>The alert's message while it's open (null: closed), so the same finding isn't sent twice.</summary>
        private string nightTimesOpen;

        private void CheckNightTimes(string why) {
            try {
                var (instructions, profileName, noLocation) = OnUi(() => {
                    var root = trees?.LoadedRoot();
                    var profile = profiles.ActiveProfile;
                    var astrometry = profile?.AstrometrySettings;
                    var none = astrometry is not null && NightTimesCheck.NoLocation(astrometry.Latitude, astrometry.Longitude);
                    return (root is null ? new List<TimedInstruction>() : TimedInstructions(root), profile?.Name, none);
                });
                var verdict = NightTimesCheck.Verdict(profileName, noLocation, instructions);
                lock (nightTimesGate) {
                    if (verdict is { } v) {
                        if (nightTimesOpen == v.Message) return;
                        nightTimesOpen = v.Message;
                        NinaLog.Instance.Warning($"Night times ({why}): {v.Message}");
                        Enqueue(Event(EventKinds.SequenceNightTimes, Severity.Warning, v.Title, v.Message) with {
                            IncidentKey = NightTimesCheck.IncidentKey, IncidentPhase = "open",
                        });
                    } else if (nightTimesOpen is not null) {
                        nightTimesOpen = null;
                        Enqueue(Event(EventKinds.SequenceNightTimes, Severity.Info, "Sequence times fit the profile again", null) with {
                            IncidentKey = NightTimesCheck.IncidentKey, IncidentPhase = "resolve",
                        });
                    }
                }
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Night times check ({why}) skipped: {ex.Message}");
            }
        }

        /// <summary>
        /// Every condition, trigger and instruction with a sky-based time source (not a plain clock time), its held
        /// time and what the source gives now. By reflection, so NINA 3.2 and 3.3 both work: NINA's time items carry
        /// SelectedProvider, Hours, Minutes, Seconds and MinutesOffset.
        /// </summary>
        private static List<TimedInstruction> TimedInstructions(ISequenceRootContainer root) {
            var found = new List<TimedInstruction>();
            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
            void Visit(object entity, int depth) {
                if (entity is null || depth > 40 || !seen.Add(entity)) return;
                var type = entity.GetType();
                if (Prop(type, "SelectedProvider")?.GetValue(entity) is IDateTimeProvider provider
                    && provider.GetType().Name != "TimeProvider"
                    && Prop(type, "HasFixedTimeProvider")?.GetValue(entity) is not true
                    && Int(type, entity, "Hours") is int h && Int(type, entity, "Minutes") is int m) {
                    var expected = Expected(provider, entity);
                    if (expected is DateTime when) {
                        found.Add(new TimedInstruction {
                            Name = (entity as NINA.Sequencer.ISequenceEntity)?.Name ?? type.Name,
                            Source = provider.Name ?? provider.GetType().Name,
                            Held = new TimeSpan(h, m, Int(type, entity, "Seconds") ?? 0),
                            Expected = when.TimeOfDay,
                            OffsetMinutes = Int(type, entity, "MinutesOffset") ?? 0,
                        });
                    }
                }
                foreach (var name in new[] { "Items", "Conditions", "Triggers" }) {
                    if (Prop(type, name)?.GetValue(entity) is IEnumerable children) {
                        foreach (var child in children.Cast<object>().ToList()) Visit(child, depth + 1);
                    }
                }
            }
            Visit(root, 0);
            return found;
        }

        private static PropertyInfo Prop(Type type, string name) => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);

        private static int? Int(Type type, object owner, string name) => Prop(type, name)?.GetValue(owner) switch {
            int i => i,
            double d when double.IsFinite(d) => (int)Math.Round(d),
            _ => null,
        };

        /// <summary>The provider's time for this item now (its GetDateTime takes the item, or nothing, by version).</summary>
        private static DateTime? Expected(IDateTimeProvider provider, object entity) {
            foreach (var method in provider.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(x => x.Name == "GetDateTime")) {
                var ps = method.GetParameters();
                try {
                    if (ps.Length == 0) return method.Invoke(provider, null) as DateTime?;
                    if (ps.Length == 1 && ps[0].ParameterType.IsInstanceOfType(entity)) return method.Invoke(provider, [entity]) as DateTime?;
                } catch (TargetInvocationException) {
                    return null;
                }
            }
            return null;
        }
    }
}

using NightManager.Core.Sequencing;
using NINA.Core.Enum;
using NINA.Sequencer;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using System.Reflection;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The NINA side of saved sequence progress: reads the loaded Advanced Sequence into plain nodes, puts a restore
    /// plan back into it, and resets it to the top. Generic on purpose: a status, a loop's "CompletedIterations" and an
    /// instruction's "ExposureCount" are found by reflection, and only NINA's own types are ever written (the Core's
    /// plan decides; plugins' blocks are left alone). Call on NINA's UI thread.
    /// </summary>
    internal static class SequenceProgressKeeper {
        private const int MaxDepth = 32;
        private static readonly Assembly NinaSequencer = typeof(SequenceRootContainer).Assembly;

        public static ProgressNode Read(ISequenceContainer root) => Node(root, 0);

        private static ProgressNode Node(ISequenceItem entity, int depth) {
            var type = entity.GetType();
            var container = entity as ISequenceContainer;
            var count = container is null ? Int(entity, "ExposureCount") : null;
            return new ProgressNode {
                Type = type.FullName ?? type.Name,
                Name = entity.Name,
                IsContainer = container is not null,
                Status = Status(entity.Status),
                Builtin = type.Assembly == NinaSequencer,
                CanSetStatus = Settable(type, "Status") is not null,
                Target = (entity as IDeepSkyObjectContainer)?.Target?.TargetName is { Length: > 0 } target ? target : null,
                Count = count,
                CanSetCount = count is not null && Settable(type, "ExposureCount") is not null,
                Children = container is null || depth >= MaxDepth ? [] : container.GetItemsSnapshot().Where(i => i is not null).Select(i => Node(i, depth + 1)).ToList(),
                Loops = container is IConditionable conditionable ? Loops(conditionable) : [],
            };
        }

        private static IReadOnlyList<ProgressLoop> Loops(IConditionable conditionable) {
            var loops = new List<ProgressLoop>();
            var conditions = conditionable.GetConditionsSnapshot().ToList();
            for (var i = 0; i < conditions.Count; i++) {
                var condition = conditions[i];
                if (condition is null || Int(condition, "CompletedIterations") is not { } completed) continue;
                var type = condition.GetType();
                loops.Add(new ProgressLoop {
                    Index = i, Type = type.FullName ?? type.Name, Completed = completed, Iterations = Int(condition, "Iterations"),
                    Builtin = type.Assembly == NinaSequencer, CanSet = Settable(type, "CompletedIterations") is not null,
                });
            }
            return loops;
        }

        /// <summary>Applies the plan; returns what couldn't be applied after all, by name.</summary>
        public static IReadOnlyList<string> Apply(ISequenceContainer root, RestorePlan plan) {
            var byKey = Index(root);
            var failed = new List<string>();
            void Try(string key, string what, Action<ISequenceItem> apply) {
                if (!byKey.TryGetValue(key, out var entity)) {
                    failed.Add($"{what} (not found)");
                    return;
                }
                try {
                    apply(entity);
                } catch (Exception ex) {
                    failed.Add($"{entity.Name ?? what} ({(ex is TargetInvocationException { InnerException: { } inner } ? inner.Message : ex.Message)})");
                }
            }
            foreach (var step in plan.Finish) {
                Try(step.Key, step.Key, e => Set(e, "Status", step.Status == ProgressStatus.Skipped ? SequenceEntityStatus.SKIPPED : SequenceEntityStatus.FINISHED));
            }
            foreach (var loop in plan.Loops) {
                Try(loop.Key, loop.Key, e => {
                    var conditions = ((IConditionable)e).GetConditionsSnapshot().ToList();
                    Set(conditions[loop.Index], "CompletedIterations", loop.Completed);
                });
            }
            foreach (var count in plan.Counts) {
                Try(count.Key, count.Key, e => Set(e, "ExposureCount", count.Count));
            }
            return failed;
        }

        /// <summary>
        /// Every step back to not done and every loop back to 0, as if the sequence had just been loaded. Switched-off
        /// steps stay off. Returns how many steps were done before.
        /// </summary>
        public static int Reset(ISequenceRootContainer root) {
            var all = new List<ISequenceItem>();
            void Collect(ISequenceItem item, int depth) {
                if (item is null || depth > MaxDepth) return;
                all.Add(item);
                if (item is ISequenceContainer container) {
                    foreach (var child in container.GetItemsSnapshot()) Collect(child, depth + 1);
                }
            }
            Collect(root, 0);
            var disabled = all.Where(i => i.Status == SequenceEntityStatus.DISABLED).ToHashSet();
            var wasDone = all.Count(i => i != root && i.Status is SequenceEntityStatus.FINISHED or SequenceEntityStatus.SKIPPED or SequenceEntityStatus.FAILED);

            // Innermost first, so a block's own reset finds its contents already reset.
            foreach (var item in Enumerable.Reverse(all)) {
                if (item is IConditionable conditionable) {
                    foreach (var condition in conditionable.GetConditionsSnapshot()) {
                        condition?.ResetProgress();
                        if (Int(condition, "CompletedIterations") is > 0) Set(condition, "CompletedIterations", 0);
                    }
                }
                if (!disabled.Contains(item)) {
                    item.ResetProgress();
                }
                if (item.GetType().Assembly == NinaSequencer && Int(item, "ExposureCount") is > 0 && Settable(item.GetType(), "ExposureCount") is not null) {
                    Set(item, "ExposureCount", 0);
                }
            }
            // Whatever ResetProgress didn't put back (or switched on again) is set directly.
            foreach (var item in all) {
                var want = disabled.Contains(item) ? SequenceEntityStatus.DISABLED : SequenceEntityStatus.CREATED;
                if (item.Status != want && Settable(item.GetType(), "Status") is not null) {
                    Set(item, "Status", want);
                }
            }
            return wasDone;
        }

        private static Dictionary<string, ISequenceItem> Index(ISequenceContainer root) {
            var found = new Dictionary<string, ISequenceItem>(StringComparer.Ordinal);
            void Walk(ISequenceContainer container, string key, int depth) {
                if (depth >= MaxDepth) return;
                var children = container.GetItemsSnapshot().ToList();
                for (var i = 0; i < children.Count; i++) {
                    var child = children[i];
                    if (child is null) continue;
                    var childKey = SequenceProgressPlanner.ChildKey(key, i, child.Name);
                    found[childKey] = child;
                    if (child is ISequenceContainer inner) Walk(inner, childKey, depth + 1);
                }
            }
            if (root is ISequenceItem self) found[string.Empty] = self;
            Walk(root, string.Empty, 0);
            return found;
        }

        private static string Status(SequenceEntityStatus status) => status switch {
            SequenceEntityStatus.RUNNING => ProgressStatus.Running,
            SequenceEntityStatus.FINISHED => ProgressStatus.Finished,
            SequenceEntityStatus.SKIPPED => ProgressStatus.Skipped,
            SequenceEntityStatus.DISABLED => ProgressStatus.Disabled,
            SequenceEntityStatus.FAILED => ProgressStatus.Failed,
            _ => ProgressStatus.Created,
        };

        private static PropertyInfo Readable(Type type, string name) =>
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(p => p.Name == name && p.GetIndexParameters().Length == 0 && p.GetMethod?.IsPublic == true);

        private static PropertyInfo Settable(Type type, string name) =>
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(p => p.Name == name && p.GetIndexParameters().Length == 0 && p.SetMethod?.IsPublic == true);

        private static int? Int(object owner, string name) {
            if (owner is null || Readable(owner.GetType(), name) is not { } property || property.PropertyType != typeof(int)) return null;
            try {
                return (int)property.GetValue(owner);
            } catch (Exception) {
                return null;
            }
        }

        private static void Set(object owner, string name, object value) {
            var property = Settable(owner.GetType(), name) ?? throw new InvalidOperationException($"{name} can't be set");
            property.SetValue(owner, value);
        }
    }
}

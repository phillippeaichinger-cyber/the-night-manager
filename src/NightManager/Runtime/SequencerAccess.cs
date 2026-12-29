using NightManager.Core.Sequencing;
using NINA.Sequencer;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.Sequencer.Utility;
using NINA.ViewModel.Sequencer;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The Advanced Sequencer's root and factory, through public API only (no private fields, no reflection):
    /// <list type="bullet">
    /// <item>NINA raises <c>ISequenceMediator.SequenceStarting</c> / <c>SequenceFinished</c> with the sequencer screen as
    /// the sender; it implements the public <see cref="ISequence2VM"/>, which has the factory and the root. Known from
    /// the first start or finish of a sequence in this NINA session.</item>
    /// <item>A target container's parent chain ends at the root (<see cref="ItemUtility.GetRootContainer"/>).</item>
    /// <item>So does the chain of any instruction that is running.</item>
    /// <item>So does the chain of one of this plugin's own instructions, triggers or conditions, which tell us their
    /// parent when NINA attaches them (on loading a sequence, before any start).</item>
    /// </list>
    /// </summary>
    internal sealed class SequencerAccess {
        private static readonly object Gate = new();
        /// <summary>Parents of our own items, newest last. Weak: a sequence that was closed is not kept alive.</summary>
        private static readonly List<WeakReference<ISequenceContainer>> OwnParents = [];

        private readonly ISequenceMediator sequence;
        private ISequence2VM screen;

        public SequencerAccess(ISequenceMediator sequence) {
            this.sequence = sequence;
        }

        /// <summary>One of this plugin's sequence items was attached to (or moved within) a sequence.</summary>
        public static void NoteOwnItemParent(ISequenceContainer parent) {
            if (parent is null) {
                return;
            }
            lock (Gate) {
                OwnParents.RemoveAll(w => !w.TryGetTarget(out var p) || ReferenceEquals(p, parent));
                OwnParents.Add(new WeakReference<ISequenceContainer>(parent));
                if (OwnParents.Count > 64) {
                    OwnParents.RemoveRange(0, OwnParents.Count - 64);
                }
            }
        }

        /// <summary>From the handlers of the two sequence events: remember the sequencer screen when it is the sender.</summary>
        public void NoteEventSender(object sender) {
            if (sender is ISequence2VM vm) {
                screen = vm;
            }
        }

        public void Forget() => screen = null;

        /// <summary>NINA's own factory, or null until a sequence has started or finished in this session.</summary>
        public ISequencerFactory Factory {
            get {
                try {
                    return screen?.SequencerFactory;
                } catch (Exception) {
                    return null;
                }
            }
        }

        /// <summary>The factory, or the plain answer for the phone.</summary>
        public ISequencerFactory RequireFactory() => Factory ?? throw new InvalidOperationException(SequencerRoutes.FactoryNotYet);

        /// <summary>
        /// The loaded sequence's root, or null. The routes that can only ever name the sequence loaded now come first
        /// (the sequencer screen, a target, a running instruction); the one through our own items comes last, because
        /// an item of a sequence that was replaced may still be in memory.
        /// </summary>
        public ISequenceRootContainer Root() => SequencerRoutes.First<ISequenceRootContainer>(
            () => screen?.Sequencer?.MainContainer,
            () => sequence.GetAllTargetsInAdvancedSequence()?.Where(t => t?.Parent is not null).Select(t => ItemUtility.GetRootContainer(t.Parent)).FirstOrDefault(r => r is not null),
            () => sequence.GetAdvancedSequencerCurrentRunningItems()?.Where(i => i?.Parent is not null).Select(i => ItemUtility.GetRootContainer(i.Parent)).FirstOrDefault(r => r is not null),
            OwnItemRoot);

        /// <summary>The root, or the plain answer for the phone.</summary>
        public ISequenceRootContainer RequireRoot() => Root() ?? throw new InvalidOperationException(SequencerRoutes.RootNotYet);

        private static ISequenceRootContainer OwnItemRoot() {
            List<ISequenceContainer> parents;
            lock (Gate) {
                parents = OwnParents.Select(w => w.TryGetTarget(out var p) ? p : null).Where(p => p is not null).Reverse().ToList();
            }
            foreach (var parent in parents) {
                // Templates in NINA's sidebar also hold our items; only a parent inside a real sequence has a root.
                if (ItemUtility.GetRootContainer(parent) is { } root) {
                    return root;
                }
            }
            return null;
        }
    }
}

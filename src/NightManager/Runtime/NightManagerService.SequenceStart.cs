using NightManager.Core.Contracts;
using NightManager.Core.Sequencing;
using System.IO;
using System.Windows;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// "Start sequence" from the phone: the sequence loaded in the Advanced Sequencer, or a saved one from NINA's
    /// default sequence folder (loaded first, the one it replaces kept as a backup). Needs the "move" tick and "Allow
    /// starting the sequence from the app"; never while a sequence runs. The saved sequences are listed in the snapshot.
    /// </summary>
    public sealed partial class NightManagerService {
        private static readonly TimeSpan SequenceFilesRefresh = TimeSpan.FromMinutes(2);

        private IReadOnlyList<SequenceFile> sequenceFiles = [];
        private DateTimeOffset sequenceFilesAt = DateTimeOffset.MinValue;
        /// <summary>A file the phone loaded: its name stands in for the title (NINA keeps the old file's save path).</summary>
        private (string Name, string SavePathThen)? phoneLoaded;

        private string SequenceFolder() {
            var folder = profiles.ActiveProfile?.SequenceSettings?.DefaultSequenceFolder;
            return string.IsNullOrWhiteSpace(folder) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "N.I.N.A") : folder;
        }

        /// <summary>Looks at the sequence folder again (on request, and every couple of minutes from the tick).</summary>
        private IReadOnlyList<SequenceFile> RefreshSequenceFiles() {
            try {
                var settings = profiles.ActiveProfile?.SequenceSettings;
                sequenceFiles = SequenceFiles.Scan(SequenceFolder(), [settings?.SequencerTargetsFolder, settings?.SequencerTemplatesFolder]);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Sequence folder unreadable: {ex.Message}");
            }
            sequenceFilesAt = DateTimeOffset.UtcNow;
            return sequenceFiles;
        }

        private void TickSequenceFiles(DateTimeOffset now) {
            if (now - sequenceFilesAt < SequenceFilesRefresh) return;
            var before = sequenceFiles;
            var after = RefreshSequenceFiles();
            if (!before.SequenceEqual(after)) PushSnapshot();
        }

        /// <summary>What the app needs for its Start sequence button, added to the sequence state.</summary>
        private SequenceState WithStartInfo(SequenceState state) => (state ?? new SequenceState()) with {
            StartAllowed = Settings.AllowStartFromApp,
            Files = Settings.AllowStartFromApp && sequenceFiles.Count > 0 ? sequenceFiles : null,
            Progress = ProgressInfo(),
        };

        private async Task<string> StartSequenceFromPhoneAsync(string file) {
            if (!Settings.AllowStartFromApp) {
                throw new InvalidOperationException("Starting the sequence from the app is off in NINA (Options → Plugins → The Night Manager → Allow starting the sequence from the app).");
            }
            if (SequenceRunningNow()) {
                throw new InvalidOperationException("A sequence is already running. Stop it in NINA (or with Abort sequence) first.");
            }
            if (file is null) {
                if (sequenceState.Loaded != true) {
                    throw new InvalidOperationException("Nothing is loaded in NINA's Advanced Sequencer. Pick a saved sequence instead.");
                }
                if (OnUi(trees.LoadedHasFinished)) {
                    throw new InvalidOperationException("The loaded sequence has already run to its end. Reset it first (Reset sequence), or pick a saved sequence.");
                }
                OnUi(() => { _ = sequence.StartAdvancedSequence(true); return 0; });
                return sequenceState.Title is { Length: > 0 } title ? $"Started \"{title}\"." : "Sequence started.";
            }
            var path = SequenceFiles.Resolve(SequenceFolder(), file);
            var name = Path.GetFileNameWithoutExtension(path);
            var message = await trees.LoadFileAndStartAsync(path, name).ConfigureAwait(false);
            phoneLoaded = (name, SafeSavePath());
            RefreshSequenceState();
            return message;
        }

        /// <summary>The loaded sequence's title: the file the phone loaded, until NINA saves or loads another one.</summary>
        private string SequenceTitle(string savePath) {
            if (phoneLoaded is { } loaded && string.Equals(loaded.SavePathThen, savePath, StringComparison.OrdinalIgnoreCase)) {
                return loaded.Name;
            }
            phoneLoaded = null;
            return Path.GetFileNameWithoutExtension(savePath);
        }

        private static T OnUi<T>(Func<T> work) {
            var dispatcher = Application.Current?.Dispatcher;
            return dispatcher is null || dispatcher.CheckAccess() ? work() : dispatcher.Invoke(work);
        }
    }
}

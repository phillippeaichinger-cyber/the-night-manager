using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NINA.Core.Locale;
using System.Globalization;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// What NINA is doing, for the app ("Idle", "Waiting for dark" with its end time, the instruction that runs, the
    /// job the phone asked for). Made from what NINA offers every plugin: the running instructions and their own
    /// estimates. Looked at every couple of seconds; a snapshot goes out only when something actually changes, never
    /// because a countdown ticked, since the app counts down from the end time on its own.
    /// </summary>
    public sealed partial class NightManagerService {
        private static readonly TimeSpan StatusPoll = TimeSpan.FromSeconds(2);

        private readonly StatusBar statusBar = new();
        private DateTimeOffset? statusUntil;
        private Timer statusTimer;
        private IReadOnlyList<ActivityLine> statusLines = [];
        private string statusKey = "";
        private int statusPolling;

        /// <summary>NINA's name for the sequencer's line, in the user's language.</summary>
        private static string SequenceSource {
            get {
                try {
                    var name = Loc.Instance["LblSequence"];
                    return string.IsNullOrWhiteSpace(name) ? "Sequence" : name;
                } catch {
                    return "Sequence";
                }
            }
        }

        private void StartStatusBar() {
            statusTimer = new Timer(_ => PollStatusBar(), null, StatusPoll, StatusPoll);
        }

        private void StopStatusBar() {
            statusTimer?.Dispose();
            statusTimer = null;
        }

        private void PollStatusBar() {
            if (Interlocked.Exchange(ref statusPolling, 1) == 1) {
                return;
            }

            try {
                var now = DateTimeOffset.UtcNow;
                bool jobRunning;
                string job, jobStep;
                lock (controlGate) {
                    jobRunning = controlJob is not null;
                    job = jobRunning ? controlJobText : null;
                    jobStep = jobRunning ? controlStepName : null;
                }
                var running = sequenceState.Running;
                var items = running ? RunningItemsNow() : null;
                var waiting = running ? SequenceReader.Waiting(items, now) : null;
                statusUntil = waiting is null ? null : PublicActivity.Steady(statusUntil, waiting.Value.Until);
                var lines = statusBar.Fresh(
                    PublicActivity.Lines(SequenceSource, running, items?.Select(i => new RunningInstruction(i?.GetType().Name, i?.Name)), waiting?.Label, statusUntil, job, jobStep),
                    now, running, jobRunning, SequenceSource, SourceConnected);
                var key = Key(lines);
                if (key == statusKey) {
                    return;
                }

                var sequenceMoved = SequenceText(lines) != SequenceText(statusLines);
                statusLines = lines;
                statusKey = key;

                if (sequenceMoved) {
                    // The sequencer moved on (a wait began or ended): read which instruction runs now.
                    RefreshSequenceState();
                }
                PushSnapshot();
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Status bar read failed: {ex.Message}");
            } finally {
                Volatile.Write(ref statusPolling, 0);
            }
        }

        /// <summary>The instructions running now (NINA's public list; the classic sequencer is read from its own root).</summary>
        private IReadOnlyCollection<NINA.Sequencer.SequenceItem.ISequenceItem> RunningItemsNow() {
            try {
                if (!SequencerReady()) return null;
                if (sequence.IsAdvancedSequenceRunning()) return sequence.GetAdvancedSequencerCurrentRunningItems();
                var classic = ClassicRoot();
                return IsClassicRunning(classic) ? SequenceReader.RunningItems(classic) : null;
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Running instructions not readable: {ex.Message}");
                return null;
            }
        }

        /// <summary>Whether the device a status line's source names is connected (NINA's English names; null otherwise).</summary>
        private bool? SourceConnected(string source) {
            var s = source?.ToLowerInvariant() ?? "";
            try {
                if (s.Contains("weather")) return weather.GetInfo()?.Connected;
                if (s.Contains("safety")) return safety.GetInfo()?.Connected;
                if (s.Contains("camera")) return camera.GetInfo()?.Connected;
                if (s.Contains("telescope") || s.Contains("mount")) return telescope.GetInfo()?.Connected;
                if (s.Contains("focuser")) return focuser.GetInfo()?.Connected;
                if (s.Contains("filter")) return filterWheel.GetInfo()?.Connected;
                if (s.Contains("rotator")) return rotator.GetInfo()?.Connected;
                if (s.Contains("guider") || s.Contains("phd")) return guider.GetInfo()?.Connected;
                if (s.Contains("dome")) return dome.GetInfo()?.Connected;
                if (s.Contains("flat")) return flatDevice.GetInfo()?.Connected;
                if (s.Contains("switch")) return switchHub.GetInfo()?.Connected;
            } catch {
                // A driver mid-change: unknown.
            }
            return null;
        }

        private NinaActivity CurrentActivity(CameraState camera) =>
            StatusBar.Compose(statusLines, SequenceSource, sequenceState, camera);

        private static string SequenceText(IReadOnlyList<ActivityLine> lines) {
            var source = SequenceSource;
            return lines.FirstOrDefault(l => string.Equals(l.Source, source, StringComparison.OrdinalIgnoreCase))?.Text;
        }

        private static string Key(IReadOnlyList<ActivityLine> lines) =>
            string.Join("\n", lines.Select(l => string.Join("|", l.Source, l.Text, l.Detail, l.Count,
                l.Progress?.ToString(CultureInfo.InvariantCulture), l.Until?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))));
    }
}

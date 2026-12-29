using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Recorder;
using NightManager.Core.Settings;
using NINA.Core.Utility;
using System.Globalization;
using System.IO;

namespace NightManager.Plugin.Runtime {
    /// <summary>
    /// The flight recorder (a user's idea, 7 Nov 2026): the last 15 minutes of what the plugin already sees, kept in memory.
    /// When something fails, the 10 minutes before and the minute after go to the phone as one file.
    /// Costs on the PC: a few hundred KB of memory, microseconds per item, one small read of NINA's log every
    /// 10 s while imaging, and one small file rewritten once a minute while a sequence runs (for crashes).
    /// </summary>
    public sealed partial class NightManagerService {
        private static readonly TimeSpan CheckpointEvery = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan LogEveryImaging = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LogEveryIdle = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan CrashMaxAge = TimeSpan.FromHours(12);

        private FlightRecorder recorder = new();
        private NinaLogTail ninaLog;
        private RecorderCheckpointFile checkpoint;
        private DateTimeOffset nextCheckpoint;
        private DateTimeOffset nextLogRead;
        private long checkpointedChanges = -1;
        private bool checkpointOnDisk;
        private UsbWatcher usbWatcher;
        private int usbAttempts;
        private int usbAttaching;

        private string RecorderNightPath => Path.Combine(dataDirectory, "recorder-night.txt");

        private string NinaLogDirectory => Path.Combine(CoreUtil.APPLICATIONTEMPPATH, "Logs");

        private RecordingContext RecorderContext => new(RigName, PluginVersion, CoreUtil.Version, sessions?.CurrentSessionId);

        private void StartRecorder() {
            try {
                recorder = new FlightRecorder();
                checkpointedChanges = -1;
                checkpointOnDisk = false;
                usbAttempts = 0;
                checkpoint = new RecorderCheckpointFile(Path.Combine(dataDirectory, "recorder.json.gz"));
                RestoreRecorderNight();
                ninaLog = new NinaLogTail(NinaLogDirectory, Environment.ProcessId);
                // A checkpoint left behind means the last run didn't close normally (it's deleted on a normal close).
                if (checkpoint.TakeLeftover(DateTimeOffset.UtcNow, CrashMaxAge) is { } leftover) {
                    _ = Task.Run(() => SendCrashRecording(leftover));
                }
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Flight recorder not started: {ex.Message}");
            }
        }

        private void StopRecorder() {
            // A normal close: no crash to report next time.
            checkpoint?.Delete();
            usbWatcher?.Dispose();
            usbWatcher = null;
        }

        private void RecordEvent(EventItem e) {
            try {
                recorder.AddEvent(e);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Recorder skipped an event: {ex.Message}");
            }
        }

        private void RecordSnapshot(ObservatorySnapshot snapshot) {
            try {
                recorder.AddSnapshot(snapshot, DateTimeOffset.UtcNow);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Recorder skipped a snapshot: {ex.Message}");
            }
        }

        private void RecordGuideStep(double raPixels, double decPixels) {
            var scale = collector.GuideSteps.PixelScale;
            recorder.AddGuideStep(DateTimeOffset.UtcNow, scale > 0 ? raPixels * scale : raPixels, scale > 0 ? decPixels * scale : decPixels);
        }

        /// <summary>PHD2's star readings, from the event stream the plugin already listens to.</summary>
        private void RecordStar(Phd2StarSignal signal) {
            if (signal.Lost) {
                starLost.Add(signal.At);
                recorder.StarLost(signal.At, signal.Snr);
            } else {
                recorder.AddStar(signal.At, signal.Snr, signal.Mass);
            }
        }

        private void RecordFrame(FrameMetrics metrics, string verdict, string frameId) {
            try {
                recorder.AddSub(new RecorderSub {
                    T = FlightRecorder.Ms(DateTimeOffset.UtcNow),
                    Type = metrics.ImageType,
                    Target = metrics.Target,
                    Filter = metrics.Filter,
                    Exposure = metrics.ExposureSeconds,
                    Hfr = metrics.Hfr,
                    Stars = metrics.Stars,
                    Rms = metrics.GuidingRmsTotal,
                    Verdict = verdict,
                    FrameId = frameId,
                });
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Recorder skipped a sub: {ex.Message}");
            }
        }

        /// <summary>Every tick (10 s): new NINA log lines, a due recording, the crash checkpoint.</summary>
        private void TickRecorder(DateTimeOffset now) {
            try {
                var imaging = sequenceState.Running;
                recorder.GuideUnit = collector.GuideSteps.PixelScale > 0 ? "arcsec" : "px";
                // The user's tick: unticked, NINA's log isn't read for the recorder and the lines held are forgotten.
                recorder.KeepNinaLog = Settings?.SendNinaLogLines != false;
                if (ninaLog is not null && recorder.KeepNinaLog && now >= nextLogRead) {
                    nextLogRead = now + (imaging || recorder.IsArmed ? LogEveryImaging : LogEveryIdle);
                    foreach (var line in ninaLog.ReadNew(now)) {
                        recorder.AddLog(line);
                    }
                }
                AttachUsbWatcher();

                if (recorder.TakeDue(now, RecorderContext) is { } due) {
                    SendRecording(due.Recording, due.Slot);
                }

                if (checkpoint is null) {
                    return;
                }
                if (imaging) {
                    var changes = recorder.Changes;
                    if (now >= nextCheckpoint && changes != checkpointedChanges) {
                        nextCheckpoint = now + CheckpointEvery;
                        checkpointedChanges = changes;
                        checkpoint.Save(recorder.Checkpoint(now, RecorderContext));
                        checkpointOnDisk = true;
                    }
                } else if (checkpointOnDisk) {
                    // Nothing running: a crash now isn't a night lost.
                    checkpoint.Delete();
                    checkpointOnDisk = false;
                    checkpointedChanges = -1;
                }
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Recorder tick skipped: {ex.Message}");
            }
        }

        private void AttachUsbWatcher() {
            // NINA's window may not exist when the plugin starts: try on the next ticks (about 5 minutes), then give up.
            if (usbWatcher is not null || usbAttempts >= 30 || Interlocked.Exchange(ref usbAttaching, 1) == 1) {
                return;
            }
            usbAttempts++;
            try {
                UsbWatcher.TryStart((name, added) => recorder.AddUsb(DateTimeOffset.UtcNow, name, added), watcher => {
                    usbWatcher = watcher;
                    Volatile.Write(ref usbAttaching, 0);
                });
            } catch (Exception ex) {
                usbAttempts = 30;
                Volatile.Write(ref usbAttaching, 0);
                NinaLog.Instance.Debug($"USB watcher unavailable: {ex.Message}");
            }
        }

        private void SendCrashRecording(Recording leftover) {
            try {
                var now = DateTimeOffset.UtcNow;
                if (!recorder.Limiter.TryTake("crash", now, out var slot)) {
                    return;
                }
                // NINA's last words: the previous run's log, after the checkpoint.
                var since = DateTimeOffset.FromUnixTimeMilliseconds(leftover.To).UtcDateTime - TimeSpan.FromMinutes(2);
                var previous = NinaLogTail.FindPrevious(NinaLogDirectory, Environment.ProcessId, since);
                var withLog = Settings?.SendNinaLogLines != false;
                var late = previous is null || !withLog ? [] : NinaLogTail.ReadEnd(previous, 256 * 1024);
                var crash = FlightRecorder.FromCrash(withLog ? leftover : FlightRecorder.WithoutNinaLog(leftover), late, Guid.NewGuid().ToString("N"));
                SendRecording(crash, slot);
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Crash recording not sent: {ex.Message}");
            }
        }

        private void SendRecording(Recording recording, int slot) {
            SaveRecorderNight();
            if (sync is null || !DataOn(DataFeatures.Recorder)) {
                return;
            }
            var (item, bytes) = RecordingUpload.Build(recording, slot);
            sync.Enqueue(item, bytes);
            sync.Wake();
            NinaLog.Instance.Info($"Flight recorder: \"{recording.Headline}\" ({bytes.Length / 1024} KB, recording {slot} tonight)");
        }

        private void RestoreRecorderNight() {
            try {
                if (File.Exists(RecorderNightPath) && File.ReadAllText(RecorderNightPath).Split(' ') is [var night, var count]
                    && int.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) {
                    recorder.Limiter.Restore(night.Trim(), n);
                }
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Recorder count not read: {ex.Message}");
            }
        }

        private void SaveRecorderNight() {
            try {
                File.WriteAllText(RecorderNightPath, string.Create(CultureInfo.InvariantCulture, $"{recorder.Limiter.NightKey} {recorder.Limiter.Count}"));
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Recorder count not saved: {ex.Message}");
            }
        }
    }
}

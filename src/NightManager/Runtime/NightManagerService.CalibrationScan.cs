using System.Collections.Concurrent;
using System.IO;
using NightManager.Core.Exposure;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Read noise from the calibration library already on disk: NINA's image folder (and an optional calibration
    /// folder) is searched once a day for bias frames, dark flats and short darks, reading only headers, and a few
    /// per camera setting are loaded (with NINA's own reader) and measured. A watcher picks up new ones as they're
    /// saved. Never while imaging; stacked masters are skipped (their noise is averaged down).
    ///
    /// Measured from pairs: two frames of the same setting are differenced, so the sensor's fixed pattern cancels and
    /// only the read noise is left (three frames give three pairs). A setting with a single frame on disk falls back
    /// to that frame alone, marked as less exact. Settings measured from single frames by older versions are measured
    /// again from pairs at the first scan after the update (the list of files already seen starts afresh once).
    /// </summary>
    public sealed partial class NightManagerService {
        private const int CalibrationFilesPerScan = 4000;
        private const int FramesPerSetting = 3;
        private static readonly string[] ImageExtensions = [".fits", ".fit", ".fts", ".xisf"];

        private DateTimeOffset nextCalibrationScan = DateTimeOffset.UtcNow.AddMinutes(5);
        private int calibrationScanning;
        private FileSystemWatcher calibrationWatcher;
        private readonly ConcurrentDictionary<string, DateTimeOffset> calibrationArrivals = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> calibrationSeen;

        /// <summary>
        /// Files already looked at. "-2": the list from before read noise was measured from pairs is left behind, so
        /// the next scan reads the library's headers once more and pairs the frames it used to measure one by one.
        /// </summary>
        private string CalibrationSeenPath => Path.Combine(dataDirectory, "calibration-seen-2.txt");
        private string OldCalibrationSeenPath => Path.Combine(dataDirectory, "calibration-seen.txt");

        private IReadOnlyList<string> CalibrationFolders() {
            var folders = new List<string>();
            if (!string.IsNullOrWhiteSpace(Settings.CalibrationFolder)) folders.Add(Settings.CalibrationFolder);
            try {
                if (profiles.ActiveProfile?.ImageFileSettings?.FilePath is { Length: > 0 } images) folders.Add(images);
            } catch (Exception) {
                // No profile yet.
            }
            return folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private void TickCalibrationScan(DateTimeOffset now) {
            if (dataDirectory is null || imageDataFactory is null || !DataOn(Core.Settings.DataFeatures.Frames)) {
                return;
            }
            // Never compete with imaging for disk and CPU.
            if (lastSnapshot?.Activity?.State == Core.Contracts.ActivityStates.Imaging) {
                return;
            }
            EnsureCalibrationWatcher();
            var arrived = calibrationArrivals.Where(a => now - a.Value > TimeSpan.FromSeconds(15)).Select(a => a.Key).ToList();
            if (arrived.Count > 0 || now >= nextCalibrationScan) {
                if (Interlocked.Exchange(ref calibrationScanning, 1) == 1) return;
                var full = now >= nextCalibrationScan;
                if (full) nextCalibrationScan = now.AddHours(24);
                foreach (var path in arrived) calibrationArrivals.TryRemove(path, out _);
                _ = Task.Run(async () => {
                    try {
                        await ScanCalibrationAsync(full ? null : arrived).ConfigureAwait(false);
                    } catch (Exception ex) {
                        NinaLog.Instance.Debug($"Calibration scan stopped: {ex.Message}");
                    } finally {
                        Volatile.Write(ref calibrationScanning, 0);
                    }
                });
            }
        }

        /// <summary>Looks through the folders (or just the files given), measuring a few frames per camera setting.</summary>
        private async Task ScanCalibrationAsync(IReadOnlyList<string> only) {
            calibrationSeen ??= File.Exists(CalibrationSeenPath) ? new HashSet<string>(File.ReadAllLines(CalibrationSeenPath), StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
            var files = only ?? CalibrationFolders()
                .SelectMany(folder => SafeFiles(folder))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(CalibrationFilesPerScan)
                .Select(f => f.FullName)
                .ToList();

            var bySetting = new Dictionary<string, List<(string Path, ImageHeader Header)>>();
            foreach (var path in files) {
                var stamp = path + "|" + SafeWriteTicks(path);
                if (!calibrationSeen.Add(stamp)) continue;
                if (CalibrationHeader.Read(path) is not { } header || !header.IsReadNoiseFrame(ReadNoiseMaxSeconds)) continue;
                (bySetting.TryGetValue(header.SettingKey, out var list) ? list : bySetting[header.SettingKey] = []).Add((path, header));
            }

            int measured = 0, alone = 0;
            foreach (var (setting, frames) in bySetting) {
                int pairsKnown, singlesKnown;
                lock (exposureGate) {
                    pairsKnown = History().ReadNoisePairCount(setting);
                    // An older version's single-frame figures don't count: the frame is measured again.
                    singlesKnown = !History().ReadNoiseOlder.Contains(setting) && History().ReadNoise.TryGetValue(setting, out var values) ? values.Count : 0;
                }
                if (pairsKnown >= FramesPerSetting) continue;
                // The newest frame and the next ones that can be differenced with it (same camera, type, size, temperature).
                var chosen = ReadNoisePairer.Choose(frames, f => f.Header, FramesPerSetting);
                var pairer = new ReadNoisePairer();
                var pairs = new List<double>();
                double? single = null;
                foreach (var (path, header) in chosen) {
                    try {
                        var image = await imageDataFactory.CreateFromFile(path, 16, header.Bayered, NINA.Core.Enum.RawConverterEnum.FREEIMAGE).ConfigureAwait(false);
                        var props = image.Properties;
                        var pixels = image.Data.FlatArray;
                        if (BackgroundNoise.Sample(pixels, props.Width, props.Height) is { } patches) {
                            // The size as loaded, in case the header had none.
                            pairs.AddRange(pairer.Add(header with { Width = props.Width, Height = props.Height }, patches));
                        }
                        // One frame alone: only needed when nothing pairs with it.
                        if (chosen.Count == 1 || single is null && pairs.Count == 0) {
                            single = BackgroundNoise.Measure(pixels, props.Width, props.Height, header.Bayered)?.Noise;
                        }
                    } catch (Exception ex) {
                        NinaLog.Instance.Debug($"Calibration frame not read ({Path.GetFileName(path)}): {ex.Message}");
                    }
                }
                lock (exposureGate) {
                    foreach (var noise in pairs) History().AddReadNoisePair(setting, noise);
                    measured += pairs.Count;
                    // No pair to be had (one frame on disk, or the others unreadable) and none known: the frame alone.
                    if (pairs.Count == 0 && pairsKnown == 0 && singlesKnown < FramesPerSetting && single is double noiseAlone) {
                        History().AddReadNoise(setting, noiseAlone);
                        alone++;
                    }
                }
            }
            lock (exposureGate) SaveExposureHistory();
            try {
                File.WriteAllLines(CalibrationSeenPath, calibrationSeen.TakeLast(20000));
                File.Delete(OldCalibrationSeenPath);
            } catch (Exception) {
                // Only saves a re-read next time.
            }
            if (measured > 0 || alone > 0) {
                NinaLog.Instance.Info($"Read noise measured from calibration frames on disk: {measured} pair{(measured == 1 ? "" : "s")}, {alone} single frame{(alone == 1 ? "" : "s")} ({bySetting.Count} camera setting{(bySetting.Count == 1 ? "" : "s")}).");
            }
        }

        private void EnsureCalibrationWatcher() {
            if (calibrationWatcher is not null) return;
            var folder = CalibrationFolders().FirstOrDefault();
            if (folder is null) return;
            try {
                calibrationWatcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, InternalBufferSize = 64 * 1024, EnableRaisingEvents = true };
                FileSystemEventHandler arrived = (_, e) => {
                    if (ImageExtensions.Contains(Path.GetExtension(e.FullPath), StringComparer.OrdinalIgnoreCase)) {
                        calibrationArrivals[e.FullPath] = DateTimeOffset.UtcNow;
                    }
                };
                calibrationWatcher.Created += arrived;
                calibrationWatcher.Renamed += (s, e) => arrived(s, e);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Not watching {folder} for calibration frames: {ex.Message}");
                calibrationWatcher = null;
            }
        }

        private void StopCalibrationWatcher() {
            calibrationWatcher?.Dispose();
            calibrationWatcher = null;
        }

        private static IEnumerable<FileInfo> SafeFiles(string folder) {
            try {
                return new DirectoryInfo(folder)
                    .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 8 })
                    .Where(f => ImageExtensions.Contains(f.Extension, StringComparer.OrdinalIgnoreCase))
                    .ToList();
            } catch (Exception) {
                return [];
            }
        }

        private static long SafeWriteTicks(string path) {
            try {
                return File.GetLastWriteTimeUtc(path).Ticks;
            } catch (Exception) {
                return 0;
            }
        }
    }
}

using NightManager.Core.Settings;
using System.Collections.Concurrent;
using NightManager.Core.Analysis.DualBand;
using NINA.WPF.Base.Interfaces.Mediator;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Colour camera subs through a dual-band filter (Hα + [O III]), measured per channel: the raw mosaic split by pixel
    /// colour (red = Hα, greens and blue = [O III]) and each half measured like a mono frame. Like the star shape, on a
    /// background thread from the raw pixels while NINA saves, one at a time (a frame is skipped rather than queued), and
    /// joined to that frame's report and grade.
    /// </summary>
    public sealed partial class NightManagerService {
        /// <summary>Measurements in flight, by exposure start, with the image scale (arcsec per sensor pixel) when known.</summary>
        private readonly ConcurrentDictionary<long, (Task<DualBandMeasurement> Measuring, double? Scale, CancellationTokenSource Stop)> dualBandInFlight = new();

        /// <summary>The last measurement started, finished or not (one at a time, even after its frame stopped waiting).</summary>
        private Task dualBandRunning = Task.CompletedTask;

        /// <summary>A measurement still running this long after it started is stopped.</summary>
        private static readonly TimeSpan DualBandBudget = TimeSpan.FromSeconds(60);

        /// <summary>How long the frame's report waits for it after NINA saved the frame.</summary>
        private static readonly TimeSpan DualBandWait = TimeSpan.FromSeconds(20);

        /// <summary>Whether a light frame through this filter is graded per channel (the rig's settings).</summary>
        public bool IsDualBandFilter(string filter) =>
            DualBandFilters.IsDualBand(filter, Settings.DualBandFilters, Settings.FixedDualBandFilter);

        /// <summary>The filter names of NINA's active profile (for the per-filter setting on the options page).</summary>
        public IReadOnlyList<string> ProfileFilterNames() {
            try {
                return profiles.ActiveProfile?.FilterWheelSettings?.FilterWheelFilters?.Select(f => f.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Filter names not read: {ex.Message}");
                return [];
            }
        }

        private void StartDualBand(BeforeImageSavedEventArgs e) {
            try {
                var image = e.Image;
                var meta = image?.MetaData;
                if (!DataOn(DataFeatures.Frames) || image is null || meta is null || !string.Equals(meta.Image.ImageType, "LIGHT", StringComparison.OrdinalIgnoreCase)) {
                    return;
                }
                var props = image.Properties;
                // Colour cameras only, unbinned (binning mixes the colours), through a dual-band filter (or the user's fixed one).
                if (!props.IsBayered || Math.Max(1, meta.Camera.BinX) > 1 || !IsDualBandFilter(meta.FilterWheel?.Filter)) {
                    return;
                }
                // NINA describes the sensor's pattern and offsets; its pixel arrays are top-down (as it writes FITS).
                var layout = CfaLayout.FromCamera(meta.Camera.SensorType.ToString(), meta.Camera.BayerOffsetX, meta.Camera.BayerOffsetY);
                if (layout is null) {
                    NinaLog.Instance.Debug($"Dual-band grading skipped: the camera's sensor type ({meta.Camera.SensorType}) has no RGGB-type pattern.");
                    return;
                }
                var key = meta.Image.ExposureStart.ToUniversalTime().Ticks;
                foreach (var old in dualBandInFlight.Keys.Where(k => k < key - TimeSpan.FromHours(1).Ticks).ToList()) {
                    dualBandInFlight.TryRemove(old, out _);
                }
                if (!dualBandRunning.IsCompleted || dualBandInFlight.Values.Any(m => !m.Measuring.IsCompleted)) {
                    NinaLog.Instance.Debug("Dual-band grading skipped for this sub: the last one is still being measured.");
                    return;
                }
                var pixels = image.Data.FlatArray;
                double? scale = meta.Camera.PixelSize > 0 && meta.Telescope.FocalLength > 0 ? 206.265 * meta.Camera.PixelSize / meta.Telescope.FocalLength : null;
                // After this frame's target signal (its turn at the heavy-measurement gate comes first), and stopped when
                // it runs over its budget or the frame's report stops waiting for it.
                targetSignalInFlight.TryGetValue(key, out var targetSignal);
                var stop = new CancellationTokenSource(DualBandBudget);
                var token = stop.Token;
                var measuring = Task.Run(() => {
                    try {
                        // Inside this measurement's own Task.Run: a pool thread waits, never NINA's UI thread.
                        targetSignal.Measuring?.Wait(token);
                    } catch (OperationCanceledException) {
                        throw;
                    } catch {
                        // The target signal's own failure is reported with it.
                    }
                    return RunHeavy(() => DualBandAnalyzer.Measure(pixels, props.Width, props.Height, layout, token: token), DualBandBudget, token);
                }, token);
                _ = measuring.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
                dualBandRunning = measuring;
                dualBandInFlight[key] = (measuring, scale, stop);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Dual-band measurement not started: {ex.Message}");
            }
        }

        /// <summary>
        /// This frame's per-channel measurement, when one was started (waiting up to <see cref="DualBandWait"/> after the
        /// save, on top of the save itself: two half-size planes of a big sensor take a few seconds on a slow PC). A
        /// measurement not done by then is stopped, so nothing keeps running for a frame already reported. Null for every
        /// other frame.
        /// </summary>
        private (DualBandMeasurement Measurement, double? Scale)? TakeDualBand(ImageSavedEventArgs e) {
            if (e.MetaData is null || !dualBandInFlight.TryRemove(e.MetaData.Image.ExposureStart.ToUniversalTime().Ticks, out var inFlight)) {
                return null;
            }
            try {
                // Bounded wait on a pool thread (the frame's own Task.Run from OnImageSaved), never NINA's UI thread.
                if (inFlight.Measuring.Wait(DualBandWait)) {
                    if (inFlight.Measuring.Result is { } measured) {
                        return (measured, inFlight.Scale);
                    }
                    return null;
                }
                CancelQuietly(inFlight.Stop);
                NinaLog.Instance.Debug("Dual-band measurement took too long; stopped, and this sub is graded on the whole frame.");
            } catch (AggregateException ex) when (ex.InnerException is OperationCanceledException) {
                NinaLog.Instance.Debug("Dual-band measurement ran over its time and was stopped; this sub is graded on the whole frame.");
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Dual-band measurement failed: {ex.InnerException?.Message ?? ex.Message}");
            }
            return null;
        }

        private static void CancelQuietly(CancellationTokenSource stop) {
            try {
                stop.Cancel();
            } catch (ObjectDisposedException) {
                // Finished meanwhile.
            }
        }
    }
}

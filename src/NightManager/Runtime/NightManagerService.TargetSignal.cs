using System.Collections.Concurrent;
using NightManager.Core.Analysis;
using NightManager.Core.Analysis.DualBand;
using NightManager.Core.Contracts;
using NightManager.Core.Settings;
using NINA.WPF.Base.Interfaces.Mediator;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The target's signal on every light frame (docs/SNR-OUTLOOK.md §10.1, <c>tgt</c> in the frame report): measured like
    /// the noise and the star shape, on a background thread from the raw pixels while NINA saves, and joined to that
    /// frame's report. A colour sensor also gets its R, G and B planes when NINA gives its Bayer pattern.
    /// </summary>
    public sealed partial class NightManagerService {
        /// <summary>Measurements in flight, by exposure start, with whether the sensor is a colour one.</summary>
        private readonly ConcurrentDictionary<long, (Task<TargetSignalResult> Measuring, bool Osc)> targetSignalInFlight = new();

        /// <summary>
        /// The heavy per-frame measurements (target signal, dual-band) take turns rather than all run at once beside NINA's
        /// save and the lighter analyses.
        /// </summary>
        private readonly SemaphoreSlim heavyAnalysis = new(1, 1);

        /// <summary>
        /// Runs <paramref name="work"/> when no other heavy measurement is running, waiting at most
        /// <paramref name="wait"/> (and until <paramref name="token"/> is cancelled); default when it never got its turn.
        /// </summary>
        private T RunHeavy<T>(Func<T> work, TimeSpan wait, CancellationToken token = default) {
            // Only ever called inside a Task.Run (target signal, dual band): the gate is waited for on a pool thread, never NINA's UI thread.
            if (!heavyAnalysis.Wait(wait, token)) {
                NinaLog.Instance.Debug("A frame measurement was skipped: the last one was still running.");
                return default;
            }
            try {
                token.ThrowIfCancellationRequested();
                return work();
            } finally {
                heavyAnalysis.Release();
            }
        }

        private void StartTargetSignal(BeforeImageSavedEventArgs e) {
            try {
                var image = e.Image;
                var meta = image?.MetaData;
                if (!DataOn(DataFeatures.Frames) || image is null || meta is null || !string.Equals(meta.Image.ImageType, "LIGHT", StringComparison.OrdinalIgnoreCase)) {
                    return;
                }
                var key = meta.Image.ExposureStart.ToUniversalTime().Ticks;
                foreach (var old in targetSignalInFlight.Keys.Where(k => k < key - TimeSpan.FromHours(1).Ticks).ToList()) {
                    targetSignalInFlight.TryRemove(old, out _);
                }
                // One at a time: with very short subs or a slow PC, skip a frame rather than queue (each holds a frame).
                if (targetSignalInFlight.Values.Any(m => !m.Measuring.IsCompleted)) {
                    return;
                }
                var pixels = image.Data.FlatArray;
                var props = image.Properties;
                // Colour planes only on an unbinned Bayer frame whose pattern NINA describes (camera binning mixes the
                // colours). NINA's pixel arrays are top-down; its Bayer offsets are applied (as the dual-band split does).
                var cfa = props.IsBayered && Math.Max(1, meta.Camera.BinX) == 1
                    ? CfaLayout.FromCamera(meta.Camera.SensorType.ToString(), meta.Camera.BayerOffsetX, meta.Camera.BayerOffsetY)
                    : null;
                // Its turn comes first (the dual-band measurement of the same frame waits for it); a few seconds at most
                // behind an earlier frame's.
                targetSignalInFlight[key] = (Task.Run(() => RunHeavy(() => TargetSignal.Measure(pixels, props.Width, props.Height, cfa), TimeSpan.FromSeconds(5))), props.IsBayered);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Target signal measurement not started: {ex.Message}");
            }
        }

        /// <summary>This frame's report with <c>tgt</c>, when one was measured (waiting a few seconds at most).</summary>
        private FrameItem WithTargetSignal(FrameItem item, ImageSavedEventArgs e) {
            if (e.MetaData is null || !targetSignalInFlight.TryRemove(e.MetaData.Image.ExposureStart.ToUniversalTime().Ticks, out var inFlight)) {
                return item;
            }
            try {
                // Bounded wait on a pool thread (the frame's own Task.Run from OnImageSaved), never NINA's UI thread.
                var measured = inFlight.Measuring.Wait(TimeSpan.FromSeconds(5)) ? inFlight.Measuring.Result : null;
                return FrameSnrInputs.WithTarget(item, measured, inFlight.Osc);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Target signal measurement failed: {ex.InnerException?.Message ?? ex.Message}");
                return item;
            }
        }
    }
}

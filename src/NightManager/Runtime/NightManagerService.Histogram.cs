using System.Collections.Concurrent;
using NightManager.Core.Analysis;
using NightManager.Core.Settings;
using NINA.WPF.Base.Interfaces.Mediator;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Every saved frame's brightness histogram (docs/HISTOGRAM.md): counted on a background thread from the raw pixels
    /// while NINA saves (one pass, tens of milliseconds), and joined to that frame's report.
    /// </summary>
    public sealed partial class NightManagerService {
        private readonly ConcurrentDictionary<long, Task<FrameHistogram>> histogramInFlight = new();

        private void StartHistogram(BeforeImageSavedEventArgs e) {
            try {
                var image = e.Image;
                var meta = image?.MetaData;
                if (!DataOn(DataFeatures.Frames) || image is null || meta is null) {
                    return;
                }
                var key = meta.Image.ExposureStart.ToUniversalTime().Ticks;
                foreach (var old in histogramInFlight.Keys.Where(k => k < key - TimeSpan.FromHours(1).Ticks).ToList()) {
                    histogramInFlight.TryRemove(old, out _);
                }
                // One at a time: with very short subs on a slow PC, skip a frame rather than queue (each holds a frame).
                if (histogramInFlight.Values.Any(m => !m.IsCompleted)) {
                    return;
                }
                var pixels = image.Data.FlatArray;
                var props = image.Properties;
                int width = props.Width, height = props.Height, bitDepth = props.BitDepth;
                var bayered = props.IsBayered;
                histogramInFlight[key] = Task.Run(() => FrameHistogramBuilder.Build(pixels, width, height, bitDepth, bayered));
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Histogram not started: {ex.Message}");
            }
        }

        /// <summary>This frame's histogram, or null when it wasn't measured (it normally finishes long before the file is written).</summary>
        private FrameHistogram TakeHistogram(ImageSavedEventArgs e) {
            if (e.MetaData is null || !histogramInFlight.TryRemove(e.MetaData.Image.ExposureStart.ToUniversalTime().Ticks, out var counting)) {
                return null;
            }
            try {
                // Bounded wait on a pool thread (the frame's own Task.Run from OnImageSaved), never NINA's UI thread.
                return counting.Wait(TimeSpan.FromSeconds(2)) ? counting.Result : null;
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Histogram failed: {ex.InnerException?.Message ?? ex.Message}");
                return null;
            }
        }
    }
}

using System.IO;
using NightManager.Core.Settings;
using System.Collections.Concurrent;
using NightManager.Core.Analysis;
using NightManager.Core.Analysis.Optics;
using NightManager.Core.Contracts;
using NINA.WPF.Base.Interfaces.Mediator;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Star FWHM and eccentricity on every light frame, whatever NINA version and star detector: NINA 3.2's detector
    /// measures neither, and 3.3's often leaves them empty. Measured like the noise, on a background thread from the raw
    /// pixels while NINA saves, and joined to that frame's report. NINA's own values win when it has them.
    /// </summary>
    public sealed partial class NightManagerService {
        /// <summary>Measurements in flight, by exposure start, with the frame's image scale (arcsec per pixel) when known.</summary>
        private readonly ConcurrentDictionary<long, (Task<(StarShapeResult Shape, IReadOnlyList<MeasuredStar> Stars)> Measuring, double? Scale, int Width, int Height, double Saturation)> starShapeInFlight = new();

        private void StartStarShape(BeforeImageSavedEventArgs e) {
            try {
                var image = e.Image;
                var meta = image?.MetaData;
                if (!DataOn(DataFeatures.Frames) || image is null || meta is null || !string.Equals(meta.Image.ImageType, "LIGHT", StringComparison.OrdinalIgnoreCase)) {
                    return;
                }
                var key = meta.Image.ExposureStart.ToUniversalTime().Ticks;
                foreach (var old in starShapeInFlight.Keys.Where(k => k < key - TimeSpan.FromHours(1).Ticks).ToList()) {
                    starShapeInFlight.TryRemove(old, out _);
                }
                // One at a time: with very short subs or a slow PC, skip a frame rather than queue (each holds a frame).
                if (starShapeInFlight.Values.Any(m => !m.Measuring.IsCompleted)) {
                    return;
                }
                var pixels = image.Data.FlatArray;
                var props = image.Properties;
                var bin = Math.Max(1, meta.Camera.BinX);
                double? scale = meta.Camera.PixelSize > 0 && meta.Telescope.FocalLength > 0 ? 206.265 * meta.Camera.PixelSize * bin / meta.Telescope.FocalLength : null;
                int width = props.Width, height = props.Height, bitDepth = props.BitDepth;
                var bayered = props.IsBayered;
                starShapeInFlight[key] = (Task.Run(() => StarShape.MeasureWithStars(pixels, width, height, bitDepth, bayered, scale)), scale, width, height, StarShape.Saturation(bitDepth, bayered));
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Star shape measurement not started: {ex.Message}");
            }
        }

        /// <summary>A frame's own star measurement, joined before grading: shape, image scale, and the field's brightness.</summary>
        private sealed record MeasuredShape(StarShapeResult Shape, double? Scale, FieldFluxResult Field, string FieldKey);

        /// <summary>
        /// Waits (a few seconds at most; it normally finishes before the file is written) for this frame's star measurement,
        /// and finds the field's reference stars in it (<see cref="FieldReferenceStore"/>, kept on this PC per rig).
        /// </summary>
        private MeasuredShape TakeStarShape(ImageSavedEventArgs e, FrameMetrics metrics) {
            if (e.MetaData is null || !starShapeInFlight.TryRemove(e.MetaData.Image.ExposureStart.ToUniversalTime().Ticks, out var inFlight)) {
                return null;
            }
            try {
                // Bounded wait on a pool thread (the frame's own Task.Run from OnImageSaved), never NINA's UI thread.
                if (!inFlight.Measuring.Wait(TimeSpan.FromSeconds(5))) return new MeasuredShape(null, inFlight.Scale, null, null);
                var (shape, stars) = inFlight.Measuring.Result;
                FieldFluxResult field = null;
                string fieldKey = null;
                if (stars.Count > 0 && !string.IsNullOrWhiteSpace(metrics.Target)) {
                    var camera = e.MetaData.Camera;
                    var key = FieldFlux.Key(metrics.Target, metrics.Filter, metrics.ExposureSeconds, metrics.Binning, camera.Gain >= 0 ? camera.Gain : null, camera.Offset >= 0 ? camera.Offset : null);
                    field = FieldStars().Measure(key, stars, inFlight.Width, inFlight.Height, DateTimeOffset.UtcNow, inFlight.Saturation);
                    fieldKey = field is null ? null : key + "|" + field.ReferenceId;
                }
                return new MeasuredShape(shape, inFlight.Scale, field, fieldKey);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Star shape measurement failed: {ex.InnerException?.Message ?? ex.Message}");
                return new MeasuredShape(null, inFlight.Scale, null, null);
            }
        }

        private FieldReferenceStore fieldStars;
        private LastingReference lastingReference;
        private string FieldStarsPath => Path.Combine(dataDirectory, "field-stars.json");
        private string LastingReferencePath => Path.Combine(dataDirectory, "lasting-reference.json");

        private FieldReferenceStore FieldStars() => fieldStars ??= FieldReferenceStore.Load(FieldStarsPath);

        /// <summary>The rig's lasting reference (star size per filter, star brightness per field), kept in this rig's data folder.</summary>
        private LastingReference Lasting() => lastingReference ??= LastingReference.Load(LastingReferencePath);

        /// <summary>Writes the reference and the star lists when a sub changed them (two small files; failures only cost the next save).</summary>
        private void SaveReferences() {
            try {
                if (fieldStars is { Dirty: true }) fieldStars.Save(FieldStarsPath);
                lock (analysisGate) {
                    if (lastingReference is { Dirty: true }) lastingReference.Save(LastingReferencePath);
                }
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Lasting reference not saved: {ex.Message}");
            }
        }

        /// <summary>
        /// This frame's report with FWHM and eccentricity filled in: NINA's where it measured them, ours otherwise.
        /// </summary>
        private static FrameItem WithStarShape(FrameItem item, MeasuredShape taken) {
            var measured = taken?.Shape;
            var scale = taken?.Scale;
            if (item.Fwhm is double ninaFwhm) {
                return item with {
                    FwhmArcsec = scale is > 0 ? Math.Round(ninaFwhm * scale.Value, 2) : null,
                    Eccentricity = item.Eccentricity ?? measured?.Eccentricity,
                    StarFlux = measured?.StarFlux,
                };
            }
            return measured is null ? item : item with {
                Fwhm = measured.Fwhm,
                FwhmArcsec = measured.FwhmArcsec,
                Eccentricity = item.Eccentricity ?? measured.Eccentricity,
                StarFlux = measured.StarFlux,
            };
        }
    }
}

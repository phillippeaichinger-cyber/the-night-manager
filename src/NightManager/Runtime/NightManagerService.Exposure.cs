using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using NightManager.Core.Analysis;
using NightManager.Core.Analysis.Optics;
using NightManager.Core.Contracts;
using NightManager.Core.Exposure;
using NightManager.Core.Settings;
using NightManager.Core.Sync;
using NINA.WPF.Base.Interfaces.Mediator;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Sub-length advice by Dr Robin Glover's method, measured on this rig: each light frame's background noise, and
    /// the camera's read noise from bias frames, dark flats and short darks NINA takes anyway (same raw units, so the
    /// camera's gain in electrons is never needed). Everything stays on the PC; one small summary goes out a night.
    ///
    /// Read noise comes from pairs of calibration frames: each new one is differenced with the one or two before it at
    /// the same setting, so the sensor's fixed pattern cancels. Only a frame with nothing to pair with is measured
    /// alone (less exact, and the advice says so).
    /// </summary>
    public sealed partial class NightManagerService {
        /// <summary>Darks this short have next to no dark current: their noise is the read noise.</summary>
        private const double ReadNoiseMaxSeconds = 10;

        private readonly ConcurrentDictionary<long, Task<(double Noise, double Median)?>> noiseInFlight = new();
        private readonly object exposureGate = new();
        /// <summary>The last calibration frames' sampled patches, to pair the next one with (inside the exposure lock).</summary>
        private readonly ReadNoisePairer livePairer = new();
        private ExposureHistory exposureHistory;
        private double? imageScale;
        private double? rigGuidingK;
        private bool rigGuidingKKnown;

        private string ExposureHistoryPath => Path.Combine(dataDirectory, "exposure-history.json");

        private void StartNoiseMeasurement(BeforeImageSavedEventArgs e) {
            try {
                var image = e.Image;
                var meta = image?.MetaData;
                if (image is null || meta is null || !DataOn(DataFeatures.Frames)) {
                    return;
                }
                var type = meta.Image.ImageType?.ToUpperInvariant() ?? "";
                var calibration = type is "BIAS" or "DARKFLAT" || type == "DARK" && meta.Image.ExposureTime <= ReadNoiseMaxSeconds;
                if (type != "LIGHT" && !calibration) {
                    return;
                }
                var pixels = image.Data.FlatArray;
                var props = image.Properties;
                var bin = Math.Max(1, meta.Camera.BinX);
                var setting = ExposureHistory.SettingKey(meta.Camera.Gain >= 0 ? meta.Camera.Gain : null, meta.Camera.Offset >= 0 ? meta.Camera.Offset : null, bin, meta.Camera.ReadoutModeName);
                if (meta.Camera.PixelSize > 0 && meta.Telescope.FocalLength > 0) {
                    imageScale = 206.265 * meta.Camera.PixelSize * bin / meta.Telescope.FocalLength;
                }
                var key = meta.Image.ExposureStart.ToUniversalTime().Ticks;
                foreach (var old in noiseInFlight.Keys.Where(k => k < key - TimeSpan.FromHours(1).Ticks).ToList()) {
                    noiseInFlight.TryRemove(old, out _);
                }
                if (calibration) {
                    // A calibration frame: differenced with the ones just before it, the read noise of this setting.
                    var header = new ImageHeader {
                        ImageType = type, ExposureSeconds = meta.Image.ExposureTime, Gain = meta.Camera.Gain >= 0 ? meta.Camera.Gain : null,
                        Offset = meta.Camera.Offset >= 0 ? meta.Camera.Offset : null, Bin = bin, ReadoutMode = meta.Camera.ReadoutModeName,
                        Bayered = props.IsBayered, Camera = meta.Camera.Name, Temperature = double.IsFinite(meta.Camera.Temperature) ? meta.Camera.Temperature : null,
                        Width = props.Width, Height = props.Height,
                    };
                    _ = Task.Run(() => {
                        try {
                            var patches = BackgroundNoise.Sample(pixels, props.Width, props.Height);
                            var alone = BackgroundNoise.Measure(pixels, props.Width, props.Height, props.IsBayered);
                            lock (exposureGate) {
                                var pairs = patches is null ? [] : livePairer.Add(header, patches);
                                foreach (var noise in pairs) History().AddReadNoisePair(setting, noise);
                                // Nothing to pair with yet (the first frame of a run) and no pair known: the frame alone, for now.
                                if (pairs.Count == 0 && History().ReadNoisePairCount(setting) == 0 && alone is { } single) {
                                    History().AddReadNoise(setting, single.Noise);
                                }
                                if (pairs.Count > 0 || alone is not null) SaveExposureHistory();
                                NinaLog.Instance.Debug($"Read noise at {setting}: {(pairs.Count > 0 ? $"{pairs[^1]:0.0} ADU from a pair" : $"{alone?.Noise:0.0} ADU from one frame")} ({type})");
                            }
                        } catch (Exception ex) {
                            NinaLog.Instance.Debug($"Read noise not measured: {ex.Message}");
                        }
                    });
                } else {
                    noiseInFlight[key] = Task.Run(() => BackgroundNoise.Measure(pixels, props.Width, props.Height, props.IsBayered));
                }
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Noise measurement not started: {ex.Message}");
            }
        }

        /// <summary>
        /// Records a light sub for the advice. Returns its background noise (ADU, 1σ, as kept in <see cref="SubSample.NoiseAdu"/>)
        /// and its setting's read noise when known, for the frame report's SNR inputs (nulls for anything else).
        /// </summary>
        private (double? Noise, double? ReadNoise) RecordSub(ImageSavedEventArgs e, FrameMetrics metrics, string verdict, StarShapeResult shape = null) {
            double? readNoise = null;
            try {
                // Guiding for the mount's yearly record, whatever happens to the noise measurement.
                if (FrameGrader.IsLight(metrics.ImageType) && metrics.ExposureSeconds is double exposure && metrics.GuidingRmsTotal is double guidingRms) {
                    // With the sub's star size (arcseconds, at the zenith) when the image scale is known: the fit of star size against guiding.
                    var starSize = metrics.Scale is > 0 ? LastingReference.SizeOf(metrics) : null;
                    lock (exposureGate) History().AddGuiding(DateTimeOffset.UtcNow, exposure, guidingRms, starSize, $"{metrics.Target}|{metrics.Filter}");
                }
                if (e.MetaData is null || !FrameGrader.IsLight(metrics.ImageType)) {
                    return (null, null);
                }
                var camera = e.MetaData.Camera;
                var bin = Math.Max(1, camera.BinX);
                var setting = ExposureHistory.SettingKey(camera.Gain >= 0 ? camera.Gain : null, camera.Offset >= 0 ? camera.Offset : null, bin, camera.ReadoutModeName);
                lock (exposureGate) readNoise = History().ReadNoiseFor(setting);
                if (metrics.ExposureSeconds is not double seconds || seconds <= 0
                    || !noiseInFlight.TryRemove(e.MetaData.Image.ExposureStart.ToUniversalTime().Ticks, out var task)
                    // Bounded wait on a pool thread (the frame's own Task.Run from OnImageSaved), never NINA's UI thread.
                    || !task.Wait(TimeSpan.FromSeconds(10)) || task.Result is not { } measured) {
                    return (null, readNoise);
                }
                var sample = new SubSample {
                    At = DateTimeOffset.UtcNow,
                    Filter = string.IsNullOrWhiteSpace(metrics.Filter) ? "No filter" : metrics.Filter,
                    Seconds = Math.Round(seconds, 2),
                    Setting = setting,
                    Gain = camera.Gain >= 0 ? camera.Gain : null,
                    NoiseAdu = Math.Round(measured.Noise, 2),
                    GuidingRms = metrics.GuidingRmsTotal,
                    Rejected = verdict == "reject",
                    Sat = shape is { Detected: > 0 } ? shape.Saturated : null,
                    Near2 = shape is { Detected: > 0 } ? shape.Near2 : null,
                    Near4 = shape is { Detected: > 0 } ? shape.Near4 : null,
                    Stars = shape is { Detected: > 0 } ? shape.Detected : null,
                };
                lock (exposureGate) {
                    History().AddSub(sample);
                    SaveExposureHistory();
                }
                return (sample.NoiseAdu, readNoise);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Sub not recorded for the sub-length advice: {ex.Message}");
                return (null, readNoise);
            }
        }

        /// <summary>Works out the advice and sends it (one small item). Returns what was sent, in words.</summary>
        private string SendExposureAdvice() {
            try {
                ExposureAdviceItem advice;
                lock (exposureGate) {
                    if (History().Subs.Count == 0) {
                        return "No light frames measured yet: the advice comes after a night's imaging.";
                    }
                    var guiding = GuidingCapability.Assess(GuidingRecord(), imageScale, DateTimeOffset.UtcNow);
                    // The grader's lasting guiding reference uses the rig's own k once its fit is well determined.
                    rigGuidingK = guiding?.Swell is { Fitted: true } swell ? swell.K : null;
                    rigGuidingKKnown = guiding is not null;
                    advice = ExposureAdvisor.Advise(History(), Settings.FilterBandwidths, imageScale, DateTimeOffset.UtcNow, SyncEngine.NewId, guiding: guiding, typical: fleetStart?.ReadNoise);
                }
                if (rigGuidingKKnown) {
                    lock (analysisGate) Lasting().SetGuidingK(rigGuidingK);
                    SaveReferences();
                }
                if (!DataOn(DataFeatures.Frames)) {
                    return "Sub reports are switched off, so the advice isn't sent.";
                }
                Enqueue(advice);
                sync?.Wake();
                var summary = string.Join(", ", advice.Filters.Where(f => !f.Predicted).Select(f => $"{f.Filter}: {f.Status}"));
                NinaLog.Instance.Info($"Sub-length advice sent ({summary})");
                return $"Sub-length advice sent for {advice.Filters.Count} filter{(advice.Filters.Count == 1 ? "" : "s")}.";
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Sub-length advice failed: {ex.Message}");
                return "The advice couldn't be worked out: " + ex.Message;
            }
        }

        /// <summary>The app's filter choices: NINA filter name → bandwidth (nm). Kept with this rig's settings.</summary>
        private async Task<string> SetFilterBandwidthsAsync(RemoteCommand command) {
            var bandwidths = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var (name, value) in command.Args ?? new Dictionary<string, string>()) {
                if (!string.IsNullOrWhiteSpace(name) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var nm) && nm > 0 && nm <= 1000) {
                    bandwidths[name.Trim()] = nm;
                }
            }
            await ApplySettingsAsync(Settings with { FilterBandwidths = bandwidths }).ConfigureAwait(false);
            SendExposureAdvice();
            return $"Saved the bandwidths of {bandwidths.Count} filter{(bandwidths.Count == 1 ? "" : "s")}.";
        }

        /// <summary>
        /// The app's hard limits for this setup's subs (<see cref="GradingLimits.Parse"/>): kept with this rig's settings,
        /// applied from the next sub. A value that makes no sense refuses the command and leaves the limits as they were.
        /// </summary>
        private async Task<string> SetGradingLimitsAsync(RemoteCommand command) {
            var limits = GradingLimits.Parse(command.Args, out var error);
            if (limits is null) {
                throw new InvalidOperationException(error + " The limits were left as they were.");
            }
            await ApplySettingsAsync(Settings with { GradingLimits = limits }).ConfigureAwait(false);
            return limits.IsEmpty ? "Your limits are off." : $"Saved your limits: {limits.Describe()}. They apply from the next sub.";
        }

        /// <summary>
        /// What the grader's absolute checks need, added to a saved sub's figures: its own star shape, whether the guide
        /// star was lost during the exposure, and how much of the exposure the plugin's guide steps cover.
        /// </summary>
        private FrameMetrics WithAbsoluteInputs(FrameMetrics metrics, MeasuredShape shape, ImageSavedEventArgs e, DateTimeOffset now) {
            try {
                if (shape?.Shape is { } measured) {
                    metrics = metrics with { FwhmArcsec = measured.FwhmArcsec, Eccentricity = measured.Eccentricity, ShapeStars = measured.Stars };
                }
                if (!FrameGrader.IsLight(metrics.ImageType) || e.MetaData?.Image is not { } image || metrics.ExposureSeconds is not double seconds || seconds <= 0) {
                    return metrics;
                }
                var from = new DateTimeOffset(image.ExposureStart.ToUniversalTime(), TimeSpan.Zero);
                var to = from.AddSeconds(seconds);
                if (to > now) to = now;
                metrics = metrics with { GuideStarLost = starLost.During(from, to) };
                // Only while guiding (NINA recorded an RMS for the sub), when the plugin has guide steps at all and was
                // recording them for the whole exposure (the user's guiding switch off, or turned on partway: no steps
                // then says nothing about the guiding).
                guideRecording.Observe(DataOn(DataFeatures.Guiding), now);
                if (metrics.GuidingRmsTotal is not null && guideRecording.Whole(from) && nightLog is { Count: > 0 } log) {
                    metrics = metrics with { GuidingCoverage = GuidingCoverage.Fraction(log.StepTimes(from, to), from, to) };
                }
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Absolute grading inputs skipped: {ex.Message}");
            }
            return metrics;
        }

        private readonly StarLostLog starLost = new();
        private readonly GuideRecording guideRecording = new(DateTimeOffset.UtcNow);

        /// <summary>
        /// The mount's guiding over the last year: Target Scheduler's records for this profile (so it's there from the first
        /// day), plus every sub seen since that it doesn't cover. Called inside the exposure lock.
        /// </summary>
        private IEnumerable<GuidingSample> GuidingRecord() {
            var own = History().GuidingSamples().ToList();
            List<GuidingSample> scheduler = [];
            if (File.Exists(TargetSchedulerBridge.DatabasePath)) {
                try {
                    var since = DateTimeOffset.UtcNow.AddDays(-400).ToUnixTimeSeconds();
                    scheduler = ReadSchedulerHistory().Subs
                        .Where(s => s.ProfileId == RigId && s.Sub.T >= since && s.Sub.R is > 0 && s.Sub.E is > 0)
                        .Select(s => new GuidingSample(s.Sub.T, s.Sub.E!.Value, s.Sub.R!.Value,
                            // Star size as the lasting reference holds it: HFR in arcseconds, brought to the zenith.
                            s.Sub.H is > 0 && imageScale is > 0 ? s.Sub.H.Value * imageScale.Value / Math.Pow(Math.Min(Math.Max(s.Sub.A ?? 1, 1), 5), LastingReference.SizeAirmassExponent) : 0,
                            ExposureHistory.GroupNumber($"{s.Sub.K}|{s.Sub.F}")))
                        .ToList();
                } catch (Exception ex) {
                    NinaLog.Instance.Debug($"Target Scheduler's guiding record not read: {ex.Message}");
                }
            }
            if (scheduler.Count == 0) return own;
            var last = scheduler.Max(s => s.UnixSeconds);
            return scheduler.Concat(own.Where(s => s.UnixSeconds > last + 60));
        }

        private ExposureHistory History() => exposureHistory ??= ExposureHistory.Load(ExposureHistoryPath);

        private void SaveExposureHistory() {
            try {
                exposureHistory?.Save(ExposureHistoryPath);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Exposure history not saved: {ex.Message}");
            }
        }
    }
}

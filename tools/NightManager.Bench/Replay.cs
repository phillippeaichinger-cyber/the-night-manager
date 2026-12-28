using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using NightManager.Core.Analysis;
using NightManager.Core.Analysis.Optics;
using NightManager.Core.Contracts;
using NightManager.Core.Json;

namespace NightManager.Bench;

public sealed record BenchSettings {
    public string Label { get; init; } = "run";
    public GradingSensitivity Sensitivity { get; init; } = GradingSensitivity.Normal;
    /// <summary>GradingThresholds properties set by hand ("BaselineWindow=30").</summary>
    public Dictionary<string, string> Overrides { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Clear the rolling baselines after each autofocus, as the plugin does.</summary>
    public bool AutofocusReset { get; init; } = true;
    /// <summary>Give the grader the rig's lasting reference.</summary>
    public bool Lasting { get; init; } = true;
    /// <summary>Send the field brightness to the ledger (off: the frames as an older plugin would send them).</summary>
    public bool Transparency { get; init; } = true;
    public bool Tgt { get; init; }
    /// <summary>Give the lasting guiding reference the rig's own fitted k (off: the theory's 0.69 always).</summary>
    public bool GuidingFit { get; init; } = true;
    /// <summary>NINA is started afresh each night (the plugin's rolling baselines start empty); off: one NINA session runs through.</summary>
    public bool NewSessionEachNight { get; init; } = true;

    public GradingThresholds Thresholds() {
        var node = JsonSerializer.SerializeToNode(GradingThresholds.For(Sensitivity))!.AsObject();
        foreach (var (key, value) in Overrides) {
            var name = node.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"No grading threshold called {key}. There are: {string.Join(", ", node.Select(p => p.Key))}");
            node[name] = double.Parse(value, CultureInfo.InvariantCulture);
        }
        return node.Deserialize<GradingThresholds>()!;
    }

    public string Describe() => $"sensitivity {Sensitivity}{(Overrides.Count > 0 ? ", " + string.Join(", ", Overrides.Select(o => $"{o.Key}={o.Value}")) : "")}, "
        + $"baselines {(AutofocusReset ? "cleared" : "kept")} at autofocus{(NewSessionEachNight ? "" : ", one NINA session through every night")}, lasting reference {(Lasting ? "on" : "off")}, transparency in the weight {(Transparency ? "on" : "off")}";
}

/// <summary>One sub after the replay: what went in, what the grader said, what the ledger counted.</summary>
public sealed class SubResult {
    public string Id { get; set; } = "";
    public string Rig { get; set; } = "";
    public string Night { get; set; } = "";
    public DateTimeOffset Start { get; set; }
    public string FileName { get; set; } = "";
    public string? Target { get; set; }
    public string? Filter { get; set; }
    public double Exposure { get; set; }
    public int? Gain { get; set; }
    public double? Hfr { get; set; }
    public int? Stars { get; set; }
    public double? Median { get; set; }
    public double? StdDev { get; set; }
    public double? GuidingRms { get; set; }
    public double? Airmass { get; set; }
    public int? FocuserPosition { get; set; }
    public string StarsFrom { get; set; } = "none";
    public string StatsFrom { get; set; } = "none";
    public string GuidingFrom { get; set; } = "none";
    public double? BgNoise { get; set; }
    public double? StarFlux { get; set; }
    public double? Fwhm { get; set; }
    public double? Eccentricity { get; set; }
    public double? FieldFlux { get; set; }
    public int? FieldStars { get; set; }
    public string? FieldRef { get; set; }
    public bool AutofocusBefore { get; set; }
    public string Verdict { get; set; } = "";
    public int Score { get; set; }
    public List<string> Reasons { get; set; } = [];
    public bool HadBaseline { get; set; }
    public double? HfrRatio { get; set; }
    public double? StarsRatio { get; set; }
    public double? LastingSizeRatio { get; set; }
    public double? LastingBrightnessRatio { get; set; }
    public double? LastingGuidingGrowth { get; set; }
    public double? LastingGuidingUsual { get; set; }
    public double? Scale { get; set; }
    public bool LastingOnly { get; set; }
    // The ledger (the server's code).
    public double? WeightAdu { get; set; }
    public double? Tau { get; set; }
    public double? GoodHours { get; set; }
    public double? GoodHoursPlain { get; set; }
    public bool? NoiseMeasured { get; set; }
    // Known answers.
    public string? TsGrade { get; set; }
    public string? TsReason { get; set; }
    public string? LiveVerdict { get; set; }
    public Dictionary<string, double[]>? Pi { get; set; }
}

public sealed class RunFile {
    public string Label { get; set; } = "";
    public string Settings { get; set; } = "";
    public string? Commit { get; set; }
    public List<string> Notes { get; set; } = [];
    public List<SubResult> Subs { get; set; } = [];
    public JsonArray Nights { get; set; } = [];
    public JsonObject Models { get; set; } = [];
    public Dictionary<string, int> AutofocusRuns { get; set; } = [];
    public double Seconds { get; set; }
}

public static class Replay {
    public static double Altitude(double raDeg, double decDeg, double latitude, double longitude, DateTimeOffset at) {
        var days = at.ToUnixTimeMilliseconds() / 86400000.0 + 2440587.5 - 2451545.0;
        var lst = (280.46061837 + 360.98564736629 * days + longitude) % 360;
        double rad = Math.PI / 180, ha = (lst - raDeg) * rad;
        return Math.Asin(Math.Sin(decDeg * rad) * Math.Sin(latitude * rad) + Math.Cos(decDeg * rad) * Math.Cos(latitude * rad) * Math.Cos(ha)) / rad;
    }

    /// <summary>As the server's (lib/skyModel.ts): 1/(sin h + 0.025·e^(−11 sin h)).</summary>
    public static double Airmass(double altitude) {
        var s = Math.Sin(Math.Clamp(altitude, 3, 90) * Math.PI / 180);
        return 1 / (s + 0.025 * Math.Exp(-11 * s));
    }

    private sealed class RigState {
        public required FrameGrader Grader { get; init; }
        public LastingReference? Lasting { get; init; }
        public required FieldReferenceStore Fields { get; init; }
        public Sub? Previous { get; set; }
        public Dictionary<string, int> FocusByFilter { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int AutofocusAt { get; set; }
        public string? Night { get; set; }
        public Dictionary<string, bool> Covered { get; } = new(StringComparer.Ordinal);
        /// <summary>The rig's guiding record so far (as the plugin keeps it), for its fit of star size against guiding.</summary>
        public List<NightManager.Core.Exposure.GuidingSample> GuidingRecord { get; } = [];
    }

    public static RunFile Run(NightData data, BenchSettings settings, string? stateFolder, string repoRoot, int jobs, Action<string> log) {
        var clock = Stopwatch.StartNew();
        var subs = data.Subs.OrderBy(s => s.Start).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();

        // 1. The plugin's measurements on the pixels (cached per file).
        var withPixels = subs.Where(s => s.Path is not null).ToList();
        if (withPixels.Count > 0) {
            var done = 0;
            Parallel.ForEach(withPixels, new ParallelOptions { MaxDegreeOfParallelism = jobs }, s => {
                s.Measured = FrameMeasure.Measure(s.Path!, s.Bayered, settings.Tgt);
                if (Interlocked.Increment(ref done) % 50 == 0) log($"measured {done} of {withPixels.Count} frames");
            });
        }
        foreach (var s in subs) {
            if (s.Measured is not { } m) continue;
            // NINA's whole-frame statistics, when no NINA figure was saved: the same definition, so the same number.
            if (s.Median is null) { s.Median = m.Median; s.Mean = m.Mean; s.StdDev = m.StdDev; s.StatsFrom = From.Recomputed; }
            // NINA's star detector, when no NINA figure was saved: the plugin's own detector stands in.
            if (s.Hfr is null && s.Stars is null) { s.Hfr = m.PatchHfr; s.Stars = m.PatchStars; s.StarsFrom = From.StandIn; }
        }

        // 2. The night, in capture order, through the plugin's grader.
        var thresholds = settings.Thresholds();
        var states = new Dictionary<string, RigState>(StringComparer.Ordinal);
        var runs = data.Autofocus.GroupBy(a => a.Rig).ToDictionary(g => g.Key, g => g.OrderBy(a => a.At).ToList(), StringComparer.Ordinal);
        var results = new List<SubResult>(subs.Count);
        var items = new JsonArray();
        var file = new RunFile { Label = settings.Label, Settings = settings.Describe(), Notes = [.. data.Notes] };
        foreach (var s in subs) {
            var info = data.Rigs.GetValueOrDefault(s.Rig);
            double? latitude = s.Latitude ?? info?.Latitude, longitude = s.Longitude ?? info?.Longitude;
            var offsetMinutes = longitude is double lon ? (int)Math.Round(lon / 15) * 60 : 0;
            var saved = s.Start.AddSeconds(s.Exposure);
            var night = BestSubRule.NightKey(saved, offsetMinutes);
            if (!states.TryGetValue(s.Rig, out var state)) {
                var safe = string.Concat(s.Rig.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
                state = states[s.Rig] = new RigState {
                    Grader = new FrameGrader(thresholds),
                    Lasting = settings.Lasting ? (stateFolder is null ? new LastingReference() : LastingReference.Load(Path.Combine(stateFolder, safe + "-lasting-reference.json"))) : null,
                    Fields = stateFolder is null ? new FieldReferenceStore() : FieldReferenceStore.Load(Path.Combine(stateFolder, safe + "-field-stars.json")),
                };
                state.Grader.Reference = state.Lasting;
            }
            state.Grader.NightKeyOf = at => BestSubRule.NightKey(at, offsetMinutes);
            if (state.Night != night) {
                // Once a night the plugin works out the sub-length advice, and with it the rig's own k from the last year.
                if (state.Lasting is not null && settings.GuidingFit) {
                    var since = saved.AddDays(-365).ToUnixTimeSeconds();
                    var swell = NightManager.Core.Exposure.GuidingSwell.Fit(state.GuidingRecord.Where(g => g.UnixSeconds >= since));
                    state.Lasting.SetGuidingK(swell is { Fitted: true } ? swell.K : null);
                }
                if (state.Night is not null && settings.NewSessionEachNight) state.Grader.ResetBaselines();
                state.Night = night;
            }

            // Autofocus since the last sub: the recorded runs, else a focuser that moved with the filter unchanged.
            var autofocus = false;
            if (state.Previous is { } previous) {
                // Recorded runs count for a night they cover (one within 18 hours of the sub); other nights are inferred.
                var mine = runs.GetValueOrDefault(s.Rig);
                if (!state.Covered.TryGetValue(night, out var covered)) {
                    covered = state.Covered[night] = mine?.Any(a => Math.Abs((a.At - s.Start).TotalHours) < 18) == true;
                }
                if (covered) {
                    // A run is recorded when its report lands, which can be a moment after the next exposure began.
                    while (state.AutofocusAt < mine!.Count && mine[state.AutofocusAt].At <= s.Start.AddSeconds(60)) {
                        if (mine[state.AutofocusAt].At > previous.Start) autofocus = true;
                        state.AutofocusAt++;
                    }
                    if (autofocus) file.AutofocusRuns["recorded"] = file.AutofocusRuns.GetValueOrDefault("recorded") + 1;
                } else if (s.FocuserPosition is int position && s.Filter is { } filter && state.FocusByFilter.TryGetValue(filter, out var last) && last != position) {
                    autofocus = true;
                    file.AutofocusRuns["inferred from the focuser"] = file.AutofocusRuns.GetValueOrDefault("inferred from the focuser") + 1;
                }
            }
            if (s.FocuserPosition is int now && s.Filter is { } f) state.FocusByFilter[f] = now;
            if (autofocus && settings.AutofocusReset) state.Grader.ResetBaselines();

            var altitude = s.Altitude ?? (s.RaDeg is double ra && s.DecDeg is double dec && latitude is double lat && longitude is double lng ? Altitude(ra, dec, lat, lng, s.Start.AddSeconds(s.Exposure / 2)) : (double?)null);
            var airmass = s.Airmass ?? (altitude is double alt ? Airmass(alt) : null);

            // The field's reference stars (the plugin measures them with the star shape, before grading).
            FieldFluxResult? field = null;
            if (s.Measured is { Stars: { Count: > 0 } } measured) {
                var stars = measured.StarRows().Select(r => new MeasuredStar(r.X, r.Y, r.WideFlux, r.Peak, r.WideSnr, r.Ecc, r.Glow)).ToList();
                var key = FieldFlux.Key(s.Target, s.Filter, s.Exposure, s.Binning, s.Gain, s.Offset);
                field = state.Fields.Measure(key, stars, measured.Width, measured.Height, saved, StarShape.Saturation(16, s.Bayered));
            }

            var metrics = new FrameMetrics {
                Timestamp = saved, ImageType = "LIGHT", Target = s.Target, Filter = s.Filter, ExposureSeconds = s.Exposure, Binning = s.Binning,
                Hfr = s.Hfr, Stars = s.Stars, Median = s.Median, GuidingRmsTotal = s.GuidingRms,
                Airmass = airmass, Scale = s.Scale ?? (info is { PixelSizeUm: > 0, FocalLengthMm: > 0 } ? 206.265 * info.PixelSizeUm.Value / info.FocalLengthMm.Value : null),
                FieldFlux = field?.Flux, FieldKey = field is null ? null : FieldFlux.Key(s.Target, s.Filter, s.Exposure, s.Binning, s.Gain, s.Offset) + "|" + field.ReferenceId,
            };
            var analysis = state.Grader.Grade(metrics);
            if (Science.Sample(s, metrics.Scale) is { } guidingSample) state.GuidingRecord.Add(guidingSample);
            state.Previous = s;

            // The frame report, as the plugin sends it.
            var item = new FrameItem {
                Id = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(s.Rig + "|" + s.Id)))[..24].ToLowerInvariant(),
                Timestamp = saved, FileName = s.FileName, ImageType = "LIGHT", Target = s.Target, Filter = s.Filter, ExposureSeconds = s.Exposure,
                Gain = s.Gain, Offset = s.Offset, Binning = s.Binning, Hfr = s.Hfr, HfrStdDev = s.HfrStdDev, Stars = s.Stars,
                Fwhm = s.NinaFwhm ?? s.Measured?.Fwhm, Eccentricity = s.NinaEccentricity ?? s.Measured?.Eccentricity,
                Median = s.Median, Mean = s.Mean, StdDev = s.StdDev, GuidingRmsTotal = s.GuidingRms, Altitude = altitude, Airmass = airmass,
                FocuserPosition = s.FocuserPosition, FocuserTemperature = s.FocuserTemperature, Grade = analysis.Grade,
            };
            item = FrameSnrInputs.With(item, s.RaDeg / 15, s.DecDeg, s.Measured?.BgNoise, null, s.Measured?.StarFlux);
            item = FrameSnrInputs.WithFieldFlux(item, field);
            items.Add(new JsonObject { ["rig"] = s.Rig, ["night"] = night, ["item"] = JsonNode.Parse(NmJson.Serialize<IngestItem>(item)) });

            results.Add(new SubResult {
                Id = item.Id, Rig = s.Rig, Night = night, Start = s.Start, FileName = s.FileName, Target = s.Target, Filter = s.Filter, Exposure = s.Exposure, Gain = s.Gain,
                Hfr = s.Hfr, Stars = s.Stars, Median = s.Median, StdDev = s.StdDev, GuidingRms = s.GuidingRms, Airmass = airmass is double x ? Math.Round(x, 3) : null,
                FocuserPosition = s.FocuserPosition, StarsFrom = s.StarsFrom, StatsFrom = s.StatsFrom, GuidingFrom = s.GuidingFrom,
                BgNoise = s.Measured?.BgNoise, StarFlux = s.Measured?.StarFlux, Fwhm = s.Measured?.Fwhm, Eccentricity = s.Measured?.Eccentricity,
                FieldFlux = field?.Flux, FieldStars = field?.Stars, FieldRef = field?.ReferenceId, AutofocusBefore = autofocus,
                Verdict = analysis.Grade.Verdict, Score = analysis.Grade.Score, Reasons = [.. analysis.Grade.Reasons], HadBaseline = analysis.HasBaseline,
                HfrRatio = Round(analysis.HfrRatio), StarsRatio = Round(analysis.StarsRatio),
                LastingSizeRatio = Round(analysis.Lasting?.SizeRatio), LastingBrightnessRatio = Round(analysis.Lasting?.BrightnessRatio), LastingOnly = analysis.LastingOnly,
                LastingGuidingGrowth = Round(analysis.Lasting?.GuidingGrowth), LastingGuidingUsual = Round(analysis.Lasting?.GuidingReference), Scale = metrics.Scale,
                TsGrade = s.TsGrade, TsReason = s.TsReason, LiveVerdict = s.LiveVerdict,
                Pi = s.Pi?.ToDictionary(p => p.Key, p => new[] { p.Value.SnrWeight, p.Value.PsfSignalWeight }),
            });
        }
        if (stateFolder is not null) {
            Directory.CreateDirectory(stateFolder);
            foreach (var (rig, state) in states) {
                var safe = string.Concat(rig.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
                state.Lasting?.Save(Path.Combine(stateFolder, safe + "-lasting-reference.json"));
                state.Fields.Save(Path.Combine(stateFolder, safe + "-field-stars.json"));
            }
        }
        log($"graded {results.Count} subs in {clock.Elapsed.TotalSeconds:0.0} s");

        // 3. The server's stack ledger, by the server's own code.
        var rigs = new JsonObject();
        foreach (var rig in results.Select(r => r.Rig).Distinct()) {
            var info = data.Rigs.GetValueOrDefault(rig);
            var any = subs.FirstOrDefault(s => s.Rig == rig && s.Latitude is not null && s.Longitude is not null);
            double? lat = any?.Latitude ?? info?.Latitude, lon = any?.Longitude ?? info?.Longitude;
            rigs[rig] = new JsonObject { ["site"] = lat is double a && lon is double b ? new JsonObject { ["lat"] = a, ["lon"] = b } : null };
        }
        var ledger = Ledger(new JsonObject { ["transparency"] = settings.Transparency, ["rigs"] = rigs, ["frames"] = items }, repoRoot, log);
        if (ledger is not null) {
            var bySub = ledger["subs"]!.AsObject();
            foreach (var r in results) {
                if (bySub[r.Id] is not { } v) continue;
                r.WeightAdu = (double?)v["wAdu"];
                r.Tau = (double?)v["tau"];
                r.GoodHours = (double?)v["gh"];
                r.GoodHoursPlain = (double?)v["ghPlain"];
                r.NoiseMeasured = (bool?)v["measured"];
            }
            file.Nights = ledger["nights"]!.DeepClone().AsArray();
            file.Models = ledger["models"]!.DeepClone().AsObject();
            if ((int?)ledger["refused"] is > 0 and var refused) file.Notes.Add($"The ingest schema refused {refused} frame reports.");
        } else file.Notes.Add("The server's ledger did not run (see the console): no weights in this run.");
        file.Subs = results;
        file.Seconds = Math.Round(clock.Elapsed.TotalSeconds, 1);
        return file;
    }

    private static double? Round(double? v) => v is double d && double.IsFinite(d) ? Math.Round(d, 3) : null;

    /// <summary>Runs backend/functions/scripts/bench-ledger.ts (the server's own modules) over the frame reports.</summary>
    private static JsonNode? Ledger(JsonObject input, string repoRoot, Action<string> log) {
        var functions = Path.Combine(repoRoot, "backend", "functions");
        var tsx = Path.Combine(functions, "node_modules", ".bin", "tsx");
        if (!File.Exists(tsx)) { log($"No {tsx}: link backend/functions/node_modules first."); return null; }
        var work = Path.Combine(FrameMeasure.CacheRoot, "ledger");
        Directory.CreateDirectory(work);
        var stamp = Guid.NewGuid().ToString("N")[..8];
        string inPath = Path.Combine(work, $"in-{stamp}.json"), outPath = Path.Combine(work, $"out-{stamp}.json");
        try {
            File.WriteAllText(inPath, input.ToJsonString());
            var start = new ProcessStartInfo(tsx) { WorkingDirectory = functions, RedirectStandardError = true, RedirectStandardOutput = true };
            start.ArgumentList.Add("scripts/bench-ledger.ts");
            start.ArgumentList.Add(inPath);
            start.ArgumentList.Add(outPath);
            // No project, no credentials: the ledger's modules are pure, and nothing may reach a real database from here.
            start.Environment["GOOGLE_CLOUD_PROJECT"] = "demo-nightmanager-bench";
            start.Environment["FIRESTORE_EMULATOR_HOST"] = "127.0.0.1:9";
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0 || !File.Exists(outPath)) { log("bench-ledger.ts failed: " + errors.Result.Trim()); return null; }
            return JsonNode.Parse(File.ReadAllText(outPath));
        } finally {
            File.Delete(inPath);
            File.Delete(outPath);
        }
    }
}

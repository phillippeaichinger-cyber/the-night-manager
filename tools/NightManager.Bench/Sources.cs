using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace NightManager.Bench;

/// <summary>Where a number came from: NINA's saved metadata, the plugin's own measurement on the pixels, or a stand-in.</summary>
public static class From {
    public const string Nina = "nina";
    public const string Plugin = "plugin";
    /// <summary>Recomputed the way NINA defines it (whole-frame statistics): the same number.</summary>
    public const string Recomputed = "recomputed";
    /// <summary>The plugin's own star detector standing in for NINA's (no NINA figure was saved).</summary>
    public const string StandIn = "stand-in";
    public const string Header = "header";
}

/// <summary>One light sub of a real night, with everything known about it.</summary>
public sealed class Sub {
    public required string Id { get; init; }
    public required string Rig { get; init; }
    public string? Path { get; set; }
    public required string FileName { get; init; }
    /// <summary>Exposure start, UTC.</summary>
    public required DateTimeOffset Start { get; init; }
    public string? Target { get; set; }
    public string? Filter { get; set; }
    public double Exposure { get; set; }
    public string Binning { get; set; } = "1x1";
    public int? Gain { get; set; }
    public int? Offset { get; set; }
    public bool Bayered { get; set; }
    public double? RaDeg { get; set; }
    public double? DecDeg { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    /// <summary>Arcseconds per pixel of the sub.</summary>
    public double? Scale { get; set; }
    public string? PierSide { get; set; }

    // What NINA hands the plugin.
    public double? Hfr { get; set; }
    public double? HfrStdDev { get; set; }
    public int? Stars { get; set; }
    public double? Median { get; set; }
    public double? Mean { get; set; }
    public double? StdDev { get; set; }
    public double? GuidingRms { get; set; }
    public double? Altitude { get; set; }
    public double? Airmass { get; set; }
    public int? FocuserPosition { get; set; }
    public double? FocuserTemperature { get; set; }
    public double? NinaFwhm { get; set; }
    public double? NinaEccentricity { get; set; }
    public string StarsFrom { get; set; } = "none";
    public string StatsFrom { get; set; } = "none";
    public string GuidingFrom { get; set; } = "none";

    // What the plugin measures on the pixels.
    public FrameMeasurement? Measured { get; set; }

    // Known answers.
    /// <summary>Target Scheduler's own grade: accepted, rejected or pending; null when the sub isn't in a database given.</summary>
    public string? TsGrade { get; set; }
    public string? TsReason { get; set; }
    /// <summary>What the plugin itself graded on the night (its code of that day).</summary>
    public string? LiveVerdict { get; set; }
    public int? LiveScore { get; set; }
    /// <summary>PixInsight SubframeSelector weights per channel (SNR weight, PSF signal weight).</summary>
    public Dictionary<string, (double SnrWeight, double PsfSignalWeight)>? Pi { get; set; }
}

/// <summary>An autofocus run that finished (the plugin clears its rolling baselines there).</summary>
public sealed record AutofocusRun(string Rig, DateTimeOffset At, string Source);

public sealed class NightData {
    public List<Sub> Subs { get; } = [];
    public List<AutofocusRun> Autofocus { get; } = [];
    public List<string> Notes { get; } = [];
    /// <summary>Per rig: camera, focal length, site, as far as the sources say.</summary>
    public Dictionary<string, RigInfo> Rigs { get; } = new(StringComparer.Ordinal);
}

public sealed class RigInfo {
    public string? Camera { get; set; }
    public string? Telescope { get; set; }
    public double? FocalLengthMm { get; set; }
    public double? PixelSizeUm { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
}

public static class Sources {
    private static double? Num(JsonNode? node) {
        try {
            return node is null ? null : node.GetValueKind() switch {
                JsonValueKind.Number => node.GetValue<double>() is var v && double.IsFinite(v) ? v : null,
                JsonValueKind.String => double.TryParse(node.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && double.IsFinite(s) ? s : null,
                _ => null,
            };
        } catch (Exception) {
            return null;
        }
    }

    private static double? Positive(double? v) => v is > 0 ? v : null;

    /// <summary>The nearest folder named like an autofocus run ("AutoFocus_20261008_043322"), else the file's own folder.</summary>
    private static string FolderTarget(string path) {
        for (var dir = new DirectoryInfo(System.IO.Path.GetDirectoryName(path)!); dir is not null; dir = dir.Parent) {
            if (dir.Name.StartsWith("AutoFocus", StringComparison.OrdinalIgnoreCase)) return dir.Name;
        }
        return System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)!) ?? "no target";
    }

    /// <summary>FITS light frames under a folder (longer than <paramref name="minExposure"/> seconds: autofocus frames are lights too).</summary>
    public static void AddFits(NightData night, string folder, double minExposure, string? rigOverride) {
        var files = Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".fits", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".fit", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToList();
        var skipped = 0;
        foreach (var path in files) {
            Dictionary<string, string> h;
            try { h = Fits.ReadHeader(path); } catch (Exception) { skipped++; continue; }
            var exposure = Fits.Number(h, "EXPTIME") ?? Fits.Number(h, "EXPOSURE") ?? 0;
            if (!string.Equals(Fits.Text(h, "IMAGETYP"), "LIGHT", StringComparison.OrdinalIgnoreCase) || h.GetValueOrDefault("BITPIX") != "16" || exposure < minExposure
                || Fits.DateObs(h) is not { } start) { skipped++; continue; }
            var rig = rigOverride ?? Fits.Text(h, "NMRIG") ?? Fits.Text(h, "TELESCOP") ?? Fits.Text(h, "INSTRUME") ?? "rig";
            double? pixel = Fits.Number(h, "XPIXSZ"), focal = Fits.Number(h, "FOCALLEN");
            var bin = Fits.Int(h, "XBINNING") ?? 1;
            var sub = new Sub {
                Id = System.IO.Path.GetRelativePath(folder, path), Rig = rig, Path = path, FileName = System.IO.Path.GetFileName(path), Start = start,
                // Frames without a target (autofocus exposures) group by the run's folder.
                Target = Fits.Text(h, "OBJECT") ?? FolderTarget(path), Filter = Fits.Text(h, "FILTER"), Exposure = exposure, Binning = $"{bin}x{Fits.Int(h, "YBINNING") ?? bin}",
                Gain = Fits.Int(h, "GAIN"), Offset = Fits.Int(h, "OFFSET"), Bayered = h.ContainsKey("BAYERPAT"),
                // The target's place: NINA's OBJCTRA/OBJCTDEC (the sequence target), or where the telescope pointed (degrees).
                RaDeg = Fits.Sexagesimal(Fits.Text(h, "OBJCTRA")) is double raHours ? raHours * 15 : Fits.Number(h, "RA"),
                DecDeg = Fits.Sexagesimal(Fits.Text(h, "OBJCTDEC")) ?? Fits.Number(h, "DEC"),
                Latitude = Fits.Number(h, "SITELAT"), Longitude = Fits.Number(h, "SITELONG"),
                Scale = pixel is > 0 && focal is > 0 ? 206.265 * pixel.Value * bin / focal.Value : null,
                PierSide = Fits.Text(h, "PIERSIDE"),
                Altitude = Fits.Number(h, "CENTALT"), Airmass = Positive(Fits.Number(h, "AIRMASS")),
                FocuserPosition = Fits.Int(h, "FOCPOS"), FocuserTemperature = Fits.Number(h, "FOCTEMP"),
            };
            if (Positive(Fits.Number(h, "GUIDERMS")) is double rms) { sub.GuidingRms = rms; sub.GuidingFrom = From.Header; }
            night.Subs.Add(sub);
            var info = night.Rigs.TryGetValue(rig, out var known) ? known : night.Rigs[rig] = new RigInfo();
            info.Camera ??= Fits.Text(h, "INSTRUME");
            info.Telescope ??= Fits.Text(h, "TELESCOP");
            info.FocalLengthMm ??= focal;
            info.PixelSizeUm ??= pixel;
            info.Latitude ??= sub.Latitude;
            info.Longitude ??= sub.Longitude;
        }
        night.Notes.Add($"{folder}: {night.Subs.Count(s => s.Path?.StartsWith(folder, StringComparison.Ordinal) == true)} light frames ({skipped} other files left out).");
    }

    /// <summary>
    /// A night exported from the server (plugin/tools/NightManager.Replay/fetch-night.py): the frame reports the plugin
    /// sent, so NINA's own numbers exactly as the plugin received them, the grade it gave on the night, and its autofocus
    /// events. Joined to the FITS by file name; subs without a FITS are added from the report alone.
    /// </summary>
    public static void AddNightJson(NightData night, string file) {
        var root = JsonNode.Parse(File.ReadAllText(file))!;
        var rigNode = root["rig"];
        var byName = night.Subs.Where(s => s.Path is not null).GroupBy(s => s.FileName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        int joined = 0, added = 0;
        string? rigName = null;
        foreach (var f in root["frames"]?.AsArray() ?? []) {
            if (f is null || !string.Equals((string?)f["imageType"], "LIGHT", StringComparison.OrdinalIgnoreCase)) continue;
            var name = ((string?)f["fileName"] ?? string.Empty).Split('\\', '/').Last();
            var exposure = Num(f["exposureSeconds"]) ?? 0;
            if (!byName.TryGetValue(name, out var sub)) {
                if (!DateTimeOffset.TryParse((string?)f["at"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var saved)) continue;
                sub = new Sub {
                    Id = name, Rig = rigName ?? (string?)rigNode?["name"] ?? "rig", FileName = name, Start = saved.ToUniversalTime().AddSeconds(-exposure - 5),
                    Target = (string?)f["target"], Filter = (string?)f["filter"], Exposure = exposure, Binning = (string?)f["binning"] ?? "1x1",
                };
                night.Subs.Add(sub);
                added++;
            } else joined++;
            rigName ??= sub.Rig;
            sub.Gain ??= (int?)Num(f["gain"]);
            sub.Offset ??= (int?)Num(f["offset"]);
            sub.Hfr = Positive(Num(f["hfr"])); sub.HfrStdDev = Positive(Num(f["hfrStdDev"])); sub.Stars = (int?)Num(f["stars"]); sub.StarsFrom = From.Nina;
            sub.Median = Num(f["median"]); sub.Mean = Num(f["mean"]); sub.StdDev = Num(f["stdDev"]); sub.StatsFrom = From.Nina;
            if (Positive(Num(f["guidingRmsTotal"])) is double rms) { sub.GuidingRms = rms; sub.GuidingFrom = From.Nina; }
            sub.Altitude = Num(f["altitude"]) ?? sub.Altitude;
            sub.Airmass = Positive(Num(f["airmass"])) ?? sub.Airmass;
            sub.FocuserPosition = (int?)Num(f["focuserPosition"]) ?? sub.FocuserPosition;
            sub.FocuserTemperature = Num(f["focuserTemperature"]) ?? sub.FocuserTemperature;
            sub.NinaFwhm = Positive(Num(f["fwhm"]));
            sub.LiveVerdict = (string?)f["grade"]?["verdict"];
            sub.LiveScore = (int?)Num(f["grade"]?["score"]);
        }
        // The plugin clears its baselines when NINA reports an autofocus finished. A run NINA gave up on ("Run Autofocus
        // failed" within half a minute of it) reports nothing, so it clears nothing.
        int runs = 0, failed = 0;
        var events = (root["events"]?.AsArray() ?? []).Where(e => e is not null).Select(e => (Kind: (string?)e!["kind"], Title: (string?)e["title"],
            At: DateTimeOffset.TryParse((string?)e["at"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUniversalTime() : (DateTimeOffset?)null)).Where(e => e.At is not null).ToList();
        foreach (var e in events.Where(e => e.Kind == "focus.autofocusFinished")) {
            if (events.Any(x => x.Kind == "sequence.itemFailed" && x.Title?.Contains("Autofocus", StringComparison.OrdinalIgnoreCase) == true && x.At >= e.At && x.At <= e.At!.Value.AddSeconds(30))) { failed++; continue; }
            night.Autofocus.Add(new AutofocusRun(rigName ?? "rig", e.At!.Value, "plugin event"));
            runs++;
        }
        if (rigName is not null && rigNode?["equipment"] is { } eq) {
            var info = night.Rigs.TryGetValue(rigName, out var known) ? known : night.Rigs[rigName] = new RigInfo();
            info.Camera ??= (string?)eq["cameraName"];
            info.Telescope ??= (string?)eq["telescopeName"];
            info.FocalLengthMm ??= Num(eq["focalLengthMm"]);
            info.PixelSizeUm ??= Num(eq["pixelSizeUm"]);
            info.Latitude ??= Num(rigNode["site"]?["latitude"]);
            info.Longitude ??= Num(rigNode["site"]?["longitude"]);
        }
        night.Notes.Add($"{file}: {joined} frame reports joined to frames by file name, {added} without a frame on disk, {runs} autofocus runs ({failed} more that NINA reported as failed: no baseline reset).");
    }

    /// <summary>
    /// A Target Scheduler database, read as data (its acquired-image rows hold NINA's image metadata as JSON and TS's own
    /// grade). With <paramref name="asSource"/> every row becomes a sub (no pixels: NINA's numbers only); otherwise rows
    /// are only joined to the subs already loaded, by file name, to bring TS's grade.
    /// </summary>
    public static void AddSchedulerDatabase(NightData night, string file, bool asSource, string? profile, DateTimeOffset? from, DateTimeOffset? to, double minExposure) {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        // Target names and positions (hours, degrees).
        var targets = new Dictionary<long, (string Name, double Ra, double Dec)>();
        using (var command = connection.CreateCommand()) {
            command.CommandText = "select Id, name, ra, dec from target";
            using var reader = command.ExecuteReader();
            while (reader.Read()) targets[reader.GetInt64(0)] = (reader.GetString(1), reader.IsDBNull(2) ? 0 : reader.GetDouble(2), reader.IsDBNull(3) ? 0 : reader.GetDouble(3));
        }
        var byName = night.Subs.GroupBy(s => s.FileName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        int rows = 0, joined = 0, added = 0;
        using (var command = connection.CreateCommand()) {
            command.CommandText = "select Id, targetId, gradingStatus, rejectreason, profileId, metadata from acquiredimage order by acquireddate, Id";
            using var reader = command.ExecuteReader();
            while (reader.Read()) {
                rows++;
                var profileId = reader.IsDBNull(4) ? "" : reader.GetString(4);
                if (profile is not null && !profileId.StartsWith(profile, StringComparison.OrdinalIgnoreCase)) continue;
                JsonNode? m;
                try { m = JsonNode.Parse(reader.GetString(5)); } catch (JsonException) { continue; }
                if (m is null) continue;
                var name = ((string?)m["FileName"] ?? string.Empty).Split('\\', '/').Last();
                // 0 pending, 1 accepted, 2 rejected (TS's published grading states).
                var grade = reader.GetInt32(2) switch { 1 => "accepted", 2 => "rejected", _ => "pending" };
                var reason = reader.IsDBNull(3) ? null : reader.GetString(3) is { Length: > 0 } text ? text : null;
                if (byName.TryGetValue(name, out var known)) {
                    foreach (var k in known) { k.TsGrade = grade; k.TsReason = reason; }
                    joined++;
                    continue;
                }
                if (!asSource) continue;
                var exposure = Num(m["ExposureDuration"]) ?? 0;
                if (exposure < minExposure || !DateTimeOffset.TryParse((string?)m["ExposureStartTime"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)) continue;
                start = start.ToUniversalTime();
                if (from is { } f && start < f || to is { } t && start >= t) continue;
                targets.TryGetValue(reader.GetInt64(1), out var target);
                var rms = Positive(Num(m["GuidingRMSArcSec"]));
                var sub = new Sub {
                    Id = $"{profileId[..Math.Min(4, profileId.Length)]}-{reader.GetInt64(0)}", Rig = profileId, FileName = name, Start = start,
                    Target = target.Name, Filter = (string?)m["FilterName"], Exposure = exposure, Binning = (string?)m["Binning"] ?? "1x1",
                    Gain = (int?)Num(m["Gain"]), Offset = (int?)Num(m["Offset"]),
                    RaDeg = target.Name is null || target is { Ra: 0, Dec: 0 } ? null : target.Ra * 15, DecDeg = target.Name is null || target is { Ra: 0, Dec: 0 } ? null : target.Dec,
                    Hfr = Positive(Num(m["HFR"])), HfrStdDev = Positive(Num(m["HFRStDev"])), Stars = (int?)Num(m["DetectedStars"]), StarsFrom = From.Nina,
                    Median = Num(m["ADUMedian"]), Mean = Num(m["ADUMean"]), StdDev = Num(m["ADUStDev"]), StatsFrom = From.Nina,
                    GuidingRms = rms, GuidingFrom = rms is null ? "none" : From.Nina,
                    Airmass = Num(m["Airmass"]) is >= 1 and var x ? x : null,
                    FocuserPosition = (int?)Num(m["FocuserPosition"]), FocuserTemperature = Num(m["FocuserTemp"]),
                    NinaFwhm = Positive(Num(m["FWHM"])), NinaEccentricity = Positive(Num(m["Eccentricity"])),
                    PierSide = (string?)m["PierSide"], TsGrade = grade, TsReason = reason,
                };
                night.Subs.Add(sub);
                added++;
            }
        }
        night.Notes.Add($"{file}: {rows} acquired-image rows; {joined} joined to frames by file name{(asSource ? $", {added} read as subs (NINA's metadata, no pixels)" : "")}.");
    }

    /// <summary>NINA's autofocus reports in a folder ("2026-10-16--21-39-52--{profile}.json"): each run's time, for the baseline reset.</summary>
    public static void AddAutofocusReports(NightData night, string folder, string? rig) {
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json", SearchOption.AllDirectories)) {
            if (!System.IO.Path.GetFileName(path).Contains("--", StringComparison.Ordinal) && !System.IO.Path.GetFileName(path).StartsWith("autofocus_report", StringComparison.OrdinalIgnoreCase)) continue;
            try {
                var report = JsonNode.Parse(File.ReadAllText(path));
                if (!DateTimeOffset.TryParse((string?)report?["Timestamp"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started)) continue;
                var duration = TimeSpan.TryParse((string?)report?["Duration"], CultureInfo.InvariantCulture, out var d) ? d : TimeSpan.FromMinutes(2);
                // The file name ends with the NINA profile id (the rig in a scheduler database).
                var parts = System.IO.Path.GetFileNameWithoutExtension(path).Split("--");
                var owner = rig ?? (parts.Length >= 4 ? parts[3] : parts.Length == 3 && Guid.TryParse(parts[2], out _) ? parts[2] : "rig");
                night.Autofocus.Add(new AutofocusRun(owner, started.ToUniversalTime() + duration, "NINA autofocus report"));
                count++;
            } catch (Exception ex) when (ex is JsonException or IOException) {
                // Not a report.
            }
        }
        night.Notes.Add($"{folder}: {count} autofocus reports.");
    }

    /// <summary>PixInsight SubframeSelector output as the tester sent it (file, channel, ..., snr_weight, ..., psf_signal_weight).</summary>
    public static void AddPixInsight(NightData night, string csv) {
        var lines = File.ReadAllLines(csv);
        if (lines.Length < 2) return;
        var columns = lines[0].Split(',').Select((c, i) => (c.Trim(), i)).ToDictionary(p => p.Item1, p => p.i, StringComparer.OrdinalIgnoreCase);
        if (!columns.TryGetValue("file", out var fileAt) || !columns.TryGetValue("channel", out var channelAt) || !columns.TryGetValue("snr_weight", out var snrAt)) return;
        columns.TryGetValue("psf_signal_weight", out var psfAt);
        var joined = 0;
        foreach (var line in lines.Skip(1)) {
            var cells = line.Split(',');
            if (cells.Length <= Math.Max(snrAt, Math.Max(fileAt, channelAt))) continue;
            var sub = night.Subs.FirstOrDefault(s => string.Equals(s.FileName, cells[fileAt].Trim(), StringComparison.OrdinalIgnoreCase));
            if (sub is null || !double.TryParse(cells[snrAt], NumberStyles.Float, CultureInfo.InvariantCulture, out var snr)) continue;
            var psf = psfAt > 0 && psfAt < cells.Length && double.TryParse(cells[psfAt], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : double.NaN;
            (sub.Pi ??= new(StringComparer.OrdinalIgnoreCase))[cells[channelAt].Trim()] = (snr, psf);
            joined++;
        }
        night.Notes.Add($"{csv}: {joined} PixInsight rows joined by file name.");
    }
}

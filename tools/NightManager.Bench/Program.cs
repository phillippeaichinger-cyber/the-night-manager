using System.Diagnostics;
using System.Globalization;
using NightManager.Bench;
using NightManager.Core.Analysis;

// Replay bench: see docs/REPLAY-BENCH.md (commands, what is measured and what comes from NINA, how to read the output).
//
//   nm-bench run       --name <label> --out <folder> [sources] [settings]
//   nm-bench compare   <run A folder> <run B folder> [--out <folder>]
//   nm-bench inventory <folder or scheduler database> ...
//
// Sources:   --fits <folder> (repeatable)   --night-json <file>   --ts-db <sqlite> (repeatable)   --autofocus <folder>
//            --pi <csv> (repeatable)        --profile <id start>  --from/--to <yyyy-mm-dd>        --rig <name>
//            --min-exposure <seconds, default 30>   --gain <n> --offset <n> --site <lat,lon> --scale <arcsec/px> (where the sources don't say)
// Settings:  --sensitivity relaxed|normal|strict   --set <Threshold>=<value> (repeatable)   --no-autofocus-reset
//            --no-lasting   --no-transparency   --one-session   --state <folder>   --tgt   --jobs <n>

var argv = args.ToList();
var mode = argv.Count > 0 ? argv[0] : "help";
string? Opt(string name) { var i = argv.IndexOf("--" + name); return i >= 0 && i + 1 < argv.Count ? argv[i + 1] : null; }
List<string> Opts(string name) => Enumerable.Range(0, argv.Count - 1).Where(i => argv[i] == "--" + name).Select(i => argv[i + 1]).ToList();
bool Flag(string name) => argv.Contains("--" + name);
void Log(string text) => Console.Error.WriteLine(text);

// The repository's root (for the server's ledger script): above plugin/tools/NightManager.Bench, or NM_REPO.
string RepoRoot() {
    if (Environment.GetEnvironmentVariable("NM_REPO") is { Length: > 0 } set) return set;
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent) {
        if (Directory.Exists(Path.Combine(dir.FullName, "backend", "functions", "src")) && Directory.Exists(Path.Combine(dir.FullName, "plugin"))) return dir.FullName;
    }
    return Directory.GetCurrentDirectory();
}

string? Commit(string repo) {
    try {
        var start = new ProcessStartInfo("git", "rev-parse --short HEAD") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode == 0 && text.Length > 0 ? text : null;
    } catch (Exception) {
        return null;
    }
}

NightData? LoadData() {
        var data = new NightData();
        var minExposure = double.Parse(Opt("min-exposure") ?? "30", CultureInfo.InvariantCulture);
        foreach (var folder in Opts("fits")) Sources.AddFits(data, folder, minExposure, Opt("rig"));
        if (Opt("night-json") is { } nightJson) Sources.AddNightJson(data, nightJson);
        DateTimeOffset? Day(string? text) => text is null ? null : new DateTimeOffset(DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddHours(12), TimeSpan.Zero);
        var hasFrames = data.Subs.Count > 0;
        foreach (var database in Opts("ts-db")) Sources.AddSchedulerDatabase(data, database, asSource: !hasFrames, Opt("profile"), Day(Opt("from")), Day(Opt("to")), minExposure);
        foreach (var folder in Opts("autofocus")) Sources.AddAutofocusReports(data, folder, hasFrames ? data.Subs.FirstOrDefault()?.Rig : null);
        foreach (var csv in Opts("pi")) Sources.AddPixInsight(data, csv);
        if (data.Subs.Count == 0) { Log("No light subs found in the sources given."); return null; }
        // The site and image scale, where the sources don't hold them (a scheduler database has neither).
        if (Opt("site") is { } site) {
            var parts = site.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
            foreach (var s in data.Subs.Where(s => s.Latitude is null || s.Longitude is null)) { s.Latitude = parts[0]; s.Longitude = parts[1]; }
        }
        if (Opt("scale") is { } scale) foreach (var s in data.Subs.Where(s => s.Scale is null)) s.Scale = double.Parse(scale, CultureInfo.InvariantCulture);
        // A camera setting the files don't record (told by whoever took them): without it, subs don't group with later ones that do.
        if (Opt("gain") is { } gain) foreach (var s in data.Subs.Where(s => s.Gain is null)) s.Gain = int.Parse(gain, CultureInfo.InvariantCulture);
        if (Opt("offset") is { } offset) foreach (var s in data.Subs.Where(s => s.Offset is null)) s.Offset = int.Parse(offset, CultureInfo.InvariantCulture);
        return data;
}

switch (mode) {
    case "run": {
        if (LoadData() is not { } data) return 2;
        var settings = new BenchSettings {
            Label = Opt("name") ?? "run",
            Sensitivity = Enum.Parse<GradingSensitivity>(Opt("sensitivity") ?? "normal", ignoreCase: true),
            Overrides = Opts("set").Select(s => s.Split('=', 2)).ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase),
            AutofocusReset = !Flag("no-autofocus-reset"), Lasting = !Flag("no-lasting"), Transparency = !Flag("no-transparency"), Tgt = Flag("tgt"), GuidingFit = !Flag("no-guiding-fit"), NewSessionEachNight = !Flag("one-session"),
        };
        var repo = RepoRoot();
        var run = Replay.Run(data, settings, Opt("state"), repo, int.Parse(Opt("jobs") ?? "8", CultureInfo.InvariantCulture), Log);
        run.Commit = Commit(repo);
        var folder2 = Opt("out") ?? Path.Combine(FrameMeasure.CacheRoot, "runs", settings.Label);
        Reports.Write(run, folder2);
        Console.WriteLine(Reports.Summary(run));
        Log($"Written to {folder2}: run.json, subs.csv, nights.csv, report.md");
        return 0;
    }
    case "science": {
        var what = argv.Count > 1 ? argv[1] : "";
        double? scaleOpt = Opt("scale") is { } sc ? double.Parse(sc, CultureInfo.InvariantCulture) : null;
        string text;
        switch (what) {
            case "guiding": { if (LoadData() is not { } data) return 2; text = Science.Guiding(data, scaleOpt); break; }
            case "polar": {
                var place = (Opt("site") ?? "0,0").Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                var truth = Opt("truth")?.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                text = Science.Polar(Opts("phd2"), place[0], truth?[0], truth?[1], RepoRoot(), Opt("truth-note"), Opt("elevation") is { } el ? double.Parse(el, CultureInfo.InvariantCulture) : null);
                break;
            }
            case "focus": {
                var data = LoadData() ?? new NightData();
                double? Number(string name) => Opt(name) is { } v ? double.Parse(v, CultureInfo.InvariantCulture) : null;
                text = Science.Focus(data, Opts("reports"), Number("focal-ratio"), Number("step-microns"));
                break;
            }
            case "skyratio": { if (LoadData() is not { } data) return 2; text = Science.SkyRatio(data); break; }
            case "saturation": { if (LoadData() is not { } data) return 2; text = Science.Saturation(data, int.Parse(Opt("jobs") ?? "8", CultureInfo.InvariantCulture)); break; }
            default: Log("science guiding | polar | focus | saturation | skyratio: see docs/REPLAY-BENCH.md"); return 2;
        }
        Console.WriteLine(text);
        if (Opt("out") is { } outFile) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!); File.WriteAllText(outFile, text); }
        return 0;
    }
    case "compare": {
        var folders = argv.Skip(1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        if (folders.Count != 2) { Log("compare needs two run folders."); return 2; }
        RunFile a = Reports.Load(folders[0]), b = Reports.Load(folders[1]);
        var text = Reports.Compare(a, b);
        Console.WriteLine(text);
        if (Opt("out") is { } outFolder) {
            Directory.CreateDirectory(outFolder);
            File.WriteAllText(Path.Combine(outFolder, "compare.md"), text);
            File.WriteAllText(Path.Combine(outFolder, "compare.csv"), Reports.CompareCsv(a, b));
            Log($"Written to {outFolder}: compare.md, compare.csv");
        }
        return 0;
    }
    case "inventory": {
        foreach (var path in argv.Skip(1)) {
            var data = new NightData();
            if (File.Exists(path)) Sources.AddSchedulerDatabase(data, path, asSource: true, null, null, null, 0);
            else if (Directory.Exists(path)) Sources.AddFits(data, path, 0, null);
            else { Console.WriteLine($"{path}: not found"); continue; }
            Console.WriteLine($"## {path}");
            foreach (var note in data.Notes) Console.WriteLine(note);
            foreach (var g in data.Subs.GroupBy(s => (s.Rig, Night: BestSubRule.NightKey(s.Start, (int)Math.Round((s.Longitude ?? 0) / 15) * 60))).OrderBy(g => g.Key.Night).ThenBy(g => g.Key.Rig)) {
                var graded = g.Count(s => s.TsGrade is "accepted" or "rejected");
                Console.WriteLine($"{g.Key.Night}  {(Guid.TryParse(g.Key.Rig, out _) ? g.Key.Rig[..4] : g.Key.Rig),-14} {g.Count(),4} subs  "
                    + string.Join(", ", g.GroupBy(s => $"{s.Target} {s.Filter} {s.Exposure:0.#}s").OrderByDescending(x => x.Count()).Take(6).Select(x => $"{x.Key} ×{x.Count()}"))
                    + (graded > 0 ? $"  [TS: {g.Count(s => s.TsGrade == "accepted")} accepted, {g.Count(s => s.TsGrade == "rejected")} rejected]" : ""));
            }
        }
        return 0;
    }
    default:
        Console.WriteLine("nm-bench run | compare | inventory: see docs/REPLAY-BENCH.md");
        return mode == "help" ? 0 : 2;
}

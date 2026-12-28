using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NightManager.Core.Analysis;

namespace NightManager.Bench;

public static partial class Science {
    /// <summary>
    /// §8: PHD2 guide logs through the plugin's own <see cref="DecDriftRecorder"/> (each guide step as NINA hands it
    /// over: Dec error in pixels, Dec pulse in ms), then the server's own polar fit (scripts/bench-polar.ts) with and
    /// without the refraction term, against a polar error measured independently (a pointing survey's model).
    /// </summary>
    public static string Polar(IReadOnlyList<string> logs, double latitude, double? truthAlt, double? truthAz, string repoRoot, string? truthNote, double? elevation) {
        var nights = new JsonArray();
        foreach (var log in logs) nights.Add(Phd2Night(log, latitude, elevation));
        var input = new JsonObject { ["nights"] = nights, ["truth"] = truthAlt is null ? null : new JsonObject { ["alt"] = truthAlt, ["az"] = truthAz, ["note"] = truthNote } };
        var functions = Path.Combine(repoRoot, "backend", "functions");
        var tsx = Path.Combine(functions, "node_modules", ".bin", "tsx");
        var work = Path.Combine(FrameMeasure.CacheRoot, "polar");
        Directory.CreateDirectory(work);
        string inPath = Path.Combine(work, "in.json"), outPath = Path.Combine(work, "out.md");
        File.WriteAllText(inPath, input.ToJsonString());
        var start = new ProcessStartInfo(tsx) { WorkingDirectory = functions, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("scripts/bench-polar.ts");
        start.ArgumentList.Add(inPath);
        start.ArgumentList.Add(outPath);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && File.Exists(outPath) ? File.ReadAllText(outPath) : "bench-polar.ts failed: " + errors.Result;
    }

    private static readonly Regex Header = new(@"^RA = ([\d.+-]+) hr, Dec = ([\d.+-]+) deg, Hour angle = ([\d.+-]+|N/A) hr, Pier side = (\w+)", RegexOptions.Compiled);

    /// <summary>One PHD2 guide log as the night's drift rows (what the plugin would have sent in the session's totals).</summary>
    private static JsonObject Phd2Night(string path, double latitude, double? elevation) {
        var recorder = new DecDriftRecorder();
        var segments = new List<(DriftSegment Segment, double North)>();
        DateTimeOffset begin = default;
        double scale = 0, rate = 0, ha0 = 0, dec = 0;
        string? pier = null;
        var guiding = false;
        // PHD2's own north/south for each pulse, summed per stretch: a stand-in for the mount's reported declination.
        double north = 0;
        void Keep(DriftSegment? s) {
            if (s is not null) segments.Add((s, north));
            if (s is not null) north = 0;
        }
        foreach (var line in File.ReadLines(path)) {
            if (line.StartsWith("Guiding Begins at ", StringComparison.Ordinal)) {
                begin = DateTimeOffset.ParseExact(line[18..].Trim(), "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.AssumeLocal);
                guiding = true;
                north = 0;
                continue;
            }
            if (line.StartsWith("Guiding Ends", StringComparison.Ordinal)) { Keep(recorder.Break(begin)); guiding = false; north = 0; continue; }
            if (!guiding) continue;
            if (line.StartsWith("Pixel scale = ", StringComparison.Ordinal)) { scale = double.Parse(line[14..].Split(' ')[0], Inv); continue; }
            if (line.StartsWith("RA Guide Speed", StringComparison.Ordinal)) {
                var m = Regex.Match(line, @"Dec Guide Speed = ([\d.]+) a-s/s");
                rate = m.Success ? double.Parse(m.Groups[1].Value, Inv) : 0;
                continue;
            }
            if (Header.Match(line) is { Success: true } h) {
                dec = double.Parse(h.Groups[2].Value, Inv);
                ha0 = h.Groups[3].Value == "N/A" ? double.NaN : double.Parse(h.Groups[3].Value, Inv);
                pier = h.Groups[4].Value.ToLowerInvariant() is "east" or "west" ? h.Groups[4].Value.ToLowerInvariant() : null;
                continue;
            }
            if (line.StartsWith("INFO:", StringComparison.Ordinal)) {
                // A dither or a settle: the plugin breaks the stretch there (NINA raises the same events).
                if (line.Contains("DITHER", StringComparison.Ordinal) || line.Contains("Settling started", StringComparison.Ordinal) || line.Contains("SET LOCK", StringComparison.Ordinal)) {
                    // PHD2 logs local time; the settle window runs from the last step seen.
                    Keep(recorder.Break(lastAt));
                    north = 0;
                }
                continue;
            }
            var cells = line.Split(',');
            if (cells.Length < 13 || !int.TryParse(cells[0], out _) || cells[2] != "\"Mount\"") continue;
            if (!double.TryParse(cells[1], NumberStyles.Float, Inv, out var t) || !double.TryParse(cells[6], NumberStyles.Float, Inv, out var decRaw)) { Keep(recorder.Break(lastAt)); continue; }
            var pulse = double.TryParse(cells[11], NumberStyles.Float, Inv, out var p) ? p : 0;
            var at = begin.AddSeconds(t);
            lastAt = at;
            var ha = ha0 + t / 3600 * 1.0027379;
            var altitude = Math.Asin(Math.Sin(dec * Math.PI / 180) * Math.Sin(latitude * Math.PI / 180) + Math.Cos(dec * Math.PI / 180) * Math.Cos(latitude * Math.PI / 180) * Math.Cos(ha * Math.PI / 12)) * 180 / Math.PI;
            // As NINA passes it on: the Dec pulse's length, unsigned (the recorder takes its sign from the error it answers).
            Keep(recorder.AddStep(at, decRaw, pulse, new DriftContext(ha, dec, altitude, pier, rate > 0 ? rate : null, scale)));
            north += (cells[12] == "N" ? 1 : cells[12] == "S" ? -1 : 0) * pulse / 1000 * rate;
        }
        Keep(recorder.Break(lastAt));
        var rows = new JsonArray();
        foreach (var (s, n) in segments) {
            rows.Add(new JsonObject {
                ["at"] = s.At.ToUniversalTime().ToString("o", Inv), ["min"] = s.Min, ["ha"] = s.Ha, ["dec"] = s.Dec, ["alt"] = s.Alt, ["pier"] = s.Pier, ["steps"] = s.Steps, ["drift"] = s.Drift,
                ["phd2North"] = Math.Round(n, 1),
            });
        }
        return new JsonObject {
            ["name"] = Path.GetFileName(path), ["latitude"] = latitude, ["elevation"] = elevation, ["guideRate"] = rate, ["rateAssumed"] = recorder.RateAssumed, ["segments"] = rows,
        };
    }

    [ThreadStatic] private static DateTimeOffset lastAt;
}

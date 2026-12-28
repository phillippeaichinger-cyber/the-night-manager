using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using NightManager.Core.Analysis;
using NightManager.Core.Focus;

namespace NightManager.Bench;

public static partial class Science {
    /// <summary>
    /// §9: the focus model on real autofocus runs (NINA's reports), per rig and filter. Each run gets the altitude and
    /// the temperature history of the subs around it (a Target Scheduler database: NINA's metadata per sub), and every
    /// model is judged on nights it was not fitted to.
    /// </summary>
    public static string Focus(NightData data, IReadOnlyList<string> folders, double? focalRatio, double? stepMicrons) {
        CultureInfo.CurrentCulture = Inv;
        var text = new StringBuilder("# Focus against temperature\n\n");
        var reports = new List<(string Rig, AutofocusResult Run)>();
        foreach (var folder in folders) {
            foreach (var path in Directory.EnumerateFiles(folder, "*.json", SearchOption.AllDirectories)) {
                try {
                    var parts = Path.GetFileNameWithoutExtension(path).Split("--");
                    reports.Add((parts.Length >= 3 ? parts[^1] : "rig", AutofocusReport.Parse(File.ReadAllText(path))));
                } catch (Exception) {
                    // Not a report.
                }
            }
        }
        foreach (var rig in reports.GroupBy(r => r.Rig).OrderByDescending(g => g.Count())) {
            var history = new FocusHistory();
            foreach (var (_, run) in rig) history.Add(run);
            // The rig's subs, for where it pointed and how its temperature ran (NINA's metadata; none: the terms can't be tried).
            var subs = data.Subs.Where(s => s.Rig.StartsWith(rig.Key, StringComparison.OrdinalIgnoreCase) || rig.Key.StartsWith(s.Rig, StringComparison.OrdinalIgnoreCase)).OrderBy(s => s.Start).ToList();
            var temperatures = subs.Where(s => s.FocuserTemperature is not null).Select(s => (s.Start.ToUnixTimeSeconds(), s.FocuserTemperature!.Value)).ToList();
            text.AppendLine(Inv, $"## Rig {(Guid.TryParse(rig.Key, out _) ? rig.Key[..4] : rig.Key)}: {history.Runs.Count} runs on {history.Runs.Select(r => FocusModel.NightOf(r.At)).Distinct().Count()} nights\n");
            text.AppendLine("| Filter | Runs | Nights | °C | Before: median of slopes | After: least squares, refit | + altitude | + lag | + both | Chosen |\n|---|---|---|---|---|---|---|---|---|---|");
            foreach (var filter in history.Runs.GroupBy(r => r.Filter).OrderByDescending(g => g.Count())) {
                if (filter.Count() < 10) continue;
                var samples = filter.Select(r => {
                    // The sub that started soonest after the run (within 20 minutes): the telescope is on that target.
                    var next = subs.FirstOrDefault(s => s.Start.ToUnixTimeSeconds() >= r.At && s.Start.ToUnixTimeSeconds() - r.At < 1200);
                    double? sin = next?.Airmass is double x && x >= 1 ? 1 / x : null;
                    var history2 = temperatures.Where(t => t.Item1 <= r.At && t.Item1 > r.At - 6 * 3600).ToList();
                    return new FocusSample(r.At, r.Temperature, r.Position, sin, FocusModel.LagOf(history2, r.At));
                }).ToList();
                var nights = samples.Select(s => FocusModel.NightOf(s.At)).Distinct().Count();
                var full = samples.Where(s => s.SinAltitude is not null && s.Lag is not null).ToList();
                string Held(IReadOnlyList<FocusSample> on, bool altitude, bool lag) => F(FocusModel.HeldOutError(on, altitude, lag), "0.0");
                var before = FocusModel.HeldOutError(samples, fit: FocusModel.TheilSen);
                var after = FocusModel.HeldOutError(samples);
                var chosen = FocusModel.Choose(samples);
                text.AppendLine($"| {filter.Key} | {samples.Count} | {nights} | {samples.Min(s => s.Temperature):0.0} to {samples.Max(s => s.Temperature):0.0} | {F(before, "0.0")} | {F(after, "0.0")} | "
                    + (full.Count >= 10 ? $"{Held(full, true, false)} (plain on the same {full.Count} runs: {Held(full, false, false)}) | {Held(full, false, true)} | {Held(full, true, true)}" : $"only {full.Count} runs with subs around them | – | –")
                    + $" | {(chosen is null ? "–" : $"{chosen.Slope:0.0} steps/°C{(chosen.Altitude is double a ? $", altitude {a:0}" : "")}{(chosen.Lag is double l ? $", lag {l:0}" : "")}; error {chosen.ErrorSteps:0.0}, {chosen.Outliers} left out")} |");
            }
            var tolerance = Median(history.Runs.Where(r => r.ToleranceSteps is > 0).Select(r => r.ToleranceSteps!.Value));
            text.AppendLine($"\nHeld-out error in focuser steps (each night predicted from the others). For scale: the V-curves put the 5 % tolerance at {F(tolerance, "0")} steps"
                + (focalRatio is double n ? $"; the critical focus zone at f/{n:0.#} is {FocusModel.CriticalFocusMicrons(n):0} µm wide (±{FocusModel.CriticalFocusMicrons(n) / 2:0} µm)"
                    + (FocusModel.ToleranceSteps(n, stepMicrons) is double steps ? $", ±{steps:0} steps at {stepMicrons:0.##} µm a step" : "") : "") + ".\n");
            // How the readiness bars behave: the held-out error of a model fitted to the first n runs only.
            var main = history.Runs.GroupBy(r => r.Filter).OrderByDescending(g => g.Count()).First().OrderBy(r => r.At).Select(r => new FocusSample(r.At, r.Temperature, r.Position)).ToList();
            text.AppendLine("Fitted to the first runs only, how far off are all the later runs (steps, RMS)?\n\n| First runs | Nights | °C spanned | Slope | Later runs' error |\n|---|---|---|---|---|");
            foreach (var n2 in new[] { 5, 10, 15, 25, 40 }) {
                if (main.Count < n2 + 10) break;
                var head = main.Take(n2).ToList();
                var line = FocusModel.Fit(head);
                var later = main.Skip(n2).ToList();
                text.AppendLine(Inv, $"| {n2} | {head.Select(s => FocusModel.NightOf(s.At)).Distinct().Count()} | {head.Max(s => s.Temperature) - head.Min(s => s.Temperature):0.0} | {(line is null ? "–" : line.Slope.ToString("0.0", Inv))} | {(line is null ? "–" : Math.Sqrt(later.Average(s => Math.Pow(s.Position - line.At(s.Temperature), 2))).ToString("0.0", Inv))} |");
            }
            text.AppendLine();
        }
        return text.ToString();
    }
}

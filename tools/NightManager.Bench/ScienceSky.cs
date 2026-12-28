using System.Globalization;
using System.Text;
using NightManager.Core.Analysis;
using NightManager.Core.Analysis.Optics;
using NightManager.Core.Exposure;

namespace NightManager.Bench;

public static partial class Science {
    private static bool NarrowName(string? f) => f is not null && f.Trim().ToUpperInvariant() is "H" or "HA" or "S" or "SII" or "O" or "OIII" or "S2" or "O3" or "N" or "NII";
    private static bool ColourName(string? f) => f is not null && f.Trim().ToUpperInvariant() is "R" or "G" or "B" or "RED" or "GREEN" or "BLUE";

    /// <summary>
    /// §10: how far the sky's brightness through one filter is from what another filter and the bandwidths predict.
    /// The sky rate per sub is (median − pedestal) / exposure, the pedestal worked out per camera setting from nights
    /// that used two sub lengths with one filter (two points on a line through the pedestal). The rigs' bandwidths are
    /// not recorded, so only pairs that should be equal are compared with the prediction (R, G and B against each
    /// other; the narrowband filters against each other); for every pair, the night-to-night scatter of the ratio is
    /// what even a perfectly known bandwidth ratio could not remove.
    /// </summary>
    public static string SkyRatio(NightData data) {
        CultureInfo.CurrentCulture = Inv;
        var text = new StringBuilder("# Sky brightness between filters against the bandwidth prediction\n\n");
        var like = new List<double>();
        var scatterNear = new List<double>();
        var scatterFar = new List<double>();
        foreach (var rig in data.Subs.Where(s => s.Median is > 0 && s.Exposure > 0 && s.Filter is not null).GroupBy(s => (s.Rig, s.Gain, s.Offset)).OrderByDescending(g => g.Count())) {
            if (rig.Count() < 500) continue;
            string NightOf(Sub s) => BestSubRule.NightKey(s.Start, 0);
            // The pedestal: the same filter at two lengths on one night.
            var pedestals = new List<double>();
            foreach (var group in rig.GroupBy(s => (NightOf(s), s.Filter))) {
                var lengths = group.GroupBy(s => Math.Round(s.Exposure)).Where(g => g.Count() >= 3).OrderBy(g => g.Key).ToList();
                if (lengths.Count < 2 || lengths[^1].Key < lengths[0].Key * 1.5) continue;
                double t1 = lengths[0].Key, t2 = lengths[^1].Key, m1 = Median(lengths[0].Select(s => s.Median!.Value)), m2 = Median(lengths[^1].Select(s => s.Median!.Value));
                pedestals.Add((m1 * t2 - m2 * t1) / (t2 - t1));
            }
            if (pedestals.Count < 3) { text.AppendLine($"Rig {rig.Key.Rig[..Math.Min(4, rig.Key.Rig.Length)]} gain {rig.Key.Gain}: no nights with two sub lengths, so no pedestal: left out.\n"); continue; }
            var pedestal = Median(pedestals);
            text.AppendLine($"## Rig {rig.Key.Rig[..Math.Min(4, rig.Key.Rig.Length)]}, gain {rig.Key.Gain}, offset {rig.Key.Offset}: {rig.Count()} subs; pedestal {pedestal:0} ADU (from {pedestals.Count} night-filter pairs of lengths, spread {Quantile(pedestals, 0.16):0}–{Quantile(pedestals, 0.84):0})\n");
            // Per night and filter: the median sky rate (ADU/s), from subs high enough for the sky to be over the horizon glow.
            var rates = rig.Where(s => s.Median!.Value - pedestal > 5).GroupBy(s => (Night: NightOf(s), s.Filter!)).Where(g => g.Count() >= 3)
                .ToDictionary(g => g.Key, g => Median(g.Select(s => (s.Median!.Value - pedestal) / s.Exposure)));
            var filters = rates.Keys.Select(k => k.Item2).Distinct().Order().ToList();
            text.AppendLine("| Pair | Nights | Median ratio | Night to night: 16th–84th percentile of the ratio | Factor either way |\n|---|---|---|---|---|");
            for (var i = 0; i < filters.Count; i++) {
                for (var j = i + 1; j < filters.Count; j++) {
                    var ratios = rates.Keys.Where(k => k.Item2 == filters[i] && rates.ContainsKey((k.Night, filters[j]))).Select(k => rates[k] / rates[(k.Night, filters[j])]).Where(r => r > 0).ToList();
                    if (ratios.Count < 5) continue;
                    var middle = Median(ratios);
                    var factor = Quantile(ratios.Select(r => Math.Exp(Math.Abs(Math.Log(r / middle)))), 0.68);
                    text.AppendLine($"| {filters[i]} / {filters[j]} | {ratios.Count} | {middle:0.00} | {Quantile(ratios, 0.16):0.00}–{Quantile(ratios, 0.84):0.00} | ×{factor:0.00} |");
                    var same = ColourName(filters[i]) && ColourName(filters[j]) || NarrowName(filters[i]) && NarrowName(filters[j]);
                    // Pairs that the bandwidths call equal: every night's ratio against 1.
                    if (same) like.AddRange(ratios.Select(r => Math.Exp(Math.Abs(Math.Log(r)))));
                    (NarrowName(filters[i]) == NarrowName(filters[j]) ? scatterNear : scatterFar).AddRange(ratios.Select(r => Math.Exp(Math.Abs(Math.Log(r / middle)))));
                }
            }
            text.AppendLine();
        }
        text.AppendLine("## Across the rigs\n");
        text.AppendLine($"- Filters the bandwidths call equal (R, G, B among themselves; the narrowband filters among themselves, assuming one width per set): the real ratio is within ×{Quantile(like, 0.68):0.00} of 1 on 68 % of {like.Count} night-pairs, ×{Quantile(like, 0.95):0.00} on 95 %.");
        text.AppendLine($"- Night-to-night scatter of a pair's ratio about its own median (what no fixed ratio can remove): ×{Quantile(scatterNear, 0.68):0.00} at 68 % for pairs of one kind ({scatterNear.Count} night-pairs), ×{Quantile(scatterFar, 0.68):0.00} for a narrowband filter against a broadband one ({scatterFar.Count}).");
        return text.ToString();
    }

    /// <summary>§10: saturated stars per sub, by the plugin's own count, on real frames; and what the advice makes of them.</summary>
    public static string Saturation(NightData data, int jobs) {
        CultureInfo.CurrentCulture = Inv;
        var text = new StringBuilder("# Saturated stars per sub\n\n");
        var rows = new System.Collections.Concurrent.ConcurrentBag<(Sub Sub, StarShapeResult? Shape, double Ms)>();
        Parallel.ForEach(data.Subs.Where(s => s.Path is not null), new ParallelOptions { MaxDegreeOfParallelism = jobs }, s => {
            var (_, pixels, width, height) = Fits.Read(s.Path!);
            if (pixels is null) return;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var shape = StarShape.MeasureWithStars(pixels, width, height, 16, s.Bayered, null, TimeSpan.FromSeconds(60)).Shape;
            rows.Add((s, shape, clock.Elapsed.TotalMilliseconds));
        });
        text.AppendLine("| Night | Target | Filter | Length | Gain | Subs | Stars in the patches | Saturated | Would saturate at 2× | at 4× | Of the brightest tenth: now | at 2× | at 4× |\n|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var g in rows.Where(r => r.Shape is not null).GroupBy(r => (Night: BestSubRule.NightKey(r.Sub.Start, 0), r.Sub.Target, r.Sub.Filter, r.Sub.Exposure, r.Sub.Gain)).OrderBy(g => g.Key.Night).ThenBy(g => g.Key.Target).ThenBy(g => g.Key.Filter)) {
            var samples = g.Select(r => new SubSample {
                At = r.Sub.Start, Filter = r.Sub.Filter ?? "", Seconds = r.Sub.Exposure, Setting = "", NoiseAdu = 1,
                Sat = r.Shape!.Saturated, Near2 = r.Shape.Near2, Near4 = r.Shape.Near4, Stars = r.Shape.Detected,
            }).ToList();
            text.AppendLine($"| {g.Key.Night} | {g.Key.Target} | {g.Key.Filter} | {g.Key.Exposure:0} s | {g.Key.Gain} | {g.Count()} | {Median(g.Select(r => (double)r.Shape!.Detected)):0} | {Median(g.Select(r => (double)r.Shape!.Saturated)):0} ({g.Min(r => r.Shape!.Saturated)}–{g.Max(r => r.Shape!.Saturated)}) | "
                + $"{Median(g.Select(r => (double)r.Shape!.Near2)):0} | {Median(g.Select(r => (double)r.Shape!.Near4)):0} | {P(ExposureAdvisor.SaturatedShare(samples, 1), "0")} | {P(ExposureAdvisor.SaturatedShare(samples, 2), "0")} | {P(ExposureAdvisor.SaturatedShare(samples, 4), "0")} |");
        }
        text.AppendLine($"\n{rows.Count} frames; {rows.Count(r => r.Shape is null)} with too few stars to measure. The count added {Median(rows.Select(r => r.Ms)):0} ms a frame here for the whole star pass (the saturated count itself is one more look at the nine patches).\n");
        text.AppendLine($"The advice says so from {ExposureAdvisor.SaturationCaveat:P0} of the brightest tenth and holds a longer suggestion back from {ExposureAdvisor.SaturationCap:P0}.");
        return text.ToString();
    }
}

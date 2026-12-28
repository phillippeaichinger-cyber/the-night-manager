using System.Globalization;
using System.Text;
using NightManager.Core.Analysis;
using NightManager.Core.Exposure;

namespace NightManager.Bench;

/// <summary>
/// The science checks of docs/REPLAY-BENCH.md §7–§10: what the guiding fit, the polar fit, the focus model and the
/// saturation count do on the real data, before and after. Each prints a Markdown report. The "before" figures come
/// from <see cref="Legacy"/>, a copy of the rules as they were, kept only to be compared against.
/// </summary>
public static partial class Science {
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    internal static string F(double? v, string format = "0.00") => v is double d && double.IsFinite(d) ? d.ToString(format, Inv) : "–";
    internal static string P(double? v, string format = "0.0") => v is double d && double.IsFinite(d) ? (d * 100).ToString(format, Inv) + " %" : "–";

    internal static double Median(IEnumerable<double> values) {
        var s = values.Where(double.IsFinite).Order().ToList();
        return s.Count == 0 ? double.NaN : s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    internal static double Quantile(IEnumerable<double> values, double q) {
        var s = values.Where(double.IsFinite).Order().ToArray();
        if (s.Length == 0) return double.NaN;
        var p = (s.Length - 1) * q;
        return s[(int)Math.Floor(p)] + (s[(int)Math.Ceiling(p)] - s[(int)Math.Floor(p)]) * (p - Math.Floor(p));
    }

    /// <summary>A sub as the guiding record holds it: the star size is the lasting reference's (HFR″ at the zenith).</summary>
    internal static GuidingSample? Sample(Sub s, double? scale) {
        if (s.GuidingRms is not double rms || rms <= 0) return null;
        var metrics = new FrameMetrics { Timestamp = s.Start, ImageType = "LIGHT", Hfr = s.Hfr, Airmass = s.Airmass, Scale = s.Scale ?? scale };
        var size = metrics.Scale is > 0 ? LastingReference.SizeOf(metrics) : null;
        return new GuidingSample(s.Start.AddSeconds(s.Exposure).ToUnixTimeSeconds(), s.Exposure, rms, size ?? 0, ExposureHistory.GroupNumber($"{s.Target}|{s.Filter}"));
    }

    private static long Night(GuidingSample s) => (s.UnixSeconds - 43200) / 86400;

    /// <summary>§7: the guiding fit and the sub-length loss, per rig.</summary>
    public static string Guiding(NightData data, double? scale) {
        var text = new StringBuilder("# Guiding and star size\n\n");
        foreach (var rig in data.Subs.GroupBy(s => s.Rig).OrderByDescending(g => g.Count())) {
            var samples = rig.Select(s => Sample(s, scale)).Where(s => s is not null).Select(s => s!.Value).OrderBy(s => s.UnixSeconds).ToList();
            if (samples.Count < 200) continue;
            var now = DateTimeOffset.FromUnixTimeSeconds(samples[^1].UnixSeconds).AddHours(1);
            // The year the record ends in, as the plugin would see it that day.
            var after = GuidingCapability.Assess(samples, scale, now);
            var before = Legacy.Assess(samples, scale, now);
            if (after is null || before is null) continue;
            var name = Guid.TryParse(rig.Key, out _) ? rig.Key[..4] : rig.Key;
            text.AppendLine(Inv, $"## Rig {name}: {after.Subs} subs on {after.Nights} nights ({after.Period}), median RMS {F(after.MedianRms)}″\n");
            var swell = after.Swell;
            text.AppendLine(swell is null ? "No star sizes with the guiding: the fit cannot be made.\n"
                : string.Create(Inv, $"Fit of size² = seeing² + k·RMS² within {swell.Groups} night-target-filter groups ({swell.Subs} subs): k = {F(swell.FittedK)} ± {F(swell.Sigma)} "
                    + $"(theory {GuidingSwell.TheoryK}); {(swell.Fitted ? "well determined" : "not well determined")}, k used {F(swell.K)}; star size without guiding {F(swell.Seeing)}″ HFR. "
                    + $"The usual guiding makes stars {P(after.StarGrowth)} bigger.\n"));

            // Held out: k from the even nights, star size predicted on the odd ones.
            if (swell is not null) text.AppendLine(HeldOut(samples));

            text.AppendLine("| | Before | After |\n|---|---|---|");
            text.AppendLine(Inv, $"| A sub counts as spoiled above | {F(before.Threshold)}″ (1.5 × median, or a pixel) | {F(after.SpikeThreshold)}″ ({(after.ThresholdFrom == "stars" ? "stars 15 % bigger than perfect guiding gives" : "the same rule: no star sizes")}) |");
            text.AppendLine(Inv, $"| Subs over it | {before.Spoiled} ({P(before.Spoiled / (double)before.Subs)}) | {after.Spoiled} ({P(after.Spoiled / (double)after.Subs)}) |");
            text.AppendLine(Inv, $"| Nights poor throughout | {before.BadNights} | {after.BadNights} |\n");

            text.AppendLine(Evidence(samples, before.Threshold, after.SpikeThreshold, swell is null ? null : swell.Seeing * Math.Sqrt((GuidingCapability.SpoiledGrowth * GuidingCapability.SpoiledGrowth - 1) / GuidingSwell.TheoryK)));

            text.AppendLine(Inv, $"Longer subs, from joining consecutive {F(after.TypicalSeconds, "0")} s subs (after), against the spike-rate formula (before: {F(before.SpikesPerHour, "0.000")} spikes an hour, 1 − e^(−λt)):\n");
            text.AppendLine("| Length | Blocks | Spoiled, joined (after) | Spike formula (before) |\n|---|---|---|---|");
            foreach (var (seconds, loss, blocks) in after.LossByLength) {
                text.AppendLine(Inv, $"| {F(seconds, "0")} s | {blocks} | {P(loss)} | {P(before.LossAt(seconds))} |");
            }
            text.AppendLine(Inv, $"\nLoss grows with length as length^{F(after.Persistence)} between one and two sub lengths (0: the same share at any length; 1: in proportion, which is what the spike formula assumes).\n");
            text.AppendLine(CrossLength(samples, scale, now));
            // What the advice would do for a filter that read noise wants much longer (Glover's length 30 min, read
            // variance equal to the sky's at the usual length): the old cap against the length of best efficiency.
            var typical = after.TypicalSeconds;
            var cap = before.MaxSeconds();
            var oldTo = double.IsFinite(cap) ? Math.Max(typical, ExposureAdvisor.NiceDown(Math.Min(cap, 1800))) : 1800;
            var newTo = ExposureAdvisor.BestSeconds(typical, 1800, 1.0, after);
            text.AppendLine(Inv, $"For a filter whose read noise equals its sky noise at {F(typical, "0")} s (so Glover's length is far longer): before, the advice stopped at {F(oldTo, "0")} s (the spike formula's 1-in-10 point, {F(cap, "0")} s); after, it suggests {F(newTo, "0")} s, where {P(after.LossAt(newTo))} of subs would be spoiled and the night keeps {P(ExposureAdvisor.Efficiency(newTo, typical, 1.0, after))} of a perfect camera's signal-to-noise² against {P(ExposureAdvisor.Efficiency(oldTo, typical, 1.0, after))} at {F(oldTo, "0")} s.\n");
        }
        return text.ToString();
    }

    /// <summary>Do the subs each rule calls spoiled really have bigger stars? Size against the sub's own night, target and filter.</summary>
    private static string Evidence(List<GuidingSample> samples, double oldThreshold, double newThreshold, double? theoryThreshold) {
        var rows = new List<(double Rms, double Ratio)>();
        foreach (var group in samples.Where(s => s.Size > 0).GroupBy(s => (Night(s), s.Group))) {
            var list = group.ToList();
            if (list.Count < GuidingSwell.MinGroupSubs) continue;
            // The group's own size when guiding was good: the median of the better-guided half.
            var calm = Median(list.OrderBy(s => s.Rms).Take(Math.Max(4, list.Count / 2)).Select(s => s.Size));
            rows.AddRange(list.Select(s => (s.Rms, s.Size / calm)));
        }
        if (rows.Count < 50) return "";
        var text = new StringBuilder("Do the subs called spoiled have bigger stars? Star size over the better-guided half of the same night, target and filter:\n\n");
        text.AppendLine("| Subs | Count | Median size ratio | Stars 15 % or more bigger | Stars under 5 % bigger (false alarm) |\n|---|---|---|---|---|");
        void Row(string label, Func<(double Rms, double Ratio), bool> pick) {
            var set = rows.Where(pick).ToList();
            text.AppendLine(Inv, $"| {label} | {set.Count} | {F(Median(set.Select(r => r.Ratio)))} | {(set.Count == 0 ? "–" : P(set.Count(r => r.Ratio >= 1.15) / (double)set.Count))} | {(set.Count == 0 ? "–" : P(set.Count(r => r.Ratio < 1.05) / (double)set.Count))} |");
        }
        Row("Spoiled by the old rule", r => r.Rms > oldThreshold);
        Row("Spoiled by the new rule", r => r.Rms > newThreshold);
        Row("Old rule only", r => r.Rms > oldThreshold && r.Rms <= newThreshold);
        Row("New rule only", r => r.Rms > newThreshold && r.Rms <= oldThreshold);
        Row("Neither", r => r.Rms <= oldThreshold && r.Rms <= newThreshold);
        if (theoryThreshold is double theory) Row(string.Create(Inv, $"Over the theory's line ({F(theory)}″, k = {GuidingSwell.TheoryK})"), r => r.Rms > theory);
        var missed = rows.Count(r => r.Ratio >= 1.15);
        text.AppendLine(Inv, $"\nOf the {missed} subs whose stars were 15 % or more bigger, guiding was over the old line in {P(rows.Count(r => r.Ratio >= 1.15 && r.Rms > oldThreshold) / (double)Math.Max(1, missed))} and over the new line in {P(rows.Count(r => r.Ratio >= 1.15 && r.Rms > newThreshold) / (double)Math.Max(1, missed))}: the rest swelled for another reason (focus, seeing, cloud).\n");
        return text.ToString();
    }

    /// <summary>k fitted on the even nights; on the odd nights, how well size² = (the group's level) + k·RMS² predicts each sub's star size.</summary>
    private static string HeldOut(List<GuidingSample> samples) {
        var train = samples.Where(s => Night(s) % 2 == 0).ToList();
        var test = samples.Where(s => Night(s) % 2 != 0 && s.Size > 0).ToList();
        var fit = GuidingSwell.Fit(train);
        if (fit?.FittedK is not double k) return "";
        double Error(double use) {
            double sum = 0;
            var n = 0;
            foreach (var group in test.GroupBy(s => (Night(s), s.Group))) {
                var list = group.ToList();
                if (list.Count < GuidingSwell.MinGroupSubs) continue;
                var typical = Median(list.Select(s => s.Size));
                list = list.Where(s => s.Size < 2 * typical).ToList();
                // Leave one out: the level from the other subs of the group, so a sub does not predict itself.
                var total = list.Sum(s => s.Size * s.Size - use * s.Rms * s.Rms);
                foreach (var s in list) {
                    var level = (total - (s.Size * s.Size - use * s.Rms * s.Rms)) / (list.Count - 1);
                    var predicted = Math.Sqrt(Math.Max(level + use * s.Rms * s.Rms, 0.01));
                    sum += (predicted - s.Size) * (predicted - s.Size);
                    n++;
                }
            }
            return n == 0 ? double.NaN : Math.Sqrt(sum / n);
        }
        return string.Create(Inv, $"Held out: k = {F(k)} from the even nights ({fit.Subs} subs). On the odd nights each sub's star size is predicted from the rest of its group with an error of "
            + $"{F(Error(0), "0.000")}″ ignoring guiding, {F(Error(Math.Clamp(k, 0, GuidingSwell.TheoryK)), "0.000")}″ with the fitted k (capped at the theory), {F(Error(GuidingSwell.TheoryK), "0.000")}″ with the theory's {GuidingSwell.TheoryK}.\n");
    }

    /// <summary>Where a rig used two sub lengths: the longer one's spoiled share predicted from the shorter one's subs, against what happened.</summary>
    private static string CrossLength(List<GuidingSample> samples, double? scale, DateTimeOffset now) {
        var lengths = samples.GroupBy(s => Math.Round(s.Seconds)).Where(g => g.Count() >= 100).OrderBy(g => g.Key).ToList();
        if (lengths.Count < 2) return "Only one sub length with 100 subs or more: the joined figures cannot be checked against real longer subs on this rig.\n";
        var text = new StringBuilder("Checked against real subs of another length (poor nights left out on both sides; the threshold is the whole record's):\n\n| From | To | Real subs | Really spoiled | Joined (after) | Spike formula (before) |\n|---|---|---|---|---|---|\n");
        var whole = GuidingCapability.Assess(samples, scale, now)!;
        var legacyWhole = Legacy.Assess(samples, scale, now)!;
        foreach (var a in lengths) {
            foreach (var b in lengths.Where(b => b.Key > a.Key * 1.4)) {
                // The record as it would be with only the shorter subs, judged at the whole record's threshold.
                var only = a.ToList();
                var after = GuidingCapability.Assess(only, scale, now);
                var before = Legacy.Assess(only, scale, now);
                if (after is null || before is null || after.LossByLength.Count == 0) continue;
                var joined = WithThreshold(only, whole.SpikeThreshold, b.Key);
                var bad = b.GroupBy(Night).Where(n => n.Count() >= 5 && n.Count(s => s.Rms > whole.SpikeThreshold) > n.Count() / 2).Select(n => n.Key).ToHashSet();
                var real = b.Where(s => !bad.Contains(Night(s))).ToList();
                var badOld = b.GroupBy(Night).Where(n => n.Count() >= 5 && n.Count(s => s.Rms > legacyWhole.Threshold) > n.Count() / 2).Select(n => n.Key).ToHashSet();
                var realOld = b.Where(s => !badOld.Contains(Night(s))).ToList();
                text.AppendLine(Inv, $"| {a.Key:0} s ({only.Count}) | {b.Key:0} s | {real.Count} | {P(real.Count(s => s.Rms > whole.SpikeThreshold) / (double)Math.Max(1, real.Count))} (after's line); {P(realOld.Count(s => s.Rms > legacyWhole.Threshold) / (double)Math.Max(1, realOld.Count))} (before's line) | {(joined is double j ? P(j) : "too few neighbours to join")} | {P(Legacy.LossWith(only, legacyWhole.Threshold, b.Key))} |");
            }
        }
        return text.ToString();
    }

    /// <summary>The joined loss at a length, from subs of one length, at a given threshold (as <see cref="GuidingCapability"/> joins them).</summary>
    private static double? WithThreshold(List<GuidingSample> usual, double threshold, double seconds) {
        var typical = Math.Round(usual[0].Seconds);
        var bad = usual.GroupBy(Night).Where(n => n.Count() >= 5 && n.Count(s => s.Rms > threshold) > n.Count() / 2).Select(n => n.Key).ToHashSet();
        var good = usual.Where(s => !bad.Contains(Night(s))).OrderBy(s => s.UnixSeconds).ToList();
        var m = Math.Max(1, (int)Math.Round(seconds / typical));
        int blocks = 0, over = 0, run = 0;
        double sum = 0;
        var gap = typical + Math.Max(180, typical / 2);
        for (var i = 0; i < good.Count; i++) {
            if (i > 0 && good[i].UnixSeconds - good[i - 1].UnixSeconds > gap) { run = 0; sum = 0; }
            sum += good[i].Rms * good[i].Rms;
            if (++run == m) { blocks++; if (Math.Sqrt(sum / m) > threshold) over++; run = 0; sum = 0; }
        }
        return blocks >= GuidingCapability.MinimumBlocks ? over / (double)blocks : null;
    }
}

/// <summary>The guiding rules as they were before the star-size fit (dev at 730b96f), kept only for the before column.</summary>
public static class Legacy {
    public sealed record Guiding(double MedianRms, int Subs, double Threshold, int Spoiled, int BadNights, double SpikesPerHour) {
        public double LossAt(double seconds) => 1 - Math.Exp(-SpikesPerHour * seconds / 3600);
        public double MaxSeconds(double loss = 0.10) => SpikesPerHour <= 0 ? double.PositiveInfinity : -Math.Log(1 - loss) / SpikesPerHour * 3600;
    }

    private static long Night(GuidingSample s) => (s.UnixSeconds - 43200) / 86400;

    public static Guiding? Assess(IEnumerable<GuidingSample> samples, double? imageScale, DateTimeOffset now) {
        var all = samples.Where(s => s.Rms > 0 && s.Seconds > 0 && double.IsFinite(s.Rms)).ToList();
        var yearStart = new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var year = all.Where(s => s.UnixSeconds >= yearStart && s.UnixSeconds <= now.ToUnixTimeSeconds()).ToList();
        if (year.Count < 200 || year.Select(Night).Distinct().Count() < 5) year = all.Where(s => s.UnixSeconds >= now.AddDays(-365).ToUnixTimeSeconds()).ToList();
        if (year.Count < 40) return null;
        var sorted = year.Select(s => s.Rms).OrderBy(r => r).ToList();
        var median = sorted[sorted.Count / 2];
        var threshold = Math.Max(median * 1.5, imageScale ?? 0);
        var bad = year.GroupBy(Night).Where(n => n.Count() >= 5 && n.Count(s => s.Rms > threshold) > n.Count() / 2).Select(n => n.Key).ToHashSet();
        var good = year.Where(s => !bad.Contains(Night(s))).ToList();
        if (good.Count < 40) good = year;
        var meanHours = good.Sum(s => s.Seconds) / 3600 / good.Count;
        var share = Math.Min(good.Count(s => s.Rms > threshold) / (double)good.Count, 0.999);
        return new Guiding(median, year.Count, threshold, year.Count(s => s.Rms > threshold), bad.Count, meanHours > 0 ? -Math.Log(1 - share) / meanHours : 0);
    }

    /// <summary>The spike formula's loss at a length, from these subs and this threshold.</summary>
    public static double LossWith(List<GuidingSample> subs, double threshold, double seconds) {
        var bad = subs.GroupBy(Night).Where(n => n.Count() >= 5 && n.Count(s => s.Rms > threshold) > n.Count() / 2).Select(n => n.Key).ToHashSet();
        var good = subs.Where(s => !bad.Contains(Night(s))).ToList();
        if (good.Count == 0) return 0;
        var meanHours = good.Sum(s => s.Seconds) / 3600 / good.Count;
        var share = Math.Min(good.Count(s => s.Rms > threshold) / (double)good.Count, 0.999);
        return 1 - Math.Exp(Math.Log(1 - share) / meanHours * seconds / 3600);
    }
}

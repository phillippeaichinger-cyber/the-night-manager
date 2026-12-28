using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NightManager.Bench;

public static class Reports {
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string N(double? v, string format = "0.###") => v is double d && double.IsFinite(d) ? d.ToString(format, Inv) : "";
    private static string Csv(string? text) => text is null ? "" : text.Contains(',') || text.Contains('"') || text.Contains('\n') ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;

    public static RunFile Load(string path) {
        var file = Directory.Exists(path) ? Path.Combine(path, "run.json") : path;
        return JsonSerializer.Deserialize<RunFile>(File.ReadAllText(file), Json) ?? throw new InvalidDataException($"{file} is not a bench run.");
    }

    public static void Write(RunFile run, string folder) {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "run.json"), JsonSerializer.Serialize(run, Json));

        var subs = new StringBuilder("night,rig,start_utc,target,filter,exposure_s,gain,hfr,stars,stars_from,median,std_dev,stats_from,guiding_rms,guiding_from,airmass,focuser,"
            + "bg_noise,star_flux,field_flux,field_stars,field_ref,fwhm_px,eccentricity,autofocus_before,verdict,score,reasons,had_baseline,hfr_ratio,stars_ratio,"
            + "lasting_size_ratio,lasting_brightness_ratio,lasting_guiding_growth,lasting_guiding_usual,lasting_only,weight_adu,transparency,good_hours,good_hours_without_transparency,noise_measured,ts_grade,ts_reason,plugin_on_the_night,file\n");
        foreach (var s in run.Subs) {
            subs.AppendLine(string.Join(',', s.Night, Csv(s.Rig), s.Start.ToString("yyyy-MM-ddTHH:mm:ss", Inv), Csv(s.Target), Csv(s.Filter), N(s.Exposure), s.Gain?.ToString(Inv) ?? "",
                N(s.Hfr), s.Stars?.ToString(Inv) ?? "", s.StarsFrom, N(s.Median), N(s.StdDev, "0.#"), s.StatsFrom, N(s.GuidingRms), s.GuidingFrom, N(s.Airmass), s.FocuserPosition?.ToString(Inv) ?? "",
                N(s.BgNoise, "0.##"), N(s.StarFlux, "0"), N(s.FieldFlux, "0"), s.FieldStars?.ToString(Inv) ?? "", s.FieldRef ?? "", N(s.Fwhm, "0.##"), N(s.Eccentricity),
                s.AutofocusBefore ? "1" : "", s.Verdict, s.Score.ToString(Inv), Csv(string.Join(" ", s.Reasons)), s.HadBaseline ? "1" : "0", N(s.HfrRatio), N(s.StarsRatio),
                N(s.LastingSizeRatio), N(s.LastingBrightnessRatio), N(s.LastingGuidingGrowth), N(s.LastingGuidingUsual), s.LastingOnly ? "1" : "", N(s.WeightAdu, "0.####"), N(s.Tau), N(s.GoodHours, "0.#####"), N(s.GoodHoursPlain, "0.#####"),
                s.NoiseMeasured is bool m ? (m ? "1" : "0") : "", s.TsGrade ?? "", Csv(s.TsReason), s.LiveVerdict ?? "", Csv(s.FileName)));
        }
        File.WriteAllText(Path.Combine(folder, "subs.csv"), subs.ToString());

        var nights = new StringBuilder("night,rig,target,filter,subs,rejected,hours,good_hours,good_hours_without_transparency,subs_weighted_by_transparency,clear_level,rough,stack_good_hours\n");
        foreach (var n in run.Nights) {
            nights.AppendLine(string.Join(',', (string?)n!["night"], Csv((string?)n["rig"]), Csv((string?)n["target"]), Csv((string?)n["filter"]), (int?)n["subs"], (int?)n["rejected"],
                N((double?)n["seconds"] / 3600, "0.##"), N((double?)n["goodHours"], "0.####"), N((double?)n["goodHoursPlain"], "0.####"), (int?)n["transSubs"], N((double?)n["clearLevel"], "0"),
                (bool?)n["rough"] == true ? "1" : "0", N((double?)n["stackGoodHours"], "0.####")));
        }
        File.WriteAllText(Path.Combine(folder, "nights.csv"), nights.ToString());
        File.WriteAllText(Path.Combine(folder, "report.md"), Summary(run));
    }

    public static string Summary(RunFile run) {
        var o = new StringBuilder();
        o.AppendLine($"# Replay bench: {run.Label}").AppendLine();
        o.AppendLine($"Settings: {run.Settings}. {run.Subs.Count} subs, {run.Subs.Select(s => (s.Rig, s.Night)).Distinct().Count()} rig-nights, {run.Seconds:0.#} s.").AppendLine();
        foreach (var note in run.Notes) o.AppendLine($"- {note}");
        if (run.AutofocusRuns.Count > 0) o.AppendLine($"- Autofocus runs between subs: {string.Join(", ", run.AutofocusRuns.Select(a => $"{a.Value} {a.Key}"))}.");
        o.AppendLine("- Where the numbers come from: " + string.Join("; ", new[] {
            ("HFR and star count", run.Subs.GroupBy(s => s.StarsFrom)), ("median and standard deviation", run.Subs.GroupBy(s => s.StatsFrom)), ("guiding RMS", run.Subs.GroupBy(s => s.GuidingFrom)),
        }.Select(p => $"{p.Item1}: {string.Join(", ", p.Item2.OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"))}"))
            + $"; background noise, star flux, field brightness, FWHM: the plugin's own code on {run.Subs.Count(s => s.BgNoise is not null)} subs with pixels.");
        o.AppendLine();

        o.AppendLine("## Nights").AppendLine();
        o.AppendLine("| night | rig | subs | accept | marginal | reject | by lasting ref only | hours | good hours | without transparency |");
        o.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var g in run.Subs.GroupBy(s => (s.Night, s.Rig)).OrderBy(g => g.Key.Night).ThenBy(g => g.Key.Rig)) {
            if (run.Subs.Count > 4000 && g.Count() < 1) continue;
            o.AppendLine($"| {g.Key.Night} | {Short(g.Key.Rig)} | {g.Count()} | {g.Count(s => s.Verdict == "accept")} | {g.Count(s => s.Verdict == "marginal")} | {g.Count(s => s.Verdict == "reject")} | "
                + $"{g.Count(s => s.LastingOnly)} | {g.Where(s => s.Verdict != "reject").Sum(s => s.Exposure) / 3600:0.00} | {N(g.Sum(s => s.GoodHours ?? 0), "0.00")} | {N(g.Sum(s => s.GoodHoursPlain ?? 0), "0.00")} |");
        }
        o.AppendLine();
        double total = run.Subs.Sum(s => s.GoodHours ?? 0), plain = run.Subs.Sum(s => s.GoodHoursPlain ?? 0);
        o.AppendLine($"Total: {run.Subs.Count(s => s.Verdict == "accept")} accepted, {run.Subs.Count(s => s.Verdict == "marginal")} marginal, {run.Subs.Count(s => s.Verdict == "reject")} rejected; "
            + $"{total:0.00} good hours ({plain:0.00} without transparency, {run.Subs.Count(s => s.Tau is not null)} subs weighted by it).").AppendLine();

        Agreement(o, run);
        Brightness(o, run);
        return o.ToString();
    }

    private static string Short(string rig) => Guid.TryParse(rig, out _) ? rig[..4] : rig;

    /// <summary>Agreement with the known answers: Target Scheduler's own grade, the plugin's grade on the night, PixInsight's weights.</summary>
    private static void Agreement(StringBuilder o, RunFile run) {
        var ts = run.Subs.Where(s => s.TsGrade is "accepted" or "rejected").ToList();
        if (run.Subs.Any(s => s.TsGrade is not null)) {
            o.AppendLine("## Against Target Scheduler's own grade").AppendLine();
            o.AppendLine($"{run.Subs.Count(s => s.TsGrade is not null)} subs are in a scheduler database: {ts.Count(s => s.TsGrade == "accepted")} accepted, {ts.Count(s => s.TsGrade == "rejected")} rejected, "
                + $"{run.Subs.Count(s => s.TsGrade == "pending")} never graded by it (pending).").AppendLine();
            if (ts.Count > 0) {
                o.AppendLine("| Target Scheduler | ours: accept | marginal | reject |").AppendLine("|---|---|---|---|");
                foreach (var grade in new[] { "accepted", "rejected" }) {
                    var of = ts.Where(s => s.TsGrade == grade).ToList();
                    o.AppendLine($"| {grade} ({of.Count}) | {of.Count(s => s.Verdict == "accept")} | {of.Count(s => s.Verdict == "marginal")} | {of.Count(s => s.Verdict == "reject")} |");
                }
                var same = ts.Count(s => (s.TsGrade == "rejected") == (s.Verdict == "reject"));
                o.AppendLine().AppendLine($"Same keep-or-reject call on {same} of {ts.Count} ({100.0 * same / ts.Count:0.0} %). Target Scheduler rejected {ts.Count(s => s.TsGrade == "rejected")}; of those we rejected "
                    + $"{ts.Count(s => s.TsGrade == "rejected" && s.Verdict == "reject")} and marked {ts.Count(s => s.TsGrade == "rejected" && s.Verdict == "marginal")} marginal.").AppendLine();
            }
        }
        var live = run.Subs.Where(s => s.LiveVerdict is not null).ToList();
        if (live.Count > 0) {
            var same = live.Count(s => s.LiveVerdict == s.Verdict);
            o.AppendLine("## Against the plugin's grade on the night").AppendLine();
            o.AppendLine($"{same} of {live.Count} subs get the verdict the plugin gave live. Different:").AppendLine();
            foreach (var s in live.Where(s => s.LiveVerdict != s.Verdict).Take(40)) o.AppendLine($"- {s.Start:HH:mm:ss} {s.Target} {s.Filter}: live {s.LiveVerdict}, now {s.Verdict}. {string.Join(" ", s.Reasons)}");
            o.AppendLine();
        }
        var pi = run.Subs.Where(s => s.Pi is { Count: > 0 } && s.GoodHours is not null).ToList();
        if (pi.Count > 0) {
            o.AppendLine("## Against PixInsight's weights").AppendLine();
            foreach (var g in pi.GroupBy(s => (s.Target, s.Filter))) {
                var list = g.OrderBy(s => s.Start).ToList();
                o.AppendLine($"{g.Key.Target} {g.Key.Filter}: {list.Count} subs.");
                foreach (var channel in list.SelectMany(s => s.Pi!.Keys).Distinct()) {
                    var rows = list.Where(s => s.Pi!.ContainsKey(channel)).ToList();
                    if (rows.Count < 2) continue;
                    string Order(Func<SubResult, double> f) => string.Join(" > ", rows.OrderByDescending(f).Select(s => s.Start.ToString("HH:mm", Inv)));
                    var ours = Order(s => s.GoodHours!.Value);
                    var plain = Order(s => s.GoodHoursPlain!.Value);
                    var theirs = Order(s => s.Pi![channel][0]);
                    var psf = Order(s => s.Pi![channel][1]);
                    o.AppendLine($"- {channel}: PixInsight SNR weight orders them {theirs}; PSF signal weight {psf}; ours {ours} (without transparency {plain})."
                        + (rows.Count >= 4 ? $" Rank agreement (Spearman) with SNR weight {Spearman(rows.Select(s => s.GoodHours!.Value).ToList(), rows.Select(s => s.Pi![channel][0]).ToList()):0.00}, "
                            + $"without transparency {Spearman(rows.Select(s => s.GoodHoursPlain!.Value).ToList(), rows.Select(s => s.Pi![channel][0]).ToList()):0.00}." : " Too few subs for a rank figure."));
                }
            }
            o.AppendLine();
        }
    }

    /// <summary>How the two star-brightness figures behave per night, target and filter: steadiness, airmass, focus, cloud.</summary>
    private static void Brightness(StringBuilder o, RunFile run) {
        var groups = run.Subs.Where(s => s.FieldFlux is not null && s.StarFlux is not null && s.Airmass is not null).GroupBy(s => (s.Night, s.Rig, s.Target, s.Filter, s.FieldRef))
            .Where(g => g.Count() >= 8).OrderBy(g => g.Key.Night).ThenBy(g => g.First().Start).ToList();
        if (groups.Count == 0) return;
        o.AppendLine("## Star brightness: the old figure (starFlux) and the reference stars (fieldFlux)").AppendLine();
        o.AppendLine("Per night, target and filter. Clear subs: accepted, with the sky background within 10 % of the group's lowest quarter. Scatter: robust (1.48 × median absolute deviation ÷ median), after "
            + "taking out the fitted airmass slope. Extinction: the slope of fieldFlux against airmass over the clear subs, magnitudes per airmass (blank under 0.25 airmass of span). "
            + "With HFR: rank correlation over the clear subs. Hazy subs: star count 30 % or more below the group's median or background 30 % or more above its floor; "
            + "their median figure against the clear subs' at the same airmass.").AppendLine();
        o.AppendLine("| night | target | filter | subs | clear | starFlux scatter | fieldFlux scatter | extinction | starFlux~HFR | fieldFlux~HFR | hazy | starFlux hazy÷clear | fieldFlux hazy÷clear |");
        o.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var g in groups) {
            var all = g.OrderBy(s => s.Start).ToList();
            var backgrounds = all.Where(s => s.Median is not null).Select(s => s.Median!.Value).Order().ToList();
            var floor = backgrounds.Count > 0 ? backgrounds[backgrounds.Count / 4] : 0;
            var stars = Median(all.Where(s => s.Stars is not null).Select(s => (double)s.Stars!.Value));
            bool Hazy(SubResult s) => s.Stars is int n && stars > 0 && n <= 0.7 * stars || s.Median is double m && floor > 0 && m >= 1.3 * floor;
            var clear = all.Where(s => s.Verdict == "accept" && !Hazy(s) && (s.Median is not double m || floor <= 0 || m <= 1.1 * floor)).ToList();
            var hazy = all.Where(Hazy).ToList();
            if (clear.Count < 5) { o.AppendLine($"| {g.Key.Night} | {g.Key.Target} | {g.Key.Filter} | {all.Count} | {clear.Count} | | | | | | {hazy.Count} | | |"); continue; }
            // ln(flux) against airmass over the clear subs.
            (double Slope, double Intercept) Fit(Func<SubResult, double> f) {
                double mx = clear.Average(s => s.Airmass!.Value), my = clear.Average(s => Math.Log(f(s)));
                var sxx = clear.Sum(s => Math.Pow(s.Airmass!.Value - mx, 2));
                var slope = sxx > 1e-9 ? clear.Sum(s => (s.Airmass!.Value - mx) * (Math.Log(f(s)) - my)) / sxx : 0;
                return (slope, my - slope * mx);
            }
            var span = clear.Max(s => s.Airmass!.Value) - clear.Min(s => s.Airmass!.Value);
            string Column(Func<SubResult, double> f, out string correlation, out string against, bool extinction, out string k) {
                var fit = span >= 0.25 ? Fit(f) : (Slope: 0.0, Intercept: Math.Log(Median(clear.Select(f))));
                double Residual(SubResult s) => f(s) / Math.Exp(fit.Intercept + fit.Slope * s.Airmass!.Value);
                var residuals = clear.Select(Residual).ToList();
                var mid = Median(residuals);
                var scatter = 1.4826 * Median(residuals.Select(r => Math.Abs(r - mid))) / mid;
                correlation = clear.Count(s => s.Hfr is not null) >= 6 ? Spearman(clear.Where(s => s.Hfr is not null).Select(Residual).ToList(), clear.Where(s => s.Hfr is not null).Select(s => s.Hfr!.Value).ToList()).ToString("+0.00;-0.00", Inv) : "";
                against = hazy.Count > 0 ? Median(hazy.Select(Residual)).ToString("0.00", Inv) : "";
                k = extinction && span >= 0.25 ? (-2.5 * fit.Slope / Math.Log(10)).ToString("0.00", Inv) : "";
                return (100 * scatter).ToString("0.0", Inv) + " %";
            }
            var old = Column(s => s.StarFlux!.Value, out var oldHfr, out var oldHazy, false, out _);
            var field = Column(s => s.FieldFlux!.Value, out var fieldHfr, out var fieldHazy, true, out var k);
            o.AppendLine($"| {g.Key.Night} | {g.Key.Target} | {g.Key.Filter} | {all.Count} | {clear.Count} | {old} | {field} | {k} | {oldHfr} | {fieldHfr} | {hazy.Count} | {oldHazy} | {fieldHazy} |");
        }
        o.AppendLine();
        var measured = run.Subs.Count(s => s.BgNoise is not null);
        o.AppendLine($"Field brightness found on {run.Subs.Count(s => s.FieldFlux is not null)} of {measured} subs with pixels; star lists made: {run.Subs.Where(s => s.FieldRef is not null).Select(s => s.FieldRef).Distinct().Count()}.").AppendLine();
    }

    public static double Median(IEnumerable<double> values) {
        var s = values.Where(double.IsFinite).Order().ToList();
        return s.Count == 0 ? double.NaN : s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    public static double Spearman(IReadOnlyList<double> a, IReadOnlyList<double> b) {
        static double[] Ranks(IReadOnlyList<double> v) {
            var order = Enumerable.Range(0, v.Count).OrderBy(i => v[i]).ToArray();
            var ranks = new double[v.Count];
            for (var i = 0; i < order.Length;) {
                var j = i;
                while (j + 1 < order.Length && v[order[j + 1]] == v[order[i]]) j++;
                for (var k = i; k <= j; k++) ranks[order[k]] = (i + j) / 2.0;
                i = j + 1;
            }
            return ranks;
        }
        if (a.Count < 3) return double.NaN;
        double[] ra = Ranks(a), rb = Ranks(b);
        double ma = ra.Average(), mb = rb.Average(), sab = 0, saa = 0, sbb = 0;
        for (var i = 0; i < ra.Length; i++) { sab += (ra[i] - ma) * (rb[i] - mb); saa += (ra[i] - ma) * (ra[i] - ma); sbb += (rb[i] - mb) * (rb[i] - mb); }
        return saa > 0 && sbb > 0 ? sab / Math.Sqrt(saa * sbb) : double.NaN;
    }

    /// <summary>
    /// Two runs over the same subs (two settings, or two versions of the code): every sub whose grade or weight changed,
    /// by how much, with what was measured at that moment so the change can be judged.
    /// </summary>
    public static string Compare(RunFile a, RunFile b, double weightStep = 0.02) {
        var o = new StringBuilder();
        o.AppendLine($"# Replay bench: {a.Label} against {b.Label}").AppendLine();
        o.AppendLine($"- A, {a.Label}: {a.Settings}{(a.Commit is null ? "" : $" (code {a.Commit})")}.");
        o.AppendLine($"- B, {b.Label}: {b.Settings}{(b.Commit is null ? "" : $" (code {b.Commit})")}.").AppendLine();
        var other = b.Subs.ToDictionary(s => s.Id);
        var pairs = a.Subs.Where(s => other.ContainsKey(s.Id)).Select(s => (A: s, B: other[s.Id])).ToList();
        o.AppendLine($"{pairs.Count} subs are in both ({a.Subs.Count - pairs.Count} only in A, {b.Subs.Count - pairs.Count} only in B).").AppendLine();

        o.AppendLine("## Per night").AppendLine();
        o.AppendLine("| night | rig | subs | grade changed | weight changed | accept A→B | marginal A→B | reject A→B | good hours A | good hours B | change |");
        o.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
        bool WeightChanged((SubResult A, SubResult B) p) => Math.Abs((p.A.GoodHours ?? 0) - (p.B.GoodHours ?? 0)) > weightStep * Math.Max(p.A.GoodHours ?? 0, p.B.GoodHours ?? 0) + 1e-9;
        foreach (var g in pairs.GroupBy(p => (p.A.Night, p.A.Rig)).OrderBy(g => g.Key.Night).ThenBy(g => g.Key.Rig)) {
            double ha = g.Sum(p => p.A.GoodHours ?? 0), hb = g.Sum(p => p.B.GoodHours ?? 0);
            var changed = g.Count(p => p.A.Verdict != p.B.Verdict);
            var weights = g.Count(WeightChanged);
            if (pairs.Count > 3000 && changed == 0 && weights == 0) continue;
            string Arrow(string verdict) => $"{g.Count(p => p.A.Verdict == verdict)}→{g.Count(p => p.B.Verdict == verdict)}";
            o.AppendLine($"| {g.Key.Night} | {Short(g.Key.Rig)} | {g.Count()} | {changed} | {weights} | {Arrow("accept")} | {Arrow("marginal")} | {Arrow("reject")} | {ha:0.00} | {hb:0.00} | {(ha > 0 ? 100 * (hb / ha - 1) : 0):+0.0;-0.0} % |");
        }
        double ta = pairs.Sum(p => p.A.GoodHours ?? 0), tb = pairs.Sum(p => p.B.GoodHours ?? 0);
        o.AppendLine().AppendLine($"All nights: {pairs.Count(p => p.A.Verdict != p.B.Verdict)} grades changed, {pairs.Count(WeightChanged)} weights changed by more than {100 * weightStep:0} %; "
            + $"good hours {ta:0.00} → {tb:0.00} ({(ta > 0 ? 100 * (tb / ta - 1) : 0):+0.0;-0.0} %).").AppendLine();
        var moves = pairs.Where(p => p.A.Verdict != p.B.Verdict).GroupBy(p => $"{p.A.Verdict} → {p.B.Verdict}").OrderByDescending(g => g.Count()).ToList();
        if (moves.Count > 0) o.AppendLine("Grade changes: " + string.Join(", ", moves.Select(m => $"{m.Count()} {m.Key}")) + ".").AppendLine();

        var grades = pairs.Where(p => p.A.Verdict != p.B.Verdict).ToList();
        if (grades.Count > 0) {
            o.AppendLine("## Subs whose grade changed").AppendLine();
            o.AppendLine("| night | start (UTC) | target | filter | A | B | HFR | stars | background | guiding | field brightness | after autofocus | B's reasons | Target Scheduler |");
            o.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
            foreach (var (x, y) in grades.Take(400)) {
                o.AppendLine($"| {x.Night} | {x.Start:HH:mm:ss} | {x.Target} | {x.Filter} | {x.Verdict} {x.Score} | {y.Verdict} {y.Score} | {N(y.Hfr, "0.00")} | {y.Stars} | {N(y.Median, "0")} | {N(y.GuidingRms, "0.00")} | "
                    + $"{N(y.LastingBrightnessRatio ?? x.LastingBrightnessRatio, "0.00")} | {(y.AutofocusBefore ? "yes" : "")} | {string.Join(" ", y.Reasons.Count > 0 ? y.Reasons : x.Reasons)} | {y.TsGrade} {y.TsReason} |");
            }
            if (grades.Count > 400) o.AppendLine($"| … | {grades.Count - 400} more in the CSV | | | | | | | | | | | | |");
            o.AppendLine();
        }
        var weightsChanged = pairs.Where(p => p.A.Verdict == p.B.Verdict && WeightChanged(p)).OrderBy(p => (p.B.GoodHours ?? 0) - (p.A.GoodHours ?? 0)).ToList();
        if (weightsChanged.Count > 0) {
            o.AppendLine("## Subs whose weight changed (same grade), biggest loss first").AppendLine();
            o.AppendLine("| night | start (UTC) | target | filter | grade | good hours A | B | change | transparency | HFR | stars | background | noise | guiding |");
            o.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
            foreach (var (x, y) in weightsChanged.Take(60)) {
                double ga = x.GoodHours ?? 0, gb = y.GoodHours ?? 0;
                o.AppendLine($"| {x.Night} | {x.Start:HH:mm:ss} | {x.Target} | {x.Filter} | {y.Verdict} | {ga:0.0000} | {gb:0.0000} | {(ga > 0 ? 100 * (gb / ga - 1) : 0):+0;-0} % | {N(y.Tau ?? x.Tau, "0.00")} | "
                    + $"{N(y.Hfr, "0.00")} | {y.Stars} | {N(y.Median, "0")} | {N(y.BgNoise, "0.0")} | {N(y.GuidingRms, "0.00")} |");
            }
            if (weightsChanged.Count > 60) o.AppendLine($"| … | {weightsChanged.Count - 60} more: see compare.csv | | | | | | | | | | | | |");
            o.AppendLine();
        }
        return o.ToString();
    }

    public static string CompareCsv(RunFile a, RunFile b) {
        var other = b.Subs.ToDictionary(s => s.Id);
        var o = new StringBuilder("night,rig,start_utc,target,filter,verdict_a,verdict_b,score_a,score_b,good_hours_a,good_hours_b,transparency_a,transparency_b,hfr,stars,median,bg_noise,guiding_rms,airmass,field_flux,autofocus_before,reasons_a,reasons_b,ts_grade,file\n");
        foreach (var x in a.Subs) {
            if (!other.TryGetValue(x.Id, out var y)) continue;
            if (x.Verdict == y.Verdict && Math.Abs((x.GoodHours ?? 0) - (y.GoodHours ?? 0)) < 1e-9) continue;
            o.AppendLine(string.Join(',', x.Night, Csv(x.Rig), x.Start.ToString("yyyy-MM-ddTHH:mm:ss", Inv), Csv(x.Target), Csv(x.Filter), x.Verdict, y.Verdict, x.Score, y.Score, N(x.GoodHours, "0.#####"), N(y.GoodHours, "0.#####"),
                N(x.Tau), N(y.Tau), N(y.Hfr), y.Stars, N(y.Median), N(y.BgNoise), N(y.GuidingRms), N(y.Airmass), N(y.FieldFlux, "0"), y.AutofocusBefore ? "1" : "", Csv(string.Join(" ", x.Reasons)), Csv(string.Join(" ", y.Reasons)), y.TsGrade, Csv(x.FileName)));
        }
        return o.ToString();
    }
}

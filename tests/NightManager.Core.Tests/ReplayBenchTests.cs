using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using NightManager.Bench;
using NightManager.Core.Analysis;
using NightManager.Core.Contracts;

namespace NightManager.Core.Tests;

/// <summary>
/// The replay bench (plugin/tools/NightManager.Bench) on a made-up night: FITS files written here, read back, measured
/// by the plugin's code and graded in capture order; two runs compared. The server's ledger is left out (it needs Node):
/// set NM_BENCH_REPO to the repository's root to run it too.
/// </summary>
public class ReplayBenchTests {
    private const int W = 900, H = 700;
    private string folder = "";
    private string cache = "";
    private string? cacheBefore;

    [SetUp]
    public void SetUp() {
        folder = Path.Combine(Path.GetTempPath(), "nm-bench-test-" + Guid.NewGuid().ToString("N"));
        cache = Path.Combine(folder, "cache");
        Directory.CreateDirectory(Path.Combine(folder, "lights"));
        cacheBefore = Environment.GetEnvironmentVariable("NM_BENCH_CACHE");
        Environment.SetEnvironmentVariable("NM_BENCH_CACHE", cache);
    }

    [TearDown]
    public void TearDown() {
        Environment.SetEnvironmentVariable("NM_BENCH_CACHE", cacheBefore);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>A sub: the same 260 stars every time, dimmed by <paramref name="brightness"/>, on a sky of <paramref name="sky"/> ADU.</summary>
    private void WriteSub(int index, DateTimeOffset start, double brightness = 1, double sigma = 1.4, double sky = 1000, string filter = "L") {
        var noise = new Random(100 + index);
        var img = new double[W * H];
        for (var i = 0; i < img.Length; i++) img[i] = sky + (noise.NextDouble() + noise.NextDouble() + noise.NextDouble() - 1.5) * 20 * Math.Sqrt(sky / 1000);
        var places = new Random(42);
        for (var n = 0; n < 260; n++) {
            double cx = 30 + places.NextDouble() * (W - 60) + index % 3, cy = 30 + places.NextDouble() * (H - 60) - index % 2;
            var amplitude = 6000 * Math.Pow(10, places.NextDouble() * 1.6) * brightness / (2 * Math.PI * sigma * sigma);
            var reach = (int)Math.Ceiling(5 * sigma);
            for (var y = Math.Max(0, (int)cy - reach); y <= Math.Min(H - 1, (int)cy + reach); y++) {
                for (var x = Math.Max(0, (int)cx - reach); x <= Math.Min(W - 1, (int)cx + reach); x++) {
                    img[y * W + x] += amplitude * Math.Exp(-((x - cx) * (x - cx) + (y - cy) * (y - cy)) / (2 * sigma * sigma));
                }
            }
        }
        var cards = new List<string> {
            "SIMPLE  =                    T", "BITPIX  =                   16", "NAXIS   =                    2", $"NAXIS1  = {W,20}", $"NAXIS2  = {H,20}", "BZERO   =                32768",
            "IMAGETYP= 'LIGHT   '", "EXPTIME =                300.0", $"DATE-OBS= '{start.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fff}'", "OBJECT  = 'Test field'", $"FILTER  = '{filter}'",
            "GAIN    =                  100", "OFFSET  =                   50", "XBINNING=                    1", "YBINNING=                    1", "XPIXSZ  =                 3.76",
            "FOCALLEN=                530.0", "SITELAT =                 52.0", "SITELONG=                  0.0", "OBJCTRA = '21 18 26'", "OBJCTDEC= '+43 56 16'", "GUIDERMS=                  0.6", "END",
        };
        var header = new StringBuilder();
        foreach (var card in cards) header.Append(card.PadRight(80));
        while (header.Length % 2880 != 0) header.Append(' ');
        var bytes = new byte[header.Length + ((W * H * 2 + 2879) / 2880) * 2880];
        Encoding.ASCII.GetBytes(header.ToString(), bytes);
        for (var i = 0; i < img.Length; i++) {
            BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(header.Length + 2 * i, 2), (short)(Math.Clamp((int)Math.Round(img[i]), 0, 65535) - 32768));
        }
        File.WriteAllBytes(Path.Combine(folder, "lights", $"Test field_{filter}_{index:0000}.fits"), bytes);
    }

    private RunFile Run(BenchSettings settings) {
        var data = new NightData();
        Sources.AddFits(data, Path.Combine(folder, "lights"), minExposure: 30, rigOverride: null);
        var repo = Environment.GetEnvironmentVariable("NM_BENCH_REPO") is { Length: > 0 } set ? set : folder;
        return Replay.Run(data, settings, stateFolder: null, repo, jobs: 2, _ => { });
    }

    [Test]
    public void A_Made_Up_Night_Is_Read_Measured_Graded_In_Order_And_Compared() {
        var start = new DateTimeOffset(2026, 10, 16, 21, 0, 0, TimeSpan.Zero);
        // Eight clear subs, then haze (stars at half, sky brighter), then clear again, written out of order on disk.
        var plan = Enumerable.Range(0, 14).Select(i => (Index: i, Brightness: i is >= 8 and <= 10 ? 0.5 : 1.0, Sky: i is >= 8 and <= 10 ? 1300.0 : 1000.0)).ToList();
        foreach (var p in plan.OrderByDescending(p => p.Index)) WriteSub(p.Index, start.AddMinutes(5.2 * p.Index), p.Brightness, sky: p.Sky);
        // A dark and a 3 s frame are not subs of the night.
        File.Copy(Path.Combine(folder, "lights", "Test field_L_0000.fits"), Path.Combine(folder, "lights", "notes.txt"));

        var run = Run(new BenchSettings { Label = "with" });
        Assert.That(run.Subs, Has.Count.EqualTo(14));
        Assert.That(run.Subs.Select(s => s.Start), Is.Ordered, "capture order, whatever the files' order");
        Assert.That(run.Subs.Select(s => s.Night).Distinct().Single(), Is.EqualTo("2026-10-16"));
        var first = run.Subs[0];
        // Where each number came from.
        Assert.That(first.StarsFrom, Is.EqualTo(From.StandIn));
        Assert.That(first.StatsFrom, Is.EqualTo(From.Recomputed));
        Assert.That(first.GuidingFrom, Is.EqualTo(From.Header));
        Assert.That(first.Median, Is.EqualTo(1000).Within(3));
        Assert.That(first.BgNoise, Is.EqualTo(10).Within(2.5), "the plugin's background noise on a sky with σ = 10");
        Assert.That(first.Hfr, Is.EqualTo(1.4 * 1.1774).Within(0.25));
        Assert.That(first.Airmass, Is.InRange(1.0, 3.0), "worked out from the target, the site and the time");
        // The same stars in every sub: the hazy ones read half.
        Assert.That(run.Subs.Select(s => s.FieldRef).Distinct().Count(), Is.EqualTo(1));
        foreach (var (sub, p) in run.Subs.Zip(plan)) {
            Assert.That(sub.FieldFlux!.Value / first.FieldFlux!.Value, Is.EqualTo(p.Brightness).Within(0.04), $"sub {p.Index}");
        }
        // The lasting reference marks the haze from tonight's own clear level; the measured numbers say why.
        var hazy = run.Subs.Skip(8).Take(3).ToList();
        Assert.That(hazy.Select(s => s.Verdict), Is.All.Not.EqualTo(Verdicts.Accept));
        Assert.That(hazy[0].Reasons, Has.Some.Contain("dimmer than earlier tonight"));
        Assert.That(run.Subs.Take(8).Select(s => s.Verdict), Is.All.EqualTo(Verdicts.Accept));
        Assert.That(run.Subs[13].Verdict, Is.EqualTo(Verdicts.Accept));

        // The same night with the reference off: compare lists exactly the subs whose grade moved.
        var without = Run(new BenchSettings { Label = "without", Lasting = false });
        Assert.That(without.Subs.Select(s => s.Id), Is.EqualTo(run.Subs.Select(s => s.Id)), "the same ids in both runs, so they can be joined");
        var changed = run.Subs.Zip(without.Subs).Count(p => p.First.Verdict != p.Second.Verdict);
        var text = Reports.Compare(without, run);
        Assert.That(text, Does.Contain($"{changed} grades changed"));
        Assert.That(text, Does.Contain("| 2026-10-16 |"));
        if (changed > 0) Assert.That(text, Does.Contain("## Subs whose grade changed").And.Contain("dimmer than earlier tonight"));
        Assert.That(Reports.CompareCsv(without, run).Split('\n').Length - 2, Is.GreaterThanOrEqualTo(changed));

        // A threshold set by hand reaches the grader: the hazy subs' sky is 1.3 × the clear ones'.
        Assert.That(without.Subs.Skip(8).Take(3).Select(s => s.Verdict), Is.All.EqualTo(Verdicts.Accept), "1.3 × is under the usual 1.6 ×");
        var strict = Run(new BenchSettings { Label = "strict sky", Lasting = false, Overrides = new() { ["BackgroundMarginalRatio"] = "1.2" } });
        Assert.That(strict.Subs.Skip(8).Take(3).Select(s => s.Verdict), Is.All.EqualTo(Verdicts.Marginal));
        Assert.That(strict.Subs[8].Reasons.Single(), Does.StartWith("Sky background is 1.3× brighter than usual"));
        Assert.That(Reports.Compare(without, strict), Does.Contain("3 accept → marginal"));
        Assert.Throws<ArgumentException>(() => new BenchSettings { Overrides = new() { ["NoSuchThreshold"] = "1" } }.Thresholds());

        // The run's files, and the second run came from the cache.
        var output = Path.Combine(folder, "out");
        Reports.Write(run, output);
        Assert.That(new[] { "run.json", "subs.csv", "nights.csv", "report.md" }.Select(f => File.Exists(Path.Combine(output, f))), Is.All.True);
        Assert.That(File.ReadAllLines(Path.Combine(output, "subs.csv")), Has.Length.EqualTo(15));
        Assert.That(Reports.Load(output).Subs, Has.Count.EqualTo(14));
        Assert.That(Directory.EnumerateFiles(Path.Combine(cache, "frames"), "*.json", SearchOption.AllDirectories).Count(), Is.EqualTo(14));
        // With the repository at hand the server's ledger ran too: every kept sub has a weight.
        if (Environment.GetEnvironmentVariable("NM_BENCH_REPO") is { Length: > 0 }) {
            Assert.That(run.Subs.Where(s => s.Verdict != Verdicts.Reject).Select(s => s.GoodHours), Is.All.GreaterThan(0));
            Assert.That(hazy.Where(s => s.Verdict != Verdicts.Reject).Select(s => s.Tau), Is.All.LessThan(0.6));
        } else {
            Assert.That(run.Notes, Has.Some.Contain("ledger did not run"));
        }
    }

    [Test]
    public void Autofocus_Runs_Clear_The_Baselines_And_A_New_Night_Starts_Empty() {
        var data = new NightData();
        var start = new DateTimeOffset(2026, 10, 16, 21, 0, 0, TimeSpan.Zero);
        Sub Make(int i, DateTimeOffset at, double hfr, int focuser = 12000) => new() {
            Id = $"s{i}", Rig = "rig", FileName = $"s{i}.fits", Start = at, Target = "M 31", Filter = "L", Exposure = 300, Hfr = hfr, Stars = 2000, Median = 1000, GuidingRms = 0.6,
            StarsFrom = From.Nina, StatsFrom = From.Nina, GuidingFrom = From.Nina, Latitude = 52, Longitude = 0, FocuserPosition = focuser,
        };
        for (var i = 0; i < 6; i++) data.Subs.Add(Make(i, start.AddMinutes(5 * i), 1.5));
        // An autofocus, then soft subs: with the reset they are the first three of a new baseline, without it they are rejected.
        data.Autofocus.Add(new AutofocusRun("rig", start.AddMinutes(31), "test"));
        for (var i = 6; i < 9; i++) data.Subs.Add(Make(i, start.AddMinutes(5 * i + 3), 2.4));
        // The next night, no autofocus recorded: the focuser moved with the filter unchanged, and NINA was restarted anyway.
        for (var i = 9; i < 12; i++) data.Subs.Add(Make(i, start.AddDays(1).AddMinutes(5 * i), 2.4, focuser: 12040));

        var settings = new BenchSettings { Lasting = false };
        var reset = Replay.Run(data, settings, null, folder, 1, _ => { });
        Assert.That(reset.Subs.Select(s => s.Verdict), Is.All.EqualTo(Verdicts.Accept));
        Assert.That(reset.Subs[6].AutofocusBefore, Is.True);
        Assert.That(reset.Subs.Count(s => s.AutofocusBefore), Is.EqualTo(2), "one recorded, one inferred from the focuser on the night without records");
        Assert.That(reset.AutofocusRuns, Is.EquivalentTo(new Dictionary<string, int> { ["recorded"] = 1, ["inferred from the focuser"] = 1 }));

        var kept = Replay.Run(data, settings with { AutofocusReset = false, NewSessionEachNight = false }, null, folder, 1, _ => { });
        Assert.That(kept.Subs.Skip(6).Select(s => s.Verdict), Has.Some.EqualTo(Verdicts.Reject));
        Assert.That(Reports.Compare(reset, kept), Does.Contain("accept → reject"));
    }

    [Test]
    public void A_Scheduler_Grade_And_PixInsight_Weights_Are_Scored() {
        var run = new RunFile { Label = "r", Settings = "s" };
        SubResult Sub(int i, string verdict, string? ts, double gh, double pi) => new() {
            Id = $"s{i}", Rig = "rig", Night = "2026-10-16", Start = new DateTimeOffset(2026, 10, 16, 21, 5 * i, 0, TimeSpan.Zero), Target = "M 31", Filter = "L", Exposure = 300,
            Verdict = verdict, TsGrade = ts, GoodHours = gh, GoodHoursPlain = gh, Pi = new() { ["L"] = [pi, pi] },
        };
        run.Subs.AddRange([Sub(0, "accept", "accepted", 0.08, 90), Sub(1, "accept", "accepted", 0.07, 80), Sub(2, "reject", "rejected", 0, 10), Sub(3, "marginal", "rejected", 0.03, 30), Sub(4, "accept", "pending", 0.06, 70)]);
        var text = Reports.Summary(run);
        Assert.That(text, Does.Contain("5 subs are in a scheduler database: 2 accepted, 2 rejected, 1 never graded by it (pending)."));
        Assert.That(text, Does.Contain("| rejected (2) | 0 | 1 | 1 |"));
        Assert.That(text, Does.Contain("Same keep-or-reject call on 3 of 4 (75.0 %)"));
        Assert.That(text, Does.Contain("Rank agreement (Spearman) with SNR weight 1.00"));
        Assert.That(Reports.Spearman([1, 2, 3, 4], [4, 3, 2, 1]), Is.EqualTo(-1).Within(1e-9));
    }

    [Test]
    public void Headers_Are_Read_As_NINA_Writes_Them() {
        WriteSub(0, new DateTimeOffset(2026, 10, 16, 21, 0, 0, TimeSpan.Zero));
        var path = Directory.EnumerateFiles(Path.Combine(folder, "lights")).Single();
        var (header, pixels, width, height) = Fits.Read(path);
        Assert.That((width, height, pixels!.Length), Is.EqualTo((W, H, W * H)));
        Assert.That(Fits.Text(header, "OBJECT"), Is.EqualTo("Test field"));
        Assert.That(Fits.DateObs(header), Is.EqualTo(new DateTimeOffset(2026, 10, 16, 21, 0, 0, TimeSpan.Zero)));
        Assert.That(Fits.Sexagesimal("21 18 26")!.Value * 15, Is.EqualTo(319.608).Within(0.001));
        Assert.That(Fits.Sexagesimal("-05 30 00"), Is.EqualTo(-5.5));
        Assert.That(FrameMeasure.WholeFrame(pixels).Median, Is.EqualTo(1000).Within(3));
        Assert.That(Replay.Airmass(90), Is.EqualTo(1).Within(1e-3));
        Assert.That(Replay.Airmass(30), Is.EqualTo(1.995).Within(0.01));
    }
}

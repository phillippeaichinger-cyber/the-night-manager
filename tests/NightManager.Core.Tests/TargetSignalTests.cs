using System.Diagnostics;
using System.Globalization;
using System.Text;
using NightManager.Core.Analysis;
using NightManager.Core.Analysis.DualBand;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NUnit.Framework;

namespace NightManager.Core.Tests;

/// <summary>The single-frame target signal, x16u on a flattened 2×2 bin (docs/SNR-OUTLOOK.md §10.1), and its <c>tgt</c> field.</summary>
public class TargetSignalTests {
    private const double Sky = 1000, ReadNoise = 4;

    /// <summary>A nebula, centred a little off the middle (ADU per sensor pixel at x, y).</summary>
    private static double Nebula(int x, int y, int w, int h, double amplitude, double radius) {
        // Flat-topped with a soft edge, exp(−(r/R)⁴): bright core, faint rim, clean sky outside ~1.4 R.
        double dx = x - 0.55 * w, dy = y - 0.45 * h, q = (dx * dx + dy * dy) / (radius * radius);
        return amplitude * Math.Exp(-q * q);
    }

    /// <summary>A strong gradient (500 ADU across, diagonal) plus vignetting (−150 ADU at the corners).</summary>
    private static double Gradient(int x, int y, int w, int h) {
        double u = 2.0 * x / w - 1, v = 2.0 * y / h - 1;
        return 250 * (0.8 * u + 0.6 * v) - 75 * (u * u + v * v);
    }

    /// <summary>
    /// Sky + gradient + nebula + stars, with Poisson noise (1 e⁻/ADU) and read noise. <paramref name="colourOf"/>: for a
    /// Bayer frame, the colour of each pixel; the nebula is then only in <paramref name="nebulaColour"/> pixels.
    /// </summary>
    private static ushort[] Frame(int w, int h, double nebula, double nebulaSigma, bool gradient = true, int stars = 400,
        Func<int, int, int>? colourOf = null, int nebulaColour = 0, int seed = 3) {
        var rng = new Random(seed);
        var model = new double[w * h];
        for (var y = 0; y < h; y++) {
            for (var x = 0; x < w; x++) {
                var neb = colourOf is null || colourOf(x, y) == nebulaColour ? Nebula(x, y, w, h, nebula, nebulaSigma) : 0;
                model[y * w + x] = Sky + (gradient ? Gradient(x, y, w, h) : 0) + neb;
            }
        }
        for (var s = 0; s < stars; s++) {
            double cx = rng.NextDouble() * w, cy = rng.NextDouble() * h, sig = 1.6, flux = 3000 * Math.Exp(rng.NextDouble() * 4);
            var amp = flux / (2 * Math.PI * sig * sig);
            for (var y = Math.Max(0, (int)cy - 8); y < Math.Min(h, (int)cy + 9); y++) {
                for (var x = Math.Max(0, (int)cx - 8); x < Math.Min(w, (int)cx + 9); x++) {
                    double dx = x - cx, dy = y - cy;
                    model[y * w + x] += amp * Math.Exp(-(dx * dx + dy * dy) / (2 * sig * sig));
                }
            }
        }
        var img = new ushort[w * h];
        for (var i = 0; i < img.Length; i++) {
            var noise = Math.Sqrt(model[i] + ReadNoise * ReadNoise) * Gauss(rng);
            img[i] = (ushort)Math.Clamp(Math.Round(model[i] + noise), 0, 65535);
        }
        return img;
    }

    private static double Gauss(Random rng) => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());

    /// <summary>
    /// The truth: the same split-half ranking on the noiseless nebula alone (per 2×2-binned block, its mean), faint =
    /// mean over ranks 75–90 %, bright over 95–99 %.
    /// </summary>
    private static (double Faint, double Bright) Truth(int w, int h, double nebula, double nebulaSigma, Func<int, int, int>? colourOf = null, int colour = -1) {
        int bw = w / 2, bh = h / 2, nbx = bw / 16, nby = bh / 16;
        var level = new List<double>();
        // The blocks the measurement uses: a 5 % edge left out on every side.
        for (var by = bh / 20 / 16; by < Math.Min(nby, (bh - bh / 20) / 16); by++) {
            for (var bx = bw / 20 / 16; bx < Math.Min(nbx, (bw - bw / 20) / 16); bx++) {
                var cx = (bx * 16 + 8) * 2;
                var cy = (by * 16 + 8) * 2;
                // A smooth nebula: the block's median is its value at the centre; one colour of a cell carries it.
                level.Add(Nebula(cx, cy, w, h, nebula, nebulaSigma) * (colourOf is null ? 1 : colour == 1 ? 0.5 : 1));
            }
        }
        level.Sort();
        double Mean(double a, double b) => level.Skip((int)(a * level.Count)).Take((int)(b * level.Count) - (int)(a * level.Count)).Average();
        return (Mean(0.75, 0.90), Mean(0.95, 0.99));
    }

    [Test]
    public void Gradient_Is_Removed_And_Faint_Bright_And_Sigma_Come_Out_Near_Truth() {
        const int w = 2048, h = 1536;
        const double amp = 600, sig = 560;
        var r = TargetSignal.Measure(Frame(w, h, amp, sig), w, h)!;
        Assert.That(r, Is.Not.Null);
        var (faint, bright) = Truth(w, h, amp, sig);
        // The binned mean of 4 Poisson pixels at ~1,000 ADU: σ = √(1000 + 16) / 2 ≈ 15.9 (the gradient moves it ±15 %).
        var sigma = Math.Sqrt(Sky + ReadNoise * ReadNoise) / 2;
        TestContext.Out.WriteLine($"faint {r.Faint:0.0} (truth {faint:0.0}), bright {r.Bright:0.0} (truth {bright:0.0}), sigma {r.Sigma:0.00} (truth ≈{sigma:0.00}), sky {r.Sky:0.0}");
        // The known cost of the quadratic: this nebula fills ~40 % of the frame and its soft rim lifts the fit under it
        // by ~25 ADU, so faint and bright read ~8 % low. Without the flatten the gradient would add ~+20 %.
        Assert.That(r.Faint, Is.EqualTo(faint).Within(0.12 * faint));
        Assert.That(r.Bright, Is.EqualTo(bright).Within(0.12 * bright));
        Assert.That(r.Sigma, Is.EqualTo(sigma).Within(0.08 * sigma));
        Assert.That(r.Sky, Is.EqualTo(Sky).Within(60), "the fit's median is the sky");
        Assert.That(r.Pattern, Is.Null);
        Assert.That(r.R, Is.Null);
        var unflattened = TargetSignal.Measure(Frame(w, h, amp, sig), w, h, background: TargetBackground.None)!;
        Assert.That(unflattened.Faint, Is.GreaterThan(1.15 * faint), "the gradient, left in");
    }

    [Test]
    public void Split_And_Edges_Are_Unbiased_On_A_Flat_Sky() {
        // No gradient, no flatten: the symmetric split on the 5 %-edged blocks measures the nebula as it is.
        const int w = 2048, h = 1536;
        const double amp = 600, sig = 560;
        var r = TargetSignal.Measure(Frame(w, h, amp, sig, gradient: false), w, h, background: TargetBackground.None)!;
        var (faint, bright) = Truth(w, h, amp, sig);
        TestContext.Out.WriteLine($"faint {r.Faint:0.0} (truth {faint:0.0}), bright {r.Bright:0.0} (truth {bright:0.0}), sky {r.Sky:0.0}");
        Assert.That(r.Faint, Is.EqualTo(faint).Within(0.03 * faint));
        Assert.That(r.Bright, Is.EqualTo(bright).Within(0.03 * bright));
    }

    [Test]
    public void A_Gradient_Alone_Reads_As_No_Target() {
        // Without flattening, the 75–90 % blocks would be the gradient's bright side: ~200 ADU of "signal".
        const int w = 1600, h = 1200;
        var r = TargetSignal.Measure(Frame(w, h, nebula: 0, nebulaSigma: 1), w, h)!;
        TestContext.Out.WriteLine($"faint {r.Faint:0.00}, bright {r.Bright:0.00}, sigma {r.Sigma:0.00}");
        // Block median noise ≈ 1.25 σ / √128 ≈ 1.8 ADU; stars kept lift the 95–99 % blocks a little.
        Assert.That(Math.Abs(r.Faint), Is.LessThan(2));
        Assert.That(Math.Abs(r.Bright), Is.LessThan(6));
        // And the same frame with no gradient agrees.
        var flat = TargetSignal.Measure(Frame(w, h, nebula: 0, nebulaSigma: 1, gradient: false), w, h)!;
        Assert.That(r.Faint, Is.EqualTo(flat.Faint).Within(2));
    }

    [Test]
    public void Tiny_Or_Bad_Frames_Give_Null() {
        Assert.That(TargetSignal.Measure(new ushort[510 * 600], 510, 600), Is.Null, "under 256 binned on one side");
        Assert.That(TargetSignal.Measure(new ushort[100], 640, 640), Is.Null, "too few pixels for the size");
        Assert.That(TargetSignal.Measure(new ushort[64 * 64], 64, 64), Is.Null);
        // A perfectly flat (noiseless) frame has no noise to measure.
        var flat = Enumerable.Repeat((ushort)1000, 600 * 600).ToArray();
        Assert.That(TargetSignal.Measure(flat, 600, 600), Is.Null);
    }

    [Test]
    public void Float_Frames_Measure_Like_Ushort() {
        const int w = 1024, h = 1024;
        var img = Frame(w, h, 400, 180);
        var a = TargetSignal.Measure(img, w, h)!;
        var b = TargetSignal.Measure(img.Select(v => (float)v).ToArray(), w, h)!;
        Assert.That(b.Faint, Is.EqualTo(a.Faint).Within(1e-6));
        // σ: the ushort frame interpolates its median within the quarter-ADU step, a float frame can't know the step.
        Assert.That(b.Sigma, Is.EqualTo(a.Sigma).Within(0.03 * a.Sigma));
    }

    [TestCase(BayerPattern.Rggb, 0, 0)]
    [TestCase(BayerPattern.Bggr, 0, 0)]
    [TestCase(BayerPattern.Grbg, 0, 0)]
    [TestCase(BayerPattern.Gbrg, 0, 0)]
    [TestCase(BayerPattern.Rggb, 1, 0)]
    [TestCase(BayerPattern.Rggb, 0, 1)]
    [TestCase(BayerPattern.Rggb, 1, 1)]
    public void A_Red_Only_Nebula_Shows_In_R_Only(BayerPattern pattern, int xOffset, int yOffset) {
        const int w = 2048, h = 1536;
        const double amp = 600, sig = 560;
        var layout = new CfaLayout(pattern, xOffset, yOffset);
        var img = Frame(w, h, amp, sig, colourOf: layout.ColourAtDisplay, nebulaColour: 0);
        var r = TargetSignal.Measure(img, w, h, layout)!;
        Assert.That(r, Is.Not.Null);
        Assert.That(r.Pattern, Is.EqualTo(TargetSignal.PatternAtOrigin(layout)));
        Assert.That(r.R, Is.Not.Null);
        TestContext.Out.WriteLine($"{r.Pattern}: R {r.R!.Faint:0.0}/{r.R.Bright:0.0}/{r.R.Sigma:0.00}  G {r.G!.Faint:0.0}/{r.G.Bright:0.0}/{r.G.Sigma:0.00}  B {r.B!.Faint:0.0}/{r.B.Bright:0.0}/{r.B.Sigma:0.00}  all {r.Faint:0.0}/{r.Bright:0.0}/{r.Sigma:0.00}");
        var (faint, bright) = Truth(w, h, amp, sig);
        Assert.That(r.R.Faint, Is.EqualTo(faint).Within(0.12 * faint));
        Assert.That(r.R.Bright, Is.EqualTo(bright).Within(0.1 * bright));
        Assert.That(Math.Abs(r.G.Faint), Is.LessThan(4));
        Assert.That(Math.Abs(r.B.Faint), Is.LessThan(4));
        // The superpixel carries a quarter of it; one pixel's noise √(1016) ≈ 31.9 in R and B, /√2 in G.
        Assert.That(r.Faint, Is.EqualTo(faint / 4).Within(0.15 * faint / 4));
        Assert.That(r.R.Sigma, Is.EqualTo(Math.Sqrt(Sky + 16)).Within(0.08 * Math.Sqrt(Sky + 16)));
        Assert.That(r.G.Sigma, Is.EqualTo(Math.Sqrt(Sky + 16) / Math.Sqrt(2)).Within(0.08 * Math.Sqrt(Sky + 16) / Math.Sqrt(2)));
    }

    [Test]
    public void Pattern_At_Origin_Applies_The_Offsets() {
        Assert.That(TargetSignal.PatternAtOrigin(new CfaLayout(BayerPattern.Rggb)), Is.EqualTo("RGGB"));
        Assert.That(TargetSignal.PatternAtOrigin(new CfaLayout(BayerPattern.Rggb, 1, 0)), Is.EqualTo("GRBG"));
        Assert.That(TargetSignal.PatternAtOrigin(new CfaLayout(BayerPattern.Rggb, 0, 1)), Is.EqualTo("GBRG"));
        Assert.That(TargetSignal.PatternAtOrigin(new CfaLayout(BayerPattern.Rggb, 1, 1)), Is.EqualTo("BGGR"));
    }

    /// <summary>
    /// Budget: about 150 ms for a 26 MP mono frame (6248×4176, the ASI2600MM) on the observatory PCs, measured on the dev
    /// PC (Linux, .NET 8 Release) in the as-built notes of docs/SNR-OUTLOOK.md §10.1. Best of five after a warm-up, with a
    /// loose bound (a loaded build machine ran it at 222 ms): it catches a change that makes it several times slower, not
    /// noise. The colour run uses at most half the cores (TargetSignal's parallelism cap).
    /// </summary>
    [Test, Category("Timing")]
    public void Timing_26MP() {
        const int w = 6248, h = 4176;
        var img = new ushort[w * h];
        uint s = 12345;
        for (var i = 0; i < img.Length; i++) {
            // xorshift: sum of four uniforms ≈ Gaussian, σ ≈ 30, on a 1,000 ADU sky with a gradient.
            int sum = 0;
            for (var k = 0; k < 4; k++) { s ^= s << 13; s ^= s >> 17; s ^= s << 5; sum += (int)(s & 63); }
            img[i] = (ushort)(1000 + (i % w) / 50 + sum - 126);
        }
        TargetSignal.Measure(img, w, h);
        var best = long.MaxValue;
        for (var run = 0; run < 5; run++) {
            var watch = Stopwatch.StartNew();
            Assert.That(TargetSignal.Measure(img, w, h), Is.Not.Null);
            best = Math.Min(best, watch.ElapsedMilliseconds);
        }
        // The same frame as an RGGB colour sensor (mean plus R, G, B planes).
        var colour = long.MaxValue;
        for (var run = 0; run < 3; run++) {
            var watch = Stopwatch.StartNew();
            TargetSignal.Measure(img, w, h, new CfaLayout(BayerPattern.Rggb));
            colour = Math.Min(colour, watch.ElapsedMilliseconds);
        }
        TestContext.Out.WriteLine($"6248×4176: mono {best} ms, colour (4 planes) {colour} ms");
        Assert.That(best, Is.LessThan(500));
        Assert.That(colour, Is.LessThan(2000));
    }

    // --- the tgt field ---

    private static FrameItem Light(string type = "LIGHT") => new() { Id = "f1", Timestamp = DateTimeOffset.UnixEpoch, FileName = "a.fits", ImageType = type };

    private static readonly TargetSignalResult Mono = new() { Faint = 12.3456, Bright = 87.6543, Sigma = 15.87654, Sky = 1012.345 };

    [Test]
    public void Tgt_Serialises_With_Version_And_Bin() {
        IngestItem item = FrameSnrInputs.WithTarget(Light(), Mono);
        var json = NmJson.Serialize(item);
        Assert.That(json, Does.Contain("\"tgt\":{\"v\":1,\"faint\":12.35,\"bright\":87.65,\"sigma\":15.877,\"sky\":1012.3,\"bin\":2}"));
        var back = (FrameItem)NmJson.Deserialize<IngestItem>(json)!;
        Assert.That(back.Tgt, Is.EqualTo(((FrameItem)item).Tgt));
    }

    [Test]
    public void Tgt_On_A_Colour_Sensor_Has_Pattern_And_Channels() {
        var measured = Mono with {
            Pattern = "RGGB",
            R = new TargetSignalPlane(40.123, 300.456, 31.2346, 1000),
            G = new TargetSignalPlane(5.5, 20.25, 22.1, 1000),
            B = new TargetSignalPlane(4.4, 18.18, 31.9, 1000),
        };
        var json = NmJson.Serialize<IngestItem>(FrameSnrInputs.WithTarget(Light(), measured, osc: true));
        Assert.That(json, Does.Contain("\"bin\":2,\"osc\":true,\"pattern\":\"RGGB\",\"ch\":{\"r\":{\"faint\":40.12,\"bright\":300.46,\"sigma\":31.235},\"g\":{\"faint\":5.5,\"bright\":20.25,\"sigma\":22.1},\"b\":{\"faint\":4.4,\"bright\":18.18,\"sigma\":31.9}}}"));
        // A colour sensor whose pattern NINA doesn't give: osc without channels.
        var noPattern = FrameSnrInputs.WithTarget(Light(), Mono, osc: true).Tgt!;
        Assert.That(noPattern.Osc, Is.True);
        Assert.That(noPattern.Pattern, Is.Null);
        Assert.That(noPattern.Ch, Is.Null);
    }

    [Test]
    public void Tgt_Is_Absent_When_Not_Measured_Or_Not_A_Light() {
        Assert.That(NmJson.Serialize<IngestItem>(FrameSnrInputs.WithTarget(Light(), null)), Does.Not.Contain("tgt"));
        Assert.That(NmJson.Serialize<IngestItem>(Light()), Does.Not.Contain("tgt"));
        foreach (var type in new[] { "DARK", "FLAT", "BIAS", "SNAPSHOT" }) {
            Assert.That(FrameSnrInputs.WithTarget(Light(type), Mono).Tgt, Is.Null, type);
        }
        Assert.That(FrameSnrInputs.WithTarget(Light(), Mono with { Sigma = double.NaN }).Tgt, Is.Null);
        Assert.That(FrameSnrInputs.WithTarget(Light(), Mono with { Sigma = 0 }).Tgt, Is.Null);
        Assert.That(FrameSnrInputs.WithTarget(Light("light"), Mono).Tgt, Is.Not.Null);
    }

    /// <summary>
    /// Real mono refractor subs against the reference measurements (columns x16u_faint / x16u_bright / sigma of
    /// results/signal/signal_*.tsv, copied with each frame into sample.tsv): median ratio and spread per group for each
    /// background variant. Skipped unless NM_MONO_SAMPLE names a folder with sample.tsv and the frames.
    /// </summary>
    [Test]
    public void Mono_Frames_Against_The_Reference() {
        var folder = Environment.GetEnvironmentVariable("NM_MONO_SAMPLE");
        if (string.IsNullOrEmpty(folder) || !File.Exists(Path.Combine(folder, "sample.tsv"))) Assert.Ignore("NM_MONO_SAMPLE not set.");
        var variants = new[] { TargetBackground.Quadratic, TargetBackground.Plane, TargetBackground.None };
        var ratios = new Dictionary<(string Group, TargetBackground Bg, string What), List<double>>();
        var perFrame = new StringBuilder("group | frame | variant | faint (ours/ref) | bright (ours/ref) | sigma (ours/ref) | sky (ours/ref) | ms\n");
        static double D(string s) => double.Parse(s, CultureInfo.InvariantCulture);
        foreach (var line in File.ReadLines(Path.Combine(folder, "sample.tsv")).Skip(1)) {
            var c = line.Split('\t');
            var (group, local) = (c[0], c[2]);
            var path = Path.Combine(folder, local);
            if (!File.Exists(path)) continue;
            double refSky = D(c[3]), refSigma = D(c[4]), refFaint = D(c[5]), refBright = D(c[6]);
            ushort[] pixels;
            int w, h;
            try {
                (_, pixels, w, h) = DualBandRealFrameTests.ReadFits(path);
            } catch (Exception ex) {
                perFrame.AppendLine($"{group} | {local} | unreadable: {ex.Message}");
                continue;
            }
            foreach (var bg in variants) {
                var watch = Stopwatch.StartNew();
                var r = TargetSignal.Measure(pixels, w, h, background: bg);
                var ms = watch.ElapsedMilliseconds;
                if (r is null) { perFrame.AppendLine($"{group} | {local} | {bg} | null"); continue; }
                void Add(string what, double ours, double reference) {
                    if (!ratios.TryGetValue((group, bg, what), out var list)) ratios[(group, bg, what)] = list = [];
                    list.Add(ours / reference);
                }
                Add("faint", r.Faint, refFaint);
                Add("bright", r.Bright, refBright);
                Add("sigma", r.Sigma, refSigma);
                // The same blocks against the reference's sky (its star detector's whole-frame background): isolates
                // the split and edges from the sky's definition.
                Add("faint@refSky", r.Faint + r.Sky - refSky, refFaint);
                Add("bright@refSky", r.Bright + r.Sky - refSky, refBright);
                perFrame.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"{group} | {local} | {bg} | {r.Faint:0.00}/{refFaint:0.00} | {r.Bright:0.00}/{refBright:0.00} | {r.Sigma:0.000}/{refSigma:0.000} | {r.Sky:0.0}/{refSky:0.0} | {ms}"));
            }
        }
        var summary = new StringBuilder("group | variant | faint ratio median [min–max] | bright ratio | sigma ratio | faint, bright on the reference's sky\n");
        foreach (var group in ratios.Keys.Select(k => k.Group).Distinct()) {
            foreach (var bg in variants) {
                string S(string what) {
                    if (!ratios.TryGetValue((group, bg, what), out var l) || l.Count == 0) return "-";
                    var s = l.Order().ToList();
                    var med = s.Count % 2 == 1 ? s[s.Count / 2] : 0.5 * (s[s.Count / 2 - 1] + s[s.Count / 2]);
                    return string.Create(CultureInfo.InvariantCulture, $"{med:0.000} [{s[0]:0.000}–{s[^1]:0.000}] n={s.Count}");
                }
                summary.AppendLine($"{group} | {bg} | {S("faint")} | {S("bright")} | {S("sigma")} | {S("faint@refSky")}, {S("bright@refSky")}");
            }
        }
        TestContext.Out.WriteLine(summary.ToString());
        TestContext.Out.WriteLine(perFrame.ToString());
        if (ratios.Count == 0) Assert.Ignore("No frames in the sample.");
    }

    /// <summary>
    /// Real colour subs (ASI2400MC Pro, RGGB, IDAS NBZ dual-band, 600 s): Hα should show in R, [O III] in G and B.
    /// Prints r/g/b; skipped when the folder isn't on this machine (NM_DUALBAND_DIR points at another).
    /// </summary>
    [Test]
    public void Real_Dual_Band_Subs_Per_Colour() {
        var folder = DualBandRealFrameTests.Folder();
        if (folder is null) Assert.Ignore("The real dual-band subs are not on this machine.");
        var output = new StringBuilder();
        var any = false;
        foreach (var path in Directory.GetFiles(folder, "*.fits", SearchOption.AllDirectories).Order()) {
            var (header, pixels, w, h) = DualBandRealFrameTests.ReadFits(path);
            var layout = CfaLayout.FromHeader(header);
            if (layout is null || layout.RowOrder != RowOrder.TopDown) continue;
            var watch = Stopwatch.StartNew();
            var r = TargetSignal.Measure(pixels, w, h, layout);
            var ms = watch.ElapsedMilliseconds;
            Assert.That(r?.R, Is.Not.Null, path);
            any = true;
            string P(TargetSignalPlane p) => string.Create(CultureInfo.InvariantCulture, $"faint {p.Faint,7:0.00} bright {p.Bright,7:0.00} sigma {p.Sigma,6:0.00} sky {p.Sky,7:0.0}");
            output.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(path)[..24]} {w}×{h} {r!.Pattern} {ms} ms"));
            output.AppendLine(string.Create(CultureInfo.InvariantCulture, $"   all faint {r.Faint,7:0.00} bright {r.Bright,7:0.00} sigma {r.Sigma,6:0.00} sky {r.Sky,7:0.0}"));
            output.AppendLine($"   r   {P(r.R!)}");
            output.AppendLine($"   g   {P(r.G!)}");
            output.AppendLine($"   b   {P(r.B!)}");
        }
        TestContext.Out.WriteLine(output.ToString());
        if (!any) Assert.Ignore("No colour subs found.");
    }
}

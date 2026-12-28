using NightManager.Core.Analysis;
using NightManager.Core.Analysis.DualBand;
using NightManager.Core.Contracts;
using NightManager.Core.Json;

namespace NightManager.Core.Tests;

/// <summary>Dual-band (Hα + [O III]) splitting, measuring, trust and grading.</summary>
public class DualBandTests {
    private static readonly BayerPattern[] Patterns = [BayerPattern.Rggb, BayerPattern.Bggr, BayerPattern.Grbg, BayerPattern.Gbrg];

    // MARK: Synthetic subs

    /// <summary>A small repeatable random source (xorshift64*).</summary>
    private sealed class Rng(ulong seed) {
        private ulong state = seed;

        public double Next() {
            state ^= state >> 12;
            state ^= state << 25;
            state ^= state >> 27;
            return (state * 0x2545_F491_4F6C_DD1DUL >> 11) / (double)(1UL << 53);
        }

        public double Gauss() {
            var u = Math.Max(Next(), 1e-12);
            var v = Next();
            return Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * v);
        }
    }

    private sealed record Spec(CfaLayout Layout) {
        public int Width { get; init; } = 1024;
        public int Height { get; init; } = 768;
        public double[] Background { get; init; } = [800, 1000, 900];
        public double Noise { get; init; } = 20;
        /// <summary>Star FWHM in half-size pixels, and the short axis over the long (1 round).</summary>
        public double Fwhm { get; init; } = 3;
        public double AxisRatio { get; init; } = 1;
        public int HaStars { get; init; } = 60;
        public double HaPeak { get; init; } = 3000;
        public int OiiiStars { get; init; } = 40;
        public double OiiiPeakG { get; init; } = 1200;
        public double OiiiPeakB { get; init; } = 600;
        public double HaNebula { get; init; }
        public double OiiiNebula { get; init; }
        /// <summary>Round values to multiples of this (4: a 14-bit camera scaled to 16 bits).</summary>
        public int Quantum { get; init; } = 1;
        public ulong Seed { get; init; } = 1;
    }

    /// <summary>
    /// A synthetic raw sub: each channel drawn on the half-size grid (Gaussian stars and nebula) and written to its own
    /// pixel of every 2×2 cell, noise added, then rows stored in the layout's order.
    /// </summary>
    private static ushort[] Synthesize(Spec spec) {
        int fw = spec.Width, fh = spec.Height, w = fw / 2, h = fh / 2;
        var rng = new Rng((spec.Seed * 0x9E37_79B9_7F4A_7C15UL) | 1);
        var total = spec.HaStars + spec.OiiiStars;
        var cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(total * (double)w / h)));
        var rows = Math.Max(1, (total + cols - 1) / cols);
        double cellW = (w - 40.0) / cols, cellH = (h - 40.0) / rows;
        var ha = new List<(double X, double Y)>();
        var oiii = new List<(double X, double Y)>();
        for (var k = 0; k < total; k++) {
            int i = k % cols, j = k / cols;
            var x = 20 + (i + 0.3 + 0.4 * rng.Next()) * cellW;
            var y = 20 + (j + 0.3 + 0.4 * rng.Next()) * cellH;
            var isHa = (k % 2 == 0 && ha.Count < spec.HaStars) || oiii.Count >= spec.OiiiStars;
            (isHa ? ha : oiii).Add((x, y));
        }
        var sigma = spec.Fwhm / 2.3548;
        var ratio = Math.Clamp(spec.AxisRatio, 0.1, 1);
        double sx = sigma / Math.Sqrt(ratio), sy = sigma * Math.Sqrt(ratio);
        var light = new[] { new double[w * h], new double[w * h], new double[w * h] };
        var r = (int)Math.Ceiling(4 * Math.Max(sx, sy));
        void Stamp(double[] plane, double cx, double cy, double peak) {
            int ix = (int)Math.Round(cx), iy = (int)Math.Round(cy);
            for (var y = Math.Max(0, iy - r); y <= Math.Min(h - 1, iy + r); y++) {
                for (var x = Math.Max(0, ix - r); x <= Math.Min(w - 1, ix + r); x++) {
                    double dx = x - cx, dy = y - cy;
                    plane[y * w + x] += peak * Math.Exp(-(dx * dx) / (2 * sx * sx) - (dy * dy) / (2 * sy * sy));
                }
            }
        }
        foreach (var (x, y) in ha) Stamp(light[0], x, y, spec.HaPeak);
        foreach (var (x, y) in oiii) {
            Stamp(light[1], x, y, spec.OiiiPeakG);
            Stamp(light[2], x, y, spec.OiiiPeakB);
        }
        if (spec.HaNebula > 0 || spec.OiiiNebula > 0) {
            double nx = w / 2.0, ny = h / 2.0, ns = Math.Min(w, h) / 5.0;
            for (var y = 0; y < h; y++) {
                for (var x = 0; x < w; x++) {
                    var g = Math.Exp(-((x - nx) * (x - nx) + (y - ny) * (y - ny)) / (2 * ns * ns));
                    light[0][y * w + x] += spec.HaNebula * g;
                    light[1][y * w + x] += spec.OiiiNebula * g;
                    light[2][y * w + x] += spec.OiiiNebula * 0.5 * g;
                }
            }
        }
        var display = new ushort[fw * fh];
        for (var y = 0; y < fh; y++) {
            for (var x = 0; x < fw; x++) {
                var c = spec.Layout.ColourAtDisplay(x, y);
                var above = x / 2 < w && y / 2 < h ? light[c][(y / 2) * w + x / 2] : 0;
                var v = spec.Background[c] + above + spec.Noise * rng.Gauss();
                v = Math.Round(v / spec.Quantum) * spec.Quantum;
                display[y * fw + x] = (ushort)Math.Clamp(v, 0, 65_535);
            }
        }
        if (spec.Layout.RowOrder == RowOrder.TopDown) return display;
        var stored = new ushort[display.Length];
        for (var y = 0; y < fh; y++) Array.Copy(display, (fh - 1 - y) * fw, stored, y * fw, fw);
        return stored;
    }

    private static readonly CfaChannel[] All = [CfaChannel.R, CfaChannel.G, CfaChannel.B, CfaChannel.Oiii];

    private static DualBandMeasurement MeasureAll(Spec spec, CfaLayout? readAs = null) =>
        DualBandAnalyzer.Measure(Synthesize(spec), spec.Width, spec.Height, readAs ?? spec.Layout, channels: All)!;

    /// <summary>The known values of a synthetic sub, against what was measured.</summary>
    private static DualBandMeasurement Check(Spec spec, string what) {
        var rep = MeasureAll(spec);
        double bgR = spec.Background[0], bgG = spec.Background[1], bgB = spec.Background[2], sigma = spec.Noise;
        (CfaChannel C, double Bg, double Noise)[] expect = [
            (CfaChannel.R, bgR, sigma),
            (CfaChannel.G, bgG, sigma / Math.Sqrt(2)),
            (CfaChannel.B, bgB, sigma),
            (CfaChannel.Oiii, (2 * bgG + bgB) / 3, sigma / Math.Sqrt(3)),
        ];
        foreach (var (c, bg, noise) in expect) {
            var m = rep.Channel(c)!;
            var lift = 0.08 * Math.Max(spec.HaNebula, spec.OiiiNebula);
            Assert.That(m.Background - bg, Is.InRange(-(0.03 * noise + 1), 0.03 * noise + 1 + lift), $"{what} {c} background {m.Background} vs {bg}");
            Assert.That(m.Noise / noise, Is.EqualTo(1).Within(0.06), $"{what} {c} noise {m.Noise} vs {noise}");
        }
        var r = rep.Channel(CfaChannel.R)!;
        var g = rep.Channel(CfaChannel.G)!;
        var o = rep.Channel(CfaChannel.Oiii)!;
        // Hα stars only in red, [O III] stars only in green and blue.
        Assert.That(r.Stars, Is.EqualTo(spec.HaStars), $"{what} red stars");
        Assert.That(g.Stars, Is.EqualTo(spec.OiiiStars), $"{what} green stars");
        Assert.That(o.Stars, Is.EqualTo(spec.OiiiStars), $"{what} OIII stars");
        foreach (var m in new[] { r, g, o }) {
            Assert.That(m.Fwhm ?? 0, Is.EqualTo(spec.Fwhm).Within(0.12 * spec.Fwhm), $"{what} {m.Channel} FWHM");
        }
        return rep;
    }

    // MARK: Layout

    [Test]
    public void Layout_From_Header_Reads_Pattern_Offsets_And_Row_Order() {
        var l = CfaLayout.FromHeader(new Dictionary<string, string> { ["BAYERPAT"] = "'GRBG'", ["XBAYROFF"] = "1", ["YBAYROFF"] = "0", ["ROWORDER"] = "BOTTOM-UP" });
        Assert.That(l, Is.EqualTo(new CfaLayout(BayerPattern.Grbg, 1, 0, RowOrder.BottomUp)));
        Assert.That(CfaLayout.FromHeader(new Dictionary<string, string> { ["BAYERPAT"] = "RGGB" })!.RowOrder, Is.EqualTo(RowOrder.TopDown));
        Assert.That(CfaLayout.FromHeader(new Dictionary<string, string> { ["FILTER"] = "L-eXtreme" }), Is.Null);
        // An offset of one shifts RGGB to GRBG along the row.
        var shifted = new CfaLayout(BayerPattern.Rggb, 1);
        foreach (var (x, y) in new[] { (0, 0), (1, 0), (0, 1), (1, 1) }) {
            Assert.That(shifted.ColourAtDisplay(x, y), Is.EqualTo(CfaLayout.ColourOf(BayerPattern.Grbg, x, y)));
        }
    }

    [Test]
    public void Layout_From_Nina_Camera() {
        Assert.That(CfaLayout.FromCamera("RGGB", 0, 0), Is.EqualTo(new CfaLayout(BayerPattern.Rggb)));
        Assert.That(CfaLayout.FromCamera("GBRG", 1, 3), Is.EqualTo(new CfaLayout(BayerPattern.Gbrg, 1, 1)));
        Assert.That(CfaLayout.FromCamera("Monochrome", 0, 0), Is.Null);
        Assert.That(CfaLayout.FromCamera("Color", 0, 0), Is.Null);
        Assert.That(CfaLayout.FromCamera("CMYG", 0, 0), Is.Null);
    }

    [Test]
    public void Bottom_Up_Rows_Count_From_The_Last_Stored_Row() {
        // RGGB, 4 rows bottom-up: stored row 0 is displayed row 3 (G B).
        var l = new CfaLayout(BayerPattern.Rggb, RowOrder: RowOrder.BottomUp);
        Assert.That((l.ColourAtStored(0, 0, 4), l.ColourAtStored(1, 0, 4)), Is.EqualTo((1, 2)));
        Assert.That((l.ColourAtStored(0, 3, 4), l.ColourAtStored(1, 3, 4)), Is.EqualTo((0, 1)));
        // Five rows: stored row 0 is displayed row 4, an R G row.
        Assert.That((l.ColourAtStored(0, 0, 5), l.ColourAtStored(1, 0, 5)), Is.EqualTo((0, 1)));
    }

    [Test]
    public void Split_Puts_Each_Pixel_Colour_In_Its_Own_Plane() {
        // A 4×4 mosaic whose values are 100 × colour + 10 × cell row + cell column, in every layout.
        foreach (var pattern in Patterns) {
            foreach (var order in new[] { RowOrder.TopDown, RowOrder.BottomUp }) {
                foreach (var (xo, yo) in new[] { (0, 0), (1, 0), (0, 1), (1, 1) }) {
                    foreach (var height in new[] { 4, 5 }) {
                        var l = new CfaLayout(pattern, xo, yo, order);
                        var f = new ushort[4 * height];
                        for (var y = 0; y < height; y++) {
                            for (var x = 0; x < 4; x++) {
                                var displayY = order == RowOrder.TopDown ? y : height - 1 - y;
                                f[y * 4 + x] = (ushort)(100 * l.ColourAtStored(x, y, height) + 10 * (displayY / 2) + x / 2 + 1000);
                            }
                        }
                        var s = DualBandAnalyzer.Split(f, 4, height, l);
                        Assert.That((s.Width, s.Height), Is.EqualTo((2, 2)));
                        for (var cy = 0; cy < 2; cy++) {
                            for (var cx = 0; cx < 2; cx++) {
                                var b = 1000f + 10 * cy + cx;
                                var i = cy * 2 + cx;
                                var at = $"{pattern} {order} {xo},{yo} h{height}";
                                Assert.That(s.R[i], Is.EqualTo(b), at);
                                Assert.That(s.G[i], Is.EqualTo(b + 100), at);
                                Assert.That(s.B[i], Is.EqualTo(b + 200), at);
                                Assert.That(s.Oiii[i], Is.EqualTo(b + 400f / 3).Within(1e-3), at);
                            }
                        }
                    }
                }
            }
        }
    }

    // MARK: Background and noise

    [Test]
    public void Noise_On_A_14_Bit_Camera_Is_Measured_Between_Its_Steps() {
        // Gaussian noise of σ on a sky of 1400, then cut to multiples of 4 as a 14-bit camera's numbers are.
        float[] Plane(double sigma, ulong seed) {
            var r = new Rng(seed);
            return Enumerable.Range(0, 400 * 400).Select(_ => (float)(Math.Round((1400 + sigma * r.Gauss()) / 4) * 4)).ToArray();
        }
        var seen = new List<double>();
        foreach (var (sigma, seed) in new[] { (20.0, 1UL), (21.0, 2UL), (22.0, 3UL), (24.0, 4UL), (26.0, 5UL) }) {
            var n = DualBandAnalyzer.DifferenceNoise(Plane(sigma, seed), 400, 400);
            Assert.That(n / sigma, Is.EqualTo(1).Within(0.03), $"σ {sigma}: read {n}");
            seen.Add(n);
        }
        // Every step up in σ reads as a step up, not the same number twice.
        Assert.That(seen.Zip(seen.Skip(1)).All(p => p.Second > p.First), string.Join(", ", seen));
        // A split plane's [O III]: the mean of three such numbers, so steps of 4/3 that floating point blurs.
        float[] Oiii(double sigma, ulong seed) {
            var (a, b, c) = (Plane(sigma, seed), Plane(sigma, seed + 100), Plane(sigma, seed + 200));
            return Enumerable.Range(0, a.Length).Select(i => (a[i] + b[i] + c[i]) / 3).ToArray();
        }
        var n1 = DualBandAnalyzer.DifferenceNoise(Oiii(10 * Math.Sqrt(3), 11), 400, 400);
        var n2 = DualBandAnalyzer.DifferenceNoise(Oiii(10.5 * Math.Sqrt(3), 12), 400, 400);
        Assert.That(n1 / 10, Is.EqualTo(1).Within(0.03));
        Assert.That(n2 / 10.5, Is.EqualTo(1).Within(0.03));
        Assert.That(n2, Is.GreaterThan(n1));
        Assert.That(DualBandAnalyzer.ClippedBackground(Plane(20, 9)).Median, Is.EqualTo(1400).Within(0.5));
    }

    [Test]
    public void A_Plain_Median_Would_Read_14_Bit_Noise_In_Steps() {
        // The reason for the stepped median: a plain MAD of differences can only be a multiple of 4 here (noise in
        // jumps of 4.2), so σ from 20 to 22 all read the same; the stepped median sees each change.
        var plain = new List<double>();
        var stepped = new List<double>();
        foreach (var (sigma, seed) in new[] { (20.0, 21UL), (20.5, 22UL), (21.0, 23UL), (21.5, 24UL), (22.0, 25UL) }) {
            var r = new Rng(seed);
            var plane = Enumerable.Range(0, 300 * 300).Select(_ => (float)(Math.Round((1400 + sigma * r.Gauss()) / 4) * 4)).ToArray();
            var diffs = Enumerable.Range(0, plane.Length - 1).Where(i => i % 300 != 299).Select(i => Math.Abs(plane[i + 1] - plane[i])).Order().ToArray();
            plain.Add(Math.Round(1.4826 * diffs[diffs.Length / 2] / Math.Sqrt(2), 3));
            stepped.Add(DualBandAnalyzer.DifferenceNoise(plane, 300, 300));
        }
        Assert.That(plain.Distinct().Count(), Is.EqualTo(1), string.Join(", ", plain));
        Assert.That(stepped.Zip(stepped.Skip(1)).All(p => p.Second > p.First), string.Join(", ", stepped));
    }

    [Test]
    public void Clipped_Background_Ignores_Stars() {
        var rng = new Rng(7);
        var data = Enumerable.Range(0, 200_000).Select(_ => (float)(500 + 10 * rng.Gauss())).ToArray();
        for (var i = 0; i < data.Length; i += 50) data[i] += 5000;
        var (bg, noise) = DualBandAnalyzer.ClippedBackground(data);
        Assert.That(bg, Is.EqualTo(500).Within(0.5));
        Assert.That(noise, Is.EqualTo(10).Within(0.3));
    }

    // MARK: Measuring synthetic subs

    [Test]
    public void Synthetic_Subs_Measure_Right_In_Every_Pattern_And_Row_Order() {
        foreach (var pattern in Patterns) {
            foreach (var order in new[] { RowOrder.TopDown, RowOrder.BottomUp }) {
                var spec = new Spec(new CfaLayout(pattern, RowOrder: order)) { Seed = (ulong)pattern * 2 + (ulong)order + 3 };
                var rep = Check(spec, $"{pattern} {order}");
                var r = rep.Ha;
                Assert.That(r.Eccentricity, Is.LessThan(0.35), "round stars");
                // The [O III] stars are weaker but the channel is quieter: both scores there, Hα's the higher.
                Assert.That(rep.HaTrust.Trusted && rep.OiiiTrust.Trusted, $"{string.Join(";", rep.HaTrust.Reasons)} | {string.Join(";", rep.OiiiTrust.Reasons)}");
                Assert.That(rep.HaScore, Is.GreaterThan(rep.OiiiScore));
                // SNR of a Gaussian star in a 2.5 HFR circle: flux / (noise √area), roughly.
                var s = 3 / 2.3548;
                var flux = 3000 * 2 * Math.PI * s * s;
                var rAp = 2.5 * 1.1774 * s;
                var expect = flux * 0.97 / (20 * Math.Sqrt(Math.PI * rAp * rAp));
                Assert.That(r.StarSnr!.Value / expect, Is.EqualTo(1).Within(0.25), $"Hα star SNR {r.StarSnr} vs about {expect}");
            }
        }
    }

    [Test]
    public void Fourteen_Bit_Quantised_Subs_Measure_Right() {
        var spec = new Spec(new CfaLayout(BayerPattern.Rggb)) { Quantum = 4, Noise = 22, Seed = 41 };
        var rep = Check(spec, "14-bit");
        Assert.That(rep.HaTrust.Trusted && rep.OiiiTrust.Trusted);
    }

    [Test]
    public void Stars_On_A_Bright_Nebula_Still_Measure_Right() {
        var spec = new Spec(new CfaLayout(BayerPattern.Rggb)) { HaNebula = 400, OiiiNebula = 120 };
        var rep = Check(spec, "nebula");
        // The nebula is signal: the SNR weight rises well above pure noise's 0.64.
        Assert.That(rep.Ha.SnrWeight, Is.GreaterThan(1.0));
    }

    [Test]
    public void Offsets_And_Odd_Sizes_Are_Handled() {
        var spec = new Spec(new CfaLayout(BayerPattern.Rggb, 1, 1, RowOrder.BottomUp)) { Width = 1001, Height = 767 };
        Check(spec, "offset odd");
    }

    [Test]
    public void Elongated_Stars_Read_As_Elongated() {
        var spec = new Spec(new CfaLayout(BayerPattern.Gbrg)) { AxisRatio = 0.6 };
        var e = MeasureAll(spec).Ha.Eccentricity!.Value;
        // Axes in the ratio 0.6: e = √(1 − 0.36) = 0.8, a little less from thresholded moments.
        Assert.That(e, Is.EqualTo(0.8).Within(0.1));
    }

    [Test]
    public void Weak_Oiii_Is_Flagged_Not_Scored_As_If_It_Were_Fine() {
        var spec = new Spec(new CfaLayout(BayerPattern.Rggb)) { OiiiPeakG = 60, OiiiPeakB = 30 };
        var rep = MeasureAll(spec);
        Assert.That(rep.HaTrust.Trusted);
        Assert.That(rep.OiiiTrust.Trusted, Is.False);
        Assert.That(rep.OiiiTrust.Reasons, Is.Not.Empty);
    }

    [Test]
    public void A_Wrong_Pattern_Puts_The_Ha_Stars_In_The_Wrong_Channel() {
        // Guarding against a silently wrong pattern or row order: read as BGGR, an RGGB sub's Hα stars land in blue.
        var spec = new Spec(new CfaLayout(BayerPattern.Rggb));
        var rep = MeasureAll(spec, new CfaLayout(BayerPattern.Bggr));
        Assert.That(rep.Channel(CfaChannel.B)!.Stars, Is.EqualTo(spec.HaStars));
        Assert.That(rep.Channel(CfaChannel.R)!.Stars, Is.EqualTo(spec.OiiiStars));
    }

    [Test]
    public void Measures_Only_Ha_And_Oiii_By_Default() {
        var spec = new Spec(new CfaLayout(BayerPattern.Rggb));
        var rep = DualBandAnalyzer.Measure(Synthesize(spec), spec.Width, spec.Height, spec.Layout)!;
        Assert.That(rep.Channels.Select(c => c.Channel), Is.EquivalentTo(new[] { CfaChannel.R, CfaChannel.Oiii }));
        Assert.That(DualBandAnalyzer.Measure(new ushort[10], 2, 5, spec.Layout), Is.Null);
    }

    // MARK: Which filters

    [TestCase("IDAS NBZ", true)]
    [TestCase("NBZ", true)]
    [TestCase("Optolong L-eXtreme", true)]
    [TestCase("L-Extreme", true)]
    [TestCase("L-eNhance", true)]
    [TestCase("L-Ultimate", true)]
    [TestCase("Antlia ALP-T", true)]
    [TestCase("Askar ColorMagic D1", true)]
    [TestCase("Askar D2", true)]
    [TestCase("STC Duo", true)]
    [TestCase("ZWO Duo-band", true)]
    [TestCase("Radian Triad", true)]
    [TestCase("Radian Quad", true)]
    [TestCase("dual band", true)]
    [TestCase("Dualband", true)]
    [TestCase("Ha-OIII", true)]
    [TestCase("HaOIII", true)]
    [TestCase("Ha", false)]
    [TestCase("OIII", false)]
    [TestCase("SII", false)]
    [TestCase("L", false)]
    [TestCase("Red", false)]
    [TestCase("UV/IR cut", false)]
    [TestCase("D1", false)]
    [TestCase("Duomo", false)]
    [TestCase("Light pollution", false)]
    [TestCase("", false)]
    public void Guesses_Dual_Band_Filters_From_Their_Names(string name, bool expected) =>
        Assert.That(DualBandFilters.LooksDualBand(name), Is.EqualTo(expected));

    [Test]
    public void The_Users_Setting_Wins_And_No_Wheel_Needs_The_Tick() {
        var modes = new Dictionary<string, DualBandMode> { ["My filter"] = DualBandMode.DualBand, ["nbz"] = DualBandMode.NotDualBand };
        Assert.That(DualBandFilters.IsDualBand("My filter ", modes, false), Is.True);
        Assert.That(DualBandFilters.IsDualBand("NBZ", modes, false), Is.False);
        Assert.That(DualBandFilters.IsDualBand("L-eXtreme", modes, false), Is.True);
        Assert.That(DualBandFilters.IsDualBand("Ha", null, false), Is.False);
        Assert.That(DualBandFilters.IsDualBand(null, null, false), Is.False);
        Assert.That(DualBandFilters.IsDualBand(" ", null, true), Is.True);
    }

    [Test]
    public void Filter_Settings_Survive_Saving() {
        var settings = new Settings.RigSettings {
            DualBandFilters = new Dictionary<string, DualBandMode> { ["Optolong L-eNhance"] = DualBandMode.NotDualBand, ["Custom"] = DualBandMode.DualBand },
            FixedDualBandFilter = true,
        };
        var json = NmJson.Serialize(settings);
        Assert.That(json, Does.Contain("\"Optolong L-eNhance\":\"NotDualBand\""));
        var back = NmJson.Deserialize<Settings.RigSettings>(json)!;
        Assert.That(back.FixedDualBandFilter, Is.True);
        Assert.That(DualBandFilters.IsDualBand("optolong l-enhance", back.DualBandFilters, false), Is.False);
        Assert.That(DualBandFilters.IsDualBand("Custom", back.DualBandFilters, false), Is.True);
        Assert.That(NmJson.Deserialize<Settings.RigSettings>("{}")!.DualBandFilters, Is.Empty);
    }

    // MARK: Grading

    private static FrameMetrics Light(string target = "NGC 2237") => new() {
        Timestamp = DateTimeOffset.UtcNow, ImageType = "LIGHT", Target = target, Filter = "IDAS NBZ", ExposureSeconds = 600, Binning = "1x1",
    };

    private static readonly FrameGrade Whole = new() { Score = 90, Verdict = Verdicts.Accept };

    private static DualBandMeasurement Measured(double haScore, double oiiiScore, int haStars = 3000, int oiiiStars = 4000,
        double fwhm = 2.1, double ecc = 0.35, bool oiiiTrusted = true) {
        ChannelMeasure M(CfaChannel c, double score, int stars) => new() {
            Channel = c, Background = 1400, Noise = 20, MeanDeviation = 40, SnrWeight = 4, StarSnr = score, Stars = stars, Hfr = fwhm / 2, Fwhm = fwhm, Eccentricity = ecc, Measured = 500,
        };
        return new DualBandMeasurement {
            Layout = new CfaLayout(BayerPattern.Rggb), Width = 3036, Height = 2021,
            Channels = [M(CfaChannel.R, haScore, haStars), M(CfaChannel.Oiii, oiiiScore, oiiiStars)],
            HaTrust = new ChannelTrust(true, []),
            OiiiTrust = oiiiTrusted ? new ChannelTrust(true, []) : new ChannelTrust(false, ["only 5 stars found (needs 20)"]),
        };
    }

    [Test]
    public void Grades_Each_Channel_Against_Tonights_Same_Channel() {
        var grader = new DualBandGrader();
        for (var i = 0; i < 5; i++) {
            var (_, warm) = grader.Grade(Light(), Measured(2000, 4800), Whole);
            Assert.That(warm.Verdict, Is.EqualTo(Verdicts.Accept));
        }
        // Haze: [O III] (blue) drops first, Hα barely.
        var (report, grade) = grader.Grade(Light(), Measured(1900, 2400), Whole, scale: 2.37);
        Assert.That(report.GradeHa!.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(report.GradeOiii!.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(report.GradeOiii.Reasons[0], Does.StartWith("[O III] stars 50 % weaker than tonight's usual"));
        Assert.That(grade.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(grade.Score, Is.EqualTo(report.GradeOiii.Score));
        Assert.That(report.Ha.FwhmArcsec, Is.EqualTo(Math.Round(2.1 * 2 * 2.37, 2)));
        Assert.That(report.Bayer, Is.EqualTo("RGGB"));
        Assert.That(report.Filter, Is.EqualTo("IDAS NBZ"));

        // Another target has its own baseline: no comparison yet.
        var (other, _) = grader.Grade(Light("Sh2 240"), Measured(900, 1200), Whole);
        Assert.That(other.GradeOiii!.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(other.GradeOiii.Reasons, Is.Empty);
    }

    [Test]
    public void Bigger_Fewer_Or_Elongated_Stars_Mark_A_Channel_Down() {
        var grader = new DualBandGrader();
        for (var i = 0; i < 4; i++) grader.Grade(Light(), Measured(2000, 4800), Whole);
        var (bloated, _) = grader.Grade(Light(), Measured(2000, 4800, fwhm: 3.0), Whole);
        Assert.That(bloated.GradeHa!.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(bloated.GradeHa.Reasons.Single(), Does.Contain("bigger"));
        var (few, _) = grader.Grade(Light(), Measured(2000, 4800, haStars: 1800), Whole);
        Assert.That(few.GradeHa!.Verdict, Is.EqualTo(Verdicts.Marginal));
        var (trailed, _) = grader.Grade(Light(), Measured(2000, 4800, ecc: 0.8), Whole);
        Assert.That(trailed.GradeHa!.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(trailed.GradeOiii!.Reasons.Single(), Does.Contain("elongated"));
    }

    [Test]
    public void An_Untrusted_Channel_Never_Rejects_On_Its_Own() {
        var grader = new DualBandGrader();
        for (var i = 0; i < 4; i++) grader.Grade(Light(), Measured(2000, 4800), Whole);
        var (report, grade) = grader.Grade(Light(), Measured(2000, 3, oiiiStars: 5, oiiiTrusted: false), Whole);
        Assert.That(report.Oiii.Trusted, Is.False);
        Assert.That(report.GradeOiii!.Verdict, Is.EqualTo(Verdicts.NotGraded));
        Assert.That(grade.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(grade.Reasons, Has.Some.StartsWith("[O III] not used for the verdict"));

        // Neither trusted: the whole frame's grade, saying so.
        var weak = Measured(3, 3, 5, 5, oiiiTrusted: false) with { HaTrust = new ChannelTrust(false, ["only 5 stars found (needs 20)"]) };
        var wholeReject = new FrameGrade { Score = 10, Verdict = Verdicts.Reject, Reasons = ["Only 30 stars vs a baseline of 3000"] };
        var (_, fallback) = grader.Grade(Light(), weak, wholeReject);
        Assert.That(fallback.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(fallback.Reasons, Has.Some.Contains("graded on the whole frame"));
    }

    [Test]
    public void A_Frame_Rejected_For_Guiding_Stays_Rejected_With_Good_Channels() {
        var frames = new FrameGrader();
        var grader = new DualBandGrader();
        FrameMetrics Sub(double rms, double median = 1400) => Light() with { Hfr = 2.0, Stars = 900, GuidingRmsTotal = rms, Median = median };
        for (var i = 0; i < 4; i++) {
            var warm = frames.Grade(Sub(0.6));
            var (_, g) = grader.Grade(Light(), Measured(2000, 4800), warm.Grade, frameWide: warm.FrameWide);
            Assert.That(g.Verdict, Is.EqualTo(Verdicts.Accept));
        }
        var trailed = frames.Grade(Sub(2.4));
        Assert.That(trailed.Grade.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(trailed.FrameWide!.Verdict, Is.EqualTo(Verdicts.Reject));
        var (report, grade) = grader.Grade(Light(), Measured(2000, 4800), trailed.Grade, frameWide: trailed.FrameWide);
        Assert.That(report.GradeHa!.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(report.GradeOiii!.Verdict, Is.EqualTo(Verdicts.Accept));
        Assert.That(grade.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(grade.Score, Is.LessThanOrEqualTo(39));
        Assert.That(grade.Reasons, Has.Some.StartsWith("Guiding RMS 2.40\""));
    }

    [Test]
    public void Subs_Rejected_Frame_Wide_Stay_Out_Of_The_Channel_Baselines() {
        var frames = new FrameGrader();
        var grader = new DualBandGrader();
        frames.ResetBaselines();
        grader.ResetBaselines();
        FrameMetrics Sub(bool lost) => Light() with { Hfr = 2.0, Stars = 900, GuidingRmsTotal = 0.6, Median = 1400, GuideStarLost = lost };
        // Three trailed subs straight after an autofocus, each rejected because the guide star was lost.
        for (var i = 0; i < 3; i++) {
            var lost = frames.Grade(Sub(true));
            Assert.That(lost.FrameWide!.Verdict, Is.EqualTo(Verdicts.Reject));
            var (r, g) = grader.Grade(Light(), Measured(2000, 4800, fwhm: 3.2, ecc: 0.8), lost.Grade, frameWide: lost.FrameWide);
            Assert.That(g.Verdict, Is.EqualTo(Verdicts.Reject));
            Assert.That(r.GradeHa!.Verdict, Is.EqualTo(Verdicts.Accept), "the channel alone has nothing to compare with yet");
        }
        // A trailed-ish sub the frame-wide checks pass: were the three in the baselines, it would now be compared with them.
        var next = frames.Grade(Sub(false));
        Assert.That(next.FrameWide!.Verdict, Is.Not.EqualTo(Verdicts.Reject));
        var (report, _) = grader.Grade(Light(), Measured(2000, 4800, fwhm: 3.0, ecc: 0.75), next.Grade, frameWide: next.FrameWide);
        Assert.That(report.GradeHa!.BaselineStars, Is.Null, "no baseline yet: the rejected subs were not kept");
        Assert.That(report.GradeOiii!.BaselineStars, Is.Null);
        Assert.That(report.GradeHa.Reasons, Is.Empty);

        // And the good subs that follow set the baseline, so a trailed one stands out against them.
        for (var i = 0; i < 4; i++) {
            var good = frames.Grade(Sub(false));
            grader.Grade(Light("M 33"), Measured(2000, 4800), good.Grade, frameWide: good.FrameWide);
        }
        for (var i = 0; i < 2; i++) {
            var lost = frames.Grade(Sub(true));
            grader.Grade(Light("M 33"), Measured(2000, 4800, fwhm: 3.2, ecc: 0.8), lost.Grade, frameWide: lost.FrameWide);
        }
        var after = frames.Grade(Sub(false));
        var (trailed, _) = grader.Grade(Light("M 33"), Measured(2000, 4800, ecc: 0.8), after.Grade, frameWide: after.FrameWide);
        Assert.That(trailed.GradeHa!.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(trailed.GradeHa.Reasons.Single(), Does.Contain("vs tonight's usual 0.35"));
    }

    [Test]
    public void A_Bright_Sky_Background_Is_Carried_Over_As_Marginal() {
        var frames = new FrameGrader();
        var grader = new DualBandGrader();
        FrameMetrics Sub(double median) => Light() with { Hfr = 2.0, Stars = 900, GuidingRmsTotal = 0.6, Median = median };
        for (var i = 0; i < 4; i++) {
            var warm = frames.Grade(Sub(1400));
            grader.Grade(Light(), Measured(2000, 4800), warm.Grade, frameWide: warm.FrameWide);
        }
        var moon = frames.Grade(Sub(3000));
        var (_, grade) = grader.Grade(Light(), Measured(2000, 4800), moon.Grade, frameWide: moon.FrameWide);
        Assert.That(grade.Verdict, Is.EqualTo(Verdicts.Marginal));
        Assert.That(grade.Score, Is.InRange(40, 69));
        Assert.That(grade.Reasons, Has.Some.StartsWith("Sky background is 2.1× brighter"));

        // A channel reject is still a reject, with both reasons.
        var hazy = frames.Grade(Sub(3000));
        var (_, worse) = grader.Grade(Light(), Measured(2000, 1200), hazy.Grade, frameWide: hazy.FrameWide);
        Assert.That(worse.Verdict, Is.EqualTo(Verdicts.Reject));
        Assert.That(worse.Reasons, Has.Some.StartsWith("Sky background"));
        Assert.That(worse.Reasons, Has.Some.StartsWith("[O III] stars"));
    }

    [Test]
    public void Report_Json_Is_The_Contract() {
        var grader = new DualBandGrader();
        var (report, grade) = grader.Grade(Light() with { Filter = null }, Measured(2000, 4800), Whole);
        var item = new FrameItem { Id = "f1", Timestamp = DateTimeOffset.UnixEpoch, FileName = "a.fits", Grade = grade, DualBand = report with { GradeOiii = null } };
        var json = NmJson.Serialize<IngestItem>(item);
        Assert.That(json, Does.Contain("\"dualBand\":{\"filter\":null,\"bayer\":\"RGGB\",\"ha\":{\"score\":2000,\"stars\":3000,\"hfr\":1.05,\"fwhm\":2.1,\"fwhmArcsec\":null,\"eccentricity\":0.35,\"background\":1400,\"noise\":20,\"snrWeight\":4,\"trusted\":true,\"reasons\":[]}"));
        Assert.That(json, Does.Contain("\"gradeHa\":{\"score\":"));
        Assert.That(json, Does.Contain("\"gradeOiii\":null"));
        // Not a dual-band frame: no key at all.
        Assert.That(NmJson.Serialize<IngestItem>(item with { DualBand = null }), Does.Not.Contain("dualBand"));
    }
}

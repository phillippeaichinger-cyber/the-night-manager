using System.Diagnostics;
using NightManager.Core.Analysis.Optics;
using NUnit.Framework;

namespace NightManager.Core.Tests;

public class StarShapeTests {
    /// <summary>
    /// A synthetic sub: Gaussian stars every <paramref name="spacing"/> pixels on a 1,000 ADU sky with noise (σ ≈ 10).
    /// <paramref name="sigma"/> is the short axis; <paramref name="stretch"/> makes the long axis that much longer, at
    /// <paramref name="angle"/> degrees.
    /// </summary>
    private static ushort[] Field(int w, int h, double sigma, double stretch = 1, double angle = 30, int spacing = 50, int seed = 7) {
        var rng = new Random(seed);
        var img = new ushort[w * h];
        for (var i = 0; i < img.Length; i++) img[i] = (ushort)(985 + rng.Next(31) + rng.Next(31) - 15 + rng.Next(31) - 15);
        var phi = angle * Math.PI / 180;
        double sa = sigma * stretch, sb = sigma;
        for (var gy = spacing / 2; gy < h - 20; gy += spacing) {
            for (var gx = spacing / 2; gx < w - 20; gx += spacing) {
                // Off the pixel grid by a fraction, brightness varying from star to star (always unsaturated here).
                double cx = gx + rng.NextDouble(), cy = gy + rng.NextDouble();
                var amplitude = Math.Min(40_000, 250_000 * Math.Exp(rng.NextDouble() * 1.2) / (2 * Math.PI * sa * sb));
                AddStar(img, w, h, cx, cy, sa, sb, phi, amplitude);
            }
        }
        return img;
    }

    private static void AddStar(ushort[] img, int w, int h, double cx, double cy, double sa, double sb, double phi, double amplitude) {
        var r = (int)Math.Ceiling(5 * sa);
        for (var y = Math.Max(0, (int)cy - r); y <= Math.Min(h - 1, (int)cy + r); y++) {
            for (var x = Math.Max(0, (int)cx - r); x <= Math.Min(w - 1, (int)cx + r); x++) {
                double dx = x - cx, dy = y - cy;
                double u = dx * Math.Cos(phi) + dy * Math.Sin(phi), v = -dx * Math.Sin(phi) + dy * Math.Cos(phi);
                var value = img[y * w + x] + amplitude * Math.Exp(-(u * u / (2 * sa * sa) + v * v / (2 * sb * sb)));
                img[y * w + x] = (ushort)Math.Min(65535, value);
            }
        }
    }

    [Test]
    public void Round_Stars_Read_Round_With_Their_FWHM() {
        const double sigma = 1.8;
        var r = StarShape.Measure(Field(1600, 1200, sigma), 1600, 1200, scale: 1.5)!;
        Assert.That(r, Is.Not.Null);
        Assert.That(r.Stars, Is.GreaterThan(50));
        Assert.That(r.Fwhm, Is.EqualTo(2.3548 * sigma).Within(0.08 * 2.3548 * sigma));
        Assert.That(r.FwhmArcsec!.Value, Is.EqualTo(r.Fwhm * 1.5).Within(0.02));
        Assert.That(r.Eccentricity, Is.LessThan(0.2));
    }

    [Test]
    public void Elongated_Stars_Read_Elongated() {
        // Long axis 1.5× the short one: eccentricity √(1 − 1/1.5²) = 0.745.
        var r = StarShape.Measure(Field(1600, 1200, 1.6, stretch: 1.5, angle: 30), 1600, 1200)!;
        Assert.That(r.Eccentricity, Is.EqualTo(0.745).Within(0.07));
        // FWHM from the half-flux radius: about the geometric mean of the two axes' FWHMs.
        Assert.That(r.Fwhm, Is.EqualTo(2.3548 * 1.6 * Math.Sqrt(1.5)).Within(0.4));

        var slight = StarShape.Measure(Field(1600, 1200, 1.8, stretch: 1.15, angle: 100), 1600, 1200)!;
        Assert.That(slight.Eccentricity, Is.GreaterThan(0.3).And.LessThan(0.6)); // true value 0.49
    }

    [Test]
    public void Hot_Pixels_And_Saturated_Stars_Are_Left_Out() {
        const int w = 1600, h = 1200;
        var clean = StarShape.Measure(Field(w, h, 1.8), w, h)!;

        var img = Field(w, h, 1.8);
        var rng = new Random(3);
        // Thousands of hot pixels and cosmic-ray hits, single pixels well above the stars' peaks...
        for (var i = 0; i < 4000; i++) img[rng.Next(img.Length)] = (ushort)(20_000 + rng.Next(40_000));
        // ...and big bright stars clipped at full well, between the others.
        for (var i = 0; i < 60; i++) {
            AddStar(img, w, h, 50 + rng.Next(w - 100) + 25.5, 50 + rng.Next(h - 100) + 25.5, 4, 4, 0, 400_000);
        }
        var dirty = StarShape.Measure(img, w, h)!;
        Assert.That(dirty.Fwhm, Is.EqualTo(clean.Fwhm).Within(0.06 * clean.Fwhm));
        Assert.That(dirty.Eccentricity, Is.EqualTo(clean.Eccentricity).Within(0.04));
    }

    [Test]
    public void Sharp_Undersampled_Stars_Are_Not_Taken_For_Hot_Pixels() {
        // FWHM 1.9 px: steep, but not one-pixel steep.
        var r = StarShape.Measure(Field(1600, 1200, 0.8), 1600, 1200)!;
        Assert.That(r, Is.Not.Null);
        Assert.That(r.Stars, Is.GreaterThan(50));
        Assert.That(r.Fwhm, Is.EqualTo(2.3548 * 0.8).Within(0.15 * 2.3548 * 0.8));
    }

    [Test]
    public void A_Colour_Sensor_Reports_In_Pixels_Of_The_Sub() {
        var r = StarShape.Measure(Field(1600, 1200, 2.4), 1600, 1200, bayered: true)!;
        Assert.That(r.Fwhm, Is.EqualTo(2.3548 * 2.4).Within(0.12 * 2.3548 * 2.4));
    }

    [Test]
    public void No_Stars_No_Figures() {
        var rng = new Random(1);
        var sky = Enumerable.Range(0, 1000 * 800).Select(_ => (ushort)(1000 + rng.Next(30))).ToArray();
        Assert.That(StarShape.Measure(sky, 1000, 800), Is.Null);
        Assert.That(StarShape.Measure(sky, 1000, 900), Is.Null); // fewer pixels than claimed
    }

    [Test]
    public void Patches_Sample_The_Whole_Field_On_Even_Pixels() {
        var patches = StarShape.Patches(6248, 4176).ToList();
        Assert.That(patches, Has.Count.EqualTo(9));
        Assert.That(patches.All(p => p.X % 2 == 0 && p.Y % 2 == 0 && p.W % 2 == 0 && p.H % 2 == 0));
        Assert.That(patches.All(p => p.X >= 0 && p.Y >= 0 && p.X + p.W <= 6248 && p.Y + p.H <= 4176));
        Assert.That(patches.Min(p => p.X), Is.LessThan(1000));
        Assert.That(patches.Max(p => p.X + p.W), Is.GreaterThan(5248));
        // A small frame is measured whole.
        Assert.That(StarShape.Patches(1200, 800).Single(), Is.EqualTo((0, 0, 1200, 800)));
    }

    [Test]
    public void A_26_Megapixel_Sub_Takes_Well_Under_A_Second() {
        const int w = 6248, h = 4176; // IMX571 (ASI2600MM/MC), 26 MP
        var img = Field(w, h, 1.8, spacing: 60);
        StarShape.Measure(Field(800, 600, 1.8), 800, 600); // JIT warm-up
        var times = new List<double>();
        StarShapeResult? r = null;
        for (var i = 0; i < 3; i++) {
            var clock = Stopwatch.StartNew();
            r = StarShape.Measure(img, w, h, scale: 0.7);
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        TestContext.Progress.WriteLine($"StarShape on {w}×{h}: {string.Join(", ", times.Select(t => $"{t:0} ms"))} ({r?.Stars} stars)");
        Assert.That(r, Is.Not.Null);
        Assert.That(r!.Fwhm, Is.EqualTo(2.3548 * 1.8).Within(0.08 * 2.3548 * 1.8));
        // Well under a second here; generous for a loaded CI machine.
        Assert.That(times.Min(), Is.LessThan(1500));
    }

    /// <summary>On a real 16-bit FITS sub when NM_FITS points at one (skipped otherwise): against the full-frame optics measurement.</summary>
    [Test]
    public void Measures_A_Real_Sub() {
        var path = Environment.GetEnvironmentVariable("NM_FITS");
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) Assert.Ignore("Set NM_FITS to a FITS file to run.");
        var (pixels, w, h, header) = OpticsLab.ReadFits(path);
        var bayered = header.ContainsKey("BAYERPAT");
        StarShape.Measure(pixels, w, h, bayered: bayered); // JIT warm-up
        var clock = Stopwatch.StartNew();
        var r = StarShape.Measure(pixels, w, h, bayered: bayered);
        var ms = clock.ElapsedMilliseconds;
        var full = OpticsAnalyzer.Analyze(pixels, w, h, bayered: bayered);
        TestContext.Out.WriteLine($"{w}×{h} in {ms} ms: {r?.Stars} stars, FWHM {r?.Fwhm} px, e {r?.Eccentricity}");
        if (full is not null) {
            TestContext.Out.WriteLine($"Full frame: FWHM by region {string.Join(" ", full.Regions.Select(g => g.Fwhm))}, e centre {full.CenterEccentricity} edge {full.EdgeEccentricity}");
        }
        Assert.That(r, Is.Not.Null);
    }

    [Test]
    public void The_Time_Budget_Is_A_Hard_Stop() {
        var img = Field(6248, 4176, 1.8, spacing: 60);
        var clock = Stopwatch.StartNew();
        StarShape.Measure(img, 6248, 4176, budget: TimeSpan.Zero);
        Assert.That(clock.ElapsedMilliseconds, Is.LessThan(200));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.That(StarShape.Measure(img, 6248, 4176, token: cancelled.Token), Is.Null);
    }

    [Test]
    public void Saturated_Stars_Are_Counted_And_Hot_Pixels_Are_Not() {
        // 1600 × 1200 is measured whole (one patch), so every star placed is in the count.
        const int w = 1600, h = 1200;
        var img = Field(w, h, 1.8);
        var clean = StarShape.MeasureWithStars(img, w, h).Shape!;
        Assert.Multiple(() => {
            Assert.That(clean.Saturated, Is.EqualTo(0));
            Assert.That(clean.Detected, Is.GreaterThan(500));
            Assert.That(clean.Near4, Is.GreaterThanOrEqualTo(clean.Near2));
        });
        var rng = new Random(11);
        // Hot pixels at full scale, alone on the sky: not stars.
        for (var i = 0; i < 300; i++) img[(40 + rng.Next(h - 80)) * w + 40 + rng.Next(w - 80)] = 65535;
        // 23 bright stars clipped at full scale, on a grid of their own between the others.
        var placed = 0;
        for (var gy = 100; gy < h - 100 && placed < 23; gy += 200) {
            for (var gx = 100; gx < w - 100 && placed < 23; gx += 200) {
                AddStar(img, w, h, gx + 0.5, gy + 0.5, 3, 3, 0, 500_000);
                placed++;
            }
        }
        var dirty = StarShape.MeasureWithStars(img, w, h).Shape!;
        Assert.Multiple(() => {
            Assert.That(dirty.Saturated, Is.InRange(23, 26), "the clipped stars, give or take a hot pixel that fell in a star's wings");
            Assert.That(dirty.Detected, Is.GreaterThanOrEqualTo(dirty.Saturated));
        });
    }

    [Test]
    public void Stars_Near_Saturation_Are_Told_By_How_Much_Longer_The_Sub_Could_Be() {
        const int w = 1600, h = 1200;
        var rng = new Random(5);
        var img = new ushort[w * h];
        for (var i = 0; i < img.Length; i++) img[i] = (ushort)(990 + rng.Next(21));
        // 40 faint stars (peak about 3,000), 10 that peak near a third of full scale, 10 near two thirds.
        var n = 0;
        for (var gy = 60; gy < h - 60; gy += 110) {
            for (var gx = 60; gx < w - 60 && n < 60; gx += 110, n++) {
                AddStar(img, w, h, gx, gy, 2, 2, 0, n < 40 ? 3_000 : n < 50 ? 21_000 : 42_000);
            }
        }
        var shape = StarShape.MeasureWithStars(img, w, h).Shape!;
        Assert.Multiple(() => {
            Assert.That(shape.Saturated, Is.EqualTo(0));
            // 85 % of full scale is 55,700: the 43,000 stars get there at 1.3×, the 22,000 ones at 2.6×.
            Assert.That(shape.Near2, Is.EqualTo(10));
            Assert.That(shape.Near4, Is.EqualTo(20));
        });
    }
}

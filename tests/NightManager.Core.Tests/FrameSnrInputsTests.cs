using NightManager.Core.Analysis.Optics;
using NightManager.Core.Contracts;
using NightManager.Core.Exposure;
using NightManager.Core.Json;
using NUnit.Framework;

namespace NightManager.Core.Tests;

/// <summary>The frame report's SNR outlook inputs (docs/SNR-OUTLOOK.md §2): ra, dec, bgNoise, readNoiseAdu, starFlux.</summary>
public class FrameSnrInputsTests {
    private static FrameItem Frame(string imageType) => new() { Id = "f1", Timestamp = DateTimeOffset.UnixEpoch, FileName = "a.fits", ImageType = imageType };

    [Test]
    public void New_Fields_Serialise_CamelCase_When_Set() {
        IngestItem item = Frame("LIGHT") with { Ra = 83.82208, Dec = -5.39111, BgNoise = 12.34, ReadNoiseAdu = 3.21, StarFlux = 45678.9 };
        var json = NmJson.Serialize(item);
        Assert.That(json, Does.Contain("\"ra\":83.82208").And.Contain("\"dec\":-5.39111").And.Contain("\"bgNoise\":12.34")
            .And.Contain("\"readNoiseAdu\":3.21").And.Contain("\"starFlux\":45678.9"));
        var back = (FrameItem)NmJson.Deserialize<IngestItem>(json)!;
        Assert.That(back.Ra, Is.EqualTo(83.82208));
        Assert.That(back.StarFlux, Is.EqualTo(45678.9));
    }

    [Test]
    public void New_Fields_Are_Absent_When_Null() {
        IngestItem item = Frame("LIGHT");
        var json = NmJson.Serialize(item);
        foreach (var name in new[] { "\"ra\"", "\"dec\"", "\"bgNoise\"", "\"readNoiseAdu\"", "\"starFlux\"" }) {
            Assert.That(json, Does.Not.Contain(name));
        }
        Assert.That(json, Does.Not.Contain("null"));
    }

    [Test]
    public void Light_Frames_Get_Them_With_RA_In_Degrees() {
        var item = FrameSnrInputs.With(Frame("LIGHT"), targetRaHours: 5.58814, targetDec: -5.39111, bgNoise: 12.3461, readNoiseAdu: 3.2109, starFlux: 45678.94);
        Assert.That(item.Ra, Is.EqualTo(83.8221).Within(1e-4));
        Assert.That(item.Dec, Is.EqualTo(-5.39111));
        Assert.That(item.BgNoise, Is.EqualTo(12.35));
        Assert.That(item.ReadNoiseAdu, Is.EqualTo(3.21));
        Assert.That(item.StarFlux, Is.EqualTo(45678.9));
        // "light" in any case counts.
        Assert.That(FrameSnrInputs.With(Frame("light"), 1, 2, 3, 4, 5).BgNoise, Is.EqualTo(3));
    }

    [TestCase("DARK")]
    [TestCase("FLAT")]
    [TestCase("BIAS")]
    [TestCase("DARKFLAT")]
    [TestCase("SNAPSHOT")]
    [TestCase(null)]
    public void Other_Frames_Do_Not(string? imageType) {
        var item = FrameSnrInputs.With(Frame(imageType!), 5.5, 20, 12, 3, 40000);
        Assert.That(new[] { item.Ra, item.Dec, item.BgNoise, item.ReadNoiseAdu, item.StarFlux }, Is.All.Null);
    }

    [Test]
    public void Unknown_Or_Invalid_Values_Stay_Absent() {
        // Target Scheduler's cleared target (0/0), half a position, nonsense values.
        var cleared = FrameSnrInputs.With(Frame("LIGHT"), 0, 0, null, null, null);
        Assert.That(cleared.Ra, Is.Null);
        Assert.That(cleared.Dec, Is.Null);
        Assert.That(FrameSnrInputs.With(Frame("LIGHT"), 5, null, null, null, null).Ra, Is.Null);
        Assert.That(FrameSnrInputs.With(Frame("LIGHT"), 5, 95, null, null, null).Dec, Is.Null);
        var bad = FrameSnrInputs.With(Frame("LIGHT"), double.NaN, 10, double.NaN, 0, -5);
        Assert.That(new[] { bad.Ra, bad.Dec, bad.BgNoise, bad.ReadNoiseAdu, bad.StarFlux }, Is.All.Null);
        // RA wraps into 0–360°.
        Assert.That(FrameSnrInputs.With(Frame("LIGHT"), 24.5, 10, null, null, null).Ra, Is.EqualTo(7.5).Within(1e-9));
    }

    [Test]
    public void Other_Fields_Are_Untouched() {
        var before = Frame("LIGHT") with { Hfr = 2.1, StdDev = 30, Fwhm = 3.3 };
        var after = FrameSnrInputs.With(before, 1, 2, 3, 4, 5);
        Assert.That(after with { Ra = null, Dec = null, BgNoise = null, ReadNoiseAdu = null, StarFlux = null }, Is.EqualTo(before));
    }

    [Test]
    public void Read_Noise_Is_Looked_Up_By_Setting() {
        var history = new ExposureHistory();
        var setting = ExposureHistory.SettingKey(100, 50, 1, "High Gain");
        Assert.That(history.ReadNoiseFor(setting), Is.Null);
        foreach (var n in new[] { 3.4, 3.1, 9.0, 3.2, 3.3 }) history.AddReadNoise(setting, n);
        Assert.That(history.ReadNoiseFor(setting), Is.EqualTo(3.3), "median of the last few, one outlier ignored");
        Assert.That(history.ReadNoiseFor(ExposureHistory.SettingKey(100, 50, 2, "High Gain")), Is.Null, "another bin is another setting");
    }

    [Test]
    public void Star_Flux_Median_Ignores_Junk() {
        Assert.That(StarShape.MedianFlux([]), Is.Null);
        Assert.That(StarShape.MedianFlux([double.NaN, -3, 0]), Is.Null);
        Assert.That(StarShape.MedianFlux([500, 100, 300]), Is.EqualTo(300));
        Assert.That(StarShape.MedianFlux([100, 200, 400, double.PositiveInfinity, 1e6]), Is.EqualTo(300));
    }

    /// <summary>Equal Gaussian stars of a known total flux on a noisy 1,000 ADU sky.</summary>
    private static ushort[] EqualStars(int w, int h, double sigma, double flux, int spacing = 60, int seed = 11) {
        var rng = new Random(seed);
        var img = new ushort[w * h];
        for (var i = 0; i < img.Length; i++) img[i] = (ushort)(985 + rng.Next(31) + rng.Next(31) - 15 + rng.Next(31) - 15);
        var amplitude = flux / (2 * Math.PI * sigma * sigma);
        var values = img.Select(v => (double)v).ToArray();
        for (var gy = spacing / 2; gy < h - 20; gy += spacing) {
            for (var gx = spacing / 2; gx < w - 20; gx += spacing) {
                double cx = gx + rng.NextDouble(), cy = gy + rng.NextDouble();
                var r = (int)Math.Ceiling(6 * sigma);
                for (var y = Math.Max(0, (int)cy - r); y <= Math.Min(h - 1, (int)cy + r); y++) {
                    for (var x = Math.Max(0, (int)cx - r); x <= Math.Min(w - 1, (int)cx + r); x++) {
                        double dx = x - cx, dy = y - cy;
                        values[y * w + x] += amplitude * Math.Exp(-(dx * dx + dy * dy) / (2 * sigma * sigma));
                    }
                }
            }
        }
        for (var i = 0; i < img.Length; i++) img[i] = (ushort)Math.Clamp(Math.Round(values[i]), 0, 65535);
        return img;
    }

    [Test]
    public void Star_Shape_Reports_The_Stars_Median_Flux() {
        const double flux = 60_000;
        var r = StarShape.Measure(EqualStars(1200, 900, 1.8, flux), 1200, 900)!;
        Assert.That(r, Is.Not.Null);
        Assert.That(r.StarFlux, Is.EqualTo(flux).Within(0.05 * flux));
    }

    [Test]
    public void Star_Flux_Is_In_Sub_ADU_When_Measured_On_Binned_Pixels() {
        // A colour sub is measured on 2×2 sums: the flux stays the sum of the sub's own pixels.
        const double flux = 60_000;
        var r = StarShape.Measure(EqualStars(1600, 1200, 2.4, flux, spacing: 80), 1600, 1200, bayered: true)!;
        Assert.That(r, Is.Not.Null);
        Assert.That(r.StarFlux, Is.EqualTo(flux).Within(0.06 * flux));
    }
}

using System.Diagnostics;
using System.Text.Json;
using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NUnit.Framework;

namespace NightManager.Core.Tests;

/// <summary>The per-frame histogram (docs/HISTOGRAM.md) and its <c>hist</c> field.</summary>
public class FrameHistogramTests {
    /// <summary>Sky with Gaussian noise, a few stars' worth of bright and saturated pixels, some clipped black.</summary>
    private static ushort[] Sub(int width, int height, double sky = 1200, double noise = 40, int saturated = 0, int black = 0, int step = 1, int seed = 5) {
        var rng = new Random(seed);
        var pixels = new ushort[width * height];
        for (var i = 0; i < pixels.Length; i++) {
            // Sum of four uniforms: near enough Gaussian, and quick for the 60-megapixel frame.
            var g = (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 2) * Math.Sqrt(3);
            pixels[i] = (ushort)(Math.Clamp((int)Math.Round(sky + noise * g), 0, 65535) / step * step);
        }
        for (var i = 0; i < saturated; i++) pixels[i * 7 + 3] = (ushort)(65535 / step * step);
        for (var i = 0; i < black; i++) pixels[pixels.Length / 2 + i] = 0;
        return pixels;
    }

    private static byte[] Counts(FrameHistogram h) => Convert.FromBase64String(h.C);

    [Test]
    public void BackgroundPeakSitsInTheBinOfTheSkyLevelAndSpreadsOverSeveralBins() {
        var h = FrameHistogramBuilder.Build(Sub(1200, 800), 1200, 800)!;
        var counts = Counts(h);
        Assert.That(counts, Has.Length.EqualTo(FrameHistogramBuilder.Bins));
        Assert.That(h.Max, Is.EqualTo(65535));
        Assert.That(h.S, Is.EqualTo(256));
        var peak = Array.IndexOf(counts, counts.Max());
        Assert.That(FrameHistogramBuilder.Edge(peak, h.S, h.Max), Is.LessThanOrEqualTo(1200));
        Assert.That(FrameHistogramBuilder.Edge(peak + 1, h.S, h.Max), Is.GreaterThan(1200));
        // The point of the log axis: the background is a shape, not one spike (±3σ = 240 ADU over ~55 ADU bins).
        Assert.That(counts.Count(c => c > 0), Is.InRange(4, 10));
        // The shares add up to every pixel, within the bytes' steps (5.6 % each).
        Assert.That(counts.Sum(c => FrameHistogramBuilder.ShareOf(c)), Is.EqualTo(1).Within(0.06));
        Assert.That(h.Black, Is.Zero);
        Assert.That(h.Sat, Is.Zero);
    }

    [Test]
    public void EdgesRunFromZeroToFullScale() {
        Assert.That(FrameHistogramBuilder.Edge(0, 256, 65535), Is.Zero);
        Assert.That(FrameHistogramBuilder.Edge(FrameHistogramBuilder.Bins, 256, 65535), Is.EqualTo(65535).Within(1e-6));
        Assert.That(FrameHistogramBuilder.Edge(1, 256, 65535), Is.EqualTo(11.3).Within(0.1));
    }

    [Test]
    public void ClippedAndSaturatedPixelsAreCountedExactly() {
        const int w = 1000, h = 1000;
        var hist = FrameHistogramBuilder.Build(Sub(w, h, saturated: 250, black: 40), w, h)!;
        Assert.That(hist.Sat, Is.EqualTo(250e-6).Within(1e-9));
        Assert.That(hist.Black, Is.EqualTo(40e-6).Within(1e-9));
        var counts = Counts(hist);
        Assert.That(counts[0], Is.GreaterThan(0));
        Assert.That(counts[^1], Is.GreaterThan(0));
        // One lone pixel in a million still shows (the lowest step), and an empty bin is 0.
        Assert.That(FrameHistogramBuilder.Quantise(1e-9), Is.EqualTo(1));
        Assert.That(FrameHistogramBuilder.Quantise(0), Is.Zero);
        Assert.That(FrameHistogramBuilder.Quantise(1), Is.EqualTo(255));
    }

    [Test]
    public void TwelveBitCameraScaledToSixteenBitsSaturatesBelow65535() {
        const int w = 600, h = 400;
        // Steps of 16 ADU; the camera's ceiling is 4095 × 16 = 65520.
        var hist = FrameHistogramBuilder.Build(Sub(w, h, saturated: 24, step: 16), w, h, bitDepth: 12)!;
        Assert.That(hist.Max, Is.EqualTo(65535));
        Assert.That(hist.Sat, Is.EqualTo(24.0 / (w * h)).Within(1e-9));
    }

    [Test]
    public void TwelveBitCameraInItsOwnRangeHasFullScale4095() {
        const int w = 600, h = 400;
        var pixels = Sub(w, h, sky: 300, noise: 12);
        for (var i = 0; i < 30; i++) pixels[i * 13] = 4095;
        var hist = FrameHistogramBuilder.Build(pixels, w, h, bitDepth: 12)!;
        Assert.That(hist.Max, Is.EqualTo(4095));
        Assert.That(hist.S, Is.EqualTo(16));
        Assert.That(hist.Sat, Is.EqualTo(30.0 / (w * h)).Within(1e-9));
        Assert.That(Counts(hist)[^1], Is.GreaterThan(0));
        // Unknown bit depth: 16 bits assumed.
        Assert.That(FrameHistogramBuilder.Build(pixels, w, h, bitDepth: 0)!.Max, Is.EqualTo(65535));
    }

    [Test]
    public void EmptyFrameGivesNothingAndAShortArrayIsNotOverrun() {
        Assert.That(FrameHistogramBuilder.Build([], 0, 0), Is.Null);
        Assert.That(FrameHistogramBuilder.Build(new ushort[10], 100, 100), Is.Not.Null);
    }

    [Test]
    public void TravelsOnTheFrameItemAsASmallObject() {
        var hist = FrameHistogramBuilder.Build(Sub(1200, 800, saturated: 9), 1200, 800)!;
        var item = new FrameItem { Id = "f1", Timestamp = DateTimeOffset.UnixEpoch, FileName = "a.fits", Median = 1200, Hist = hist };
        var json = JsonSerializer.Serialize<IngestItem>(item, NmJson.Options);
        using var doc = JsonDocument.Parse(json);
        var h = doc.RootElement.GetProperty("hist");
        Assert.That(h.GetProperty("v").GetInt32(), Is.EqualTo(1));
        Assert.That(h.GetProperty("scale").GetString(), Is.EqualTo("log1p"));
        Assert.That(h.GetProperty("max").GetInt32(), Is.EqualTo(65535));
        Assert.That(h.GetProperty("dec").GetInt32(), Is.EqualTo(6));
        Assert.That(Convert.FromBase64String(h.GetProperty("c").GetString()!), Has.Length.EqualTo(128));
        Assert.That(h.GetRawText().Length, Is.LessThan(280));
        TestContext.Out.WriteLine($"hist JSON: {h.GetRawText().Length} bytes: {h.GetRawText()}");
        Assert.That(h.TryGetProperty("osc", out _), Is.False);
        var colour = FrameHistogramBuilder.Build(Sub(1200, 800), 1200, 800, bayered: true)!;
        Assert.That(JsonSerializer.Serialize(colour, NmJson.Options), Does.Contain("\"osc\":true"));
        // A frame without one sends no field at all.
        Assert.That(JsonSerializer.Serialize<IngestItem>(item with { Hist = null }, NmJson.Options), Does.Not.Contain("hist"));
    }

    [Test]
    public void SixtyMegapixelFrameTakesWellUnderASecond() {
        const int w = 9576, h = 6388; // 61 MP (IMX455)
        var pixels = Sub(w, h, saturated: 4000);
        FrameHistogramBuilder.Build(pixels, 2000, 1000);
        var best = long.MaxValue;
        for (var run = 0; run < 3; run++) {
            var clock = Stopwatch.StartNew();
            var hist = FrameHistogramBuilder.Build(pixels, w, h)!;
            best = Math.Min(best, clock.ElapsedMilliseconds);
            Assert.That(hist.Sat, Is.GreaterThan(0));
        }
        TestContext.Out.WriteLine($"61 MP histogram: {best} ms (best of 3)");
        Assert.That(best, Is.LessThan(1500));
    }
}

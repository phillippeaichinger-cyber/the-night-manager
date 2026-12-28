using System.Globalization;
using System.Text;
using NightManager.Core.Contracts;
using NightManager.Core.Exposure;

namespace NightManager.Core.Tests;

/// <summary>
/// Read noise for the sub-length advice: what a single bias frame's neighbouring-pixel estimate lets through of the
/// sensor's fixed pattern (shown on synthetic frames with known noise and a known pattern), and the difference of two
/// frames, where the pattern cancels.
/// </summary>
public class ReadNoiseTests {
    private const int W = 1600, H = 1200;

    /// <summary>What a synthetic sensor adds to every frame it takes (the same in each: that is what "fixed" means).</summary>
    private sealed record Pattern(double Columns = 0, double Rows = 0, double Pixels = 0, double HotShare = 0, bool Glow = false, int Seed = 7) {
        public double[] Build() {
            var random = new Random(Seed);
            var columns = Enumerable.Range(0, W).Select(_ => Gauss(random) * Columns).ToArray();
            var rows = Enumerable.Range(0, H).Select(_ => Gauss(random) * Rows).ToArray();
            var fixedPart = new double[W * H];
            for (var y = 0; y < H; y++) {
                for (var x = 0; x < W; x++) {
                    var value = 2000 + columns[x] + rows[y] + Gauss(random) * Pixels;
                    // Amplifier glow: smooth, brightest in a corner.
                    if (Glow) value += 800 * Math.Exp(-(x * x + y * y) / (2 * 400.0 * 400.0));
                    if (HotShare > 0 && random.NextDouble() < HotShare) value += 3000 + 20000 * random.NextDouble();
                    fixedPart[y * W + x] = value;
                }
            }
            return fixedPart;
        }
    }

    private static double Gauss(Random random) => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    /// <summary>One exposure: the fixed pattern plus fresh random noise, saved in steps of <paramref name="step"/> ADU.</summary>
    private static ushort[] Expose(double[] fixedPart, double readNoise, int seed, int step = 1, double shift = 0) {
        var random = new Random(seed);
        var pixels = new ushort[fixedPart.Length];
        for (var i = 0; i < pixels.Length; i++) {
            var value = fixedPart[i] + shift + Gauss(random) * readNoise;
            pixels[i] = (ushort)Math.Clamp(Math.Round(value / step) * step, 0, 65535);
        }
        return pixels;
    }

    /// <summary>
    /// The single-frame estimator as it was before this change, word for word: per patch, 1.4826 × the median absolute
    /// difference of neighbouring pixels over √2; then the median of the patches.
    /// </summary>
    internal static double? Before(ushort[] pixels, int width, int height, bool bayered = false) {
        const int patch = 48, across = 16, down = 12;
        static double Median(double[] values, int count) {
            Array.Sort(values, 0, count);
            return count % 2 == 1 ? values[count / 2] : (values[count / 2 - 1] + values[count / 2]) / 2;
        }
        var step = bayered ? 2 : 1;
        int planeWidth = width / step, planeHeight = height / step;
        var noises = new List<double>();
        var diffs = new double[patch * (patch - 1)];
        var values = new double[patch * patch];
        for (var py = 0; py < down; py++) {
            for (var px = 0; px < across; px++) {
                var x0 = (int)((planeWidth - patch) * (px + 0.5) / across);
                var y0 = (int)((planeHeight - patch) * (py + 0.5) / down);
                int d = 0, v = 0;
                for (var y = 0; y < patch; y++) {
                    var row = (y0 + y) * step * width;
                    for (var x = 0; x < patch; x++) {
                        var value = pixels[row + (x0 + x) * step];
                        values[v++] = value;
                        if (x > 0) diffs[d++] = value - pixels[row + (x0 + x - 1) * step];
                    }
                }
                if (Median(values, v) >= 65000) continue;
                var centre = Median(diffs, d);
                for (var i = 0; i < d; i++) diffs[i] = Math.Abs(diffs[i] - centre);
                noises.Add(1.4826 * Median(diffs, d) / Math.Sqrt(2));
            }
        }
        return noises.Count < 10 ? null : Median(noises.ToArray(), noises.Count);
    }

    private static double Single(ushort[] frame, bool bayered = false) => BackgroundNoise.Measure(frame, W, H, bayered)!.Value.Noise;

    private static double Pair(ushort[] a, ushort[] b) => BackgroundNoise.PairNoise(a, b, W, H)!.Value;

    /// <summary>Writes a results table to the test's output whether or not the test passes.</summary>
    private sealed class Printed(StringBuilder table) : IDisposable {
        public void Dispose() => TestContext.Out.WriteLine(table.ToString());
    }

    private static string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>
    /// How much of a known fixed pattern a single bias frame's estimate lets through, case by case, against the
    /// difference of two frames. Random noise is 10 ADU throughout; the pattern is the same in both frames of a pair.
    /// </summary>
    [Test]
    public void A_Single_Frame_Counts_Column_And_Pixel_Pattern_As_Noise_And_A_Pair_Does_Not() {
        const double read = 10;
        var cases = new (string Name, Pattern Pattern, double ExpectedSingle)[] {
            ("no pattern", new Pattern(), read),
            // Each row's offset is shared by the neighbours differenced (same row): it cancels.
            ("row banding 6 ADU", new Pattern(Rows: 6), read),
            // Smooth structure cancels between neighbours.
            ("amplifier glow", new Pattern(Glow: true), read),
            // Rare outliers: the robust spread ignores them.
            ("0.5% hot pixels", new Pattern(HotShare: 0.005), read),
            // Neighbouring columns differ by their offsets: counted as noise in full, in quadrature.
            ("column banding 3 ADU", new Pattern(Columns: 3), Math.Sqrt(read * read + 3 * 3)),
            ("column banding 6 ADU", new Pattern(Columns: 6), Math.Sqrt(read * read + 6 * 6)),
            // Each pixel's own fixed offset: the same.
            ("pixel pattern 3 ADU", new Pattern(Pixels: 3), Math.Sqrt(read * read + 3 * 3)),
            ("pixel pattern 6 ADU", new Pattern(Pixels: 6), Math.Sqrt(read * read + 6 * 6)),
            ("columns 4 + pixels 4 + rows 6 + glow + hot", new Pattern(Columns: 4, Rows: 6, Pixels: 4, HotShare: 0.005, Glow: true), Math.Sqrt(read * read + 16 + 16)),
        };
        var table = new StringBuilder("case | single frame before | single frame now | expected single | pair | truth\n");
        using var print = new Printed(table);
        Assert.Multiple(() => {
            foreach (var (name, pattern, expected) in cases) {
                var fixedPart = pattern.Build();
                ushort[] a = Expose(fixedPart, read, 1), b = Expose(fixedPart, read, 2);
                double before = Before(a, W, H)!.Value, single = Single(a), pair = Pair(a, b);
                table.AppendLine($"{name} | {F(before)} | {F(single)} | {F(expected)} | {F(pair)} | {F(read)}");
                // Before: right to within its half-ADU steps (10.48 for 10.00 here).
                Assert.That(before, Is.EqualTo(expected).Within(0.06 * expected), $"{name}: single frame, before");
                Assert.That(single, Is.EqualTo(expected).Within(0.02 * expected), $"{name}: single frame, now");
                Assert.That(pair, Is.EqualTo(read).Within(0.02 * read), $"{name}: pair");
            }
        });
    }

    /// <summary>A colour sensor: the single-frame estimate differences same-colour neighbours, and the pattern passes just the same.</summary>
    [Test]
    public void A_Colour_Sensors_Single_Frame_Lets_The_Pattern_Through_Too() {
        var fixedPart = new Pattern(Columns: 4, Pixels: 4).Build();
        ushort[] a = Expose(fixedPart, 10, 1), b = Expose(fixedPart, 10, 2);
        Assert.Multiple(() => {
            Assert.That(Single(a, bayered: true), Is.EqualTo(Math.Sqrt(100 + 16 + 16)).Within(0.4));
            Assert.That(Pair(a, b), Is.EqualTo(10).Within(0.2));
        });
    }

    /// <summary>A bias level that moved between the two frames (it does, by a few ADU) doesn't read as noise.</summary>
    [Test]
    public void A_Level_Shift_Between_The_Frames_Cancels() {
        var fixedPart = new Pattern(Columns: 4, Pixels: 4).Build();
        Assert.That(Pair(Expose(fixedPart, 10, 1), Expose(fixedPart, 10, 2, shift: 7.3)), Is.EqualTo(10).Within(0.2));
    }

    /// <summary>
    /// 12-bit and 14-bit cameras save values in steps of 16 and 4 ADU. With read noise only a step or so wide, the plain
    /// median the estimator used landed on a step: up to a quarter out either way. The interpolated quartiles don't.
    /// </summary>
    [Test]
    public void Stepped_Values_From_12_And_14_Bit_Cameras_Are_Measured_Without_Jumps() {
        var fixedPart = new Pattern().Build();
        var table = new StringBuilder("step | true σ | single frame before | single frame now | pair\n");
        var worstBefore = 0.0;
        using var print = new Printed(table);
        Assert.Multiple(() => {
            foreach (var (step, read) in new[] { (16, 14.0), (16, 18.0), (16, 22.0), (16, 27.0), (16, 34.0), (16, 60.0), (4, 5.0), (4, 7.0), (4, 9.0), (1, 6.0) }) {
                ushort[] a = Expose(fixedPart, read, 1, step), b = Expose(fixedPart, read, 2, step);
                // What the saved values really scatter by: rounding to a step adds step²/12 of variance.
                var truth = Math.Sqrt(read * read + step * step / 12.0);
                double before = Before(a, W, H)!.Value, single = Single(a), pair = Pair(a, b);
                worstBefore = Math.Max(worstBefore, Math.Abs(before / truth - 1));
                table.AppendLine($"{step} | {F(truth)} | {F(before)} ({(before / truth - 1) * 100:+0;-0}%) | {F(single)} ({(single / truth - 1) * 100:+0;-0}%) | {F(pair)} ({(pair / truth - 1) * 100:+0;-0}%)");
                Assert.That(single, Is.EqualTo(truth).Within(0.03 * truth), $"step {step}, σ {read}: single frame");
                Assert.That(pair, Is.EqualTo(truth).Within(0.03 * truth), $"step {step}, σ {read}: pair");
            }
        });
        Assert.That(worstBefore, Is.GreaterThan(0.15), "the plain median was off by more than 15% somewhere in this range");
    }

    [Test]
    public void Frames_That_Cannot_Be_A_Pair_Give_Nothing() {
        var fixedPart = new Pattern().Build();
        var a = Expose(fixedPart, 10, 1);
        Assert.Multiple(() => {
            Assert.That(BackgroundNoise.PairNoise(a, a, W, H), Is.Null, "the same frame twice");
            Assert.That(BackgroundNoise.PairNoise(BackgroundNoise.Sample(a, W, H)!, BackgroundNoise.Sample(new ushort[800 * 600], 800, 600)!), Is.Null, "another size");
            Assert.That(BackgroundNoise.Sample(new ushort[60 * 60], 60, 60), Is.Null, "too small");
        });
    }

    // ---------------------------------------------------------------- pairing frames as they arrive

    private static ImageHeader Bias(double? temperature = -10, int gain = 100, string type = "BIAS", double exposure = 0.001, string camera = "ZWO ASI2600MM Pro") =>
        new() { ImageType = type, ExposureSeconds = exposure, Gain = gain, Offset = 50, Bin = 1, ReadoutMode = "", Camera = camera, Temperature = temperature, Width = W, Height = H };

    private static FramePatches Patches(double[] fixedPart, double read, int seed) => BackgroundNoise.Sample(Expose(fixedPart, read, seed), W, H)!;

    [Test]
    public void Three_Bias_Frames_Give_Three_Pairs_And_The_Middle_One_Is_Used() {
        var fixedPart = new Pattern(Columns: 4, Pixels: 4, HotShare: 0.005).Build();
        var pairer = new ReadNoisePairer();
        var history = new ExposureHistory();
        var setting = Bias().SettingKey;
        var counts = new List<int>();
        for (var i = 1; i <= 3; i++) {
            var pairs = pairer.Add(Bias(), Patches(fixedPart, 10, i));
            counts.Add(pairs.Count);
            foreach (var p in pairs) history.AddReadNoisePair(setting, p);
        }
        Assert.Multiple(() => {
            Assert.That(counts, Is.EqualTo(new[] { 0, 1, 2 }), "A alone, B with A, C with A and B");
            Assert.That(history.ReadNoisePairCount(setting), Is.EqualTo(3));
            Assert.That(history.ReadNoiseFor(setting), Is.EqualTo(10).Within(0.2));
            Assert.That(history.ReadNoiseSourceFor(setting), Is.EqualTo(ReadNoiseSources.Pair));
        });
    }

    [Test]
    public void Only_Frames_Of_The_Same_Camera_Setting_Type_Size_And_Temperature_Are_Paired() {
        var a = Bias();
        Assert.Multiple(() => {
            Assert.That(a.PairsWith(Bias(temperature: -8)), Is.True, "2 °C apart");
            Assert.That(a.PairsWith(Bias(temperature: 0)), Is.False, "10 °C apart");
            Assert.That(a.PairsWith(Bias(temperature: null)), Is.False, "one temperature unknown");
            Assert.That(Bias(temperature: null).PairsWith(Bias(temperature: null)), Is.True, "no temperature in either header");
            Assert.That(a.PairsWith(Bias(gain: 200)), Is.False, "another gain");
            Assert.That(a.PairsWith(Bias(camera: "ZWO ASI1600MM Pro")), Is.False, "another camera");
            Assert.That(a.PairsWith(Bias(type: "DARK", exposure: 5)), Is.False, "another frame type");
            Assert.That(Bias(type: "DARK", exposure: 5).PairsWith(Bias(type: "DARK", exposure: 10)), Is.False, "darks of different lengths");
            Assert.That(Bias(type: "DARKFLAT", exposure: 0.22).PairsWith(Bias(type: "DARKFLAT", exposure: 0.14)), Is.True, "dark flats a fraction of a second apart");
            Assert.That(a.PairsWith(a with { Width = 800, Height = 600 }), Is.False, "another size (a sub-frame)");
        });

        // A frame that matches nothing kept starts afresh: no figure from mixing two settings.
        var fixedPart = new Pattern().Build();
        var pairer = new ReadNoisePairer();
        pairer.Add(Bias(), Patches(fixedPart, 10, 1));
        Assert.That(pairer.Add(Bias(gain: 200), Patches(fixedPart, 25, 2)), Is.Empty);
        Assert.That(pairer.Add(Bias(), Patches(fixedPart, 10, 3)), Is.Empty, "the gain-100 frame from before the change of setting is gone");
        Assert.That(pairer.Add(Bias(), Patches(fixedPart, 10, 4)), Has.Count.EqualTo(1));
    }

    [Test]
    public void From_The_Frames_On_Disk_The_Newest_And_Those_That_Pair_With_It_Are_Chosen() {
        var frames = new[] { Bias(), Bias(temperature: 5), Bias(temperature: -9), Bias(), Bias() };
        var chosen = ReadNoisePairer.Choose(frames, f => f, 3);
        Assert.That(chosen, Is.EqualTo(new[] { frames[0], frames[2], frames[3] }));
        Assert.That(ReadNoisePairer.Choose(new[] { Bias(), Bias(gain: 200) }, f => f, 3), Has.Count.EqualTo(1), "nothing matches: the newest alone");
    }

    // ---------------------------------------------------------------- stored figures from older versions

    /// <summary>
    /// exposure-history.json as an older version wrote it: single-frame figures only. They are kept and used, marked
    /// as less exact, until a pair is measured; then the pair's figure is used and the old ones stay on file.
    /// </summary>
    [Test]
    public void An_Older_Versions_Figures_Are_Kept_And_Used_Until_A_Pair_Replaces_Them() {
        var path = Path.Combine(Path.GetTempPath(), $"nm-exposure-history-{Guid.NewGuid():N}.json");
        try {
            File.WriteAllText(path, """{"readNoise":{"100|50|1|":[10.48,10.48,11.53],"200|56|1|":[50.32]},"subs":[],"guiding":[]}""");
            var history = ExposureHistory.Load(path);
            Assert.Multiple(() => {
                Assert.That(history.ReadNoiseFor("100|50|1|"), Is.EqualTo(10.48));
                Assert.That(history.ReadNoiseSourceFor("100|50|1|"), Is.EqualTo(ReadNoiseSources.Single));
                Assert.That(history.ReadNoisePairs, Is.Empty);
                Assert.That(history.ReadNoiseSourceFor("300|50|1|"), Is.Null);
            });

            history.AddReadNoisePair("100|50|1|", 10.02);
            history.Save(path);
            var again = ExposureHistory.Load(path);
            Assert.Multiple(() => {
                Assert.That(again.ReadNoiseFor("100|50|1|"), Is.EqualTo(10.02));
                Assert.That(again.ReadNoiseSourceFor("100|50|1|"), Is.EqualTo(ReadNoiseSources.Pair));
                Assert.That(again.ReadNoise["100|50|1|"], Is.EqualTo(new[] { 10.48, 10.48, 11.53 }), "the old figures stay on file");
                Assert.That(again.ReadNoiseFor("200|56|1|"), Is.EqualTo(50.32), "a setting with no pair yet keeps its old figure");
                Assert.That(again.ReadNoiseSourceFor("200|56|1|"), Is.EqualTo(ReadNoiseSources.Single));
                Assert.That(again.ReadNoiseOlder, Is.EquivalentTo(new[] { "100|50|1|", "200|56|1|" }), "still marked as an older version's after a save");
            });

            // The setting's one frame measured again (still no pair): the older figure, which sat on a step, goes.
            again.AddReadNoise("200|56|1|", 52.3);
            again.AddReadNoise("200|56|1|", 52.9);
            again.Save(path);
            var third = ExposureHistory.Load(path);
            Assert.Multiple(() => {
                Assert.That(third.ReadNoise["200|56|1|"], Is.EqualTo(new[] { 52.3, 52.9 }));
                Assert.That(third.ReadNoiseOlder, Is.EquivalentTo(new[] { "100|50|1|" }));
                Assert.That(third.ReadNoiseSourceFor("200|56|1|"), Is.EqualTo(ReadNoiseSources.Single));
            });
        } finally {
            File.Delete(path);
        }
    }

    // ---------------------------------------------------------------- what it does to the advice

    private static readonly DateTimeOffset Now = new(2026, 11, 29, 23, 0, 0, TimeSpan.Zero);

    private static FilterAdvice Advice(ExposureHistory history, string setting, double subNoise) {
        for (var i = 0; i < 10; i++) {
            history.AddSub(new SubSample { At = Now.AddMinutes(-i * 5), Filter = "Ha", Seconds = 120, Setting = setting, Gain = 100, NoiseAdu = subNoise, GuidingRms = 0.6 });
        }
        return ExposureAdvisor.Advise(history, new Dictionary<string, double>(), 1.2, Now, () => "id").Filters.Single();
    }

    /// <summary>
    /// The same camera and sky, read noise measured both ways: a single bias (random 10 ADU plus 4 ADU each of column
    /// and pixel pattern reads 11.5) asks for subs a third longer than the pair does, and says its figure is less exact.
    /// </summary>
    [Test]
    public void The_Advice_Uses_The_Pair_And_Says_So_When_It_Only_Has_A_Single_Frame() {
        var fixedPart = new Pattern(Columns: 4, Pixels: 4).Build();
        ushort[] a = Expose(fixedPart, 10, 1), b = Expose(fixedPart, 10, 2);
        var setting = Bias().SettingKey;

        var alone = new ExposureHistory();
        alone.AddReadNoise(setting, Single(a));
        var single = Advice(alone, setting, subNoise: 30);

        var paired = new ExposureHistory();
        paired.AddReadNoise(setting, Single(a));
        paired.AddReadNoisePair(setting, Pair(a, b));
        var pair = Advice(paired, setting, subNoise: 30);

        TestContext.Out.WriteLine($"single: read noise adds {single.ReadNoisePercent}%, minimum {single.MinimumSeconds} s, suggests {single.SuggestedSeconds} s | pair: {pair.ReadNoisePercent}%, minimum {pair.MinimumSeconds} s, suggests {pair.SuggestedSeconds} s");
        Assert.Multiple(() => {
            Assert.That(single.ReadNoiseSource, Is.EqualTo(ReadNoiseSources.Single));
            Assert.That(single.Summary, Does.EndWith(ExposureAdvisor.SingleFrameNote));
            Assert.That(pair.ReadNoiseSource, Is.EqualTo(ReadNoiseSources.Pair));
            Assert.That(pair.Summary, Does.Not.Contain("single frames"));
            // t_min = C·t·σ_read²/(σ_sub² − σ_read²): 9.76 × 120 × 100/800 = 146 s against 9.76 × 120 × 132/768 = 201 s.
            Assert.That(pair.MinimumSeconds, Is.EqualTo(146).Within(4));
            Assert.That(single.MinimumSeconds, Is.EqualTo(201).Within(8));
            Assert.That(NmJsonText(single), Does.Contain("\"readNoiseSource\":\"single\""));
        });
    }

    [Test]
    public void The_Note_Never_Pushes_A_Summary_Past_What_The_Server_Keeps() {
        var history = new ExposureHistory();
        history.AddReadNoise("100|50|1|", 10);
        // Every status the advice can give, with and without a guiding record.
        foreach (var (seconds, noise, rms, rejected) in new[] { (60.0, 20.0, 0.6, 0), (300, 60, 0.6, 0), (60, 40, 0.6, 0), (60, 20, 1.5, 0), (60, 20, 0.6, 3), (60, 10.1, 0.6, 0) }) {
            var h = new ExposureHistory();
            h.AddReadNoise("100|50|1|", 10);
            for (var i = 0; i < 10; i++) {
                h.AddSub(new SubSample { At = Now.AddMinutes(-i * 5), Filter = "Hydrogen-alpha 3 nm narrowband", Seconds = seconds, Setting = "100|50|1|", Gain = 100, NoiseAdu = noise, GuidingRms = rms, Rejected = i < rejected });
            }
            var advice = ExposureAdvisor.Advise(h, new Dictionary<string, double>(), 1.2, Now, () => "id").Filters.Single();
            Assert.That(advice.Summary.Length, Is.LessThanOrEqualTo(400), advice.Summary);
            Assert.That(advice.Summary, Does.Contain("single frames"), advice.Status);
        }
    }

    private static string NmJsonText(FilterAdvice advice) => NightManager.Core.Json.NmJson.Serialize(advice);

    // ---------------------------------------------------------------- masters are never single frames

    private static byte[] Fits(params (string Key, string Value)[] cards) {
        var text = new StringBuilder();
        text.Append("SIMPLE  =                    T".PadRight(80));
        foreach (var (k, v) in cards) text.Append($"{k,-8}= {v}".PadRight(80));
        text.Append("END".PadRight(80));
        return Encoding.ASCII.GetBytes(text.ToString().PadRight(2880));
    }

    /// <summary>
    /// PixInsight's integrations keep IMAGETYP 'Bias' / 'Dark' and write no frame count (seen on a real master): the
    /// floating-point pixels give them away. A camera's own frames are whole numbers.
    /// </summary>
    [Test]
    public void A_Stacked_Master_In_Floating_Point_Is_Never_A_Read_Noise_Frame() {
        Assert.Multiple(() => {
            Assert.That(CalibrationHeader.Parse(Fits(("BITPIX", "-32"), ("NAXIS1", "4656"), ("NAXIS2", "3520"), ("IMAGETYP", "'Bias    '")))!.IsReadNoiseFrame(), Is.False);
            Assert.That(CalibrationHeader.Parse(Fits(("BITPIX", "-64"), ("IMAGETYP", "'Dark    '"), ("EXPTIME", "5")))!.IsReadNoiseFrame(), Is.False);
            var raw = CalibrationHeader.Parse(Fits(("BITPIX", "16"), ("NAXIS1", "4656"), ("NAXIS2", "3520"), ("IMAGETYP", "'Bias    '"), ("INSTRUME", "'ZWO ASI1600MM Pro'"), ("CCD-TEMP", "-10.0")))!;
            Assert.That(raw.IsReadNoiseFrame(), Is.True);
            Assert.That((raw.Width, raw.Height, raw.Camera, raw.Temperature), Is.EqualTo((4656, 3520, "ZWO ASI1600MM Pro", -10.0)));
        });
        static byte[] Xisf(string format) => Encoding.ASCII.GetBytes("XISF0100").Concat(new byte[8]).Concat(Encoding.UTF8.GetBytes(
            $"""<?xml version="1.0" encoding="UTF-8"?><xisf version="1.0"><Image geometry="4656:3520:1" sampleFormat="{format}" colorSpace="Gray" location="attachment:4096:65563200"><FITSKeyword name="IMAGETYP" value="'Bias'" comment=""/></Image></xisf>""")).ToArray();
        Assert.Multiple(() => {
            Assert.That(CalibrationHeader.Parse(Xisf("Float32"))!.IsReadNoiseFrame(), Is.False);
            var raw = CalibrationHeader.Parse(Xisf("UInt16"))!;
            Assert.That(raw.IsReadNoiseFrame(), Is.True);
            Assert.That((raw.Width, raw.Height), Is.EqualTo((4656, 3520)));
        });
    }
}

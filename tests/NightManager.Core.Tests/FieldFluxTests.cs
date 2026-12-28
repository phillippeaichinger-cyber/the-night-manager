using NightManager.Core.Analysis;
using NightManager.Core.Analysis.Optics;
using NightManager.Core.Contracts;
using NightManager.Core.Json;

namespace NightManager.Core.Tests;

/// <summary>Star brightness that follows the same stars from sub to sub (<see cref="FieldFlux"/>), for transparency.</summary>
public class FieldFluxTests {
    private const int W = 4656, H = 3520;
    private const double Saturation = 65535 * 0.85;

    /// <summary>A field of stars: bright ones near saturation, a well-exposed middle, a faint tail.</summary>
    private static List<MeasuredStar> Field(int seed = 1, int count = 400) {
        var random = new Random(seed);
        var stars = new List<MeasuredStar>();
        for (var i = 0; i < count; i++) {
            var flux = 4000 * Math.Pow(10, random.NextDouble() * 2.3);
            stars.Add(new MeasuredStar(40 + random.NextDouble() * (W - 80), 40 + random.NextDouble() * (H - 80), flux, flux * 0.1, flux / 1500, 0.3 + 0.2 * random.NextDouble(), 0));
        }
        return stars;
    }

    /// <summary>The same field in another sub: dimmer or brighter, shifted, turned half round, the faint end lost, every flux a little noisy.</summary>
    private static List<MeasuredStar> Again(List<MeasuredStar> field, double brightness, double dx = 0, double dy = 0, bool flipped = false, double lostBelowSnr = 5, int seed = 7, double blur = 1) {
        var random = new Random(seed);
        var stars = new List<MeasuredStar>();
        foreach (var s in field) {
            var flux = s.ApertureFlux * brightness * (1 + 0.03 * (random.NextDouble() - 0.5));
            var snr = s.Snr * brightness;
            var peak = s.Peak * brightness / (blur * blur);
            if (snr < lostBelowSnr || peak >= Saturation) continue;
            double x = s.X + dx, y = s.Y + dy;
            if (flipped) { x = W - 1 - x; y = H - 1 - y; }
            if (x < 30 || y < 30 || x > W - 30 || y > H - 30) continue;
            stars.Add(new MeasuredStar(x, y, flux, peak, snr, s.Eccentricity, 0));
        }
        return stars;
    }

    private static FieldReference List(List<MeasuredStar> field) => FieldFlux.Build(field, W, H, "m 31|l|300|1x1|100|50", DateTimeOffset.UnixEpoch, Saturation)!;

    [Test]
    public void The_List_Holds_Well_Exposed_Stars_And_Reads_One_Against_Its_Own_Sub() {
        var field = Field();
        var list = List(field);
        Assert.That(list.Stars, Has.Count.EqualTo(FieldFlux.ListSize));
        Assert.That(list.Id, Has.Length.EqualTo(8));
        // Nothing near saturation: a sharper night would lose it.
        Assert.That(list.Stars.Max(s => s.Flux) * 0.1, Is.LessThanOrEqualTo(FieldFlux.PeakHeadroom * Saturation));
        var same = FieldFlux.Measure(list, field, W, H)!;
        Assert.That(same.Ratio, Is.EqualTo(1).Within(1e-6));
        Assert.That(same.Flux, Is.EqualTo(list.Scale).Within(0.5));
        Assert.That(same.Stars, Is.EqualTo(FieldFlux.ListSize));
    }

    [TestCase(0.9)]
    [TestCase(0.6)]
    [TestCase(0.35)]
    public void Thin_Cloud_Reads_As_Dimmer_By_The_Right_Amount(double brightness) {
        var field = Field();
        var list = List(field);
        var result = FieldFlux.Measure(list, Again(field, brightness, dx: 11.3, dy: -7.6), W, H)!;
        Assert.That(result.Ratio, Is.EqualTo(brightness).Within(0.03 * brightness));
        Assert.That(result.ReferenceId, Is.EqualTo(list.Id));
    }

    [Test]
    public void A_Dither_A_Recentred_Frame_And_A_Meridian_Flip_Still_Find_The_Field() {
        var field = Field();
        var list = List(field);
        foreach (var (dx, dy, flipped) in new[] { (3.2, -4.1, false), (130.0, -95.0, false), (21.0, 20.5, true), (-28.0, -3.0, true) }) {
            var result = FieldFlux.Measure(list, Again(field, 0.8, dx, dy, flipped), W, H);
            Assert.That(result?.Ratio, Is.EqualTo(0.8).Within(0.03), $"shift {dx},{dy} flipped {flipped}");
            Assert.That(result!.Stars, Is.GreaterThan(60));
        }
    }

    [Test]
    public void A_Flip_That_Leaves_A_Small_Turn_Is_Found_Across_The_Whole_Frame() {
        var field = Field();
        var list = List(field);
        // 0.1° about the centre: 4 px at the corners, as seen on a real night after a flip.
        var turned = Again(field, 1).Select(s => {
            double a = 0.1 * Math.PI / 180, x = s.X - W / 2.0, y = s.Y - H / 2.0;
            return s with { X = W / 2.0 + x * Math.Cos(a) - y * Math.Sin(a) + 12, Y = H / 2.0 + x * Math.Sin(a) + y * Math.Cos(a) - 9 };
        }).ToList();
        var result = FieldFlux.Measure(list, turned, W, H)!;
        Assert.That(result.Ratio, Is.EqualTo(1).Within(0.03));
        Assert.That(result.Stars, Is.GreaterThan(70));
    }

    [Test]
    public void Losing_The_Faint_Stars_Never_Pushes_The_Figure_Up() {
        // The old figure (the median flux of whatever stars a sub shows) rises when cloud hides the faint ones.
        var field = Field();
        var list = List(field);
        var cloudy = Again(field, 0.5, lostBelowSnr: 18);
        var oldClear = StarShape.MedianFlux(field.Select(s => s.ApertureFlux))!.Value;
        var oldCloudy = StarShape.MedianFlux(cloudy.Select(s => s.ApertureFlux))!.Value;
        Assert.That(oldCloudy, Is.GreaterThan(0.9 * oldClear), "the old figure hardly falls, or rises");
        var result = FieldFlux.Measure(list, cloudy, W, H)!;
        Assert.That(result.Ratio, Is.LessThanOrEqualTo(0.52));
        Assert.That(result.Ratio, Is.GreaterThan(0.4));
    }

    [Test]
    public void Blur_And_New_Bright_Stars_Do_Not_Move_It() {
        var field = Field();
        var list = List(field);
        // Soft stars: the ones that saturate when sharp are now measured too, and are brighter than every list star.
        var soft = Again(field, 1, blur: 1.6);
        soft.AddRange(Enumerable.Range(0, 15).Select(i => new MeasuredStar(100 + 250 * i, 1700, 3e6, 30000, 900, 0.3, 0)));
        Assert.That(FieldFlux.Measure(list, soft, W, H)!.Ratio, Is.EqualTo(1).Within(0.03));
    }

    [Test]
    public void Another_Framing_Is_Not_Mistaken_For_The_Field() {
        var list = List(Field(seed: 1));
        Assert.That(FieldFlux.Measure(list, Field(seed: 99), W, H), Is.Null);
        Assert.That(FieldFlux.Measure(list, Field(seed: 1), W / 2, H / 2), Is.Null, "another frame size");
    }

    [Test]
    public void A_Defocused_Or_Sparse_Sub_Makes_No_List() {
        // Defocused: the light is spread, so the brightest pixel holds little of it. Its stars would saturate once sharp.
        var defocused = Field().Select(s => s with { Peak = s.ApertureFlux * 0.006 }).ToList();
        Assert.That(FieldFlux.Build(defocused, W, H, "k", DateTimeOffset.UnixEpoch, Saturation), Is.Null);
        Assert.That(FieldFlux.Build(Field(count: 15), W, H, "k", DateTimeOffset.UnixEpoch, Saturation), Is.Null);
    }

    [Test]
    public void The_Store_Keeps_A_List_Through_Cloud_And_Replaces_It_For_A_New_Framing() {
        var store = new FieldReferenceStore();
        var field = Field();
        var now = DateTimeOffset.UnixEpoch;
        var first = store.Measure("k", field, W, H, now, Saturation)!;
        Assert.That(first.Ratio, Is.EqualTo(1).Within(1e-6));
        Assert.That(store.Dirty, Is.True);
        // Heavy cloud: too few stars to find the list, sub after sub. The list (and so the field's clear level) stays.
        var cloud = Again(field, 0.12, lostBelowSnr: 25);
        for (var i = 0; i < 8; i++) Assert.That(store.Measure("k", cloud, W, H, now, Saturation), Is.Null);
        Assert.That(store.Measure("k", Again(field, 0.9), W, H, now, Saturation)!.ReferenceId, Is.EqualTo(first.ReferenceId));
        // The target re-framed: as many good stars, none where they were. After a few subs, a new list with a new id.
        var moved = Field(seed: 5);
        FieldFluxResult? last = null;
        for (var i = 0; i < 4; i++) last = store.Measure("k", moved, W, H, now, Saturation);
        Assert.That(last, Is.Not.Null);
        Assert.That(last!.ReferenceId, Is.Not.EqualTo(first.ReferenceId));
    }

    [Test]
    public void The_Store_Survives_A_Restart() {
        var folder = Path.Combine(Path.GetTempPath(), "nm-fieldflux-" + Guid.NewGuid().ToString("N"));
        try {
            var path = Path.Combine(folder, "field-stars.json");
            var store = new FieldReferenceStore();
            var field = Field();
            var first = store.Measure("k", field, W, H, DateTimeOffset.UnixEpoch, Saturation)!;
            store.Save(path);
            Assert.That(store.Dirty, Is.False);
            var again = FieldReferenceStore.Load(path);
            Assert.That(again.Count, Is.EqualTo(1));
            var result = again.Measure("k", Again(field, 0.7), W, H, DateTimeOffset.UnixEpoch, Saturation)!;
            Assert.That(result.ReferenceId, Is.EqualTo(first.ReferenceId));
            Assert.That(result.Ratio, Is.EqualTo(0.7).Within(0.03));
            Assert.That(FieldReferenceStore.Load(Path.Combine(folder, "missing.json")).Count, Is.Zero);
        } finally {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void Keys_Keep_Different_Settings_Apart() {
        Assert.That(FieldFlux.Key("M 31", "L", 300, "1x1", 100, 50), Is.EqualTo(FieldFlux.Key(" m 31 ", "l", 300.0, "1x1", 100, 50)));
        Assert.That(FieldFlux.Key("M 31", "L", 300, "1x1", 100, 50), Is.Not.EqualTo(FieldFlux.Key("M 31", "L", 300, "1x1", 200, 50)));
        Assert.That(FieldFlux.Key("M 31", "L", 300, "1x1", 100, 50), Is.Not.EqualTo(FieldFlux.Key("M 31", "L", 180, "1x1", 100, 50)));
    }

    [Test]
    public void The_Frame_Report_Carries_It_And_Older_Reports_Read_As_Before() {
        var item = new FrameItem { Id = "f1", Timestamp = DateTimeOffset.UnixEpoch, FileName = "a.fits", ImageType = "LIGHT" };
        IngestItem with = FrameSnrInputs.WithFieldFlux(item, new FieldFluxResult(123456.74, 0.91234, 77, 80, "ab12cd34"));
        var json = NmJson.Serialize(with);
        Assert.That(json, Does.Contain("\"fieldFlux\":123456.7").And.Contain("\"fieldFluxStars\":77").And.Contain("\"fieldFluxRef\":\"ab12cd34\""));
        // Not measured: nothing is sent, and the report is byte for byte what an older plugin sends.
        IngestItem without = FrameSnrInputs.WithFieldFlux(item, null);
        Assert.That(NmJson.Serialize(without), Is.EqualTo(NmJson.Serialize<IngestItem>(item)));
        Assert.That(NmJson.Serialize(without), Does.Not.Contain("fieldFlux"));
        // A dark never carries one.
        Assert.That(((FrameItem)FrameSnrInputs.WithFieldFlux(item with { ImageType = "DARK" }, new FieldFluxResult(1, 1, 30, 80, "ab12cd34"))).FieldFlux, Is.Null);
        var back = (FrameItem)NmJson.Deserialize<IngestItem>(json)!;
        Assert.That(back.FieldFlux, Is.EqualTo(123456.7));
        Assert.That(back.FieldFluxRef, Is.EqualTo("ab12cd34"));
    }

    /// <summary>A synthetic sub: Gaussian stars at fixed places on a noisy sky. The same seed gives the same field.</summary>
    private static ushort[] Image(int w, int h, double sigma, double brightness, int shiftX = 0, int shiftY = 0, int noiseSeed = 1, double sky = 1000) {
        var noise = new Random(noiseSeed);
        var img = new double[w * h];
        for (var i = 0; i < img.Length; i++) img[i] = sky + (noise.NextDouble() + noise.NextDouble() + noise.NextDouble() - 1.5) * 20;
        var places = new Random(42);
        for (var n = 0; n < 700; n++) {
            double cx = 30 + places.NextDouble() * (w - 60) + shiftX, cy = 30 + places.NextDouble() * (h - 60) + shiftY;
            var flux = 6000 * Math.Pow(10, places.NextDouble() * 1.6) * brightness;
            var amplitude = flux / (2 * Math.PI * sigma * sigma);
            var reach = (int)Math.Ceiling(5 * sigma);
            for (var y = Math.Max(0, (int)cy - reach); y <= Math.Min(h - 1, (int)cy + reach); y++) {
                for (var x = Math.Max(0, (int)cx - reach); x <= Math.Min(w - 1, (int)cx + reach); x++) {
                    img[y * w + x] += amplitude * Math.Exp(-((x - cx) * (x - cx) + (y - cy) * (y - cy)) / (2 * sigma * sigma));
                }
            }
        }
        return img.Select(v => (ushort)Math.Clamp(Math.Round(v), 0, 65535)).ToArray();
    }

    [Test]
    public void On_Pixels_The_Same_Field_Dimmer_Softer_And_Moved_Reads_Right() {
        const int w = 1800, h = 1500;
        var store = new FieldReferenceStore();
        var now = DateTimeOffset.UnixEpoch;
        double Brightness(double sigma, double brightness, int dx = 0, int dy = 0, int seed = 1) {
            var (_, stars) = StarShape.MeasureWithStars(Image(w, h, sigma, brightness, dx, dy, seed), w, h, budget: TimeSpan.FromSeconds(60));
            return store.Measure("k", stars, w, h, now, StarShape.Saturation(16, false))?.Ratio ?? double.NaN;
        }
        Assert.That(Brightness(1.4, 1), Is.EqualTo(1).Within(1e-6), "the sub the list is made from");
        Assert.That(Brightness(1.4, 1, 7, -5, seed: 2), Is.EqualTo(1).Within(0.03), "a dither");
        Assert.That(Brightness(1.4, 0.6, -9, 4, seed: 3), Is.EqualTo(0.6).Within(0.03), "thin cloud");
        // Soft stars (seeing, guiding, focus): the fixed wide aperture keeps their light, so the figure doesn't move.
        Assert.That(Brightness(2.1, 1, 3, 3, seed: 4), Is.EqualTo(1).Within(0.04), "50 % bigger stars");
        Assert.That(Brightness(2.1, 0.75, 3, 3, seed: 5), Is.EqualTo(0.75).Within(0.04), "soft and hazy");
    }
}

using System.Globalization;
using System.Text;
using NightManager.Core.Exposure;

namespace NightManager.Core.Tests;

/// <summary>
/// Read noise on real frames, both ways: every 16-bit FITS under NM_READNOISE_DIR is listed by its header, each
/// read-noise frame (bias, dark flat, dark of 10 s or less) is measured alone (as before this change, and now) and
/// against the next frame of its group (same camera, setting, type, size, temperature within 5 °C). Prints a table;
/// asserts nothing about the camera. Read only. Skipped unless NM_READNOISE_DIR is set.
///
/// NM_READNOISE_SHORT_LIGHTS=1 also takes light frames of 10 s or less (autofocus frames): through a narrowband filter
/// their background is close to a bias, and the single-frame and pair figures see the same sky. NM_READNOISE_LIGHTS=1
/// lists longer lights' noise and level alone (for a real filter-and-sky case), with the whole frame's standard
/// deviation next to it (what NINA reports, and what the server's older SNR model used). Float (stacked master) frames are
/// measured alone, scaled to 16 bits: what is left in a master is mostly the fixed pattern.
/// NM_READNOISE_MAX caps the frames taken per group (default 8).
/// </summary>
public class ReadNoiseRealFrameTests {
    private sealed record Frame(string Path, ImageHeader Header, int Width, int Height, int BitPix, string Filter, double? Temperature, string Camera);

    [Test]
    public void Single_Frames_Against_Pairs() {
        var root = Environment.GetEnvironmentVariable("NM_READNOISE_DIR");
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) Assert.Ignore("NM_READNOISE_DIR not set.");
        var shortLights = Environment.GetEnvironmentVariable("NM_READNOISE_SHORT_LIGHTS") == "1";
        var longLights = Environment.GetEnvironmentVariable("NM_READNOISE_LIGHTS") == "1";
        var max = int.TryParse(Environment.GetEnvironmentVariable("NM_READNOISE_MAX"), out var m) && m > 1 ? m : 8;

        var frames = new List<Frame>();
        foreach (var path in Directory.EnumerateFiles(root!, "*", SearchOption.AllDirectories).Where(p => p.EndsWith(".fits", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".fit", StringComparison.OrdinalIgnoreCase)).Order()) {
            var cards = Cards(path);
            if (CalibrationHeader.Read(path) is not { } header || !cards.TryGetValue("NAXIS1", out var w) || !cards.TryGetValue("NAXIS2", out var h)) continue;
            frames.Add(new Frame(path, header, int.Parse(w), int.Parse(h), int.Parse(cards.GetValueOrDefault("BITPIX", "16")),
                cards.GetValueOrDefault("FILTER", ""), header.Temperature, header.Camera ?? ""));
        }

        var output = new StringBuilder();
        string Name(Frame f) => System.IO.Path.GetRelativePath(root!, f.Path);
        string N(double? v, string format = "0.00") => v is double d ? d.ToString(format, CultureInfo.InvariantCulture) : "-";

        // Stacked masters: what the single-frame estimate makes of the pattern left after averaging.
        foreach (var f in frames.Where(f => f.BitPix < 0)) {
            var pixels = ReadFloatAsTenths(f.Path, f.Width, f.Height);
            var now = BackgroundNoise.Measure(pixels, f.Width, f.Height, bayered: false);
            output.AppendLine($"MASTER | {Name(f)} | read as {f.Header.ImageType} (a read-noise frame: {f.Header.IsReadNoiseFrame()}) | single-frame estimate {N(now?.Noise / 10)} ADU, level {N(now?.Median / 10, "0.0")}");
        }

        var groups = frames.Where(f => f.BitPix == 16)
            .Where(f => f.Header.IsReadNoiseFrame() || f.Header.ImageType == "LIGHT" && (f.Header.ExposureSeconds <= 10 ? shortLights : longLights))
            .GroupBy(f => (f.Camera, f.Header.SettingKey, f.Header.ImageType, Exposure: Math.Round(f.Header.ExposureSeconds ?? 0, 3), f.Width, f.Height, f.Filter,
                Folder: f.Header.ImageType == "LIGHT" ? System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(f.Path)) : ""));
        output.AppendLine("group | n | single before (median [min–max]) | single now | pair | now ÷ pair | level");
        var perFrame = new StringBuilder("frame | level | single before | single now | pair with the next | whole-frame standard deviation\n");
        foreach (var group in groups.OrderBy(g => g.Key.ToString())) {
            var taken = group.Take(max).ToList();
            var pairing = taken[0].Header.IsReadNoiseFrame() || taken[0].Header.ExposureSeconds <= 10;
            List<double> before = [], now = [], pairs = [], levels = [];
            FramePatches? last = null;
            Frame? lastFrame = null;
            foreach (var f in taken) {
                ushort[] pixels;
                try {
                    (_, pixels, _, _) = DualBandRealFrameTests.ReadFits(f.Path);
                } catch (Exception ex) {
                    perFrame.AppendLine($"{Name(f)} | unreadable: {ex.Message}");
                    continue;
                }
                var single = BackgroundNoise.Measure(pixels, f.Width, f.Height, f.Header.Bayered);
                var old = ReadNoiseTests.Before(pixels, f.Width, f.Height, f.Header.Bayered);
                var patches = BackgroundNoise.Sample(pixels, f.Width, f.Height);
                double? pair = pairing && last is not null && patches is not null && lastFrame is not null && f.Header.PairsWith(lastFrame.Header) ? BackgroundNoise.PairNoise(last, patches) : null;
                if (single is { } s) { now.Add(s.Noise); levels.Add(s.Median); }
                if (old is double o) before.Add(o);
                if (pair is double p) pairs.Add(p);
                // What NINA reports as the frame's standard deviation: every pixel, stars and gradients included.
                perFrame.AppendLine($"{Name(f)} | {N(single?.Median, "0.0")} | {N(old)} | {N(single?.Noise)} | {N(pair)} | {N(WholeFrameDeviation(pixels))}");
                (last, lastFrame) = (patches, f);
            }
            string S(List<double> l) => l.Count == 0 ? "-" : $"{N(Median(l))} [{N(l.Min())}–{N(l.Max())}]";
            var ratio = now.Count > 0 && pairs.Count > 0 ? N(Median(now) / Median(pairs), "0.000") : "-";
            var k = group.Key;
            output.AppendLine($"{k.Camera} {k.SettingKey} {k.ImageType} {k.Exposure}s {k.Filter} {k.Width}x{k.Height} {(k.Folder is { Length: > 0 } ? System.IO.Path.GetFileName(k.Folder) : "")} | {taken.Count} of {group.Count()} | {S(before)} | {S(now)} | {S(pairs)} | {ratio} | {S(levels)}");
        }
        TestContext.Out.WriteLine(output.ToString());
        TestContext.Out.WriteLine(perFrame.ToString());
        if (frames.Count == 0) Assert.Ignore("No FITS frames there.");
    }

    private static double WholeFrameDeviation(ushort[] pixels) {
        double sum = 0, squares = 0;
        foreach (var p in pixels) {
            sum += p;
            squares += (double)p * p;
        }
        var mean = sum / pixels.Length;
        return Math.Sqrt(Math.Max(0, squares / pixels.Length - mean * mean));
    }

    private static double Median(List<double> values) {
        var s = values.Order().ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    private static Dictionary<string, string> Cards(string path) {
        var cards = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var stream = File.OpenRead(path);
        var buffer = new byte[Math.Min(stream.Length, 2880 * 12)];
        stream.ReadExactly(buffer);
        for (var offset = 0; offset + 80 <= buffer.Length; offset += 80) {
            var card = Encoding.ASCII.GetString(buffer, offset, 80);
            if (card.StartsWith("END", StringComparison.Ordinal) && card[3..].Trim().Length == 0) break;
            if (card[8] == '=') cards[card[..8].Trim()] = card[10..].Split('/')[0].Trim().Trim('\'').Trim();
        }
        return cards;
    }

    /// <summary>
    /// A 32-bit float FITS (a stacked master) in tenths of a 16-bit ADU, so rounding the average of many frames doesn't
    /// hide what is left in it. Levels above 6,553 ADU clip (hot pixels in a master dark: the robust spread ignores them).
    /// </summary>
    private static ushort[] ReadFloatAsTenths(string path, int width, int height) {
        var bytes = File.ReadAllBytes(path);
        var offset = 0;
        for (var done = false; !done; offset += 2880) {
            for (var i = 0; i < 36 && !done; i++) done = Encoding.ASCII.GetString(bytes, offset + i * 80, 80).StartsWith("END     ", StringComparison.Ordinal);
        }
        var values = new float[width * height];
        var max = 0f;
        for (var i = 0; i < values.Length; i++) {
            values[i] = BitConverter.Int32BitsToSingle((bytes[offset + 4 * i] << 24) | (bytes[offset + 4 * i + 1] << 16) | (bytes[offset + 4 * i + 2] << 8) | bytes[offset + 4 * i + 3]);
            max = Math.Max(max, values[i]);
        }
        // PixInsight keeps masters in 0–1; other stackers in ADU.
        var scale = max <= 1.5 ? 65535.0 : 1.0;
        var pixels = new ushort[values.Length];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (ushort)Math.Clamp(Math.Round(values[i] * scale * 10), 0, 65535);
        return pixels;
    }
}

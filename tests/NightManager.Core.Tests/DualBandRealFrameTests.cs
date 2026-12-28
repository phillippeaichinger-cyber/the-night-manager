using System.Diagnostics;
using System.Globalization;
using System.Text;
using NightManager.Core.Analysis.DualBand;

namespace NightManager.Core.Tests;

/// <summary>
/// Real dual-band subs (ZWO ASI2400MC Pro, 14-bit, RGGB, IDAS NBZ, 600 s), measured per channel and compared with
/// reference measurements of the same subs (a CSV per set next to them). Skipped when the folder isn't on this
/// machine; NM_DUALBAND_DIR points at one. Read only.
/// </summary>
public class DualBandRealFrameTests {
    private const string SetName = "dualband-2026-11-21";

    private static readonly string[] Sets = ["rosette", "sh2-240"];

    /// <summary>
    /// Where the real subs are: NM_DUALBAND_DIR, or the set's folder inside a data folder (nm-data) beside or above the
    /// repository. Null when it isn't on this machine.
    /// </summary>
    internal static string? Folder() {
        if (Environment.GetEnvironmentVariable("NM_DUALBAND_DIR") is { Length: > 0 } env) {
            return Directory.Exists(env) ? env : null;
        }
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent) {
            var data = Path.Combine(dir.FullName, "nm-data");
            if (!Directory.Exists(data)) continue;
            var found = Directory.GetDirectories(data).Select(d => Path.Combine(d, SetName)).Where(Directory.Exists).Order().FirstOrDefault();
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>
    /// The set's reference CSV: round 3 of the reference measurements, the file whose name ends with "3-{set}.csv".
    /// Earlier rounds have other columns and are not compared. With the subs here, there must be exactly one: none or
    /// several fails the test, so it can never pass or be skipped against the wrong file.
    /// </summary>
    private static string ReferenceCsv(string folder, string set) {
        var found = Directory.GetFiles(folder, "*3-" + set + ".csv");
        Assert.That(found, Has.Length.EqualTo(1), $"Expected exactly one reference CSV ending with \"3-{set}.csv\" next to the {set} subs, found {found.Length}");
        return found[0];
    }

    [Test]
    public void Measures_Real_Subs_Like_The_Reference() {
        var folder = Folder();
        if (folder is null) Assert.Ignore("The real dual-band subs are not on this machine.");
        var output = new StringBuilder();
        output.AppendLine("file | ch | background (NM / reference) | noise (NM / reference, Δ%) | SNR weight | score = star SNR | stars | HFR | FWHM | ecc | trusted | ms");
        var checkedAny = false;
        foreach (var sub in Sets) {
            var dir = Path.Combine(folder, sub);
            if (!Directory.Exists(dir)) continue;
            var reference = ReadCsv(ReferenceCsv(folder, sub));
            foreach (var path in Directory.GetFiles(dir, "*.fits").Order()) {
                var (header, pixels, w, h) = ReadFits(path);
                var layout = CfaLayout.FromHeader(header);
                Assert.That(layout, Is.Not.Null, "BAYERPAT");
                var watch = Stopwatch.StartNew();
                var rep = DualBandAnalyzer.Measure(pixels, w, h, layout!, channels: [CfaChannel.R, CfaChannel.G, CfaChannel.B, CfaChannel.Oiii])!;
                var ms = watch.ElapsedMilliseconds;
                // What the plugin measures at runtime: Hα and [O III] only.
                watch.Restart();
                DualBandAnalyzer.Measure(pixels, w, h, layout!);
                var runtimeMs = watch.ElapsedMilliseconds;
                var name = Path.GetFileName(path);
                // For comparison: the plugin's whole-frame star shape (2×2 binned, the same scale as the split planes).
                var whole = NightManager.Core.Analysis.Optics.StarShape.Measure(pixels, w, h, 16, bayered: true, budget: TimeSpan.FromSeconds(30));
                output.AppendLine(Invariant($"{name[..Math.Min(24, name.Length)]} | whole frame (StarShape, sensor px) | FWHM {whole?.Fwhm:0.00} ecc {whole?.Eccentricity:0.000} stars {whole?.Stars}"));
                var row = reference.FirstOrDefault(r => r["file"] == name);
                foreach (var m in rep.Channels) {
                    var c = m.Channel == CfaChannel.Oiii ? "OIII" : m.Channel.ToString();
                    double P(string key) => row is not null && double.TryParse(row[$"{c}_{key}"], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
                    var trusted = m.Channel == CfaChannel.R ? rep.HaTrust.Trusted : m.Channel == CfaChannel.Oiii ? rep.OiiiTrust.Trusted : (bool?)null;
                    var noiseDelta = 100 * (m.Noise / P("noise") - 1);
                    output.AppendLine(Invariant($"{name[..Math.Min(24, name.Length)]} | {c} | {m.Background:0.0} / {P("background"):0.0} | {m.Noise:0.000} / {P("noise"):0.000} ({noiseDelta:+0.0;-0.0}%) | {m.SnrWeight:0.00} / {P("snr_weight"):0.00} | {m.StarSnr:0} / {P("star_snr"):0} | {m.Stars} / {P("stars"):0} | {m.Hfr:0.000} / {P("hfr"):0.000} | {m.Fwhm:0.000} / {P("fwhm"):0.000} | {m.Eccentricity:0.000} / {P("ecc"):0.000} | {trusted} | {ms} (runtime R+OIII {runtimeMs})"));
                    if (row is null) continue;
                    checkedAny = true;
                    // Same split and the same noise and sky definitions: these agree closely.
                    Assert.That(Math.Abs(noiseDelta), Is.LessThan(2), $"{name} {c} noise");
                    Assert.That(m.Background, Is.EqualTo(P("background")).Within(0.002 * P("background")), $"{name} {c} background");
                    Assert.That(m.SnrWeight, Is.EqualTo(P("snr_weight")).Within(0.05 * P("snr_weight")), $"{name} {c} SNR weight");
                    // A different star finder: same ballpark only.
                    Assert.That(m.Fwhm ?? 0, Is.EqualTo(P("fwhm")).Within(0.3 * P("fwhm")), $"{name} {c} FWHM");
                    Assert.That(m.Stars, Is.InRange(0.2 * P("stars"), 1.2 * P("stars")), $"{name} {c} stars");
                }
                Assert.That(rep.HaTrust.Trusted && rep.OiiiTrust.Trusted, $"{name}: {string.Join("; ", rep.HaTrust.Reasons.Concat(rep.OiiiTrust.Reasons))}");
            }
        }
        TestContext.Out.WriteLine(output.ToString());
        if (!checkedAny) Assert.Ignore("No subs with reference results found.");
    }

    private static List<Dictionary<string, string>> ReadCsv(string path) {
        if (!File.Exists(path)) return [];
        var lines = File.ReadAllLines(path);
        var keys = lines[0].Split(',');
        // File names have no commas; the trailing reason columns may be empty.
        return lines.Skip(1).Where(l => l.Length > 0).Select(l => {
            var cells = l.Split(',');
            return keys.Select((k, i) => (k, v: i < cells.Length ? cells[i] : "")).ToDictionary(p => p.k, p => p.v);
        }).ToList();
    }

    /// <summary>A 16-bit FITS primary image (NINA's files: BITPIX 16, BZERO 32768).</summary>
    internal static (Dictionary<string, string> Header, ushort[] Pixels, int W, int H) ReadFits(string path) {
        var bytes = File.ReadAllBytes(path);
        var header = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var offset = 0;
        for (var done = false; !done; offset += 2880) {
            for (var i = 0; i < 36; i++) {
                var card = Encoding.ASCII.GetString(bytes, offset + i * 80, 80);
                if (card.StartsWith("END")) { done = true; break; }
                if (card.Length > 10 && card[8] == '=') header[card[..8].Trim()] = card[10..].Split('/')[0].Trim().Trim('\'').Trim();
            }
        }
        Assert.That(header["BITPIX"], Is.EqualTo("16"));
        int w = int.Parse(header["NAXIS1"]), h = int.Parse(header["NAXIS2"]);
        var bzero = header.TryGetValue("BZERO", out var z) ? double.Parse(z, CultureInfo.InvariantCulture) : 0;
        var pixels = new ushort[w * h];
        for (var i = 0; i < pixels.Length; i++) {
            var raw = (short)((bytes[offset + 2 * i] << 8) | bytes[offset + 2 * i + 1]);
            pixels[i] = (ushort)Math.Clamp(raw + bzero, 0, 65535);
        }
        return (header, pixels, w, h);
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

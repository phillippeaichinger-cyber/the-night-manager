using NightManager.Core.Site;

namespace NightManager.Core.Tests;

public class HorizonTests {
    [Test]
    public void Reads_ninas_documented_example_and_fills_the_gaps() {
        // The example in NINA's docs (Options → General → Astrometry → Custom horizon), one pair per line.
        const string file = "# Az Alt\n0 14\n5 69\n55 77\n90 70\n105 35\n115 10\n120 24\n135 25\n145 30\n205 20\n230 23\n235 14\n240 14\n265 33\n285 33\n350 20\n360 14\n";
        var points = Horizon.Parse(file)!;
        Assert.That(points, Has.Count.EqualTo(17));
        var alt = Horizon.Resample(points);
        Assert.Multiple(() => {
            Assert.That(alt, Has.Length.EqualTo(360));
            Assert.That(alt[0], Is.EqualTo(14));
            Assert.That(alt[90], Is.EqualTo(70));
            Assert.That(alt[100], Is.EqualTo(46.7).Within(0.05), "a third of the way from 70 at 90° to 35 at 105°");
            Assert.That(alt[355], Is.EqualTo(17).Within(0.05), "between 20 at 350° and 14 at 360°");
        });
    }

    [Test]
    public void Wraps_round_north_when_the_file_doesnt_cover_it() {
        var alt = Horizon.Resample(Horizon.Parse("10 20\n350 10")!);
        Assert.That(alt[0], Is.EqualTo(15).Within(0.05), "halfway from 10 at 350° to 20 at 10°");
    }

    [Test]
    public void Fewer_than_two_points_is_no_horizon() {
        Assert.That(Horizon.Parse("# nothing\n90 20\nnot a line"), Is.Null);
    }

    [Test]
    public void The_phones_drawing_round_trips_through_the_command_and_the_file() {
        var tenths = Enumerable.Range(0, 360).Select(az => (az * 7) % 300).ToArray();
        var text = string.Join(",", tenths);
        var args = new Dictionary<string, string>();
        var key = 0;
        while (text.Length > 0) {
            var cut = text.Length <= 200 ? text.Length : text.LastIndexOf(',', 199);
            args[$"a{key++}"] = text[..cut];
            text = cut >= text.Length ? "" : text[(cut + 1)..];
        }
        Assert.That(args.Count, Is.LessThanOrEqualTo(12));

        var alt = Horizon.Decode(args);
        Assert.That(alt[1], Is.EqualTo(0.7));
        var file = Horizon.Write(alt, "Pier 1");
        Assert.That(file, Does.StartWith("# Az Alt\n# Pier 1"));
        Assert.That(file, Does.Contain("\n360 0.0\n"), "360 repeats north");
        Assert.That(Horizon.Resample(Horizon.Parse(file)!), Is.EqualTo(alt));
    }

    [Test]
    public void A_damaged_command_is_refused_plainly() {
        var ex = Assert.Throws<InvalidOperationException>(() => Horizon.Decode(new Dictionary<string, string> { ["a0"] = "10,20,30" }));
        Assert.That(ex!.Message, Does.Contain("3 of its 360"));
    }

    [Test]
    public void File_names_are_safe_for_windows() {
        Assert.That(Horizon.FileName("Pier 1: west/trees", "rig"), Is.EqualTo("NightManager - Pier 1- west-trees.hrz"));
        Assert.That(Horizon.FileName("  ", "Rig B"), Is.EqualTo("NightManager - Rig B.hrz"));
    }
}

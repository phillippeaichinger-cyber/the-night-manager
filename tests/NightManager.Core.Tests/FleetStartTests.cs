using NightManager.Core.Contracts;
using NightManager.Core.Exposure;
using NightManager.Core.Focus;
using NightManager.Core.Json;
using NightManager.Core.Scheduler;
using NUnit.Framework;

namespace NightManager.Core.Tests;

/// <summary>
/// Starting values from rigs like this one (docs/FLEET.md): used only where the rig has nothing of its own, always
/// said to be other rigs', and never passed off as this rig's measurement.
/// </summary>
[TestFixture]
public class FleetStartTests {
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 22, 0, 0, TimeSpan.Zero);
    private const string Setting = "100|50|1|";

    private static readonly FleetReadNoise Typical = new() {
        Camera = "ZWO ASI2600MM",
        Settings = [new FleetReadNoiseSetting { Gain = 100, Bin = 1, Readout = "", Adu = 10 }, new FleetReadNoiseSetting { Gain = 0, Bin = 1, Readout = "", Adu = 25 }],
    };

    private static ExposureHistory Subs(string setting = Setting, double noise = 30) {
        var history = new ExposureHistory();
        for (var i = 0; i < 10; i++) {
            history.AddSub(new SubSample { At = Now.AddMinutes(-i * 5), Filter = "Ha", Seconds = 120, Setting = setting, Gain = 100, NoiseAdu = noise, GuidingRms = 0.6 });
        }
        return history;
    }

    private static FilterAdvice Advise(ExposureHistory history, FleetReadNoise? typical) =>
        ExposureAdvisor.Advise(history, new Dictionary<string, double>(), 1.2, Now, () => "id", typical: typical).Filters.Single();

    [Test]
    public void Without_Bias_Frames_The_Advice_Uses_The_Cameras_Typical_Read_Noise_And_Says_So() {
        var none = Advise(Subs(), null);
        Assert.That(none.Status, Is.EqualTo(SubLengthStatus.NeedsCalibration));
        Assert.That(none.ReadNoiseSource, Is.Null);

        var advice = Advise(Subs(), Typical);
        Assert.Multiple(() => {
            Assert.That(advice.Status, Is.Not.EqualTo(SubLengthStatus.NeedsCalibration));
            Assert.That(advice.ReadNoiseSource, Is.EqualTo(ReadNoiseSources.Typical));
            // The same sum as a measured 10 ADU: 9.76 × 120 × 100 / 800 = 146 s.
            Assert.That(advice.MinimumSeconds, Is.EqualTo(146).Within(4));
            Assert.That(advice.Summary, Does.Contain("typical for your camera (ZWO ASI2600MM, from other rigs)"));
            Assert.That(advice.Summary, Does.Contain("not measured on yours"));
            Assert.That(advice.Summary, Does.Contain("Take 3 bias frames at gain 100, offset 50, bin 1"));
            Assert.That(advice.Summary.Length, Is.LessThanOrEqualTo(400));
            Assert.That(NmJson.Serialize(advice), Does.Contain("\"readNoiseSource\":\"typical\""));
        });
    }

    [Test]
    public void The_Rigs_Own_Measurement_Replaces_The_Typical_One_At_Once() {
        var history = Subs();
        history.AddReadNoise(Setting, 12);
        var single = Advise(history, Typical);
        Assert.That(single.ReadNoiseSource, Is.EqualTo(ReadNoiseSources.Single));
        Assert.That(single.Summary, Does.Not.Contain("typical for your camera"));

        history.AddReadNoisePair(Setting, 11);
        var pair = Advise(history, Typical);
        Assert.That(pair.ReadNoiseSource, Is.EqualTo(ReadNoiseSources.Pair));
        Assert.That(pair.Summary, Does.Not.Contain("other rigs"));
    }

    [Test]
    public void The_Typical_Figure_Never_Enters_The_Rigs_Own_History() {
        var history = Subs();
        Advise(history, Typical);
        // What the frame reports send as this rig's read noise (and so what the fleet tables are built from) stays empty.
        Assert.That(history.ReadNoiseFor(Setting), Is.Null);
        Assert.That(history.ReadNoiseSourceFor(Setting), Is.Null);
        Assert.That(history.ReadNoise, Is.Empty);
        Assert.That(history.ReadNoisePairs, Is.Empty);
    }

    [Test]
    public void Only_The_Same_Gain_Binning_And_Readout_Mode_Count() {
        Assert.Multiple(() => {
            Assert.That(Typical.For("100|50|1|"), Is.EqualTo(10));
            Assert.That(Typical.For("100|12|1|"), Is.EqualTo(10), "offset doesn't move read noise");
            Assert.That(Typical.For("120|50|1|"), Is.Null, "never a neighbouring gain's");
            Assert.That(Typical.For("100|50|2|"), Is.Null);
            Assert.That(Typical.For("-|-|1|"), Is.Null);
            Assert.That(Typical.For("100|50|1|High Gain Mode"), Is.EqualTo(10), "a table without modes speaks for all of them");
        });
        var modes = new FleetReadNoise { Settings = [new FleetReadNoiseSetting { Gain = 56, Bin = 1, Readout = "high gain mode", Adu = 4 }, new FleetReadNoiseSetting { Gain = 56, Bin = 1, Readout = "photographic", Adu = 9 }] };
        Assert.That(modes.For("56|10|1|High Gain Mode"), Is.EqualTo(4));
        Assert.That(modes.For("56|10|1|Photographic"), Is.EqualTo(9));
        Assert.That(modes.For("56|10|1|Extend Fullwell"), Is.Null);
        Assert.That(Advise(Subs("120|50|1|"), Typical).Status, Is.EqualTo(SubLengthStatus.NeedsCalibration));
    }

    [Test]
    public void The_Servers_Answer_Is_Read() {
        const string json = """{"fleet":{"v":1,"readNoise":{"camera":"ZWO ASI2600MM","settings":[{"gain":100,"bin":1,"readout":"","adu":3.52}]},"focus":{"scope":"Sky-Watcher Esprit 100","focuser":"ZWO EAF","stepsPerDegree":14,"toleranceSteps":32}}}""";
        var answer = NmJson.Deserialize<IngestResponse>(json)!;
        Assert.That(answer.Fleet!.ReadNoise!.For("100|50|1|"), Is.EqualTo(3.52));
        Assert.That(answer.Fleet.Focus!.StepsPerDegree, Is.EqualTo(14));
        Assert.That(NmJson.Deserialize<IngestResponse>("{}")!.Fleet, Is.Null);
        Assert.That(NmJson.Deserialize<IngestResponse>("""{"fleet":null}""")!.Fleet, Is.Null);
    }

    [Test]
    public void The_Focus_Coachs_First_Week_Says_What_Scopes_Like_This_Usually_Do() {
        var typical = new FleetFocus { Scope = "Sky-Watcher Esprit 100", Focuser = "ZWO EAF", StepsPerDegree = 14, ToleranceSteps = 32 };
        var first = FocusCoach.Assess([], Now, () => "id", typical);
        Assert.Multiple(() => {
            Assert.That(first.Status, Is.EqualTo(FocusAdviceStatus.Learning));
            Assert.That(first.Messages, Has.Count.EqualTo(2));
            Assert.That(first.Messages[0], Does.StartWith("Learning your focuser."));
            Assert.That(first.Messages[1], Is.EqualTo("Typical for your scope (Sky-Watcher Esprit 100 with ZWO EAF, from other rigs, not measured on yours): focus moves about 14 steps per °C and stars start to swell after about 32 steps, so refocus about every 2.2 °C of cooling. A first guide only: your own figures replace it once the coach has learnt your focuser."));
            Assert.That(first.Messages[1].Length, Is.LessThanOrEqualTo(400));
            // The item's own figures stay empty: the server's fleet tables take only a ready coach's numbers.
            Assert.That(first.Coefficient, Is.Null);
            Assert.That(first.ToleranceSteps, Is.Null);
            Assert.That(first.RefocusDegrees, Is.Null);
        });
        Assert.That(FocusCoach.Assess([], Now, () => "id").Messages, Has.Count.EqualTo(1));
        Assert.That(FocusCoach.Typical(new FleetFocus { Scope = "X" }), Is.Null);
        Assert.That(FocusCoach.Typical(new FleetFocus { StepsPerDegree = -9.5 }), Does.Contain("focus moves about 9.5 steps per °C").And.Contain("your telescope"));
    }

    [Test]
    public void Target_Schedulers_Grades_Go_Out_As_Offsets_And_Letters() {
        var start = new DateTimeOffset(2026, 11, 28, 19, 0, 0, TimeSpan.Zero);
        var end = start.AddHours(8);
        var s = start.ToUnixTimeSeconds();
        var grades = SchedulerGrades.Build([(s + 900, 2), (s + 300, 1), (s + 600, 0), (s - 5000, 1), (s + 40 * 3600, 1), (s + 1200, 7)], start, end)!;
        Assert.That(grades.T, Is.EqualTo(new[] { 300, 600, 900 }));
        Assert.That(grades.V, Is.EqualTo("apr"));
        Assert.That(NmJson.Serialize(grades), Is.EqualTo("""{"t":[300,600,900],"v":"apr"}"""));
        // Nothing graded yet (Target Scheduler's delayed grading): nothing is sent.
        Assert.That(SchedulerGrades.Build([(s + 300, 0), (s + 600, 0)], start, end), Is.Null);
        Assert.That(SchedulerGrades.Build([], start, end), Is.Null);
    }
}

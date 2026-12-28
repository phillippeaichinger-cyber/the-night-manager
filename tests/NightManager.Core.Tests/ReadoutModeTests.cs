using NightManager.Core.Cameras;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Readiness;

namespace NightManager.Core.Tests;

/// <summary>Camera readout modes (any make, e.g. a QHY600's), the phone's test shots in them, and the readiness check.</summary>
public class ReadoutModeTests {
    // What a QHY600's native driver might list; the code never knows these names in advance.
    private static readonly string[] Qhy = ["Photographic DSO", "High Gain Mode", "Extended Fullwell Mode", "Extended Fullwell 2CMS"];

    // MARK: Reporting the modes

    [Test]
    public void Reports_Every_Mode_And_Names_The_Current_Ones() {
        var r = ReadoutModes.Describe(Qhy, current: 1, snapshot: 0, sequence: 1);
        Assert.Multiple(() => {
            Assert.That(r.Modes, Is.EqualTo(Qhy));
            Assert.That(r.Current, Is.EqualTo("High Gain Mode"));
            Assert.That(r.Snapshot, Is.EqualTo("Photographic DSO"));
            Assert.That(r.Sequence, Is.EqualTo("High Gain Mode"));
        });
    }

    [Test]
    public void A_One_Mode_Camera_Lists_Its_Mode_But_Offers_No_Choice() {
        var r = ReadoutModes.Describe(["Default"], 0, 0, 0);
        Assert.Multiple(() => {
            Assert.That(r.Modes, Is.EqualTo(new[] { "Default" }));
            Assert.That(r.Current, Is.Null);
            Assert.That(r.Sequence, Is.Null);
            Assert.That(ReadoutModes.HasChoice(r.Modes), Is.False);
        });
        Assert.That(ReadoutModes.Describe(null, 0, 0, 0).Modes, Is.Null);
        Assert.That(ReadoutModes.Describe([], 0, 0, 0).Modes, Is.Null);
    }

    [Test]
    public void Blank_Names_Keep_Their_Number_And_Bad_Indexes_Name_Nothing() {
        var r = ReadoutModes.Describe(["Normal", " ", "Fast "], current: 7, snapshot: -1, sequence: 2);
        Assert.Multiple(() => {
            Assert.That(r.Modes, Is.EqualTo(new[] { "Normal", "Mode 1", "Fast" }));
            Assert.That(r.Current, Is.Null);
            Assert.That(r.Snapshot, Is.Null);
            Assert.That(r.Sequence, Is.EqualTo("Fast"));
        });
    }

    [Test]
    public void The_Rig_State_Carries_The_List_And_Limits() {
        var json = NmJson.Serialize(new CameraState {
            Connected = true, ReadoutMode = "High Gain Mode", ReadoutModes = Qhy, SequenceReadoutMode = "Photographic DSO",
            SnapshotReadoutMode = "High Gain Mode", BroadbandReadoutMode = "Photographic DSO", GainMin = 0, GainMax = 200, OffsetMin = 0, OffsetMax = 255, MaxBin = 4,
        });
        Assert.Multiple(() => {
            Assert.That(json, Does.Contain("\"readoutModes\":[\"Photographic DSO\",\"High Gain Mode\""));
            Assert.That(json, Does.Contain("\"sequenceReadoutMode\":\"Photographic DSO\""));
            Assert.That(json, Does.Contain("\"broadbandReadoutMode\":\"Photographic DSO\""));
            Assert.That(json, Does.Contain("\"gainMax\":200"));
            Assert.That(json, Does.Contain("\"maxBin\":4"));
        });
    }

    // MARK: Test shots

    [Test]
    public void A_Shot_In_Another_Mode_Sets_It_And_Puts_The_Old_One_Back() {
        var plan = ShotReadout.Plan(Qhy, "high gain mode", currentSnapshotMode: 0);
        Assert.Multiple(() => {
            Assert.That(plan.Set, Is.EqualTo((short)1));
            Assert.That(plan.Restore, Is.EqualTo((short)0));
            Assert.That(plan.Name, Is.EqualTo("High Gain Mode"));
        });
    }

    [Test]
    public void A_Shot_In_The_Mode_Already_Set_Changes_Nothing() {
        var plan = ShotReadout.Plan(Qhy, "Photographic DSO", currentSnapshotMode: 0);
        Assert.Multiple(() => {
            Assert.That(plan.Set, Is.Null);
            Assert.That(plan.Restore, Is.Null);
            Assert.That(plan.Name, Is.EqualTo("Photographic DSO"));
        });
        Assert.That(ShotReadout.Plan(Qhy, null, 2), Is.EqualTo(ShotReadout.None));
        // One mode only: nothing to choose, nothing to change.
        Assert.That(ShotReadout.Plan(["Default"], "High Gain Mode", 0), Is.EqualTo(ShotReadout.None));
    }

    [Test]
    public void A_Mode_The_Camera_Does_Not_Have_Is_Refused_With_Its_Own_List() {
        var ex = Assert.Throws<InvalidOperationException>(() => ShotReadout.Plan(Qhy, "Turbo", 0));
        Assert.That(ex!.Message, Does.Contain("no readout mode \"Turbo\"").And.Contain("Photographic DSO, High Gain Mode"));
    }

    [Test]
    public void Gain_And_Offset_Follow_The_Cameras_Own_Range() {
        Assert.Multiple(() => {
            Assert.That(ShotLimits.Within(null, true, 0, 200, "gain"), Is.Null);
            Assert.That(ShotLimits.Within(56.4, true, 0, 200, "gain"), Is.EqualTo(56));
            // A QHY600 goes to 200; a ZWO range would have been wrong for it either way.
            Assert.That(ShotLimits.Within(200, true, 0, 200, "gain"), Is.EqualTo(200));
            Assert.That(ShotLimits.Range(true, 0, 200), Is.EqualTo((0, 200)));
            Assert.That(ShotLimits.Range(true, 0, 0), Is.Null);
            Assert.That(ShotLimits.Range(false, 0, 200), Is.Null);
        });
        Assert.That(Assert.Throws<InvalidOperationException>(() => ShotLimits.Within(300, true, 0, 200, "gain"))!.Message, Does.Contain("Gain 300 is outside this camera's range (0–200)"));
        Assert.That(Assert.Throws<InvalidOperationException>(() => ShotLimits.Within(10, false, 0, 0, "offset"))!.Message, Does.Contain("offset can't be set"));
    }

    // MARK: Filters

    [TestCase(null), TestCase("L"), TestCase("Lum"), TestCase("Luminance"), TestCase("R"), TestCase("G"), TestCase("B"), TestCase("Red"),
     TestCase("Antlia L"), TestCase("Baader R CMOS"), TestCase("L-Pro"), TestCase("UV/IR Cut"), TestCase("No filter"), TestCase("Clear")]
    public void Broadband_Filters(string? name) => Assert.That(ReadoutModes.Band(name), Is.EqualTo(FilterBand.Broadband));

    [TestCase("Ha"), TestCase("Hα"), TestCase("H-alpha"), TestCase("Ha 3nm"), TestCase("OIII"), TestCase("[OIII]"), TestCase("O3"), TestCase("SII 6.5nm"),
     TestCase("S2"), TestCase("L-eXtreme"), TestCase("L-eNhance"), TestCase("Dual band"), TestCase("Optolong L-Ultimate"), TestCase("NBZ")]
    public void Narrowband_Filters(string name) => Assert.That(ReadoutModes.Band(name), Is.EqualTo(FilterBand.Narrowband));

    [TestCase("Slot 7"), TestCase("Dark")]
    public void Unknown_Filters_Are_Not_Guessed(string name) => Assert.That(ReadoutModes.Band(name), Is.EqualTo(FilterBand.Unknown));

    // MARK: The readiness check

    private static ReadoutCheckInput Input(string sequenceMode, string? broadband = "Photographic DSO", string? narrowband = "High Gain Mode", params ReadoutPlanTarget[] tonight) => new() {
        Modes = Qhy, SequenceMode = sequenceMode, Broadband = broadband, Narrowband = narrowband, Tonight = tonight, HasFilterWheel = true,
    };

    [Test]
    public void Warns_When_The_First_Target_Wants_Another_Mode() {
        var items = ReadoutCheck.Evaluate(Input("High Gain Mode", tonight: [new("M31", ["L", "R", "G", "B"]), new("NGC 7000", ["Ha"])]));
        var item = items.Single(i => i.Key == ReadoutCheck.Key);
        Assert.Multiple(() => {
            Assert.That(item.Status, Is.EqualTo(ReadinessStatus.Warning));
            Assert.That(item.Title, Is.EqualTo("Camera is in High Gain Mode mode; your broadband preference is Photographic DSO (first target M31, L)"));
            Assert.That(item.Detail, Does.Contain("never changes it"));
            // NGC 7000 is narrowband and High Gain is what's set: nothing more to say.
            Assert.That(items.Any(i => i.Key == ReadoutCheck.Key + ".later"), Is.False);
        });
    }

    [Test]
    public void All_Is_Well_When_The_Mode_Matches_And_Later_Targets_Get_A_Tip() {
        var items = ReadoutCheck.Evaluate(Input("Photographic DSO", tonight: [new("M31", ["L"]), new("NGC 7000", ["Ha", "OIII"])]));
        Assert.Multiple(() => {
            Assert.That(items.Single(i => i.Key == ReadoutCheck.Key).Status, Is.EqualTo(ReadinessStatus.Ok));
            Assert.That(items.Single(i => i.Key == ReadoutCheck.Key).Title, Is.EqualTo("Camera in Photographic DSO mode, as you prefer for broadband"));
            var later = items.Single(i => i.Key == ReadoutCheck.Key + ".later");
            Assert.That(later.Status, Is.EqualTo(ReadinessStatus.Tip));
            Assert.That(later.Title, Is.EqualTo("Later tonight NGC 7000 (Ha) is narrowband: your preference there is High Gain Mode"));
        });
    }

    [Test]
    public void Uses_The_First_Filter_With_A_Preference() {
        // Only a narrowband preference: the L target is skipped, the first Ha decides.
        var items = ReadoutCheck.Evaluate(Input("Photographic DSO", broadband: null, tonight: [new("M31", ["L"]), new("IC 1396", ["Slot 7", "Ha"])]));
        Assert.That(items.Single().Title, Is.EqualTo("Camera is in Photographic DSO mode; your narrowband preference is High Gain Mode (first target IC 1396, Ha)"));
    }

    [Test]
    public void Without_A_Plan_The_Filter_In_The_Wheel_Decides() {
        var items = ReadoutCheck.Evaluate(Input("Photographic DSO") with { CurrentFilter = "Ha" });
        Assert.That(items.Single().Title, Is.EqualTo("Camera is in Photographic DSO mode; your narrowband preference is High Gain Mode (filter Ha)"));
        // A colour camera without a wheel is broadband.
        var osc = ReadoutCheck.Evaluate(Input("High Gain Mode") with { HasFilterWheel = false, Tonight = [new("M42", [null])] });
        Assert.That(osc.Single().Title, Is.EqualTo("Camera is in High Gain Mode mode; your broadband preference is Photographic DSO (first target M42, no filter)"));
        // A wheel whose filter isn't known, and no plan: nothing to compare.
        Assert.That(ReadoutCheck.Evaluate(Input("High Gain Mode")), Is.Empty);
    }

    [Test]
    public void Quiet_Without_Preferences_Or_A_Choice_Of_Modes() {
        Assert.That(ReadoutCheck.Evaluate(Input("High Gain Mode", broadband: null, narrowband: null, tonight: [new("M31", ["L"])])), Is.Empty);
        Assert.That(ReadoutCheck.Evaluate(Input("Default", tonight: [new("M31", ["L"])]) with { Modes = ["Default"] }), Is.Empty);
        // NINA's mode for sequences unknown: nothing to say.
        Assert.That(ReadoutCheck.Evaluate(Input(null!, tonight: [new("M31", ["L"])])), Is.Empty);
    }

    [Test]
    public void A_Preference_The_Camera_No_Longer_Has_Is_A_Tip_Not_A_Warning() {
        var items = ReadoutCheck.Evaluate(Input("High Gain Mode", broadband: "Low Noise", narrowband: null, tonight: [new("M31", ["L"])]));
        Assert.That(items.Single().Status, Is.EqualTo(ReadinessStatus.Tip));
        Assert.That(items.Single().Title, Does.Contain("\"Low Noise\" isn't one of this camera's modes"));
    }

    [Test]
    public void The_Readiness_Report_Counts_It_As_A_Thing_To_Look_At() {
        var report = ReadinessCheck.Evaluate(new ReadinessInput {
            Phase = ReadinessPhases.BeforeDark, Now = DateTimeOffset.UtcNow,
            Connected = new HashSet<string> { "camera", "filterWheel" }, SequenceLoaded = true, SequenceRunning = true,
            Readout = Input("High Gain Mode", tonight: [new("M31", ["L"])]),
        });
        Assert.Multiple(() => {
            Assert.That(report.Status, Is.EqualTo(ReadinessStatus.Warning));
            Assert.That(report.Headline, Is.EqualTo("Ready, with 1 thing to look at"));
            Assert.That(report.Items[0].Key, Is.EqualTo(ReadoutCheck.Key));
        });
    }

    [Test]
    public void Setting_Preferences_Is_Always_Allowed_It_Only_Stores_Them() {
        Assert.That(CommandTypes.All, Does.Contain(CommandTypes.SetReadoutModes));
        Assert.That(CommandProcessor.AlwaysAllowed, Does.Contain(CommandTypes.SetReadoutModes));
    }
}

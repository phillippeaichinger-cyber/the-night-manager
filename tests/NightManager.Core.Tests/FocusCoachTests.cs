using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Focus;

namespace NightManager.Core.Tests;

public class FocusCoachTests {
    private static readonly DateTimeOffset Now = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Nights of runs cooling from 14 °C to 9 °C, focus moving 9 steps per °C, Hα 20 steps from OIII.</summary>
    private static List<FocusRun> Season(int nights, double shiftLastTwo = 0) {
        var runs = new List<FocusRun>();
        for (var n = 0; n < nights; n++) {
            for (var k = 0; k < 6; k++) {
                var t = 14 - k;
                var filter = k % 3 == 0 ? "Ha" : "OIII";
                var shift = n >= nights - 2 ? shiftLastTwo : 0;
                runs.Add(new FocusRun { At = Now.AddDays(-nights + n).AddHours(9 + k).ToUnixTimeSeconds(), Filter = filter, Temperature = t,
                    Position = 12000 - 9 * t + (filter == "Ha" ? 20 : 0) + (n % 2 == 0 ? 2 : -2) + shift, Hfr = 1.5, ToleranceSteps = 18 });
            }
        }
        return runs;
    }

    [Test]
    public void It_Learns_Before_It_Advises() {
        var advice = FocusCoach.Assess(Season(3), Now, () => "id");
        Assert.Multiple(() => {
            Assert.That(advice.Status, Is.EqualTo(FocusAdviceStatus.Learning));
            Assert.That(advice.Coefficient, Is.Null);
            Assert.That(advice.Messages.Single(), Does.Contain("4 more nights"));
            Assert.That(advice.Progress, Is.EqualTo(3 / 7.0).Within(0.01));
        });
    }

    [Test]
    public void From_A_Week_It_Gives_The_Coefficient_Offsets_And_Refocus_Interval() {
        var advice = FocusCoach.Assess(Season(8), Now, () => "id");
        Assert.Multiple(() => {
            Assert.That(advice.Status, Is.EqualTo(FocusAdviceStatus.Ready));
            Assert.That(advice.Coefficient, Is.EqualTo(-9).Within(0.5));
            Assert.That(advice.Offsets.Single().Filter, Is.EqualTo("Ha"));
            Assert.That(advice.Offsets.Single().Steps, Is.EqualTo(20).Within(2));
            Assert.That(advice.RefocusDegrees, Is.EqualTo(2.0).Within(0.1));
            Assert.That(advice.Nightly, Has.Count.EqualTo(8));
        });
    }

    [Test]
    public void A_Sudden_Shift_Stands_Out_From_Temperature_Drift() {
        var advice = FocusCoach.Assess(Season(10, shiftLastTwo: 120), Now, () => "id");
        Assert.That(advice.Messages, Has.Some.Contains("shifted about 120 steps"));
    }

    [Test]
    public void Tolerance_Comes_From_The_V_Curve() {
        // HFR = 1.5 + 0.0002 (x − 10000)²: 5% bigger at √(0.075 / 0.0002) ≈ 19.4 steps.
        var points = Enumerable.Range(-5, 11).Select(i => new FocusPoint { Position = 10000 + i * 15, Value = 1.5 + 0.0002 * Math.Pow(i * 15, 2) }).ToList();
        Assert.That(FocusHistory.Tolerance(points), Is.EqualTo(19.4).Within(0.5));
    }

    private static List<FocusSample> Runs(int nights, double slope, double altitude = 0, double lag = 0, double noise = 2, int perNight = 8) {
        var random = new Random(9);
        var list = new List<FocusSample>();
        for (var n = 0; n < nights; n++) {
            for (var k = 0; k < perNight; k++) {
                double t = 15 - n % 5 - 0.8 * k, sin = 0.5 + 0.06 * ((k * 5 + n * 3) % 8), behind = -0.3 * (k % 4);
                list.Add(new FocusSample(Now.AddDays(-nights + n).AddHours(9 + k).ToUnixTimeSeconds(), t,
                    12000 + slope * t + altitude * sin + lag * behind + noise * (random.NextDouble() - 0.5) * 2, sin, behind));
            }
        }
        return list;
    }

    [Test]
    public void The_One_Model_Fits_The_Line_And_Leaves_A_Wild_Run_Out() {
        var runs = Runs(6, -9);
        runs[10] = runs[10] with { Position = runs[10].Position + 400 };
        var line = FocusModel.Fit(runs)!;
        Assert.Multiple(() => {
            Assert.That(line.Slope, Is.EqualTo(-9).Within(0.3));
            Assert.That(line.Outliers, Is.EqualTo(1));
            Assert.That(line.ErrorSteps, Is.LessThan(3));
            Assert.That(line.At(10), Is.EqualTo(12000 - 90).Within(3));
            Assert.That(FocusModel.Fit(runs.Take(2).ToList()), Is.Null);
        });
    }

    [Test]
    public void Altitude_Is_Kept_Only_When_It_Earns_Its_Place_On_Nights_It_Was_Not_Fitted_To() {
        // A tube that sags 60 steps between the horizon and the zenith: held out, the model with altitude is far better.
        var sagging = Runs(8, -9, altitude: 60);
        Assert.That(FocusModel.HeldOutError(sagging, altitude: true), Is.LessThan(FocusModel.HeldOutError(sagging)!.Value * 0.5));
        var chosen = FocusModel.Choose(sagging)!;
        Assert.That(chosen.Altitude, Is.EqualTo(60).Within(6));
        Assert.That(chosen.Slope, Is.EqualTo(-9).Within(0.5));
        // A stiff tube: the term buys nothing, so it is not in the model.
        Assert.That(FocusModel.Choose(Runs(8, -9))!.Altitude, Is.Null);
        // Too few runs that know their altitude: not tried.
        var few = Runs(8, -9, altitude: 60).Select((r, i) => i < 10 ? r : r with { SinAltitude = null }).ToList();
        Assert.That(FocusModel.Choose(few)!.Altitude, Is.Null);
    }

    [Test]
    public void The_Lag_Of_The_Temperature_Behind_Its_Own_Trailing_Average() {
        var start = Now.ToUnixTimeSeconds();
        // Steady for an hour: no lag. Then falling 3 °C an hour: about 1.5 °C ahead of a 30-minute trailing average.
        var readings = new List<(long, double)>();
        for (var m = 0; m <= 60; m += 2) readings.Add((start + m * 60, 12));
        Assert.That(FocusModel.LagOf(readings, start + 3600), Is.EqualTo(0).Within(1e-9));
        for (var m = 62; m <= 240; m += 2) readings.Add((start + m * 60, 12 - 3.0 * (m - 60) / 60));
        Assert.That(FocusModel.LagOf(readings, start + 240 * 60), Is.EqualTo(-1.5).Within(0.15));
        Assert.That(FocusModel.LagOf(readings.Take(3).ToList(), start + 240), Is.Null, "under ten minutes of readings");
    }

    [Test]
    public void The_Critical_Focus_Zone_Gives_A_Tolerance_From_The_First_Night() {
        // f/7 at 550 nm: 4.88 × 0.55 × 49 = 131.5 microns wide; at 4 microns a step that is ±16 steps.
        Assert.That(FocusModel.CriticalFocusMicrons(7), Is.EqualTo(131.5).Within(0.1));
        Assert.That(FocusModel.ToleranceSteps(7, 4), Is.EqualTo(16.4).Within(0.1));
        Assert.That(FocusModel.ToleranceSteps(7, null), Is.Null);
        var learning = FocusCoach.Assess(Season(1), Now, () => "id", optics: new FocusOptics(7, 4));
        Assert.Multiple(() => {
            Assert.That(learning.Status, Is.EqualTo(FocusAdviceStatus.Learning));
            Assert.That(learning.CriticalFocusMicrons, Is.EqualTo(132));
            Assert.That(learning.OpticsToleranceSteps, Is.EqualTo(16.4));
            Assert.That(learning.Messages, Has.Count.EqualTo(2));
            Assert.That(learning.Messages[1], Does.Contain("16 steps either way").And.Contain("66 microns"));
            // The progress travels with the model block, so the server need not fit its own.
            Assert.That(learning.Model!.Slope, Is.Null);
            Assert.That(learning.Model.Runs, Is.EqualTo(4));
            Assert.That(learning.Model.TempMax - learning.Model.TempMin, Is.EqualTo(learning.TemperatureSpan));
        });
        // Without the step size: in microns, and how to get steps.
        Assert.That(FocusCoach.Assess(Season(1), Now, () => "id", optics: new FocusOptics(7, null)).Messages[1], Does.Contain("66 microns").And.Contain("step size"));
        // Without the optics nothing is added (as before).
        Assert.That(FocusCoach.Assess(Season(1), Now, () => "id").Messages, Has.Count.EqualTo(1));
    }

    [Test]
    public void The_Coach_Sends_The_Model_And_A_Starting_Value_Can_Stand_In_While_It_Learns() {
        var ready = FocusCoach.Assess(Season(8), Now, () => "id", optics: new FocusOptics(7, 4));
        Assert.Multiple(() => {
            Assert.That(ready.Model!.Filter, Is.EqualTo(ready.MainFilter));
            Assert.That(ready.Model.Slope, Is.EqualTo(-9).Within(0.5));
            Assert.That(ready.Model.Slope, Is.EqualTo(ready.Coefficient).Within(0.5));
            Assert.That(ready.Model.HeldOutSteps, Is.LessThan(6));
            Assert.That(ready.Model.Last!.Position, Is.GreaterThan(11000));
            Assert.That(ready.Model.Altitude, Is.Null);
            Assert.That(ready.Messages.Any(m => m.Contains("V-curves say 18 steps")), Is.True);
        });
        // One night of this rig's own (a 1 °C spread that says little), and "typical for your scope": −12 steps/°C worth 10 runs.
        var early = FocusCoach.Assess(Season(1), Now, () => "id", prior: new FocusPrior(-12, 10, "typical for a 66 mm refractor"));
        Assert.Multiple(() => {
            Assert.That(early.Status, Is.EqualTo(FocusAdviceStatus.Learning));
            Assert.That(early.Model!.Prior, Is.EqualTo("typical for a 66 mm refractor"));
            Assert.That(early.Model.Slope, Is.EqualTo(-12).Within(1.5));
        });
    }

    [Test]
    public void Fleet_Starting_Values_Feed_The_One_Model_As_A_Prior_And_Never_The_Rigs_Own_Figures() {
        var fleet = new FleetFocus { Scope = "Esprit 100", Focuser = "EAF", StepsPerDegree = -12, ToleranceSteps = 20 };
        var runs = Season(1);
        var before = runs.Count;
        var learning = FocusCoach.Assess(runs, Now, () => "id", fleet);
        Assert.Multiple(() => {
            Assert.That(learning.Status, Is.EqualTo(FocusAdviceStatus.Learning));
            // The rig's own figures stay empty; the history is untouched; the hint in words is still there.
            Assert.That(learning.Coefficient, Is.Null);
            Assert.That(learning.ToleranceSteps, Is.Null);
            Assert.That(runs, Has.Count.EqualTo(before));
            Assert.That(learning.Messages.Any(m => m.StartsWith("Typical for your scope")), Is.True);
            // The model's line is pulled towards the fleet's slope and says so.
            Assert.That(learning.Model!.Prior, Is.EqualTo("typical for Esprit 100 with EAF, from other rigs"));
            Assert.That(learning.Model.Slope, Is.EqualTo(-12).Within(1.5));
        });
        // A fleet figure that points the other way from this rig's own runs (a focuser that counts the other way) is not used.
        var other = FocusCoach.Assess(runs, Now, () => "id", fleet with { StepsPerDegree = 12 });
        Assert.That(other.Model!.Prior, Is.Null);
        Assert.That(other.Model.Slope, Is.Null);
        // No runs at all: the hint only, no model.
        Assert.That(FocusCoach.Assess([], Now, () => "id", fleet).Model, Is.Null);
        // Once the coach is ready the model is the rig's own alone.
        Assert.That(FocusCoach.Assess(Season(8), Now, () => "id", fleet).Model!.Prior, Is.Null);
    }
}

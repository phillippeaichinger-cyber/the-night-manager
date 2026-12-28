using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Live;
using NightManager.Core.Power;

namespace NightManager.Core.Tests;

public class PowerPortTests {
    private static RemoteCommand Command(params (string Key, string Value)[] args) => new() {
        Id = Guid.NewGuid().ToString("N"), Type = CommandTypes.Equipment, IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        Args = new Dictionary<string, string>(args.Select(a => new KeyValuePair<string, string>(a.Key, a.Value))) { ["action"] = "switch.cycle" }
    };

    private static SwitchItem Port(string name = "Port 3", double? value = 1, double min = 0, double max = 1, double step = 1) =>
        PowerPorts.Describe(3, name, value, true, min, max, step);

    // MARK: Kinds, units, rounding

    [Test]
    public void PortsAreOnOffVariableOrReadings() {
        Assert.That(PowerPorts.Kind(true, 0, 1, 1), Is.EqualTo(PowerPorts.Boolean));
        Assert.That(PowerPorts.Kind(true, null, null, null), Is.EqualTo(PowerPorts.Boolean));
        Assert.That(PowerPorts.Kind(true, 0, 100, 1), Is.EqualTo(PowerPorts.Variable));
        Assert.That(PowerPorts.Kind(true, 0, 1, 0.01), Is.EqualTo(PowerPorts.Variable));
        Assert.That(PowerPorts.Kind(false, null, null, null), Is.EqualTo(PowerPorts.Gauge));
    }

    [Test]
    public void ReadingsGetTheirUnitFromTheName() {
        Assert.That(PowerPorts.Unit("Input Voltage"), Is.EqualTo("V"));
        Assert.That(PowerPorts.Unit("Total Current"), Is.EqualTo("A"));
        Assert.That(PowerPorts.Unit("Power"), Is.EqualTo("W"));
        Assert.That(PowerPorts.Unit("Temperature"), Is.EqualTo("°C"));
        Assert.That(PowerPorts.Unit("Dew Point"), Is.EqualTo("°C"));
        Assert.That(PowerPorts.Unit("Humidity"), Is.EqualTo("%"));
        Assert.That(PowerPorts.Unit("Dew A"), Is.EqualTo("%"));
        Assert.That(PowerPorts.Unit("Amp hours"), Is.EqualTo("Ah"));
        Assert.That(PowerPorts.Unit("Uptime"), Is.Null);
    }

    [Test]
    public void ReadingsAreRoundedToWhatIsWorthShowing() {
        var volts = PowerPorts.Describe(10, "Input Voltage", 12.3456, false);
        Assert.That(volts.Kind, Is.EqualTo(PowerPorts.Gauge));
        Assert.That(volts.Unit, Is.EqualTo("V"));
        Assert.That(volts.Value, Is.EqualTo(12.3));
        Assert.That(PowerPorts.Describe(11, "Total Current", 2.4567, false).Value, Is.EqualTo(2.46));
        Assert.That(PowerPorts.Describe(12, "Humidity", 64.4, false).Value, Is.EqualTo(64));
        Assert.That(PowerPorts.Describe(13, "Uptime", 123456, false).Value, Is.EqualTo(123000));
        // A 0..100 dew port is a percentage; ports keep their exact value.
        var dew = PowerPorts.Describe(4, "Dew A", 37, true, 0, 100, 1);
        Assert.That((dew.Kind, dew.Unit, dew.Value, dew.Caution), Is.EqualTo((PowerPorts.Variable, "%", 37.0, (string?)null)));
    }

    [Test]
    public void TheStoredStateIgnoresWobblingReadingsButNotPorts() {
        ObservatorySnapshot Box(double volts, double dew, double port) => new() {
            Switches = new SwitchesState {
                Connected = true, Name = "Pegasus UPBv2",
                Items = [Port(value: port), PowerPorts.Describe(4, "Dew A", dew, true, 0, 100, 1), PowerPorts.Describe(10, "Input Voltage", volts, false)]
            }
        };
        var baseline = SnapshotSignature.Compute(Box(12.31, 40, 1));
        Assert.That(SnapshotSignature.Compute(Box(12.38, 41, 1)), Is.EqualTo(baseline), "voltage and auto dew wobble");
        Assert.That(SnapshotSignature.Compute(Box(11.4, 40, 1)), Is.Not.EqualTo(baseline), "a real voltage drop");
        Assert.That(SnapshotSignature.Compute(Box(12.31, 80, 1)), Is.Not.EqualTo(baseline), "dew heater turned up");
        Assert.That(SnapshotSignature.Compute(Box(12.31, 40, 0)), Is.Not.EqualTo(baseline), "a port switched off");
    }

    // MARK: Warnings from the name

    [TestCase("Mount", "mount")]
    [TestCase("EQ6-R power", "mount")]
    [TestCase("AM5", "mount")]
    [TestCase("Mini PC", "PC")]
    [TestCase("USB hub", "PC")]
    [TestCase("Main 12V", "main power")]
    [TestCase("All outputs", "main power")]
    [TestCase("Camera", "camera")]
    [TestCase("ASI2600MM", "camera")]
    [TestCase("QHY268", "camera")]
    public void PortsThatMatterCarryAWarning(string name, string about) {
        Assert.That(PowerPorts.CycleWarning(name), Does.Contain(about));
    }

    [TestCase("Port 3")]
    [TestCase("Dew heater scope")]
    [TestCase("Focuser")]
    [TestCase("Flat panel")]
    public void OrdinaryPortsDoNot(string name) {
        Assert.That(PowerPorts.CycleWarning(name), Is.Null);
    }

    [Test]
    public void TheMountWarningSaysWhatHappens() {
        Assert.That(Port("Mount").Caution, Does.StartWith("This port may power the mount: cycling it mid-night loses tracking"));
        Assert.That(PowerPorts.Describe(10, "Mount current", 1.2, false).Caution, Is.Null, "readings aren't cycled");
    }

    // MARK: The command and its refusals

    [Test]
    public void TheWaitIsFiveSecondsBetweenTwoAndSixty() {
        Assert.That(SwitchCycle.Parse(Command(("index", "3"))).Request, Is.EqualTo(new SwitchCycle.Request(3, TimeSpan.FromSeconds(5), false)));
        Assert.That(SwitchCycle.Parse(Command(("index", "3"), ("seconds", "60"), ("anyway", "true"))).Request, Is.EqualTo(new SwitchCycle.Request(3, TimeSpan.FromSeconds(60), true)));
        Assert.That(SwitchCycle.Parse(Command(("index", "3"), ("seconds", "1"))).Error, Does.Contain("2–60"));
        Assert.That(SwitchCycle.Parse(Command(("index", "3"), ("seconds", "61"))).Error, Does.Contain("2–60"));
        Assert.That(SwitchCycle.Parse(Command(("seconds", "5"))).Error, Is.EqualTo("Which port?"));
        Assert.That(SwitchCycle.Parse(Command(("index", "2.5"))).Error, Is.EqualTo("Which port?"));
    }

    [Test]
    public void MidExposureItTakesTheSecondConfirmation() {
        var port = Port();
        Assert.That(SwitchCycle.Refusal(port, exposing: false, anyway: false), Is.Null);
        Assert.That(SwitchCycle.Refusal(port, exposing: true, anyway: false), Does.Contain("exposing"));
        Assert.That(SwitchCycle.Refusal(port, exposing: true, anyway: true), Is.Null);
        // The action itself gets through a running sequence; the exposing rule above is what holds it.
        Assert.That(EquipmentActions.Refusal(Command(("index", "3")), sequenceRunning: true, controlsMount: true), Is.Null);
    }

    [Test]
    public void OnlyPortsThatAreOnCanBeCycled() {
        Assert.That(SwitchCycle.Refusal(null, false, false), Does.Contain("isn't on the power box"));
        Assert.That(SwitchCycle.Refusal(PowerPorts.Describe(10, "Input Voltage", 12, false), false, false), Does.Contain("reading"));
        Assert.That(SwitchCycle.Refusal(Port(value: 0), false, false), Does.Contain("already off"));
        Assert.That(SwitchCycle.Refusal(Port(value: null), false, false), Does.Contain("doesn't know"));
        Assert.That(SwitchCycle.Refusal(Port("Dew A", 40, 0, 100, 1), false, false), Is.Null);
    }

    // MARK: Running it

    private sealed class FakePort(double value, int lagReads = 1) : SwitchCycle.IPort {
        public double Value = value;
        private double target = value;
        private int pending;
        public bool Stuck;
        public readonly List<double> Sets = [];

        public Task Set(double v, CancellationToken token) {
            Sets.Add(v);
            target = v;
            pending = lagReads;
            return Task.CompletedTask;
        }

        // The box reports the new value a read or two later, as a polled driver does.
        public double? Read() {
            if (!Stuck && pending-- <= 0) Value = target;
            return Value;
        }
    }

    private sealed class Clock {
        public TimeSpan Waited;
        public Func<TimeSpan, CancellationToken, Task> Delay => (t, token) => {
            token.ThrowIfCancellationRequested();
            Waited += t;
            return Task.CompletedTask;
        };
    }

    [Test]
    public async Task ItSwitchesOffWaitsAndComesBackConfirmingEachStep() {
        var device = new FakePort(1, lagReads: 2);
        var clock = new Clock();
        var steps = new List<(int, string)>();
        var result = await SwitchCycle.Run(Port(), TimeSpan.FromSeconds(5), device, (n, t) => steps.Add((n, t)), clock.Delay);

        Assert.That(result, Is.EqualTo("Port 3 back on after 5 s."));
        Assert.That(device.Sets, Is.EqualTo(new[] { 0.0, 1.0 }));
        Assert.That(device.Value, Is.EqualTo(1));
        Assert.That(steps.Select(s => s.Item1), Is.EqualTo(new[] { 1, 2, 3, 4 }));
        Assert.That(steps[1].Item2, Is.EqualTo("Port 3 off, waiting 5 s"));
        // Five seconds of wait plus a few half-second polls for the read-backs.
        Assert.That(clock.Waited, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(5)).And.LessThan(TimeSpan.FromSeconds(8)));
    }

    [Test]
    public async Task AVariablePortGoesBackToItsValue() {
        var device = new FakePort(60);
        var result = await SwitchCycle.Run(Port("Dew A", 60, 0, 100, 1), TimeSpan.FromSeconds(2), device, (_, _) => { }, new Clock().Delay);
        Assert.That(result, Is.EqualTo("Dew A back to 60 % after 2 s."));
        Assert.That(device.Sets, Is.EqualTo(new[] { 0.0, 60.0 }));
    }

    [Test]
    public async Task StoppingDuringTheWaitStillPutsThePortBack() {
        var device = new FakePort(1);
        using var cts = new CancellationTokenSource();
        Func<TimeSpan, CancellationToken, Task> delay = (t, token) => {
            if (t == TimeSpan.FromSeconds(5)) cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        var result = await SwitchCycle.Run(Port(), TimeSpan.FromSeconds(5), device, (_, _) => { }, delay, cts.Token);
        Assert.That(result, Does.StartWith("Stopped early: Port 3 back on"));
        Assert.That(device.Value, Is.EqualTo(1));
    }

    [Test]
    public void APortThatNeverReportsOffIsSetBackAndFails() {
        var device = new FakePort(1) { Stuck = true };
        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => SwitchCycle.Run(Port(), TimeSpan.FromSeconds(5), device, (_, _) => { }, new Clock().Delay));
        Assert.That(ex!.Message, Does.Contain("didn't report off").And.Contain("set back to on"));
        Assert.That(device.Sets.Last(), Is.EqualTo(1));
    }

    [Test]
    public void APortThatDoesntComeBackSaysSoPlainly() {
        var device = new FakePort(1);
        var clock = new Clock();
        Func<TimeSpan, CancellationToken, Task> delay = async (t, token) => {
            if (t == TimeSpan.FromSeconds(5)) device.Stuck = true;
            await clock.Delay(t, token);
        };
        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => SwitchCycle.Run(Port(), TimeSpan.FromSeconds(5), device, (_, _) => { }, delay));
        Assert.That(ex!.Message, Does.Contain("didn't report back on").And.Contain("may still be off"));
        // Tried twice to put it back.
        Assert.That(device.Sets, Is.EqualTo(new[] { 0.0, 1.0, 1.0 }));
    }
}

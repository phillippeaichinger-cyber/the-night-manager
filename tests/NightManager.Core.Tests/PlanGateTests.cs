using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Plans;

namespace NightManager.Core.Tests;

/// <summary>The plugin honours the owner's plan (docs/PRO-GATES.md §6) without ever locking out an emergency or a paying user.</summary>
public class PlanGateTests {
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 21, 0, 0, TimeSpan.Zero);

    private static PlanFeatures Free => PlanFeatures.Unknown.With(new Dictionary<string, bool> {
        ["powerPorts"] = false, ["sequenceReset"] = false, ["drawHorizon"] = false, ["syncthing"] = false, ["nightTools"] = false, ["startup"] = false,
    }, Now);

    private static Dictionary<string, string> Args(string action, string? value = null) {
        var args = new Dictionary<string, string> { ["action"] = action };
        if (value is not null) args["value"] = value;
        return args;
    }

    [Test]
    public void NeverReceivedMeansNothingIsLocked() {
        var unknown = PlanFeatures.Unknown;
        Assert.That(unknown.Known, Is.False);
        Assert.That(unknown.Has(PlanFeatures.PowerPorts), Is.True);
        Assert.That(PlanGate.Refusal(CommandTypes.Equipment, Args("switch.cycle"), unknown), Is.Null);
        // An older server sends no flags at all: still nothing locked, and nothing "received".
        Assert.That(unknown.With(null, Now).Known, Is.False);
        // A server that is sure of only some flags: the others stay included.
        var partial = unknown.With(new Dictionary<string, bool> { ["powerPorts"] = false }, Now);
        Assert.That((partial.Has(PlanFeatures.PowerPorts), partial.Has(PlanFeatures.SequenceReset)), Is.EqualTo((false, true)));
    }

    [Test]
    public void TheLastKnownFlagsSurviveARestartAndTheInternetBeingDown() {
        var path = Path.Combine(Path.GetTempPath(), "nm-features-" + Guid.NewGuid().ToString("N"), PlanFeatures.FileName);
        try {
            Assert.That(PlanFeatures.Load(path).Known, Is.False);
            Free.Save(path);
            var loaded = PlanFeatures.Load(path);
            Assert.That(loaded.Has(PlanFeatures.PowerPorts), Is.False);
            Assert.That(loaded.ReceivedAt, Is.EqualTo(Now));
            // A later answer without a flag keeps its last value; an upgrade switches it on at once.
            var upgraded = loaded.With(new Dictionary<string, bool> { ["powerPorts"] = true }, Now.AddHours(1));
            Assert.That((upgraded.Has(PlanFeatures.PowerPorts), upgraded.Has(PlanFeatures.SequenceReset)), Is.EqualTo((true, false)));
            File.WriteAllText(path, "{ not json");
            Assert.That(PlanFeatures.Load(path).Has(PlanFeatures.PowerPorts), Is.True, "a damaged file locks nothing");
        } finally {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Test]
    public void EveryEmergencyActionIsFreeOnTheFreePlan() {
        foreach (var type in new[] { "ping", "abortSequence", "stopGuiding", "parkMount", "closeDome", "warmCamera", "safeShutdown", "acknowledge" }) {
            Assert.That(PlanGate.Refusal(type, null, Free), Is.Null, type);
        }
        foreach (var action in new[] { "job.stop", "camera.stop", "camera.warm", "focuser.stop", "guider.stop" }) {
            Assert.That(PlanGate.Refusal(CommandTypes.Equipment, Args(action), Free), Is.Null, action);
        }
        foreach (var action in new[] { "mount.stop", "mount.park", "dome.close", "dome.park", "polar.stop" }) {
            Assert.That(PlanGate.Refusal(CommandTypes.Move, Args(action), Free), Is.Null, action);
        }
        foreach (var off in new[] { "0", "0.0", "false", "off", " OFF " }) {
            Assert.That(PlanGate.Refusal(CommandTypes.Equipment, Args("switch.set", off), Free), Is.Null, $"switch off ({off})");
        }
    }

    [Test]
    public void TheProActionsAreRefusedOnFreeWithAPlainReason() {
        Assert.That(PlanGate.Refusal(CommandTypes.Equipment, Args("switch.set", "1"), Free), Does.Contain("Switching a port off always works"));
        Assert.That(PlanGate.Refusal(CommandTypes.Equipment, Args("switch.set"), Free), Is.Not.Null, "no value is not 'off'");
        Assert.That(PlanGate.Refusal(CommandTypes.Equipment, Args("switch.cycle"), Free), Is.Not.Null);
        Assert.That(PlanGate.Refusal(CommandTypes.Equipment, Args("horizon.set"), Free), Does.Contain("Draw horizon"));
        Assert.That(PlanGate.Refusal(CommandTypes.Move, Args("sequence.reset"), Free), Does.Contain("Resetting a sequence"));
        Assert.That(PlanGate.Refusal(CommandTypes.SyncPause, null, Free), Does.Contain("Syncthing"));
        Assert.That(PlanGate.Refusal(CommandTypes.CheckReadiness, null, Free), Is.Not.Null);
    }

    [Test]
    public void NinasOwnFunctionsStayFree() {
        foreach (var action in new[] { "connect", "disconnect", "camera.cool", "camera.shot", "focuser.autofocus", "filter.set", "guider.start", "flat.light" }) {
            Assert.That(PlanGate.Refusal(CommandTypes.Equipment, Args(action), Free), Is.Null, action);
        }
        foreach (var action in new[] { "mount.slew", "mount.unpark", "dome.open", "polar.start", "sequence.start", "sequence.skipTarget", "sequence.list" }) {
            Assert.That(PlanGate.Refusal(CommandTypes.Move, Args(action), Free), Is.Null, action);
        }
        foreach (var type in new[] { "answer", "finishNight", "pause", "resume", "loadSequence", "readSequence", "importHistory", "restartNina" }) {
            Assert.That(PlanGate.Refusal(type, null, Free), Is.Null, type);
        }
    }

    [Test]
    public void OnlyCommandsTheServerNeverSawAreCheckedOnThePc() {
        RemoteCommand Command(string id) => new() { Id = id, Type = CommandTypes.Equipment, IssuedAt = Now, ExpiresAt = Now.AddMinutes(2), Args = Args("switch.cycle") };
        Assert.That(PlanGate.RefusalForLocal(Command("local-abc"), Free), Is.Not.Null, "field mode");
        // Through the server: it checked the plan as it is this minute (the user may have upgraded a moment ago).
        Assert.That(PlanGate.RefusalForLocal(Command("Jx81kd"), Free), Is.Null);
    }

    [Test]
    public async Task TheCommandProcessorRefusesAFieldModeProActionButRunsAStop() {
        var executor = new Executor();
        var processor = new CommandProcessor(executor, () => new HashSet<string> { CommandTypes.Equipment, CommandTypes.Move }) {
            EquipmentControl = (command, _) => Task.FromResult("done " + command.Args!["action"]),
            PlanRefusal = command => PlanGate.RefusalForLocal(command, Free),
        };
        RemoteCommand Local(string action, string? value = null) => new() {
            Id = "local-" + Guid.NewGuid().ToString("N"), Type = CommandTypes.Equipment, IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2), Args = Args(action, value),
        };
        var results = await processor.ProcessAsync([Local("switch.cycle")], CancellationToken.None);
        Assert.That((results[0].Outcome, results[0].Message), Is.EqualTo((CommandOutcomes.Rejected, PlanGate.Message(PlanFeatures.PowerPorts))));
        results = await processor.ProcessAsync([Local("switch.set", "0")], CancellationToken.None);
        Assert.That(results[0].Outcome, Is.EqualTo(CommandOutcomes.Executed));
        results = await processor.ProcessAsync([Local("camera.stop")], CancellationToken.None);
        Assert.That(results[0].Outcome, Is.EqualTo(CommandOutcomes.Executed));
    }

    [Test]
    public void WithoutPowerPortsTheLiveStateKeepsOnlyWhatAnEmergencyNeeds() {
        var box = new SwitchesState {
            Connected = true, Name = "Pegasus",
            Items = [
                new SwitchItem { Index = 0, Name = "Mount", Value = 1, Writable = true, Kind = "boolean", Caution = "This port may power the mount." },
                new SwitchItem { Index = 1, Name = "Spare", Value = 0, Writable = true, Kind = "boolean" },
                new SwitchItem { Index = 2, Name = "Dew A", Value = 40, Writable = true, Kind = "variable", Min = 0, Max = 100, Step = 1, Unit = "%" },
                new SwitchItem { Index = 3, Name = "Input voltage", Value = 12.4, Writable = false, Kind = "gauge", Unit = "V" },
            ],
        };
        Assert.That(PlanGate.Ports(box, PlanFeatures.Unknown), Is.SameAs(box));
        Assert.That(PlanGate.Ports(null, Free), Is.Null);
        var locked = PlanGate.Ports(box, Free)!;
        Assert.That(locked.Locked, Is.True);
        Assert.That(locked.Connected, Is.True);
        // The ports that are on can still be switched off; no readings, no ports that are off, no ranges.
        Assert.That(locked.Items.Select(i => (i.Index, i.Name)), Is.EqualTo(new[] { (0, "Mount"), (2, "Dew A") }));
        Assert.That(locked.Items[0].Caution, Is.Not.Null);
        Assert.That(locked.Items[1].Max, Is.Null);
    }

    private sealed class Executor : ICommandExecutor {
        public Task AbortSequenceAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopGuidingAsync(CancellationToken token) => Task.CompletedTask;
        public Task ParkMountAsync(CancellationToken token) => Task.CompletedTask;
        public Task CloseDomeAsync(CancellationToken token) => Task.CompletedTask;
        public Task WarmCameraAsync(CancellationToken token) => Task.CompletedTask;
        public bool IsAvailable(string commandType) => true;
        public bool MountConfirmedParked() => true;
    }
}

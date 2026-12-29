using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Security;
using NightManager.Core.Sequencing;
using NightManager.Core.Startup;
using NightManager.Core.Sync;

namespace NightManager.Core.Tests;

/// <summary>Restart NINA from the phone (docs/RESTART-NINA.md): the watcher, the rules, and the two-NINA case.</summary>
public class RestartNinaTests {
    private const string Left = "b9561562-1f9f-46b6-a176-2e30db60b073";
    private const string Right = "0a1b2c3d-1f9f-46b6-a176-2e30db60b074";
    private static readonly DateTimeOffset Night = new(2026, 11, 29, 23, 0, 0, TimeSpan.Zero);

    private string root = null!;
    private string sequence = null!;
    private Host host = null!;
    private Server server = null!;

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-restart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "launcher"));
        sequence = Path.Combine(root, "tonight.json");
        File.WriteAllText(sequence, "{}");
        host = new Host { Root = root };
        server = new Server();
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private string Rig(string id) => Path.Combine(root, "rigs", id);

    private NinaHeartbeat Beat(string id, int pid, bool running = true, bool? safe = null, TimeSpan? age = null, bool closed = false, string? path = "") {
        var beat = new NinaHeartbeat {
            ProfileId = id, Name = id == Left ? "Left" : "Right", Pid = pid, At = host.Now - (age ?? TimeSpan.Zero),
            ServerOkAt = host.Now - (age ?? TimeSpan.Zero), SequenceRunning = running, SequencePath = path == "" ? sequence : path,
            Safe = safe, SafeAt = safe is null ? null : host.Now - (age ?? TimeSpan.Zero), NightEndsAt = Night.AddHours(7), Closed = closed,
        };
        beat.Save(Rig(id));
        return beat;
    }

    private static StartupInventory Inventory(bool startAllowed = true, bool ninaFound = true) => new() {
        Profiles = [new ProfileInfo { Id = Left, Name = "Left" }, new ProfileInfo { Id = Right, Name = "Right" }],
        NinaFound = ninaFound, NinaPath = @"C:\NINA\NINA.exe", SequenceStartAllowed = startAllowed ? [Left, Right] : [],
    };

    private Task<RestartProgress> Restart(string id = Left, bool allow = true, StartupInventory? inventory = null, RestartRequest? request = null) =>
        new NinaRestarter(host, root).RunAsync(new NinaRestarter.Inputs {
            Request = request ?? new RestartRequest { Id = "r1", ProfileId = id, ExpiresAt = host.Now.AddMinutes(10) },
            Settings = new LauncherSettings { AllowRestart = allow }, Inventory = inventory ?? Inventory(),
        }, server.Report, CancellationToken.None);

    // ---- health

    [Test]
    public void AHealthyRigIsHealthyAndAClosedOneIsNotACrash() {
        var beats = new[] { Beat(Left, 100), Beat(Right, 200, closed: true) };
        var health = NinaHealth.Evaluate(beats, [new NinaProcess { Pid = 100, ProfileId = Left }], host.Now, host.Now.AddHours(-5));
        Assert.That(health.Select(h => (h.ProfileId, h.State)), Is.EqualTo(new[] { (Left, WatchStates.Healthy) }));
    }

    [Test]
    public void TellsFrozenSilentCrashedAndCutOffApart() {
        var boot = host.Now.AddHours(-5);
        string State(NinaHeartbeat beat, params NinaProcess[] processes) => NinaHealth.Evaluate([beat], processes, host.Now, boot).Single().State;
        Assert.That(State(Beat(Left, 100), new NinaProcess { Pid = 100, ProfileId = Left, Responding = false }), Is.EqualTo(WatchStates.NotResponding));
        Assert.That(State(Beat(Left, 100, age: TimeSpan.FromMinutes(3)), new NinaProcess { Pid = 100, ProfileId = Left }), Is.EqualTo(WatchStates.Silent));
        Assert.That(State(Beat(Left, 100, age: TimeSpan.FromMinutes(3))), Is.EqualTo(WatchStates.Crashed));
        var cutOff = Beat(Left, 100) with { ServerOkAt = host.Now.AddMinutes(-10) };
        Assert.That(State(cutOff, new NinaProcess { Pid = 100, ProfileId = Left }), Is.EqualTo(WatchStates.NoServer));
    }

    [Test]
    public void SendingOffOrUnlinkedIsNotCutOff() {
        var ok = host.Now.AddMinutes(-10);
        Assert.That(NinaHeartbeat.ServerOkFor(true, SyncState.Offline, ok), Is.EqualTo(ok));
        Assert.That(NinaHeartbeat.ServerOkFor(true, SyncState.Online, ok), Is.EqualTo(ok));
        Assert.That(NinaHeartbeat.ServerOkFor(false, SyncState.Offline, ok), Is.Null);
        Assert.That(NinaHeartbeat.ServerOkFor(true, SyncState.Unauthorized, ok), Is.Null);
        Assert.That(NinaHeartbeat.ServerOkFor(true, SyncState.NotPaired, ok), Is.Null);
        // Written as null, the watcher reads the rig as healthy and doesn't ask the server for help.
        var off = Beat(Left, 100) with { ServerOkAt = NinaHeartbeat.ServerOkFor(false, SyncState.Offline, ok) };
        var health = NinaHealth.Evaluate([off], [new NinaProcess { Pid = 100, ProfileId = Left }], host.Now, host.Now.AddHours(-5));
        Assert.That(health.Single().State, Is.EqualTo(WatchStates.Healthy));
    }

    [Test]
    public void AHeartbeatFromBeforeThisBootIsNotACrash() {
        var beat = Beat(Left, 100, age: TimeSpan.FromHours(2));
        Assert.That(NinaHealth.Evaluate([beat], [], host.Now, host.Now.AddHours(-1)), Is.Empty);
    }

    [Test]
    public void ABriefHangIsNotYetNotResponding() {
        var beat = Beat(Left, 100);
        var since = new Dictionary<int, DateTimeOffset> { [100] = host.Now.AddSeconds(-5) };
        var health = NinaHealth.Evaluate([beat], [new NinaProcess { Pid = 100, ProfileId = Left, Responding = false }], host.Now, host.Now.AddHours(-1), since);
        Assert.That(health.Single().State, Is.EqualTo(WatchStates.Healthy));
    }

    [Test]
    public void FindsTheRightProcessOfTwoAndNeverGuesses() {
        var processes = new[] { new NinaProcess { Pid = 100, ProfileId = Left }, new NinaProcess { Pid = 200, ProfileId = Right } };
        Assert.That(NinaHealth.ProcessOf(Beat(Right, 200), processes)!.Pid, Is.EqualTo(200));
        // The pid in the file now belongs to the other rig's NINA (Windows reused it): go by the command line.
        Assert.That(NinaHealth.ProcessOf(Beat(Right, 100), processes)!.Pid, Is.EqualTo(200));
        // Two NINA instances opened by hand, the pid gone: no way to tell, so none.
        var byHand = new[] { new NinaProcess { Pid = 300 }, new NinaProcess { Pid = 400 } };
        Assert.That(NinaHealth.ProcessOf(Beat(Right, 200), byHand), Is.Null);
        // Opened by hand but the plugin wrote its pid: that is the one.
        Assert.That(NinaHealth.ProcessOf(Beat(Right, 400), byHand)!.Pid, Is.EqualTo(400));
    }

    // ---- the restart

    [Test]
    public async Task ClosesNormallyStartsWithTheSameProfileAndResumes() {
        Beat(Left, 100);
        host.Run(100, Left);
        host.OnStart = args => {
            var pid = host.Run(101, Left);
            Beat(Left, pid);
            // The plugin restores the progress, checks safety and starts the sequence.
            var note = NmJson.Deserialize<StartAfterRestore>(File.ReadAllText(Path.Combine(Rig(Left), SequenceProgressStore.StartAfterRestoreName)))!;
            new RestartResult { RestartId = note.RestartId!, Resumed = true, Message = "\"tonight\" is running again." }.Save(Rig(Left));
        };
        var result = await Restart();
        Assert.That(result.Phase, Is.EqualTo(RestartPhases.Resumed));
        Assert.That(host.CloseAsked, Is.EqualTo(new[] { 100 }));
        Assert.That(host.Killed, Is.Empty);
        Assert.That(host.Started.Single(), Is.EqualTo(new[] { "--profileid", Left, "--sequencefile", sequence }), "never --runsequence: the plugin starts it after its checks");
        Assert.That(server.Phases, Is.EqualTo(new[] { "closing", "closed", "starting", "pluginBack", "resumed" }));
    }

    [Test]
    public async Task AFrozenNinaIsNeverForcedWithoutTheSecondConfirmation() {
        Beat(Left, 100);
        host.Run(100, Left, responding: false);
        host.IgnoresClose.Add(100);
        var result = await Restart();
        Assert.That(result.Phase, Is.EqualTo(RestartPhases.Failed));
        Assert.That(host.Killed, Is.Empty);
        Assert.That(host.Started, Is.Empty);
        Assert.That(host.Alive(100), Is.True, "left as it is");
        Assert.That(server.Phases.Distinct(), Is.EqualTo(new[] { "closing", "notClosing", "failed" }));
    }

    [Test]
    public async Task ForceCloseEndsOnlyThatProcessAfterTheSecondConfirmation() {
        Beat(Left, 100);
        Beat(Right, 200);
        host.Run(100, Left, responding: false);
        host.Run(200, Right);
        host.IgnoresClose.Add(100);
        var asked = 0;
        // The user slides "force close" a little later: the server then hands the same request back with force set.
        server.Answer = step => step.Phase == RestartPhases.NotClosing && ++asked >= 3 ? new RestartRequest { Id = "r1", ProfileId = Left, Force = true } : null;
        host.OnStart = _ => Beat(Left, host.Run(101, Left), running: false);
        var result = await Restart();
        Assert.That(host.Killed, Is.EqualTo(new[] { 100 }));
        Assert.That(host.Alive(200), Is.True, "the twin's NINA is not touched");
        Assert.That(host.CloseAsked, Is.EqualTo(new[] { 100 }));
        Assert.That(result.Phase, Is.Not.EqualTo(RestartPhases.Failed));
    }

    [Test]
    public async Task ForceForAnotherRequestIsIgnored() {
        Beat(Left, 100);
        host.Run(100, Left, responding: false);
        host.IgnoresClose.Add(100);
        server.Answer = _ => new RestartRequest { Id = "other", ProfileId = Left, Force = true };
        await Restart();
        Assert.That(host.Killed, Is.Empty);
    }

    [Test]
    public async Task ActsOnlyOnTheInstanceAskedFor() {
        Beat(Left, 100);
        Beat(Right, 200);
        host.Run(100, Left);
        host.Run(200, Right);
        host.OnStart = _ => Beat(Right, host.Run(201, Right), running: false);
        await Restart(Right);
        Assert.That(host.CloseAsked, Is.EqualTo(new[] { 200 }));
        Assert.That(host.Alive(100), Is.True);
        Assert.That(host.Started.Single()[1], Is.EqualTo(Right));
    }

    [Test]
    public async Task RefusesWhenItCantTellWhichNinaIsWhich() {
        Beat(Left, 100);
        host.Run(300, null);  // opened by hand, and not the pid the plugin wrote
        var result = await Restart();
        Assert.That(result.Phase, Is.EqualTo(RestartPhases.Refused));
        Assert.That(host.CloseAsked, Is.Empty);
        Assert.That(host.Started, Is.Empty);
    }

    [Test]
    public async Task RefusesWhenSwitchedOffOnThePcOrExpiredOrNinaCantBeReopened() {
        Beat(Left, 100);
        host.Run(100, Left);
        Assert.That((await Restart(allow: false)).Phase, Is.EqualTo(RestartPhases.Refused));
        var notFound = await Restart(inventory: Inventory(ninaFound: false) with { NinaPath = @"D:\Astro Data\Tools\NINA.exe" });
        Assert.That(notFound.Phase, Is.EqualTo(RestartPhases.Refused));
        // What is sent says so without the place it was looked for.
        Assert.That(notFound.Message, Does.StartWith("NINA wasn't found").And.Not.Contain(@":\").And.Not.Contain(@"\\").And.Not.Contain("Astro Data"));
        Assert.That((await Restart(request: new RestartRequest { Id = "old", ProfileId = Left, ExpiresAt = host.Now.AddMinutes(-1) })).Phase, Is.EqualTo(RestartPhases.Refused));
        Assert.That(host.CloseAsked, Is.Empty);
        Assert.That(host.Alive(100), Is.True);
    }

    [Test]
    public async Task DoesNotResumeWhenTheSafetyMonitorSaidUnsafe() {
        Beat(Left, 100, safe: false);
        host.Run(100, Left);
        host.OnStart = _ => Beat(Left, host.Run(101, Left), running: false);
        var result = await Restart();
        Assert.That(result.Phase, Is.EqualTo(RestartPhases.NotResumed));
        Assert.That(result.Message, Does.Contain("unsafe"));
        Assert.That(File.Exists(Path.Combine(Rig(Left), SequenceProgressStore.StartAfterRestoreName)), Is.False, "the plugin is never asked to start it");
        Assert.That(host.Started.Single(), Does.Not.Contain("--runsequence"));
    }

    [Test]
    public async Task ReportsThePluginsReasonWhenItDeclinesToResume() {
        Beat(Left, 100, safe: true);
        host.Run(100, Left);
        host.OnStart = _ => {
            Beat(Left, host.Run(101, Left), running: false);
            new RestartResult { RestartId = "r1", Resumed = false, Message = "The safety monitor says unsafe." }.Save(Rig(Left));
        };
        var result = await Restart();
        Assert.That((result.Phase, result.Message), Is.EqualTo((RestartPhases.NotResumed, "The safety monitor says unsafe.")));
    }

    [Test]
    public void ResumeNeedsARunningSavedSequenceConsentDarknessAndNoUnsafeWord() {
        var beat = Beat(Left, 100, safe: true);
        bool Resume(NinaHeartbeat? b, bool allowed = true, DateTimeOffset? now = null) => NinaRestarter.DecideResume(b, allowed, now ?? host.Now).Resume;
        Assert.That(Resume(beat), Is.True);
        Assert.That(Resume(beat with { Safe = null, SafeAt = null }), Is.True, "no safety monitor: nothing says unsafe");
        Assert.That(Resume(null), Is.False);
        Assert.That(Resume(beat with { SequenceRunning = false }), Is.False);
        Assert.That(Resume(beat with { SequencePath = null }), Is.False);
        Assert.That(Resume(beat with { SequencePath = Path.Combine(root, "gone.json") }), Is.False);
        Assert.That(Resume(beat, allowed: false), Is.False);
        Assert.That(Resume(beat with { NightEndsAt = null }), Is.False);
        Assert.That(Resume(beat, now: Night.AddHours(8)), Is.False, "after dawn");
        Assert.That(Resume(beat with { Safe = false }), Is.False);
        // An unsafe reading from hours before the freeze says nothing about now: the plugin's live check decides.
        Assert.That(Resume(beat with { Safe = false, SafeAt = beat.At.AddHours(-3) }), Is.True);
    }

    [Test]
    public void ThePluginStartsOnlyWhenTheSafetyMonitorSaysSafe() {
        Assert.That(RestartResume.Decide(safetyChosen: false, connected: false, isSafe: null, connectTried: false).Verdict, Is.EqualTo(RestartResume.Verdict.Start));
        Assert.That(RestartResume.Decide(true, true, true, false).Verdict, Is.EqualTo(RestartResume.Verdict.Start));
        Assert.That(RestartResume.Decide(true, true, false, false).Verdict, Is.EqualTo(RestartResume.Verdict.Refuse));
        Assert.That(RestartResume.Decide(true, true, null, false).Verdict, Is.EqualTo(RestartResume.Verdict.Refuse));
        Assert.That(RestartResume.Decide(true, false, null, false).Verdict, Is.EqualTo(RestartResume.Verdict.ConnectSafetyFirst));
        Assert.That(RestartResume.Decide(true, false, null, true).Verdict, Is.EqualTo(RestartResume.Verdict.Refuse));
        // Connected although not chosen in the profile (connected by hand): its word still counts.
        Assert.That(RestartResume.Decide(false, true, false, false).Verdict, Is.EqualTo(RestartResume.Verdict.Refuse));
    }

    [Test]
    public async Task StartsNinaWhenItHadCrashedWithoutClosingAnything() {
        Beat(Left, 100, age: TimeSpan.FromMinutes(5));
        host.OnStart = _ => Beat(Left, host.Run(101, Left), running: false);
        await Restart();
        Assert.That(host.CloseAsked, Is.Empty);
        Assert.That(host.Started, Has.Count.EqualTo(1));
        Assert.That(server.Phases.Take(2), Is.EqualTo(new[] { "closed", "starting" }));
    }

    // ---- the watcher

    private NinaWatcher Watcher(bool allow = true) => new(host, server, () => ApiCredential.TryParse("nm2_key1_0123456789abcdef0123456789abcdefXYZ", out var key) ? key : null, root,
        () => new LauncherSettings { AllowRestart = allow }, () => Inventory(), host.Now.AddHours(-3));

    [Test]
    public async Task NothingWrongMeansOneHelloAndThenSilence() {
        var watcher = Watcher();
        host.Run(100, Left);
        for (var i = 0; i < 360; i++) {  // an hour of looks
            Beat(Left, 100);
            Assert.That(await watcher.TickAsync(CancellationToken.None), Is.True);
            host.Now += NinaWatcher.LocalTick;
        }
        Assert.That(watcher.Polls, Is.EqualTo(1));
        Assert.That(host.CloseAsked, Is.Empty);
    }

    [Test]
    public async Task AFrozenRigIsAskedAboutButNeverRestartedUnasked() {
        var watcher = Watcher();
        host.Run(100, Left, responding: false);
        Beat(Left, 100);
        for (var i = 0; i < 360; i++) {
            await watcher.TickAsync(CancellationToken.None);
            host.Now += NinaWatcher.LocalTick;
        }
        // Every 20 seconds for an hour, give or take the hello and the change of state.
        Assert.That(watcher.Polls, Is.InRange(170, 185));
        Assert.That(server.Reports.Last().Instances.Single().State, Is.AnyOf(WatchStates.NotResponding, WatchStates.Silent));
        Assert.That(host.CloseAsked, Is.Empty);
        Assert.That(host.Killed, Is.Empty);
        Assert.That(host.Started, Is.Empty);
    }

    [Test]
    public void PollsSlowDownWhenNobodyAnswers() {
        Assert.That(NinaWatcher.PollInterval(TimeSpan.FromMinutes(5)), Is.EqualTo(TimeSpan.FromSeconds(20)));
        Assert.That(NinaWatcher.PollInterval(TimeSpan.FromHours(3)), Is.EqualTo(TimeSpan.FromSeconds(60)));
        Assert.That(NinaWatcher.PollInterval(TimeSpan.FromHours(13)), Is.EqualTo(TimeSpan.FromMinutes(5)));
    }

    [Test]
    public async Task ARequestIsActedOnOnceAndOnlyForItsRig() {
        var watcher = Watcher();
        Beat(Left, 100);
        Beat(Right, 200);
        host.Run(100, Left, responding: false);
        host.Run(200, Right);
        host.OnStart = _ => Beat(Left, host.Run(101, Left), running: false);
        server.Request = new RestartRequest { Id = "r7", ProfileId = Left, ExpiresAt = host.Now.AddMinutes(10) };
        await watcher.TickAsync(CancellationToken.None);
        Assert.That(host.CloseAsked, Is.EqualTo(new[] { 100 }));
        // The server still lists it (its write is behind): not done twice.
        Beat(Left, 101);
        Beat(Right, 200);
        host.Now += NinaWatcher.LocalTick;
        await watcher.TickAsync(CancellationToken.None);
        Assert.That(host.CloseAsked, Is.EqualTo(new[] { 100 }));
        Assert.That(host.Started, Has.Count.EqualTo(1));
        Assert.That(host.Alive(200), Is.True);
    }

    [Test]
    public async Task ThePluginsWakeFileMakesItAskAtOnceAndTheSwitchStopsIt() {
        var watcher = Watcher();
        host.Run(100, Left);
        Beat(Left, 100);
        await watcher.TickAsync(CancellationToken.None);
        host.Now += NinaWatcher.LocalTick;
        Beat(Left, 100);
        File.WriteAllText(Path.Combine(root, "launcher", NinaWatcher.WakeFileName), "now");
        await watcher.TickAsync(CancellationToken.None);
        Assert.That(watcher.Polls, Is.EqualTo(2));
        Assert.That(File.Exists(Path.Combine(root, "launcher", NinaWatcher.WakeFileName)), Is.False);

        Assert.That(await Watcher(allow: false).TickAsync(CancellationToken.None), Is.False);
        File.WriteAllText(Path.Combine(root, "launcher", NinaWatcher.UpdateFileName), "now");
        Assert.That(await watcher.TickAsync(CancellationToken.None), Is.False, "steps aside for a newer Launcher");
    }

    // ---- fakes

    private sealed class Host : INinaProcessHost {
        public required string Root { get; init; }
        private readonly Dictionary<int, NinaProcess> processes = [];
        public readonly HashSet<int> IgnoresClose = [];
        public readonly List<int> CloseAsked = [];
        public readonly List<int> Killed = [];
        public readonly List<IReadOnlyList<string>> Started = [];
        public Action<IReadOnlyList<string>>? OnStart;
        public DateTimeOffset Now { get; set; } = Night;

        public int Run(int pid, string? profile, bool responding = true) {
            processes[pid] = new NinaProcess { Pid = pid, ProfileId = profile, Responding = responding };
            return pid;
        }
        public bool Alive(int pid) => processes.ContainsKey(pid);
        public IReadOnlyList<NinaProcess> Processes() => processes.Values.ToList();
        public IReadOnlySet<string> RunningProfiles() => processes.Values.Select(p => p.ProfileId ?? LaunchPlanner.UnknownProfile).ToHashSet();
        public bool RequestClose(int pid) {
            CloseAsked.Add(pid);
            if (!IgnoresClose.Contains(pid)) processes.Remove(pid);
            return true;
        }
        public bool Kill(int pid) {
            Killed.Add(pid);
            return processes.Remove(pid);
        }
        public bool Start(string ninaPath, IReadOnlyList<string> arguments) {
            Started.Add(arguments);
            OnStart?.Invoke(arguments);
            return true;
        }
        public Task Delay(TimeSpan delay, CancellationToken token) { Now += delay; return Task.CompletedTask; }
    }

    private sealed class Server : IApiTransport {
        public readonly List<string> Phases = [];
        public readonly List<WatchReport> Reports = [];
        public Func<RestartProgress, RestartRequest?>? Answer;
        public RestartRequest? Request;

        public Task<RestartRequest?> Report(RestartProgress step, CancellationToken token) {
            Phases.Add(step.Phase);
            return Task.FromResult(Answer?.Invoke(step));
        }

        public Task<ApiResult> PostJsonAsync(string path, string json, ApiCredential? credential, CancellationToken token) {
            Assert.That(path, Is.EqualTo(NinaWatcher.WatchPath));
            var report = NmJson.Deserialize<WatchReport>(json)!;
            Reports.Add(report);
            if (report.Restart is { } step) Phases.Add(step.Phase);
            return Task.FromResult(new ApiResult(200, NmJson.Serialize(new WatchResponse { Request = Request })));
        }
        public Task<ApiResult> UploadBlobAsync(BlobUpload upload, string filePath, string contentType, CancellationToken token) => throw new NotSupportedException();
    }
}

using NightManager.Core.Json;
using NightManager.Core.Security;
using NightManager.Core.Startup;
using NightManager.Core.Sync;

namespace NightManager.Core.Tests;

public class StartupInventoryTests {
    private string root = null!;

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-startup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    // The shape of a real NINA profile: device ids and names nested deeper than the profile's own.
    private const string ProfileXml = """
        <Profile xmlns="http://schemas.datacontract.org/2004/07/NINA.Profile" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
          <CameraSettings><Id>ZWOptical_ZWO ASI1600MM Pro</Id></CameraSettings>
          <FilterWheelSettings><FilterWheelFilters><a:FilterInfo xmlns:a="x"><a:Name>Ha</a:Name></a:FilterInfo></FilterWheelFilters></FilterWheelSettings>
          <Id>b9561562-1f9f-46b6-a176-2e30db60b073</Id>
          <Name>Ridgeview Pier 1</Name>
          <SequenceSettings>
            <DefaultSequenceFolder>C:\Users\Observer\Documents\N.I.N.A</DefaultSequenceFolder>
            <SequencerTargetsFolder>C:\Users\Observer\Documents\N.I.N.A\Targets</SequencerTargetsFolder>
            <SequencerTemplatesFolder>C:\Users\Observer\Documents\N.I.N.A\Templates</SequencerTemplatesFolder>
          </SequenceSettings>
        </Profile>
        """;

    [Test]
    public void ReadsTheProfilesOwnIdNameAndSequenceFolders() {
        var profile = StartupInventoryScanner.ReadProfile(ProfileXml)!;
        Assert.That(profile.Id, Is.EqualTo("b9561562-1f9f-46b6-a176-2e30db60b073"));
        Assert.That(profile.Name, Is.EqualTo("Ridgeview Pier 1"));
        Assert.That(profile.SequenceFolder, Is.EqualTo(@"C:\Users\Observer\Documents\N.I.N.A"));
        Assert.That(profile.TemplatesFolder, Is.EqualTo(@"C:\Users\Observer\Documents\N.I.N.A\Templates"));
    }

    [Test]
    public void SkipsFilesThatArentProfiles() {
        Assert.That(StartupInventoryScanner.ReadProfile("<Other><Id>b9561562-1f9f-46b6-a176-2e30db60b073</Id></Other>"), Is.Null);
        Assert.That(StartupInventoryScanner.ReadProfile("<Profile><Id>not-a-guid</Id></Profile>"), Is.Null);
    }

    [Test]
    public void ListsTheProfileNinaHasOpen() {
        // NINA holds the profile it's using open for writing (only reads shared): it must still be listed.
        var path = Path.Combine(root, "open.profile");
        File.WriteAllText(path, ProfileXml);
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        Assert.That(StartupInventoryScanner.Profiles(root).Select(p => p.Name), Is.EqualTo(new[] { "Ridgeview Pier 1" }));
    }

    [Test]
    public void ListsProfilesFromTheFolderSkippingDamagedOnes() {
        File.WriteAllText(Path.Combine(root, "a.profile"), ProfileXml);
        File.WriteAllText(Path.Combine(root, "b.profile"), "<Profile><Id>");
        Assert.That(StartupInventoryScanner.Profiles(root).Select(p => p.Name), Is.EqualTo(new[] { "Ridgeview Pier 1" }));
    }

    [Test]
    public void OnlyWholeSequencesAreOffered() {
        var templates = Directory.CreateDirectory(Path.Combine(root, "Templates")).FullName;
        File.WriteAllText(Path.Combine(templates, "TS_Loop_West.json"), """{"$id":"1","$type":"NINA.Sequencer.Container.SequenceRootContainer, NINA.Sequencer","Name":"x"}""");
        File.WriteAllText(Path.Combine(templates, "Flat Capture.template.json"), """{"$id":"1","$type":"NINA.Sequencer.Container.SequentialContainer, NINA.Sequencer"}""");
        File.WriteAllText(Path.Combine(root, "notes.json"), """{"hello":1}""");
        var found = StartupInventoryScanner.Sequences([root, templates]);
        Assert.That(found.Select(s => s.Name), Is.EqualTo(new[] { "TS_Loop_West" }), "listed once although both folders contain it");
    }
}

public class StartupInventoryBuilderTests {
    [Test]
    public void GathersProfilesSequencesNinaAndWhichRigsAllowStartingASequence() {
        var root = Path.Combine(Path.GetTempPath(), "nm-inv-" + Guid.NewGuid().ToString("N"));
        try {
            var local = Path.Combine(root, "local");
            var profiles = Directory.CreateDirectory(Path.Combine(local, "NINA", "Profiles")).FullName;
            var seq = Directory.CreateDirectory(Path.Combine(root, "seq")).FullName;
            const string a = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", b = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
            foreach (var (id, name) in new[] { (a, "LEFT"), (b, "RIGHT") }) {
                File.WriteAllText(Path.Combine(profiles, id + ".profile"),
                    $"<Profile xmlns=\"x\"><Id>{id}</Id><Name>{name}</Name><SequenceSettings><DefaultSequenceFolder>{seq}</DefaultSequenceFolder></SequenceSettings></Profile>");
            }
            File.WriteAllText(Path.Combine(seq, "Loop.json"), "{\"$type\":\"NINA.Sequencer.Container.SequenceRootContainer, NINA.Sequencer\"}");
            var nm = Path.Combine(root, "nm");
            Directory.CreateDirectory(Path.Combine(nm, "rigs", a));
            File.WriteAllText(Path.Combine(nm, "rigs", a, "settings.json"), "{\"allowStartFromApp\": true}");
            Directory.CreateDirectory(Path.Combine(nm, "rigs", b));
            File.WriteAllText(Path.Combine(nm, "rigs", b, "session.json"), "{}");
            var nina = Directory.CreateDirectory(Path.Combine(root, "pf", StartupDefaults.NinaFolderName)).FullName;
            File.WriteAllText(Path.Combine(nina, "NINA.exe"), "");

            var inventory = StartupInventoryBuilder.Build(new LauncherSettings { Enabled = true }, nm, local, Path.Combine(root, "pf"));
            Assert.That(inventory.Profiles.Select(p => p.Name), Is.EqualTo(new[] { "LEFT", "RIGHT" }));
            Assert.That(inventory.Sequences.Select(s => s.Name), Is.EqualTo(new[] { "Loop" }));
            Assert.That(inventory.NinaFound, Is.True);
            Assert.That(inventory.SequenceStartAllowed, Is.EqualTo(new[] { a }));
            Assert.That(File.Exists(Path.Combine(nm, "rigs", b, "settings.json")), Is.False, "reading never creates a rig's settings");
            Assert.That(StartupInventoryBuilder.OpenSessions(nm, inventory.Profiles), Is.EquivalentTo(new[] { b }));
        } finally {
            Directory.Delete(root, recursive: true);
        }
    }
}

public class LaunchPlannerTests {
    private static readonly ProfileInfo Right = new() { Id = "11111111-1111-1111-1111-111111111111", Name = "Rig B" };
    private static readonly ProfileInfo Left = new() { Id = "22222222-2222-2222-2222-222222222222", Name = "Rig A" };
    private const string Sequence = @"C:\Seq\TS_Loop_West.json";

    private static LaunchPlanner.Context Context(StartupPlan plan, ISet<string>? allowed = null, ISet<string>? running = null, ISet<string>? resume = null) => new() {
        Plan = plan, Profiles = [Left, Right],
        SequenceStartAllowed = (IReadOnlySet<string>)(allowed ?? new HashSet<string> { Left.Id, Right.Id }),
        Running = (IReadOnlySet<string>)(running ?? new HashSet<string>()),
        Resume = (IReadOnlySet<string>)(resume ?? new HashSet<string>()),
        FileExists = path => path == Sequence,
    };

    private static StartupPlan Twin(bool runLeft = true) => new() {
        Enabled = true, MasterProfileId = Right.Id,
        Profiles = [
            new PlanProfile { ProfileId = Left.Id, SequencePath = Sequence, RunSequence = runLeft },
            new PlanProfile { ProfileId = Right.Id },
        ],
    };

    [Test]
    public void TheMasterStartsFirstAndTheOthersADelayAfter() {
        var steps = LaunchPlanner.Plan(Context(Twin()));
        Assert.That(steps.Select(s => s.ProfileName), Is.EqualTo(new[] { "Rig B", "Rig A" }));
        Assert.That(steps[0].DelayBefore, Is.EqualTo(TimeSpan.Zero));
        Assert.That(steps[1].DelayBefore, Is.EqualTo(TimeSpan.FromSeconds(60)));
    }

    [Test]
    public void NothingStartsWhenANinaOpenedByHandIsRunning() {
        var steps = LaunchPlanner.Plan(Context(Twin(), running: new HashSet<string> { LaunchPlanner.UnknownProfile }));
        Assert.That(steps, Has.Count.EqualTo(2));
        Assert.That(steps.All(s => s.Skipped is not null), Is.True);
    }

    [Test]
    public void ArgumentsLoadTheProfileTheSequenceAndStartIt() {
        var left = LaunchPlanner.Plan(Context(Twin())).Single(s => s.ProfileId == Left.Id);
        Assert.That(left.Arguments, Is.EqualTo(new[] { "--profileid", Left.Id, "--sequencefile", Sequence, "--runsequence" }));
        var right = LaunchPlanner.Plan(Context(Twin())).Single(s => s.ProfileId == Right.Id);
        Assert.That(right.Arguments, Is.EqualTo(new[] { "--profileid", Right.Id }));
    }

    [Test]
    public void ASequenceOnlyStartsWhereThePcAllowsIt() {
        var left = LaunchPlanner.Plan(Context(Twin(), allowed: new HashSet<string>())).Single(s => s.ProfileId == Left.Id);
        Assert.That(left.Arguments, Does.Not.Contain("--runsequence"));
        Assert.That(left.Arguments, Does.Contain("--sequencefile"), "still loaded, ready to start by hand");
        Assert.That(left.Note, Does.Contain("Allow starting the sequence"));
    }

    [Test]
    public void AMidNightRestartRunsTheSequenceEvenIfThePlanOnlyLoadsIt() {
        var left = LaunchPlanner.Plan(Context(Twin(runLeft: false), resume: new HashSet<string> { Left.Id })).Single(s => s.ProfileId == Left.Id);
        Assert.That(left.RunSequence, Is.True);
        Assert.That(left.Resuming, Is.True);
    }

    [Test]
    public void AMissingSequenceStartsNinaWithoutIt() {
        var plan = Twin() with { Profiles = [new PlanProfile { ProfileId = Left.Id, SequencePath = @"C:\gone.json", RunSequence = true }] };
        var step = LaunchPlanner.Plan(Context(plan)).Single();
        Assert.That(step.Arguments, Is.EqualTo(new[] { "--profileid", Left.Id }));
        Assert.That(step.Note, Does.Contain("gone.json"));
    }

    [Test]
    public void RunningOrMissingProfilesAreSkippedAndDontDelayTheNext() {
        var plan = new StartupPlan {
            Enabled = true, MasterProfileId = Right.Id,
            Profiles = [new PlanProfile { ProfileId = Right.Id }, new PlanProfile { ProfileId = "33333333-3333-3333-3333-333333333333" }, new PlanProfile { ProfileId = Left.Id }],
        };
        var steps = LaunchPlanner.Plan(Context(plan, running: new HashSet<string> { Right.Id }));
        Assert.That(steps[0].Skipped, Does.Contain("already running"));
        Assert.That(steps[1].Skipped, Does.Contain("isn't on this PC"));
        Assert.That(steps[2].DelayBefore, Is.EqualTo(TimeSpan.Zero), "nothing was started before it");
    }

    [Test]
    public void ProfilesSwitchedOffOrAPlanSwitchedOffStartNothing() {
        Assert.That(LaunchPlanner.Plan(Context(Twin() with { Enabled = false })), Is.Empty);
        var plan = Twin() with { Profiles = [new PlanProfile { ProfileId = Left.Id, Start = false }] };
        Assert.That(LaunchPlanner.Plan(Context(plan)), Is.Empty);
    }

    [Test]
    public void TheDelayIsClamped() {
        Assert.That(LaunchPlanner.Plan(Context(Twin() with { DelaySeconds = 1 }))[1].DelayBefore, Is.EqualTo(TimeSpan.FromSeconds(StartupDefaults.MinDelaySeconds)));
    }

    [Test]
    public void ResumeOnlyBeforeDawn() {
        var now = new DateTimeOffset(2026, 10, 21, 2, 0, 0, TimeSpan.Zero);
        var rigs = new[] {
            new RigResumeInfo { ProfileId = Left.Id, LostWhileImaging = true, NightEndsAt = now.AddHours(3) },
            new RigResumeInfo { ProfileId = Right.Id, LostWhileImaging = true, NightEndsAt = now.AddHours(-1) },
            new RigResumeInfo { ProfileId = "x", LostWhileImaging = false, NightEndsAt = now.AddHours(3) },
            new RigResumeInfo { ProfileId = "y", LostWhileImaging = true },
        };
        Assert.That(LaunchPlanner.ResumeSet(rigs, now), Is.EquivalentTo(new[] { Left.Id }));
    }

    [Test]
    public void CommandLinesQuotePathsWithSpaces() {
        Assert.That(LaunchPlanner.CommandLine(["--profileid", "abc", "--sequencefile", @"C:\My Seq\Loop.json"]),
            Is.EqualTo(@"--profileid abc --sequencefile ""C:\My Seq\Loop.json"""));
        Assert.That(LaunchPlanner.CommandLine([@"C:\Folder With Space\"]), Is.EqualTo(@"""C:\Folder With Space\\"""));
    }
}

public class LauncherRunnerTests {
    private static readonly ProfileInfo Right = new() { Id = "11111111-1111-1111-1111-111111111111", Name = "Rig B" };
    private static readonly ProfileInfo Left = new() { Id = "22222222-2222-2222-2222-222222222222", Name = "Rig A" };
    private string root = null!;
    private ApiCredential credential = null!;

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-launcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        ApiCredential.TryParse("nm2_key1_0123456789abcdef0123456789abcdefXYZ", out var key);
        credential = key!;
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private sealed class Host : ILauncherHost {
        public readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<IReadOnlyList<string>> Started = [];
        public readonly List<TimeSpan> Waits = [];
        public bool Fails;
        public DateTimeOffset Now { get; set; } = new(2026, 10, 21, 2, 0, 0, TimeSpan.Zero);
        public IReadOnlySet<string> RunningProfiles() => Running;
        public bool Start(string ninaPath, IReadOnlyList<string> arguments) {
            Started.Add(arguments);
            if (!Fails) Running.Add(arguments[1]);
            return true;
        }
        public Task Delay(TimeSpan delay, CancellationToken token) { Waits.Add(delay); Now += delay; return Task.CompletedTask; }
    }

    private sealed class Server : IApiTransport {
        public LauncherPlanResponse? Plan;
        public readonly List<LauncherStatus> Statuses = [];
        public int PlanCalls;
        /// <summary>Answers to the next plan requests, in order; once used up, <see cref="Plan"/> answers as before.</summary>
        public readonly Queue<ApiResult> PlanAnswers = new();
        /// <summary>The host's clock, so each request's time is recorded.</summary>
        public Func<DateTimeOffset>? Clock;
        public readonly List<(string Path, DateTimeOffset At)> Calls = [];
        public IEnumerable<DateTimeOffset> PlanTimes => Calls.Where(c => c.Path == LauncherRunner.PlanPath).Select(c => c.At);
        /// <summary>Plan requests throw, as a transport does for a failure it doesn't turn into a status 0 answer.</summary>
        public bool PlanThrows;
        public Task<ApiResult> PostJsonAsync(string path, string json, ApiCredential? credential, CancellationToken token) {
            if (Clock is not null) Calls.Add((path, Clock()));
            if (path == LauncherRunner.PlanPath) {
                PlanCalls++;
                if (PlanThrows) throw new HttpRequestException("No such host is known.");
                if (PlanAnswers.TryDequeue(out var answer)) return Task.FromResult(answer);
                return Task.FromResult(Plan is null ? new ApiResult(0, null, Error: "offline") : new ApiResult(200, NmJson.Serialize(Plan)));
            }
            Statuses.Add(NmJson.Deserialize<LauncherStatus>(json)!);
            return Task.FromResult(new ApiResult(204, null));
        }
        public Task<ApiResult> UploadBlobAsync(Contracts.BlobUpload upload, string filePath, string contentType, CancellationToken token) => throw new NotSupportedException();
    }

    private LauncherRunner.Inputs Inputs(bool enabled = true, ISet<string>? openSessions = null) => new() {
        Settings = new LauncherSettings { Enabled = true && enabled },
        Inventory = new StartupInventory {
            Profiles = [Left, Right], NinaFound = true, NinaPath = @"C:\NINA\NINA.exe",
            // A plan can only name a sequence this PC lists.
            Sequences = [new SequenceFile { Path = Path.Combine(root, "loop.json"), Name = "loop" }],
            SequenceStartAllowed = [Left.Id, Right.Id],
        },
        OpenSessions = (IReadOnlySet<string>)(openSessions ?? new HashSet<string>()),
        NetworkWait = TimeSpan.FromMinutes(1),
    };

    private static LauncherPlanResponse TwinPlan(bool lostWhileImaging = false, DateTimeOffset? dawn = null) => new() {
        Plan = new StartupPlan {
            Enabled = true, MasterProfileId = Right.Id,
            Profiles = [new PlanProfile { ProfileId = Left.Id }, new PlanProfile { ProfileId = Right.Id }],
        },
        Rigs = [new RigResumeInfo { ProfileId = Left.Id, LostWhileImaging = lostWhileImaging, NightEndsAt = dawn }],
    };

    [Test]
    public async Task WhenNinaIsNotFoundTheStatusSentHasNoPathInIt() {
        var server = new Server { Plan = TwinPlan() };
        var inputs = Inputs();
        inputs = inputs with { Inventory = inputs.Inventory with { NinaFound = false, NinaPath = @"D:\Astro Data\Tools\NINA.exe" } };
        var result = await new LauncherRunner(new Host(), server, () => credential, Path.Combine(root, "plan.json")).RunAsync(inputs, CancellationToken.None);

        Assert.That(result.Status.Phase, Is.EqualTo("failed"));
        var sent = NmJson.Serialize(server.Statuses.Last());
        Assert.That(server.Statuses.Last().Message, Does.StartWith("NINA wasn't found"));
        Assert.That(sent, Does.Not.Contain(@":\").And.Not.Contain(@"\\").And.Not.Contain("Astro Data").And.Not.Contain("Tools"));
    }

    [Test]
    public async Task ABootStartsTheMasterThenTheOtherAMinuteLaterAndReportsEachStep() {
        var host = new Host();
        var server = new Server { Plan = TwinPlan() };
        var result = await new LauncherRunner(host, server, () => credential, Path.Combine(root, "plan.json")).RunAsync(Inputs(), CancellationToken.None);

        Assert.That(host.Started.Select(a => a[1]), Is.EqualTo(new[] { Right.Id, Left.Id }));
        Assert.That(host.Waits, Does.Contain(TimeSpan.FromSeconds(60)));
        Assert.That(result.Status.Phase, Is.EqualTo("started"));
        Assert.That(server.Statuses.First().Phase, Is.EqualTo("launching"));
        Assert.That(server.Statuses.Last().Instances.Select(i => i.State), Is.All.EqualTo("started"));
    }

    [Test]
    public async Task ANinaThatDoesntComeUpIsReportedAsFailed() {
        var host = new Host { Fails = true };
        var result = await new LauncherRunner(host, new Server { Plan = TwinPlan() }, () => credential, Path.Combine(root, "plan.json")).RunAsync(Inputs(), CancellationToken.None);
        Assert.That(result.Status.Phase, Is.EqualTo("failed"));
    }

    [Test]
    public async Task WithoutNetworkTheLastPlanIsUsedAndAnOpenSessionResumesBeforeDawn() {
        var cache = Path.Combine(root, "plan.json");
        var host = new Host();
        var plan = TwinPlan(dawn: host.Now.AddHours(4)) with {
            Plan = TwinPlan().Plan with { Profiles = [new PlanProfile { ProfileId = Left.Id, SequencePath = Path.Combine(root, "loop.json") }] },
        };
        File.WriteAllText(Path.Combine(root, "loop.json"), "{}");
        await new LauncherRunner(host, new Server { Plan = plan }, () => credential, cache).RunAsync(Inputs(), CancellationToken.None);

        // Next boot: no network, the plugin's session for LEFT was still open.
        host.Running.Clear();
        host.Started.Clear();
        var offline = new Server();
        var result = await new LauncherRunner(host, offline, () => credential, cache).RunAsync(Inputs(openSessions: new HashSet<string> { Left.Id }), CancellationToken.None);
        Assert.That(result.UsedCachedPlan, Is.True);
        Assert.That(offline.PlanCalls, Is.GreaterThan(1), "kept trying while the network came up");
        Assert.That(host.Started.Single(), Does.Contain("--runsequence"));
        Assert.That(result.Status.Reason, Is.EqualTo("resume"));
    }

    [Test]
    public async Task OffInTheAppOrOnThePcStartsNothing() {
        var host = new Host();
        var off = new Server { Plan = TwinPlan() with { Plan = TwinPlan().Plan with { Enabled = false } } };
        var result = await new LauncherRunner(host, off, () => credential, Path.Combine(root, "plan.json")).RunAsync(Inputs(), CancellationToken.None);
        Assert.That(result.Status.Phase, Is.EqualTo("disabled"));
        Assert.That(host.Started, Is.Empty);

        var result2 = await new LauncherRunner(host, new Server { Plan = TwinPlan() }, () => credential, Path.Combine(root, "plan2.json")).RunAsync(Inputs(enabled: false), CancellationToken.None);
        Assert.That(result2.Status.Phase, Is.EqualTo("disabled"));
        Assert.That(host.Started, Is.Empty);
    }

    // MARK: 429 from launcher/plan (the server's limit: 60 an hour per observatory; Retry-After = seconds to the hour)

    /// <summary>The Launcher's own boot wait (Program.cs leaves Inputs.NetworkWait at its default).</summary>
    private static readonly TimeSpan BootWait = TimeSpan.FromMinutes(3);

    private static ApiResult Refusal(int status, int? retryAfterSeconds) =>
        new(status, """{"error":"rate_limited","message":"Too many startup requests."}""", retryAfterSeconds is { } s ? TimeSpan.FromSeconds(s) : null);

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " UTC";

    [TestCase(40)]
    [TestCase(180)] // exactly the time left: asked again, at the deadline
    public async Task A429WithRetryAfterWithinTheBootWaitAsksAgainExactlyThenAndNotBefore(int seconds) {
        var host = new Host();
        var boot = host.Now;
        var log = new HubLinkTests.RecordingLog();
        var server = new Server { Plan = TwinPlan(), Clock = () => host.Now };
        server.PlanAnswers.Enqueue(Refusal(429, seconds));
        var result = await new LauncherRunner(host, server, () => credential, Path.Combine(root, "plan.json"), log)
            .RunAsync(Inputs() with { NetworkWait = BootWait }, CancellationToken.None);

        Assert.That(server.PlanTimes, Is.EqualTo(new[] { boot, boot.AddSeconds(seconds) }));
        Assert.That(result.UsedCachedPlan, Is.False);
        Assert.That(result.Status.Phase, Is.EqualTo("started"));
        var refused = log.Lines.Where(l => l.Message.Contains("refused")).ToList();
        Assert.That(refused, Has.Count.EqualTo(1));
        Assert.That(refused[0].Level, Is.EqualTo("Info"));
        Assert.That(refused[0].Message, Does.Contain("trying again at " + Utc(boot.AddSeconds(seconds))));
    }

    [TestCase(181)]
    [TestCase(3540)]
    public async Task A429WithRetryAfterBeyondTheBootWaitUsesTheSavedPlanAtOnceWithoutAskingAgain(int seconds) {
        var cache = Path.Combine(root, "plan.json");
        File.WriteAllText(cache, NmJson.Serialize(TwinPlan()));
        var host = new Host();
        var boot = host.Now;
        var log = new HubLinkTests.RecordingLog();
        var server = new Server { Plan = TwinPlan(), Clock = () => host.Now };
        server.PlanAnswers.Enqueue(Refusal(429, seconds));
        var result = await new LauncherRunner(host, server, () => credential, cache, log)
            .RunAsync(Inputs() with { NetworkWait = BootWait }, CancellationToken.None);

        Assert.That(server.PlanCalls, Is.EqualTo(1));
        Assert.That(result.UsedCachedPlan, Is.True);
        Assert.That(server.Calls.First(c => c.Path == LauncherRunner.StatusPath).At, Is.EqualTo(boot), "no waiting before the saved plan is used");
        Assert.That(host.Started.Select(a => a[1]), Is.EqualTo(new[] { Right.Id, Left.Id }));
        // One Info line for the refusal; the fallback's own warning follows (see the wording tests below).
        var refused = log.Lines.Where(l => l.Level == "Info" && l.Message.Contains("refused")).ToList();
        Assert.That(refused, Has.Count.EqualTo(1));
        Assert.That(refused[0].Message, Does.Contain("not asking again"));
    }

    [Test]
    public async Task A429WithRetryAfterBeyondTheBootWaitAndNoSavedPlanGivesUpAtOnce() {
        var host = new Host();
        var boot = host.Now;
        var server = new Server { Plan = TwinPlan(), Clock = () => host.Now };
        server.PlanAnswers.Enqueue(Refusal(429, 3540));
        var result = await new LauncherRunner(host, server, () => credential, Path.Combine(root, "plan.json"))
            .RunAsync(Inputs() with { NetworkWait = BootWait }, CancellationToken.None);

        Assert.That(server.PlanCalls, Is.EqualTo(1));
        Assert.That(host.Waits, Is.Empty);
        Assert.That(host.Now, Is.EqualTo(boot));
        Assert.That(result.Status.Phase, Is.EqualTo("failed"));
        Assert.That(result.Status.Message, Is.EqualTo("The server refused the startup plan for now and there is no saved plan."));
        Assert.That(host.Started, Is.Empty);
    }

    [TestCase(1, 180, new[] { 0, 5 })]   // a Retry-After shorter than 5 s: still 5 s between requests
    [TestCase(4, 180, new[] { 0, 5 })]
    [TestCase(5, 180, new[] { 0, 5 })]
    [TestCase(1, 3, new[] { 0 })]        // 5 s would pass the 3 s boot wait: no second request
    public async Task AfterA429TheNextRequestWaitsAtLeastFiveSeconds(int retryAfterSeconds, int bootWaitSeconds, int[] expectedAt) {
        var host = new Host();
        var boot = host.Now;
        var server = new Server { Plan = TwinPlan(), Clock = () => host.Now };
        server.PlanAnswers.Enqueue(Refusal(429, retryAfterSeconds));
        var log = new HubLinkTests.RecordingLog();
        await new LauncherRunner(host, server, () => credential, Path.Combine(root, "plan.json"), log)
            .RunAsync(Inputs() with { NetworkWait = TimeSpan.FromSeconds(bootWaitSeconds) }, CancellationToken.None);

        Assert.That(server.PlanTimes, Is.EqualTo(expectedAt.Select(s => boot.AddSeconds(s))));
        if (expectedAt.Length > 1) Assert.That(log.Lines.Single(l => l.Level == "Info" && l.Message.Contains("refused")).Message, Does.Contain("trying again at " + Utc(boot.AddSeconds(expectedAt[1]))));
    }

    // MARK: what the fallback says, by cause

    [TestCase(3540, true)]
    [TestCase(3540, false)]
    [TestCase(null, true)]   // 429s without Retry-After until the boot wait ends
    [TestCase(null, false)]
    public async Task WhenTheServerRefusedTheFallbackSaysSoNotNoNetwork(int? retryAfterSeconds, bool saved) {
        var cache = Path.Combine(root, "plan.json");
        if (saved) File.WriteAllText(cache, NmJson.Serialize(TwinPlan()));
        var host = new Host();
        var server = new Server { Clock = () => host.Now };
        for (var i = 0; i < 20; i++) server.PlanAnswers.Enqueue(Refusal(429, retryAfterSeconds));
        var log = new HubLinkTests.RecordingLog();
        var result = await new LauncherRunner(host, server, () => credential, cache, log)
            .RunAsync(Inputs() with { NetworkWait = BootWait }, CancellationToken.None);

        var warning = log.Lines.Where(l => l.Level == "Warning").Select(l => l.Message).Single();
        Assert.That(warning, Is.EqualTo(saved
            ? "Launcher: the server refused the plan for now; using the last saved plan."
            : "Launcher: the server refused the plan for now and there is no saved plan; NINA isn't started."));
        Assert.That(result.UsedCachedPlan, Is.True);
        if (!saved) Assert.That(result.Status.Message, Is.EqualTo("The server refused the startup plan for now and there is no saved plan."));
    }

    [TestCase(false, true)]
    [TestCase(false, false)]
    [TestCase(true, true)]   // a 429 first, then the network went: the last cause counts
    [TestCase(true, false)]
    public async Task WhenTheNetworkWasDownTheFallbackStillSaysNoNetwork(bool refusedFirst, bool saved) {
        var cache = Path.Combine(root, "plan.json");
        if (saved) File.WriteAllText(cache, NmJson.Serialize(TwinPlan()));
        var host = new Host();
        var server = new Server { Clock = () => host.Now }; // no plan: every other request fails as offline
        if (refusedFirst) server.PlanAnswers.Enqueue(Refusal(429, null));
        var log = new HubLinkTests.RecordingLog();
        var result = await new LauncherRunner(host, server, () => credential, cache, log)
            .RunAsync(Inputs() with { NetworkWait = BootWait }, CancellationToken.None);

        var warning = log.Lines.Where(l => l.Level == "Warning").Select(l => l.Message).Single();
        Assert.That(warning, Is.EqualTo(saved ? "Launcher: no network; using the last saved plan." : "Launcher: no network and no saved plan; NINA isn't started."));
        if (!saved) Assert.That(result.Status.Message, Is.EqualTo("No network and no saved startup plan."));
    }

    [TestCase(429, null)]
    [TestCase(429, 0)]
    [TestCase(503, null)]
    [TestCase(503, 40)] // only a 429's Retry-After is followed
    [TestCase(500, null)]
    public async Task OtherRefusalsKeepTheUsualScheduleUntilTheBootWaitEnds(int status, int? retryAfterSeconds) {
        var host = new Host();
        var boot = host.Now;
        var server = new Server { Clock = () => host.Now };
        for (var i = 0; i < 20; i++) server.PlanAnswers.Enqueue(Refusal(status, retryAfterSeconds));
        var result = await new LauncherRunner(host, server, () => credential, Path.Combine(root, "plan.json"))
            .RunAsync(Inputs() with { NetworkWait = BootWait }, CancellationToken.None);

        // 5, 10, 20, then every 30 s; the next one (at 185 s) would be past the 3 min.
        Assert.That(server.PlanTimes, Is.EqualTo(new[] { 0, 5, 15, 35, 65, 95, 125, 155 }.Select(s => boot.AddSeconds(s))));
        Assert.That(result.Status.Phase, Is.EqualTo("failed"));
    }

    // MARK: the fallback names what went wrong (no network, an error answer, a rejected sign-in, not paired)

    private static readonly int[] UsualSchedule = [0, 5, 15, 35, 65, 95, 125, 155];

    /// <summary>Every plan request answered with <paramref name="answer"/> (null: the network is down, status 0).</summary>
    private async Task<(LauncherRunner.Result Result, string Warning, int[] At, bool Started)> Fallback(ApiResult? answer, bool saved, bool paired = true, bool throws = false) {
        var cache = Path.Combine(root, "plan.json");
        if (saved) File.WriteAllText(cache, NmJson.Serialize(TwinPlan()));
        var host = new Host();
        var boot = host.Now;
        var server = new Server { Clock = () => host.Now, PlanThrows = throws };
        if (answer is not null) for (var i = 0; i < 20; i++) server.PlanAnswers.Enqueue(answer);
        var log = new HubLinkTests.RecordingLog();
        var result = await new LauncherRunner(host, server, () => paired ? credential : null, cache, log)
            .RunAsync(Inputs() with { NetworkWait = BootWait }, CancellationToken.None);
        return (result, log.Lines.Last(l => l.Level == "Warning").Message,
            server.PlanTimes.Select(t => (int)(t - boot).TotalSeconds).ToArray(), host.Started.Count > 0);
    }

    [TestCase(false, true)]
    [TestCase(false, false)]
    [TestCase(true, true)]   // the request throws instead of answering status 0
    [TestCase(true, false)]
    public async Task NoHttpAnswerAtAllStillSaysNoNetwork(bool throws, bool saved) {
        var (result, warning, at, started) = await Fallback(null, saved, throws: throws);
        Assert.That(warning, Is.EqualTo(saved ? "Launcher: no network; using the last saved plan." : "Launcher: no network and no saved plan; NINA isn't started."));
        if (!saved) Assert.That(result.Status.Message, Is.EqualTo("No network and no saved startup plan."));
        Assert.That(at, Is.EqualTo(UsualSchedule));
        Assert.That(started, Is.EqualTo(saved));
    }

    [TestCase(503, true)]
    [TestCase(503, false)]
    [TestCase(500, true)]
    [TestCase(400, false)]
    public async Task AnErrorAnswerSaysTheServerAnsweredWithAnErrorNotNoNetwork(int status, bool saved) {
        var (result, warning, at, started) = await Fallback(Refusal(status, null), saved);
        Assert.That(warning, Is.EqualTo(saved
            ? $"Launcher: the server answered with an error (HTTP {status}); using the last saved plan."
            : $"Launcher: the server answered with an error (HTTP {status}) and there is no saved plan; NINA isn't started."));
        Assert.That(warning, Does.Not.Contain("no network"));
        if (!saved) Assert.That(result.Status.Message, Is.EqualTo($"The server answered with an error (HTTP {status}) and there is no saved startup plan."));
        // Same retries as before: only the words changed.
        Assert.That(at, Is.EqualTo(UsualSchedule));
        Assert.That(started, Is.EqualTo(saved));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A404StopsAtOnceAsBeforeAndSaysTheServerAnsweredWithAnError(bool saved) {
        var (result, warning, at, _) = await Fallback(Refusal(404, null), saved);
        Assert.That(at, Is.EqualTo(new[] { 0 }));
        Assert.That(warning, Is.EqualTo(saved
            ? "Launcher: the server answered with an error (HTTP 404); using the last saved plan."
            : "Launcher: the server answered with an error (HTTP 404) and there is no saved plan; NINA isn't started."));
        if (!saved) Assert.That(result.Status.Message, Is.EqualTo("The server answered with an error (HTTP 404) and there is no saved startup plan."));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AnEmptySuccessAnswerSaysTheServerSentNoPlan(bool saved) {
        var (result, warning, at, _) = await Fallback(new ApiResult(204, ""), saved);
        Assert.That(warning, Is.EqualTo(saved
            ? "Launcher: the server answered without a plan (HTTP 204); using the last saved plan."
            : "Launcher: the server answered without a plan (HTTP 204) and there is no saved plan; NINA isn't started."));
        if (!saved) Assert.That(result.Status.Message, Is.EqualTo("The server answered without a plan (HTTP 204) and there is no saved startup plan."));
        Assert.That(at, Is.EqualTo(UsualSchedule));
    }

    [TestCase(401, true)]
    [TestCase(401, false)]
    public async Task ARejectedSignInSaysSoAndToPairThePcAgain(int status, bool saved) {
        var (result, warning, at, started) = await Fallback(new ApiResult(status, """{"error":"unauthorized"}"""), saved);
        const string Advice = " Pair this PC again: in NINA, Options → Plugins → The Night Manager → Pair, then type the code in The Night Manager app (Add observatory).";
        Assert.That(at, Is.EqualTo(new[] { 0 }), "stops at once, as before");
        Assert.That(warning, Is.EqualTo(saved
            ? $"Launcher: the server rejected this PC's sign-in (HTTP {status}); using the last saved plan." + Advice
            : $"Launcher: the server rejected this PC's sign-in (HTTP {status}) and there is no saved plan; NINA isn't started." + Advice));
        if (!saved) Assert.That(result.Status.Message, Is.EqualTo($"The server rejected this PC's sign-in (HTTP {status}) and there is no saved startup plan." + Advice));
        Assert.That(started, Is.EqualTo(saved));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A403IsAnErrorAnswerWithoutPairingAdviceAndStillStopsAtOnce(bool saved) {
        var (result, warning, at, started) = await Fallback(new ApiResult(403, """{"error":"forbidden"}"""), saved);
        Assert.That(at, Is.EqualTo(new[] { 0 }), "stops at once, as before");
        Assert.That(warning, Is.EqualTo(saved
            ? "Launcher: the server answered with an error (HTTP 403); using the last saved plan."
            : "Launcher: the server answered with an error (HTTP 403) and there is no saved plan; NINA isn't started."));
        Assert.That(warning, Does.Not.Contain("Pair"));
        if (!saved) Assert.That(result.Status.Message, Is.EqualTo("The server answered with an error (HTTP 403) and there is no saved startup plan."));
        Assert.That(started, Is.EqualTo(saved));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ASignInRejectedForTheClockSaysTheClockNeverPairAgain(bool saved) {
        var (result, warning, at, _) = await Fallback(new ApiResult(401, null) { ClockSkew = true }, saved);
        const string Advice = " Correct the time in Windows' date and time settings.";
        Assert.That(at, Is.EqualTo(new[] { 0 }));
        Assert.That(warning, Is.EqualTo(saved
            ? "Launcher: the server rejected this PC's sign-in because the PC's clock is off; using the last saved plan." + Advice
            : "Launcher: the server rejected this PC's sign-in because the PC's clock is off and there is no saved plan; NINA isn't started." + Advice));
        Assert.That(warning, Does.Not.Contain("Pair"));
        if (!saved) {
            Assert.That(result.Status.Message, Is.EqualTo("The server rejected this PC's sign-in because the PC's clock is off and there is no saved startup plan." + Advice));
            Assert.That(result.Status.Message, Does.Not.Contain("Pair"));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task NotPairedSaysSoNotNoNetwork(bool saved) {
        var (result, warning, at, _) = await Fallback(null, saved, paired: false);
        Assert.That(at, Is.Empty, "nothing is asked without a pairing, as before");
        Assert.That(warning, Is.EqualTo(saved
            ? "Launcher: this PC isn't paired; using the last saved plan. Pair it: in NINA, Options → Plugins → The Night Manager → Pair, then type the code in The Night Manager app (Add observatory)."
            : "Launcher: this PC isn't paired and there is no saved plan; NINA isn't started. Pair it: in NINA, Options → Plugins → The Night Manager → Pair, then type the code in The Night Manager app (Add observatory)."));
        if (!saved) Assert.That(result.Status.Message, Is.EqualTo("This PC isn't paired and there is no saved startup plan. Pair it: in NINA, Options → Plugins → The Night Manager → Pair, then type the code in The Night Manager app (Add observatory)."));
    }

    [Test]
    public async Task TheLastAnswerDecidesTheWording() {
        // An error answer first, then the network went: "no network"; the network first, then an error answer: the error.
        var host = new Host();
        var server = new Server { Clock = () => host.Now };
        server.PlanAnswers.Enqueue(Refusal(503, null));
        var log = new HubLinkTests.RecordingLog();
        await new LauncherRunner(host, server, () => credential, Path.Combine(root, "plan.json"), log).RunAsync(Inputs() with { NetworkWait = BootWait }, CancellationToken.None);
        Assert.That(log.Lines.Last(l => l.Level == "Warning").Message, Is.EqualTo("Launcher: no network and no saved plan; NINA isn't started."));

        var host2 = new Host();
        var server2 = new Server { Clock = () => host2.Now };
        for (var i = 0; i < 7; i++) server2.PlanAnswers.Enqueue(new ApiResult(0, null, Error: "offline"));
        server2.PlanAnswers.Enqueue(Refusal(502, null));
        var log2 = new HubLinkTests.RecordingLog();
        await new LauncherRunner(host2, server2, () => credential, Path.Combine(root, "plan2.json"), log2).RunAsync(Inputs() with { NetworkWait = BootWait }, CancellationToken.None);
        Assert.That(server2.PlanCalls, Is.EqualTo(8));
        Assert.That(log2.Lines.Last(l => l.Level == "Warning").Message, Is.EqualTo("Launcher: the server answered with an error (HTTP 502) and there is no saved plan; NINA isn't started."));
    }
}

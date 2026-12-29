using NightManager.Core.Json;
using NightManager.Core.Startup;

namespace NightManager.Core.Tests;

public class SequenceCodesTests {
    private const string Loop = @"C:\Users\Robin\Documents\N.I.N.A\Sequences\TS_Forever_Loop.json";
    private const string Mosaic = @"D:\Astro\Private plans\Winter\Mosaic.json";
    private static readonly ProfileInfo Rig = new() {
        Id = "22222222-2222-2222-2222-222222222222", Name = "Rig A",
        SequenceFolder = @"C:\Users\Robin\Documents\N.I.N.A\Sequences", TemplatesFolder = @"C:\Users\Robin\Documents\N.I.N.A\Templates",
    };
    private static readonly IReadOnlyList<SequenceFile> Files = [
        new SequenceFile { Path = Loop, Name = "TS_Forever_Loop" },
        new SequenceFile { Path = Mosaic, Name = "Mosaic" },
    ];
    private static StartupInventory Inventory(bool ninaFound = true) => new() {
        Profiles = [Rig], Sequences = Files, NinaFound = ninaFound, NinaPath = @"C:\Users\Robin\Apps\NINA\NINA.exe",
        SequenceStartAllowed = [Rig.Id], LauncherEnabled = true,
    };

    [Test]
    public void TheCodeIsStable_DiffersPerFile_AndIgnoresLetterCase() {
        Assert.That(SequenceCodes.Code(Loop), Is.EqualTo(SequenceCodes.Code(Loop)));
        Assert.That(SequenceCodes.Code(Loop), Is.EqualTo(SequenceCodes.Code(Loop.ToUpperInvariant())).IgnoreCase, "Windows paths don't care about case");
        Assert.That(SequenceCodes.Code(Loop).Split('\\')[0], Is.EqualTo(SequenceCodes.Code(Loop.ToUpperInvariant()).Split('\\')[0]));
        Assert.That(SequenceCodes.Code(Loop).Split('\\')[0], Is.Not.EqualTo(SequenceCodes.Code(Mosaic).Split('\\')[0]));
        // Same name in another folder is another file.
        Assert.That(SequenceCodes.Code(@"E:\Other\TS_Forever_Loop.json"), Is.Not.EqualTo(SequenceCodes.Code(Loop)));
        Assert.That(SequenceCodes.Code(Loop), Does.Match(@"^seq:[0-9a-f]{12}\\TS_Forever_Loop\.json$"));
    }

    [Test]
    public void WhatIsSentHasNoDriveFolderOrUserName() {
        foreach (var inventory in new[] { Inventory(), Inventory(ninaFound: true) }) {
            var sent = NmJson.Serialize(inventory.ForUpload());
            Assert.That(sent, Does.Not.Contain("Robin").And.Not.Contain("Users").And.Not.Contain("Documents").And.Not.Contain("Private plans")
                .And.Not.Contain("Winter").And.Not.Contain("Astro").And.Not.Contain("C:").And.Not.Contain("D:").And.Not.Contain("Templates"));
            Assert.That(sent, Does.Contain("TS_Forever_Loop.json").And.Contain("\"name\":\"Mosaic\""));
        }
        var upload = Inventory().ForUpload();
        Assert.That(upload.Profiles.Single().SequenceFolder, Is.Null);
        Assert.That(upload.Profiles.Single().TemplatesFolder, Is.Null);
        Assert.That(upload.Profiles.Single().Name, Is.EqualTo("Rig A"));
        Assert.That(upload.NinaPath, Is.EqualTo("NINA.exe"));
        Assert.That(upload.Sequences.Select(s => s.Path), Is.All.StartsWith("seq:"));
        // The PC's own copy is untouched: the Launcher still has the real files.
        Assert.That(Inventory().Sequences[0].Path, Is.EqualTo(Loop));
        // Only when NINA wasn't found does the app show where it was looked for.
        // Not found either: the file name only. Where it was looked for is shown on the PC itself.
        Assert.That(Inventory(ninaFound: false).ForUpload().NinaPath, Is.EqualTo("NINA.exe"));
    }

    [Test]
    public void AppsThatShowTheLastPartOfAPathShowTheFileName() {
        var code = SequenceCodes.Code(Loop);
        // Android: path.substringAfterLast('\\').substringBeforeLast('.')
        var android = code[(code.LastIndexOf('\\') + 1)..];
        Assert.That(android[..android.LastIndexOf('.')], Is.EqualTo("TS_Forever_Loop"));
        // iOS: backslashes to slashes, last component, extension removed.
        var ios = code.Replace('\\', '/');
        ios = ios[(ios.LastIndexOf('/') + 1)..];
        Assert.That(ios[..ios.LastIndexOf('.')], Is.EqualTo("TS_Forever_Loop"));
    }

    [Test]
    public void ACodeBecomesTheFileAgainOnThisPc() {
        Assert.That(SequenceCodes.Resolve(Files, SequenceCodes.Code(Loop)), Is.EqualTo(Loop));
        Assert.That(SequenceCodes.Resolve(Files, SequenceCodes.Code(Mosaic)), Is.EqualTo(Mosaic));
        // The name after the code is for people: the code alone decides, with either slash or none.
        var hash = SequenceCodes.Code(Mosaic).Split('\\')[0];
        Assert.That(SequenceCodes.Resolve(Files, hash), Is.EqualTo(Mosaic));
        Assert.That(SequenceCodes.Resolve(Files, hash + "/Renamed in the app.json"), Is.EqualTo(Mosaic));
        Assert.That(SequenceCodes.Resolve(Files, hash.ToUpperInvariant() + @"\Mosaic.json"), Is.EqualTo(Mosaic));
    }

    [Test]
    public void AnOlderPlansFullPathCountsOnlyWhenThisPcListsIt() {
        Assert.That(SequenceCodes.Resolve(Files, Loop), Is.EqualTo(Loop));
        Assert.That(SequenceCodes.Resolve(Files, Loop.ToLowerInvariant()), Is.EqualTo(Loop));
        Assert.That(SequenceCodes.Resolve(Files, @"C:\Windows\System32\config\anything.json"), Is.Null);
        Assert.That(SequenceCodes.Resolve(Files, @"\\server\share\other.json"), Is.Null);
        Assert.That(SequenceCodes.Resolve(Files, @"..\..\secret.json"), Is.Null);
        Assert.That(SequenceCodes.Resolve(Files, SequenceCodes.Code(@"C:\not\listed.json")), Is.Null);
        Assert.That(SequenceCodes.Resolve(Files, "seq:"), Is.Null);
        Assert.That(SequenceCodes.Resolve(Files, @"seq:\Mosaic.json"), Is.Null);
        Assert.That(SequenceCodes.Resolve(Files, "TS_Forever_Loop.json"), Is.Null);
        Assert.That(SequenceCodes.Resolve(Files, null), Is.Null);
        Assert.That(SequenceCodes.Resolve(Files, "  "), Is.Null);
    }

    [Test]
    public void WithTheStartupHelperOffNothingOfThePcIsSent_AndSwitchingItOnSendsIt() {
        var off = (Inventory() with { LauncherEnabled = false }).ForUpload();
        var sent = NmJson.Serialize(off);
        Assert.That(off.Profiles, Is.Empty);
        Assert.That(off.Sequences, Is.Empty);
        Assert.That(off.SequenceStartAllowed, Is.Empty);
        Assert.That(off.NinaPath, Is.Empty);
        Assert.That(off.LauncherEnabled, Is.False, "the app is told it is off, and says to switch it on at the PC");
        Assert.That(off.NinaFound, Is.True, "no 'NINA wasn't found' warning in the app for a PC that told it nothing");
        Assert.That(sent, Does.Not.Contain("Rig A").And.Not.Contain("TS_Forever_Loop").And.Not.Contain("Mosaic").And.Not.Contain("Robin").And.Not.Contain("NINA.exe").And.Not.Contain(Rig.Id));
        // NINA not found and the helper off: still nothing of the PC, not even where NINA was looked for.
        Assert.That(NmJson.Serialize((Inventory(ninaFound: false) with { LauncherEnabled = false }).ForUpload()), Does.Not.Contain("Robin"));

        var on = Inventory().ForUpload();
        Assert.That(on.Profiles.Select(p => p.Name), Is.EqualTo(new[] { "Rig A" }));
        Assert.That(on.Sequences.Select(s => s.Name), Is.EqualTo(new[] { "TS_Forever_Loop", "Mosaic" }));
        Assert.That(on.LauncherEnabled, Is.True);
    }

    [Test]
    public void APlanWhoseOnlyPathIsToAFileNoLongerListedIsStillSavedAgainWithACode() {
        // The one-time re-save used to skip this plan and leave the full path on the server for good.
        var plan = new StartupPlan {
            Enabled = true, MasterProfileId = Rig.Id,
            Profiles = [new PlanProfile { ProfileId = Rig.Id, SequencePath = @"C:\Users\Robin\Documents\old night.json", RunSequence = true }],
        };
        Assert.That(plan.HasPaths(), Is.True, "a path that is not a code is a reason to save the plan again");

        var sent = plan.ForUpload(Files);
        Assert.That(NmJson.Serialize(sent), Does.Not.Contain("Robin").And.Not.Contain("Documents"));
        Assert.That(sent.Profiles[0].SequencePath, Does.StartWith("seq:").And.EndWith(@"\old night.json"));
        Assert.That(sent.HasPaths(), Is.False, "after that there is nothing left to change, and the marker may be written");
        Assert.That(new StartupPlan { Enabled = true, Profiles = [new PlanProfile { ProfileId = Rig.Id }] }.HasPaths(), Is.False);
    }

    [Test]
    public void APlanIsSentWithCodes_AndReadBackWithThisPcsFiles() {
        var plan = new StartupPlan {
            Enabled = true, MasterProfileId = Rig.Id,
            Profiles = [
                new PlanProfile { ProfileId = Rig.Id, SequencePath = Loop, RunSequence = true },
                new PlanProfile { ProfileId = "33333333-3333-3333-3333-333333333333", SequencePath = @"C:\Users\Robin\gone.json" },
                new PlanProfile { ProfileId = "44444444-4444-4444-4444-444444444444" },
            ],
        };
        Assert.That(plan.HasPaths(), Is.True);

        var sent = plan.ForUpload(Files);
        Assert.That(NmJson.Serialize(sent), Does.Not.Contain("Robin").And.Not.Contain("C:"));
        Assert.That(sent.Profiles[0].SequencePath, Is.EqualTo(SequenceCodes.Code(Loop)));
        Assert.That(sent.Profiles[0].RunSequence, Is.True);
        Assert.That(sent.Profiles[1].SequencePath, Does.StartWith("seq:").And.EndWith(@"\gone.json"), "a file that is gone keeps its place, without its folders");
        Assert.That(sent.Profiles[2].SequencePath, Is.Null);
        Assert.That(sent.HasPaths(), Is.False, "nothing left to change");
        Assert.That(sent.ForUpload(Files), Is.EqualTo(sent).Using<StartupPlan>((a, b) => NmJson.Serialize(a) == NmJson.Serialize(b)), "sending twice changes nothing");

        var here = sent.ForThisPc(Files);
        Assert.That(here.Profiles[0].SequencePath, Is.EqualTo(Loop));
        Assert.That(here.Profiles[1].SequencePath, Is.EqualTo(sent.Profiles[1].SequencePath), "still not found: kept as it came");
    }

    [Test]
    public void TheLauncherStartsACodedSequence_AndRefusesOneThisPcDoesNotList() {
        LaunchPlanner.Context Context(string? named) => new() {
            Plan = new StartupPlan { Enabled = true, MasterProfileId = Rig.Id, Profiles = [new PlanProfile { ProfileId = Rig.Id, SequencePath = named, RunSequence = true }] },
            Profiles = [Rig], SequenceStartAllowed = new HashSet<string> { Rig.Id }, Running = new HashSet<string>(), Resume = new HashSet<string>(),
            FileExists = _ => true, ResolveSequence = value => SequenceCodes.Resolve(Files, value),
        };

        var coded = LaunchPlanner.Plan(Context(SequenceCodes.Code(Loop))).Single();
        Assert.That(coded.Arguments, Is.EqualTo(new[] { "--profileid", Rig.Id, "--sequencefile", Loop, "--runsequence" }), "NINA gets the real file");
        Assert.That(coded.SequencePath, Is.EqualTo(Loop));

        var old = LaunchPlanner.Plan(Context(Loop)).Single();
        Assert.That(old.Arguments, Does.Contain(Loop), "a plan saved by an older version still works");

        var outside = LaunchPlanner.Plan(Context(@"C:\Elsewhere\Something.json")).Single();
        Assert.That(outside.Arguments, Is.EqualTo(new[] { "--profileid", Rig.Id }), "NINA still starts, without the file");
        Assert.That(outside.SequencePath, Is.Null);
        Assert.That(outside.RunSequence, Is.False);
        Assert.That(outside.Note, Does.StartWith("That sequence isn't in this PC's list"));
    }
}

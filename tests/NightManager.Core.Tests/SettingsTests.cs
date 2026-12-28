using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Settings;

namespace NightManager.Core.Tests;

public class SettingsTests {
    private string root = null!;

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    // Exactly what the first (single-rig) build wrote, including the numeric enum.
    private const string LegacyCombinedSettings = """
        {
          "schemaVersion": 1,
          "serviceUrl": "https://custom.example.org",
          "installationId": "3666a23494e44a63a19eae4626d543f2",
          "enabled": true,
          "uploadThumbnails": true,
          "thumbnailMaxDimension": 800,
          "thumbnailQuality": 80,
          "sendFileNames": false,
          "gradingSensitivity": 2,
          "writeCullList": true,
          "guidingAlertArcsec": 1.5,
          "allowedCommands": ["ping", "abortSequence", "parkMount"]
        }
        """;

    [Test]
    public void Installation_ReadsLegacyCombinedFile_KeepingInstallationId() {
        var path = Path.Combine(root, "settings.json");
        File.WriteAllText(path, LegacyCombinedSettings);

        var installation = InstallationSettings.Load(path);

        Assert.That(installation.InstallationId, Is.EqualTo("3666a23494e44a63a19eae4626d543f2"));
        Assert.That(installation.ServiceUrl, Is.EqualTo("https://custom.example.org"));
    }

    [Test]
    public void NewRig_IsSeededFromLegacySettings_ThenIndependent() {
        var legacy = Path.Combine(root, "settings.json");
        File.WriteAllText(legacy, LegacyCombinedSettings);
        var rigA = Path.Combine(root, "rigs", "a", "settings.json");
        var rigB = Path.Combine(root, "rigs", "b", "settings.json");

        var a = RigSettings.Load(rigA, legacy);
        Assert.That(a.SendFileNames, Is.False);
        Assert.That(a.GradingSensitivity, Is.EqualTo(GradingSensitivity.Strict));
        Assert.That(a.AllowedCommands, Is.EquivalentTo(new[] { CommandTypes.Ping, CommandTypes.AbortSequence, CommandTypes.ParkMount }));

        // Rig A disallows parking (e.g. it is a camera-only scope on a shared mount); rig B is unaffected.
        (a with { AllowedCommands = [CommandTypes.Ping] }).Save(rigA);
        var b = RigSettings.Load(rigB, legacy);

        Assert.That(RigSettings.Load(rigA, legacy).AllowedCommands, Is.EqualTo(new[] { CommandTypes.Ping }));
        Assert.That(b.AllowedCommands, Does.Contain(CommandTypes.ParkMount));
    }

    [Test]
    public void Installation_RejectsPlainHttpExceptLoopback() {
        Assert.That(new InstallationSettings { ServiceUrl = "http://example.com" }.Normalized().ServiceUrl, Is.EqualTo(InstallationSettings.DefaultServiceUrl));
        Assert.That(new InstallationSettings { ServiceUrl = "http://localhost:5001/api/" }.Normalized().ServiceUrl, Is.EqualTo("http://localhost:5001/api"));
    }

    [Test]
    public void CorruptRigSettings_AreBackedUpAndReset() {
        var path = Path.Combine(root, "rig", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");

        var settings = RigSettings.Load(path);

        Assert.That(settings.Enabled, Is.True);
        Assert.That(File.Exists(path + ".corrupt"), Is.True);
    }

    [Test]
    public void Everything_Optional_Is_On_By_Default_And_Each_Switch_Names_Its_Data() {
        Assert.That(new RigSettings().DataOff(), Is.Empty);
        var off = new RigSettings {
            SendSubReports = false, UploadThumbnails = false, OpticsAnalysis = false, LiveUpdates = false,
            LiveGuideGraph = false, ShareTargetScheduler = false, AllowPlansFromApp = false,
        }.DataOff();
        Assert.That(off, Is.EquivalentTo(new[] {
            DataFeatures.Frames, DataFeatures.Thumbnails, DataFeatures.Optics, DataFeatures.Live,
            DataFeatures.Guiding, DataFeatures.Scheduler, DataFeatures.Sequence,
        }));
    }

    [Test]
    public void Older_Settings_Files_Keep_Everything_On() {
        var path = Path.Combine(root, "rig.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "uploadThumbnails": true }""");
        Assert.That(RigSettings.Load(path).DataOff(), Is.Empty);
    }

    [Test]
    public void Research_Sharing_Is_Ticked_By_Default_And_Unticking_It_Says_Research() {
        Assert.That(new RigSettings().ShareResearchData, Is.True);
        Assert.That(new RigSettings().DataOff(), Does.Not.Contain("research"));
        // Unticked: the check-in's list holds the server's word for it, and nothing else changes.
        Assert.That(DataFeatures.Research, Is.EqualTo("research"));
        Assert.That(new RigSettings { ShareResearchData = false }.DataOff(), Is.EqualTo(new[] { "research" }));
        // Measuring the optics is its own switch: neither one moves the other.
        Assert.That(new RigSettings { OpticsAnalysis = false }.DataOff(), Is.EqualTo(new[] { DataFeatures.Optics }));
        Assert.That(new RigSettings { ShareResearchData = false }.OpticsAnalysis, Is.True);
    }

    [Test]
    public void The_Research_Untick_Is_Kept_When_Saved_And_Loaded() {
        var path = Path.Combine(root, "rig.json");
        new RigSettings { ShareResearchData = false }.Save(path);
        var loaded = RigSettings.Load(path);
        Assert.That(loaded.ShareResearchData, Is.False);
        Assert.That(loaded.DataOff(), Is.EqualTo(new[] { "research" }));
        (loaded with { ShareResearchData = true }).Save(path);
        Assert.That(RigSettings.Load(path).ShareResearchData, Is.True);
        Assert.That(RigSettings.Load(path).DataOff(), Is.Empty);
    }

    [Test]
    public void A_Settings_File_From_Before_The_Research_Switch_Reads_As_Ticked() {
        var path = Path.Combine(root, "rig.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "opticsAnalysis": false, "shareTargetScheduler": true }""");
        var loaded = RigSettings.Load(path);
        Assert.That(loaded.ShareResearchData, Is.True);
        Assert.That(loaded.DataOff(), Is.EqualTo(new[] { DataFeatures.Optics }));
    }

    [Test]
    public void A_New_Rig_Seeded_From_Older_Settings_Keeps_Their_Research_Untick() {
        var seed = Path.Combine(root, "seed.json");
        new RigSettings { ShareResearchData = false }.Save(seed);
        Assert.That(RigSettings.Load(Path.Combine(root, "new-rig.json"), seed).ShareResearchData, Is.False);
    }
}

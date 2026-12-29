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
        // Sending is on by default. The one exception is the sequence for plans built on the phone: it goes with
        // "Allow plans from the app", which like every remote action is off until ticked.
        Assert.That(new RigSettings().DataOff(), Is.EqualTo(new[] { DataFeatures.Sequence }));
        Assert.That(new RigSettings { AllowPlansFromApp = true }.DataOff(), Is.Empty);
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
        Assert.That(new RigSettings { AllowPlansFromApp = true, ShareResearchData = false }.DataOff(), Is.EqualTo(new[] { "research" }));
        // Measuring the optics is its own switch: neither one moves the other.
        Assert.That(new RigSettings { AllowPlansFromApp = true, OpticsAnalysis = false }.DataOff(), Is.EqualTo(new[] { DataFeatures.Optics }));
        Assert.That(new RigSettings { ShareResearchData = false }.OpticsAnalysis, Is.True);
    }

    [Test]
    public void The_Research_Untick_Is_Kept_When_Saved_And_Loaded() {
        var path = Path.Combine(root, "rig.json");
        new RigSettings { AllowPlansFromApp = true, ShareResearchData = false }.Save(path);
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

    // MARK: Remote actions are opt-in (schema 2); files from before keep what they allowed

    [Test]
    public void A_New_Rig_Allows_Nothing_Remote() {
        var path = Path.Combine(root, "rigs", "new", "settings.json");

        var fresh = RigSettings.Load(path);

        Assert.That(fresh.SchemaVersion, Is.EqualTo(2));
        Assert.That(fresh.AllowedCommands, Is.EqualTo(new[] { CommandTypes.Ping }));
        Assert.That(fresh.AllowPlansFromApp, Is.False);
        Assert.That(fresh.AllowPhoneControl, Is.False);
        Assert.That(fresh.AllowStartFromApp, Is.False);
        Assert.That(fresh.UpgradeNoticeOwed, Is.False);
        Assert.That(fresh.EffectiveAllowedCommands(), Is.EquivalentTo(new[] { CommandTypes.Ping }));
        Assert.That(new SyncthingSettings().AllowRemoteControl, Is.False);
        // Written in full, as version 2, so the next start doesn't mistake it for a file from before.
        Assert.That(File.ReadAllText(path), Does.Contain("\"schemaVersion\": 2").And.Contain("\"allowPhoneControl\": false").And.Contain("\"allowPlansFromApp\": false"));
        var again = RigSettings.Load(path);
        Assert.That(again.EffectiveAllowedCommands(), Is.EquivalentTo(new[] { CommandTypes.Ping }));
        Assert.That(again.UpgradeNoticeOwed, Is.False);
        // What the owner then ticks is kept.
        (again with { AllowPhoneControl = true, AllowedCommands = [CommandTypes.Ping, CommandTypes.AbortSequence] }).Save(path);
        Assert.That(RigSettings.Load(path).EffectiveAllowedCommands(), Is.EquivalentTo(new[] { CommandTypes.Ping, CommandTypes.AbortSequence }.Concat(CommandTypes.PhoneControl)));
    }

    [Test]
    public void A_New_Rig_On_A_Pc_That_Already_Has_The_Plugin_Also_Allows_Nothing_Remote() {
        // The PC's own settings file (version 1, no rig settings in it) is the seed of every new rig.
        var pc = Path.Combine(root, "settings.json");
        File.WriteAllText(pc, """{ "schemaVersion": 1, "serviceUrl": "https://custom.example.org", "installationId": "3666a23494e44a63a19eae4626d543f2", "syncthing": { "enabled": false } }""");
        var path = Path.Combine(root, "rigs", "new", "settings.json");

        var fresh = RigSettings.Load(path, pc);
        var again = RigSettings.Load(path, pc);

        foreach (var settings in new[] { fresh, again }) {
            Assert.That(settings.SchemaVersion, Is.EqualTo(2));
            Assert.That(settings.EffectiveAllowedCommands(), Is.EquivalentTo(new[] { CommandTypes.Ping }));
            Assert.That(settings.UpgradeNoticeOwed, Is.False);
        }
    }

    [Test]
    public void A_File_From_Before_Keeps_Abort_And_Plans_Gets_The_Pause_Tick_And_Is_Owed_The_Notice() {
        var path = Path.Combine(root, "rig.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "allowPlansFromApp": true, "allowStartFromApp": false, "allowedCommands": ["ping", "abortSequence", "parkMount"] }""");

        var loaded = RigSettings.Load(path);

        Assert.That(loaded.SchemaVersion, Is.EqualTo(2));
        Assert.That(loaded.AllowedCommands, Is.EqualTo(new[] { CommandTypes.Ping, CommandTypes.AbortSequence, CommandTypes.ParkMount }));
        Assert.That(loaded.AllowPlansFromApp, Is.True);
        Assert.That(loaded.AllowPhoneControl, Is.True);
        Assert.That(loaded.UpgradeNoticeOwed, Is.True);
        Assert.That(loaded.EffectiveAllowedCommands(), Is.EquivalentTo(
            new[] { CommandTypes.Ping, CommandTypes.AbortSequence, CommandTypes.ParkMount }.Concat(CommandTypes.PhoneControl).Concat(CommandTypes.Plans)));
        // Saved as version 2: the second start changes nothing, and a notice already shown stays shown.
        (loaded with { UpgradeNoticeOwed = false }).Save(path);
        var second = RigSettings.Load(path);
        Assert.That(second.UpgradeNoticeOwed, Is.False);
        Assert.That(second.AllowPhoneControl, Is.True);
        Assert.That(second.AllowedCommands, Is.EqualTo(loaded.AllowedCommands));
    }

    [Test]
    public void A_File_From_Before_With_Keys_Missing_Takes_The_Defaults_Of_Its_Day() {
        var path = Path.Combine(root, "rig.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "uploadThumbnails": true }""");
        var noVersion = Path.Combine(root, "rig-no-version.json");
        File.WriteAllText(noVersion, """{ "uploadThumbnails": false }""");

        foreach (var loaded in new[] { RigSettings.Load(path), RigSettings.Load(noVersion) }) {
            Assert.That(loaded.AllowedCommands, Is.EqualTo(new[] { CommandTypes.Ping, CommandTypes.AbortSequence }));
            Assert.That(loaded.AllowPlansFromApp, Is.True);
            Assert.That(loaded.AllowPhoneControl, Is.True);
            Assert.That(loaded.UpgradeNoticeOwed, Is.True);
            Assert.That(loaded.SchemaVersion, Is.EqualTo(2));
        }
        Assert.That(RigSettings.Load(noVersion).UploadThumbnails, Is.False);
    }

    [Test]
    public void A_File_From_Before_Where_The_User_Turned_Things_Off_Stays_Off() {
        var path = Path.Combine(root, "rig.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "allowPlansFromApp": false, "allowedCommands": ["ping"] }""");

        var loaded = RigSettings.Load(path);

        Assert.That(loaded.AllowedCommands, Is.EqualTo(new[] { CommandTypes.Ping }));
        Assert.That(loaded.AllowPlansFromApp, Is.False);
        Assert.That(loaded.EffectiveAllowedCommands(), Does.Not.Contain(CommandTypes.AbortSequence).And.Not.Contain(CommandTypes.LoadSequence));
        // Pause and finish had no tick then and always worked, so they still do; nothing else is switched on.
        Assert.That(loaded.AllowPhoneControl, Is.True);
        Assert.That(loaded.EffectiveAllowedCommands(), Is.EquivalentTo(new[] { CommandTypes.Ping }.Concat(CommandTypes.PhoneControl)));
    }

    [Test]
    public void A_Rig_Seeded_From_The_First_Single_Rig_File_Counts_As_From_Before() {
        var legacy = Path.Combine(root, "settings.json");
        File.WriteAllText(legacy, LegacyCombinedSettings);
        var before = File.ReadAllText(legacy);

        var rig = RigSettings.Load(Path.Combine(root, "rigs", "a", "settings.json"), legacy);

        Assert.That(rig.AllowedCommands, Is.EquivalentTo(new[] { CommandTypes.Ping, CommandTypes.AbortSequence, CommandTypes.ParkMount }));
        Assert.That(rig.AllowPlansFromApp, Is.True); // the key is missing from that file: its old default
        Assert.That(rig.AllowPhoneControl, Is.True);
        Assert.That(rig.UpgradeNoticeOwed, Is.True);
        Assert.That(File.ReadAllText(legacy), Is.EqualTo(before)); // the seed itself is never rewritten
    }

    [Test]
    public void The_Effective_List_Follows_The_Pause_And_Plans_Ticks_Whatever_The_Stored_List_Says() {
        var settings = new RigSettings { AllowedCommands = [CommandTypes.Ping, CommandTypes.AbortSequence, CommandTypes.Pause, CommandTypes.LoadSequence] };
        Assert.That(settings.EffectiveAllowedCommands(), Is.EquivalentTo(new[] { CommandTypes.Ping, CommandTypes.AbortSequence }));
        Assert.That((settings with { AllowPhoneControl = true }).EffectiveAllowedCommands(), Is.SupersetOf(CommandTypes.PhoneControl).And.Not.Contain(CommandTypes.LoadSequence));
        Assert.That((settings with { AllowPlansFromApp = true }).EffectiveAllowedCommands(), Is.SupersetOf(CommandTypes.Plans).And.Not.Contain(CommandTypes.Pause));
    }

    [Test]
    public void Syncthing_Control_Is_Off_On_A_New_Pc_And_Kept_On_One_From_Before() {
        var fresh = Path.Combine(root, "fresh", "settings.json");
        Assert.That(InstallationSettings.Load(fresh).Syncthing.AllowRemoteControl, Is.False);
        Assert.That(InstallationSettings.Load(fresh).Syncthing.AllowRemoteControl, Is.False, "the written file says off, and stays off");

        // From before the key existed, or before the Syncthing settings existed at all: as it was (on).
        var noKey = Path.Combine(root, "no-key.json");
        File.WriteAllText(noKey, """{ "schemaVersion": 1, "syncthing": { "enabled": true } }""");
        var noSection = Path.Combine(root, "no-section.json");
        File.WriteAllText(noSection, """{ "schemaVersion": 1, "serviceUrl": "https://custom.example.org" }""");
        Assert.That(InstallationSettings.Load(noKey).Syncthing.AllowRemoteControl, Is.True);
        Assert.That(InstallationSettings.Load(noSection).Syncthing.AllowRemoteControl, Is.True);
        Assert.That(File.ReadAllText(noKey), Does.Not.Contain("allowRemoteControl"), "loading doesn't rewrite the PC's file");

        // The owner's own choice, either way, is kept.
        var off = Path.Combine(root, "off.json");
        File.WriteAllText(off, """{ "schemaVersion": 1, "syncthing": { "enabled": true, "allowRemoteControl": false } }""");
        var on = Path.Combine(root, "on.json");
        File.WriteAllText(on, """{ "schemaVersion": 1, "syncthing": { "enabled": true, "allowRemoteControl": true } }""");
        Assert.That(InstallationSettings.Load(off).Syncthing.AllowRemoteControl, Is.False);
        Assert.That(InstallationSettings.Load(on).Syncthing.AllowRemoteControl, Is.True);
    }

    [Test]
    public void The_Upgrade_Notice_Lists_What_The_Phone_Can_Do_On_This_Profile() {
        var path = Path.Combine(root, "rig.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "allowedCommands": ["ping", "abortSequence", "closeDome"] }""");
        var rig = RigSettings.Load(path);

        var notice = RemoteAccess.UpgradeNotice(rig, new SyncthingSettings { Enabled = true, AllowRemoteControl = true });

        Assert.That(notice, Does.Contain("your existing choices were kept"));
        Assert.That(RemoteAccess.Allowed(rig, new SyncthingSettings { Enabled = true, AllowRemoteControl = true }), Is.EqualTo(new[] {
            "abort the sequence", "pause, resume and finish the night, and answer the sequence's phone instructions", "close the dome or roof",
            "send plans to NINA", "pause and resume Syncthing",
        }));
        foreach (var item in RemoteAccess.Allowed(rig)) {
            Assert.That(notice, Does.Contain(item));
        }
        Assert.That(notice, Does.Not.Contain("park the mount").And.Not.Contain("restart NINA"));
        // Syncthing that isn't set up, and a rig that allows nothing, say so plainly.
        Assert.That(RemoteAccess.Allowed(rig, new SyncthingSettings { AllowRemoteControl = true }), Does.Not.Contain("pause and resume Syncthing"));
        Assert.That(RemoteAccess.Summary(new RigSettings()), Is.EqualTo("The phone can't make NINA do anything on this profile."));
        Assert.That(RemoteAccess.Allowed(new RigSettings { AllowPlansFromApp = true, AllowStartFromApp = true }, restartAllowed: true), Is.EqualTo(new[] { "send plans to NINA and start them", "restart NINA" }));
        // The sequence instructions that wait for the phone get an issue when their tick is off.
        Assert.That(RemoteAccess.PhoneControlIssue(new RigSettings()), Is.EqualTo(RemoteAccess.PhoneControlOffIssue));
        Assert.That(RemoteAccess.PhoneControlIssue(rig), Is.Null);
        // The issue names the tick by the words on the options page, and where to find it.
        Assert.That(RemoteAccess.PhoneControlOffIssue, Does.Contain("\"Pause and finish from the phone\"").And.Contain("Options > Plugins > The Night Manager"));
        // The options summary line also counts this PC's own switches, and reads as one sentence.
        Assert.That(RemoteAccess.Summary(new RigSettings { AllowPhoneControl = true }, new SyncthingSettings { Enabled = true, AllowRemoteControl = true }, restartAllowed: true),
            Is.EqualTo("On this profile the phone can: pause, resume and finish the night, and answer the sequence's phone instructions; pause and resume Syncthing; restart NINA."));
    }

    // MARK: The home Wi-Fi link is off until ticked; a paired PC that had it keeps it

    [Test]
    public void TheLocalLink_IsOffOnANewPc_AndNeedsTheTickPairingAndAHomeSite() {
        var fresh = InstallationSettings.Load(Path.Combine(root, "new-pc", "settings.json"));
        Assert.That(fresh.LocalLinkEnabled, Is.False);
        Assert.That(fresh.WithLocalLinkDecided(paired: true).LocalLinkEnabled, Is.False, "a new PC is never switched on by pairing");
        Assert.That(InstallationSettings.Load(Path.Combine(root, "new-pc", "settings.json")).LocalLinkEnabled, Is.False, "and the written file says so");
        Assert.That(fresh.LocalLinkWanted(paired: true), Is.False);

        var ticked = fresh with { LocalLinkEnabled = true };
        Assert.That(ticked.LocalLinkWanted(paired: true), Is.True);
        Assert.That(ticked.LocalLinkWanted(paired: false), Is.False, "not before pairing");
        Assert.That((ticked with { RemoteObservatory = true }).LocalLinkWanted(paired: true), Is.False, "never at a remote site");
        Assert.That(ticked.LocalLinkWanted(paired: true, rigEnabled: false), Is.False, "nor while this NINA is paused");
        Assert.That((ticked with { LocalLinkEnabled = null }).LocalLinkWanted(paired: true), Is.False, "nor before it has been decided");
    }

    [Test]
    public void TheLocalLink_OnAPcFromBefore_IsDecidedOnceFromWhatWasRunning() {
        string File_(string name, string json) { var p = Path.Combine(root, name); File.WriteAllText(p, json); return p; }
        var home = File_("home.json", """{ "schemaVersion": 1, "remoteObservatory": false }""");
        var remote = File_("remote.json", """{ "schemaVersion": 1, "remoteObservatory": true }""");

        // Not decided by loading alone: pairing isn't in this file.
        Assert.That(InstallationSettings.Load(home).LocalLinkEnabled, Is.Null);
        // Paired at home: it was running, so it stays on. Unpaired, or a remote site: it wasn't, so off.
        Assert.That(InstallationSettings.Load(home).WithLocalLinkDecided(paired: true).LocalLinkEnabled, Is.True);
        Assert.That(InstallationSettings.Load(home).WithLocalLinkDecided(paired: false).LocalLinkEnabled, Is.False);
        Assert.That(InstallationSettings.Load(remote).WithLocalLinkDecided(paired: true).LocalLinkEnabled, Is.False);

        // Saved once decided: later starts, and pairing later, change nothing.
        InstallationSettings.Load(home).WithLocalLinkDecided(paired: false).Save(home);
        Assert.That(InstallationSettings.Load(home).LocalLinkEnabled, Is.False);
        Assert.That(InstallationSettings.Load(home).WithLocalLinkDecided(paired: true).LocalLinkEnabled, Is.False);

        // A save of something else before the decision keeps it undecided.
        (InstallationSettings.Load(remote) with { LowBandwidth = true }).Save(remote);
        Assert.That(InstallationSettings.Load(remote).LocalLinkEnabled, Is.Null);

        // The owner's own tick, either way, is kept.
        Assert.That(InstallationSettings.Load(File_("on.json", """{ "schemaVersion": 1, "localLinkEnabled": true }""")).LocalLinkEnabled, Is.True);
        Assert.That(InstallationSettings.Load(File_("off.json", """{ "schemaVersion": 1, "localLinkEnabled": false }""")).WithLocalLinkDecided(paired: true).LocalLinkEnabled, Is.False);
    }

    [Test]
    public void TheUpgradeNotice_SaysWhenTheHomeLinkWasLeftOn() {
        var rig = new RigSettings { AllowPhoneControl = true };
        Assert.That(RemoteAccess.UpgradeNotice(rig, localLink: true), Does.Contain("home Wi-Fi link").And.Contain("was left on").And.EndWith("Options > Plugins > The Night Manager."));
        Assert.That(RemoteAccess.UpgradeNotice(rig), Does.Not.Contain("Wi-Fi link"));
    }

    // MARK: Network card addresses go to the server only for a Guard or the home link

    [Test]
    public void GuardWake_IsOffOnANewPc_KeptOnAPcFromBefore_AndDecidesWhatIsSent() {
        var fresh = InstallationSettings.Load(Path.Combine(root, "guard-new", "settings.json"));
        Assert.That(fresh.GuardWakeEnabled, Is.False);
        Assert.That(InstallationSettings.Load(Path.Combine(root, "guard-new", "settings.json")).GuardWakeEnabled, Is.False, "and the written file says so");
        Assert.That(fresh.SendsPcNetwork(localLinkWanted: false), Is.False, "nothing about this PC's network cards is sent");
        Assert.That(fresh.SendsPcNetwork(localLinkWanted: true), Is.True, "the home link needs them");
        Assert.That((fresh with { GuardWakeEnabled = true }).SendsPcNetwork(localLinkWanted: false), Is.True);

        // From before the tick: the addresses were always sent, so it reads as on until the owner unticks it.
        var old = Path.Combine(root, "guard-old.json");
        File.WriteAllText(old, """{ "schemaVersion": 1, "remoteObservatory": true }""");
        Assert.That(InstallationSettings.Load(old).GuardWakeEnabled, Is.True);
        (InstallationSettings.Load(old) with { GuardWakeEnabled = false }).Save(old);
        Assert.That(InstallationSettings.Load(old).GuardWakeEnabled, Is.False);

        Assert.That(RemoteAccess.UpgradeNotice(new RigSettings(), guardWake: true), Does.Contain("network card addresses").And.Contain("Observatory Guard"));
        Assert.That(RemoteAccess.UpgradeNotice(new RigSettings()), Does.Not.Contain("network card"));
    }
}

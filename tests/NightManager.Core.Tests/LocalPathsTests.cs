using System.Text.Json;
using NightManager.Core.Contracts;
using NightManager.Core.LocalLink;
using NightManager.Core.Privacy;
using NightManager.Core.Readiness;
using NightManager.Core.Startup;
using NUnit.Framework;

namespace NightManager.Core.Tests;

/// <summary>
/// What leaves the PC about its disks and files: drive letters, "Network share", sizes and file names. Never a
/// folder, a network server or share name, or a volume label.
/// </summary>
[TestFixture]
public class LocalPathsTests {
    // Invented values, chosen so that any of them surviving in a payload is unmistakable.
    private const string ImageFolder = @"D:\Astro Data\Secret Project\Lights";
    private const string ShareFolder = @"\\nas-kitchen\family-photos\astro";
    private static readonly string[] MustNotLeave = ["Astro Data", "Secret Project", "Lights", "nas-kitchen", "family-photos", "MyBackupDisk", "Tools", "My Scripts", "jane", "--token", "hunter2"];

    private static void AssertClean(string json) {
        Assert.That(json, Does.Not.Contain(@":\"), "a drive path");
        Assert.That(json, Does.Not.Contain(":/"), "a drive path with forward slashes");
        Assert.That(json, Does.Not.Contain(@"\\"), "a network path (or any folder separator)");
        Assert.That(json, Does.Not.Contain("//"), "a network path with forward slashes");
        foreach (var word in MustNotLeave) {
            Assert.That(json, Does.Not.Contain(word).IgnoreCase, word);
        }
    }

    [TestCase(@"D:\Astro Data\Lights", "D:")]
    [TestCase(@"d:\", "D:")]
    [TestCase("E:", "E:")]
    [TestCase("C:/Users/jane/Pictures", "C:")]
    [TestCase(@"\\?\F:\very\long", "F:")]
    [TestCase(@"\\nas-kitchen\family-photos\astro", "Network share")]
    [TestCase(@"\\?\UNC\nas-kitchen\family-photos", "Network share")]
    [TestCase("//nas-kitchen/family-photos", "Network share")]
    [TestCase(@"""D:\With Space\x""", "D:")]
    public void A_folder_is_named_by_its_drive_letter_or_as_a_network_share(string folder, string expected) =>
        Assert.That(LocalPaths.DriveRoot(folder), Is.EqualTo(expected));

    [TestCase(null)]
    [TestCase("")]
    [TestCase("relative\\folder")]
    [TestCase("Lights")]
    public void What_is_neither_has_no_root(string? folder) => Assert.That(LocalPaths.DriveRoot(folder), Is.Null);

    [TestCase(@"C:\Tools\park.bat", "park.bat")]
    [TestCase(@"""C:\Tools\My Scripts\park roof.bat"" --now D:\x", "park roof.bat")]
    [TestCase(@"C:\Tools\My Scripts\park.bat --token hunter2 D:\Astro Data\x", "park.bat")]
    [TestCase(@"\\nas-kitchen\family-photos\close.ps1 -Force", "close.ps1")]
    [TestCase(@"C:\Tools\run.exe", "run.exe")]
    [TestCase(@"C:/Tools/My Scripts/flat.py --panel 3", "flat.py")]
    [TestCase(@"C:\Tools\noending --flag", "noending")]
    [TestCase("park.bat", "park.bat")]
    [TestCase(@"C:\", "a script")]
    public void A_script_is_named_by_its_file_only_without_folder_or_arguments(string entry, string expected) =>
        Assert.That(LocalPaths.ScriptFileName(entry), Is.EqualTo(expected));

    [Test]
    public void The_storage_report_holds_drive_letters_and_sizes_only() {
        var state = StorageReport.State(ImageFolder, 40, 100, 7, [
            new DriveFacts { Name = @"C:\", FreeBytes = 1, TotalBytes = 2, System = true },
            new DriveFacts { Name = @"D:\", FreeBytes = 40, TotalBytes = 100, Images = true },
            new DriveFacts { Name = @"Z:\", FreeBytes = 5, TotalBytes = 9, Network = true },
        ]);
        Assert.That(state.Path, Is.EqualTo("D:"));
        Assert.That(state.Drives.Select(d => d.Name), Is.EqualTo(new[] { "D:", "C:", "Z:" }));
        Assert.That(state.Drives.Select(d => (d.Images, d.System, d.Network)), Is.EqualTo(new[] { (true, false, false), (false, true, false), (false, false, true) }));
        Assert.That((state.FreeBytes, state.TotalBytes, state.SessionBytes), Is.EqualTo((40L, 100L, 7L)));
        AssertClean(JsonSerializer.Serialize(state));
    }

    [Test]
    public void An_image_folder_on_a_network_share_is_only_called_a_network_share() {
        var state = StorageReport.State(ShareFolder, 40, 100, 0, [
            new DriveFacts { Name = @"C:\", FreeBytes = 1, TotalBytes = 2, System = true },
            new DriveFacts { Name = ShareFolder, FreeBytes = 40, TotalBytes = 100, Images = true, Network = true },
        ]);
        Assert.That(state.Path, Is.EqualTo("Network share"));
        Assert.That(state.Drives[0], Is.EqualTo(new DriveSpace { Name = "Network share", FreeBytes = 40, TotalBytes = 100, Images = true, Network = true }));
        AssertClean(JsonSerializer.Serialize(state));
    }

    [Test]
    public void No_volume_label_can_be_sent_because_the_report_has_no_place_for_one() {
        // The contract itself: a drive is a name, sizes and three flags.
        Assert.That(typeof(DriveSpace).GetProperties().Select(p => p.Name).Order(), Is.EqualTo(new[] { "FreeBytes", "Images", "Name", "Network", "System", "TotalBytes" }));
        Assert.That(typeof(DriveFacts).GetProperty("Label"), Is.Null);
    }

    [Test]
    public void The_readiness_report_names_a_missing_script_by_file_name_whatever_it_is_given() {
        var report = ReadinessCheck.Evaluate(new ReadinessInput {
            Phase = ReadinessPhases.BeforeDark, Now = DateTimeOffset.Parse("2026-12-29T20:00:00Z"),
            MissingScripts = [@"""C:\Tools\My Scripts\park roof.bat"" --token hunter2 D:\Astro Data\x", @"\\nas-kitchen\family-photos\close.ps1 -Force"],
        });
        var scripts = report.Items.Where(i => i.Key == "scripts").Select(i => i.Detail).ToList();
        Assert.That(scripts, Is.EqualTo(new[] { "park roof.bat", "close.ps1" }));
        AssertClean(JsonSerializer.Serialize(report));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void The_startup_inventory_names_the_program_by_file_name_found_or_not(bool found) {
        var inventory = new StartupInventory {
            LauncherEnabled = true, NinaFound = found, NinaPath = @"D:\Astro Data\Tools\NINA.exe",
            Profiles = [new ProfileInfo { Id = "p1", Name = "Refractor", SequenceFolder = @"D:\Astro Data\Secret Project", TemplatesFolder = ShareFolder }],
            Sequences = [new NightManager.Core.Startup.SequenceFile { Path = @"D:\Astro Data\Secret Project\m31.json", Name = "m31" }],
        }.ForUpload();
        Assert.That(inventory.NinaPath, Is.EqualTo("NINA.exe"));
        Assert.That(inventory.Profiles.Single(), Is.EqualTo(new ProfileInfo { Id = "p1", Name = "Refractor" }));
        // A sequence is a code (a hash and the file's name), not a path.
        Assert.That(inventory.Sequences.Single().Path, Does.StartWith(SequenceCodes.Prefix).And.EndWith("m31.json"));
        var json = JsonSerializer.Serialize(inventory);
        Assert.That(json, Does.Not.Contain(@":\").And.Not.Contain("nas-kitchen").And.Not.Contain("Astro Data").And.Not.Contain("Secret Project").And.Not.Contain("Tools"));
    }
}

/// <summary>The listener's restart after a network change must never run once the plugin has stopped.</summary>
[TestFixture]
public class RestartDebounceTests {
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(40);
    private static void LetItFire() => Thread.Sleep(400);

    [Test]
    public void A_restart_waiting_at_stop_never_runs() {
        var runs = 0;
        using var debounce = new RestartDebounce(Soon, () => true, () => Interlocked.Increment(ref runs));
        debounce.Request();
        Assert.That(debounce.Pending, Is.True);
        debounce.Cancel(); // what stopping does
        LetItFire();
        Assert.That(runs, Is.Zero);
        Assert.That(debounce.Pending, Is.False);
    }

    [Test]
    public void A_restart_that_comes_due_after_the_owner_stopped_does_nothing() {
        var runs = 0; var started = true;
        using var debounce = new RestartDebounce(Soon, () => Volatile.Read(ref started), () => Interlocked.Increment(ref runs));
        debounce.Request();
        Volatile.Write(ref started, false); // stopped without cancelling: the callback still checks
        LetItFire();
        Assert.That(runs, Is.Zero);
    }

    [Test]
    public void Nothing_is_scheduled_while_the_owner_is_not_started() {
        var runs = 0;
        using var debounce = new RestartDebounce(Soon, () => false, () => Interlocked.Increment(ref runs));
        debounce.Request();
        Assert.That(debounce.Pending, Is.False);
        LetItFire();
        Assert.That(runs, Is.Zero);
    }

    [Test]
    public void Several_changes_in_a_row_give_one_restart_and_a_later_change_another() {
        var runs = 0;
        using var debounce = new RestartDebounce(Soon, () => true, () => Interlocked.Increment(ref runs));
        debounce.Request(); debounce.Request(); debounce.Request();
        LetItFire();
        Assert.That(runs, Is.EqualTo(1));
        debounce.Request();
        LetItFire();
        Assert.That(runs, Is.EqualTo(2));
    }

    [Test]
    public void The_restart_runs_under_the_owners_lock_and_may_cancel_from_inside() {
        var gate = new object(); var held = false; RestartDebounce? debounce = null;
        debounce = new RestartDebounce(Soon, () => true, () => { held = Monitor.IsEntered(gate); debounce!.Cancel(); }, gate);
        debounce.Request();
        LetItFire();
        Assert.That(held, Is.True);
        debounce.Dispose();
    }
}

using NightManager.Core.Contracts;
using NightManager.Core.Privacy;
using NightManager.Core.Recorder;

namespace NightManager.Core.Tests;

public class PathScrubberTests {
    private static string? Scrub(string? text) => PathScrubber.Scrub(text, "jsmith", "OBS-PC01");

    [TestCase(@"Could not open C:\Users\jsmith\Documents\N.I.N.A\Targets\M31.json", "Could not open M31.json")]
    [TestCase(@"Saving image to D:\Astro\2026-12-28\LIGHT\M31_300s_0001.fits failed", "Saving image to M31_300s_0001.fits failed")]
    // Forward slashes, and doubled separators as in a JSON-escaped line.
    [TestCase("Script: C:/Tools/scripts/park.bat - exit 1", "Script: park.bat - exit 1")]
    [TestCase(@"read C:\\Users\\jsmith\\AppData\\Local\\NINA\\profile.xml", "read profile.xml")]
    // Quoted, with spaces anywhere, in either kind of quote.
    [TestCase("""Access to the path "C:\Users\John Smith\My Astro Pictures\flat 01.fits" is denied.""", """Access to the path "flat 01.fits" is denied.""")]
    [TestCase(@"File 'E:\Deep Sky\NGC 7000\sub 12.xisf' not found", "File 'sub 12.xisf' not found")]
    // Unquoted folders with spaces: everything up to the file name goes.
    [TestCase(@"Could not find a part of the path C:\Program Files\N.I.N.A. - Nighttime Imaging 'N' Astronomy\NINA.exe.", "Could not find a part of the path NINA.exe.")]
    // Network paths.
    [TestCase(@"Copy to \\nas01\astro\raw\2026\M42.fits timed out", "Copy to M42.fits timed out")]
    [TestCase("""Copy to "\\nas01\astro share\raw files\M42 final.fits" timed out""", """Copy to "M42 final.fits" timed out""")]
    [TestCase(@"\\?\C:\Users\jsmith\very\long\path\frame.fits is locked", "frame.fits is locked")]
    // file:// addresses.
    [TestCase("Loaded file:///C:/Users/jsmith/Documents/N.I.N.A/seq/Night%201.json ok", "Loaded Night 1.json ok")]
    [TestCase("Loaded file://nas01/astro/seq/plan.json ok", "Loaded plan.json ok")]
    // Several in one line; a folder alone gives its last part; what follows the path stays.
    [TestCase(@"Moved C:\a\b\one.fits to D:\x\y\two.fits, then deleted C:\a\b\", "Moved one.fits to two.fits, then deleted b")]
    [TestCase(@"Folder C:\Astro\Lights\ is full", "Folder Lights is full")]
    // The Windows user name and the PC's name, whole words only, any case.
    // The names are replaced where they are what is left of a path, or stand together as an account: never as loose words.
    [TestCase("Logged on as JSmith on obs-pc01; jsmithson and OBS-PC012 are other things", "Logged on as JSmith on obs-pc01; jsmithson and OBS-PC012 are other things")]
    [TestCase(@"Profile of jsmith at C:\Users\jsmith\ could not be read", "Profile of jsmith at <user> could not be read")]
    [TestCase(@"Access denied for OBS-PC01\jsmith and for jsmith@obs-pc01.", @"Access denied for <pc>\<user> and for <user>@<pc>.")]
    [TestCase(@"Share \\OBS-PC01\astro\ is offline; host \\nas01\OBS-PC01", "Share astro is offline; host <pc>")]
    // An unquoted path ends at its file name, and words, dates and "N/A" after it are not folders.
    [TestCase(@"Could not open C:\data\x.fits because the RA/Dec is wrong", "Could not open x.fits because the RA/Dec is wrong")]
    [TestCase(@"Could not open C:\My Images\M31 Ha\x.fits because the RA/Dec is wrong", "Could not open x.fits because the RA/Dec is wrong")]
    [TestCase(@"Saved to C:\data on 12/01/2026, filter N/A", "Saved to data on 12/01/2026, filter N/A")]
    [TestCase(@"Folder D:\Astro\Lights is N/A", "Folder Lights is N/A")]
    [TestCase(@"Copy \\nas01\astro\raw\M42.fits failed: RA/Dec unknown on 28/12/2026", "Copy M42.fits failed: RA/Dec unknown on 28/12/2026")]
    [TestCase(@"Read C:\Program Files\N.I.N.A\v3.2 beta\NINA.dll and D:\a b\c.txt then stopped at 3/4", "Read NINA.dll and c.txt then stopped at 3/4")]
    // Nothing to change: times, ratios, web addresses, plain sentences.
    [TestCase("Autofocus failed at 21:14:03: HFR 3.2 after 9 points (ratio 1:2)", "Autofocus failed at 21:14:03: HFR 3.2 after 9 points (ratio 1:2)")]
    [TestCase("GET https://example.org/v1/checkin answered 503", "GET https://example.org/v1/checkin answered 503")]
    [TestCase("Guide star lost", "Guide star lost")]
    [TestCase("", "")]
    public void PathsBecomeTheFileNameOnly_AndNamesAreReplaced(string text, string expected) {
        var once = Scrub(text);
        Assert.That(once, Is.EqualTo(expected));
        Assert.That(Scrub(once), Is.EqualTo(expected), "scrubbing again changes nothing");
        Assert.That(once, Does.Not.Contain(@":\").And.Not.Contain(@"\\"));
    }

    [Test]
    public void OrdinaryOrVeryShortNamesAreNotReplacedEverywhere() {
        // A Windows user called "NINA" or "Admin" must not turn every log line into "<user>": the path is still removed.
        Assert.That(PathScrubber.Scrub(@"NINA could not save C:\Users\nina\x.fits", "nina", "PC"), Is.EqualTo("NINA could not save x.fits"));
        Assert.That(PathScrubber.Scrub("Admin rights needed on AB", "Admin", "AB"), Is.EqualTo("Admin rights needed on AB"));
        // A PC called CAMERA or MOUNT, a user called Red or Light: ordinary words stay ordinary words.
        Assert.That(PathScrubber.Scrub("Camera disconnected; mount parked", "Red", "CAMERA"), Is.EqualTo("Camera disconnected; mount parked"));
        Assert.That(PathScrubber.Scrub("Mount disconnected while taking Light frames through the Red filter", "Light", "MOUNT"),
            Is.EqualTo("Mount disconnected while taking Light frames through the Red filter"));
        Assert.That(PathScrubber.Scrub(@"Light frame not saved to C:\Users\Light\Pictures\Red\Light_0001.fits on MOUNT\Light", "Light", "MOUNT"),
            Is.EqualTo(@"Light frame not saved to Light_0001.fits on <pc>\<user>"));
        Assert.That(PathScrubber.Scrub(null, "jsmith", "PC"), Is.Null);
        Assert.That(PathScrubber.Scrub("no names known", null, null), Is.EqualTo("no names known"));
    }

    [Test]
    public void EventsAndCommandResultsAreCleanedOnTheirWayOut() {
        var user = Environment.UserName;
        var e = (EventItem)PathScrubber.Clean(new EventItem {
            Id = "e1", Timestamp = DateTimeOffset.UnixEpoch, Kind = EventKinds.SequenceFinished,
            Title = @"Sequence aborted: C:\Seq\Night 1.json failed",
            Message = @"System.IO.IOException: The process cannot access the file 'D:\Astro\Lights\M31 0001.fits' because it is being used by another process.",
            Data = new Dictionary<string, object?> { ["detail"] = @"at C:\build\src\File.cs", ["count"] = 3 },
        });
        Assert.That(e.Title, Does.Not.Contain(@":\"));
        Assert.That(e.Message, Is.EqualTo("System.IO.IOException: The process cannot access the file 'M31 0001.fits' because it is being used by another process."));
        Assert.That(e.Data!["detail"], Is.EqualTo("at File.cs"));
        Assert.That(e.Data["count"], Is.EqualTo(3));

        var r = (CommandResultItem)PathScrubber.Clean(new CommandResultItem {
            Id = "r1", Timestamp = DateTimeOffset.UnixEpoch, CommandId = "c1", CommandType = CommandTypes.LoadSequence, Outcome = CommandOutcomes.Failed,
            Message = @"Could not find file 'C:\Users\someone\Documents\N.I.N.A\plan.json'.",
        });
        Assert.That(r.Message, Is.EqualTo("Could not find file 'plan.json'."));
        Assert.That(user, Is.Not.Empty); // the real names of this machine are the ones used here
    }

    [Test]
    public void ARecordingLeavesWithNoFolderInAnyOfItsTexts() {
        var dirty = @"Failed to save C:\Users\jsmith\Pictures\a.fits";
        var recording = new Recording {
            Id = "rec1", Headline = dirty,
            Trigger = new RecordingTrigger { Kind = "sequence.failed", Title = dirty, Msg = dirty },
            Also = [new RecordingTrigger { Kind = "x", Title = dirty }],
            Causes = [new RecordingCause { Text = dirty }],
            Events = [new RecorderEvent { Kind = "x", Title = dirty, Msg = dirty }],
            // As a checkpoint written by an older build would hold it.
            Log = [new RecorderLogLine { Level = "ERROR", Msg = dirty }],
        };

        var (item, bytes) = RecordingUpload.Build(recording, slot: 1);

        var json = System.Text.Encoding.UTF8.GetString(Decompress(bytes));
        Assert.That(json, Does.Contain("a.fits").And.Not.Contain(@":\\").And.Not.Contain("Pictures"));
        Assert.That(item.Title, Does.Not.Contain(@":\"));
        Assert.That(item.Headline, Does.Not.Contain(@":\"));
    }

    private static byte[] Decompress(byte[] gzip) {
        using var input = new System.IO.Compression.GZipStream(new MemoryStream(gzip), System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    [Test]
    public void NinaLogLinesAreCleanedAsTheyAreRead() {
        var folder = Path.Combine(Path.GetTempPath(), "nm-scrub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try {
            var path = Path.Combine(folder, "20261228-190000-3.2.0.9001.4242-202612.log");
            File.WriteAllText(path,
                "2026-12-28T19:20:23.4347|ERROR|ImageData.cs|SaveToDisk|120|Could not save C:\\Users\\Jo Bloggs\\Pictures\\N.I.N.A\\M31\\LIGHT\\M31_0001.fits\n" +
                "   due to \"D:\\Astro Data\\temp files\\x.tmp\" being locked\n" +
                "2026-12-28T19:20:24.0000|WARNING|Script.cs|Run|20|Script: \\\\nas\\scripts\\close roof.bat - exit 1\n" +
                "2026-12-28T19:20:25.0000|ERROR|Seq.cs|Load|5|Loaded file:///C:/Users/Jo%20Bloggs/seq.json with issues\n");

            var lines = NinaLogTail.ReadEnd(path, 64 * 1024, TimeZoneInfo.Utc);

            Assert.That(lines, Has.Count.EqualTo(3));
            Assert.That(lines[0].Msg, Is.EqualTo("Could not save M31_0001.fits due to \"x.tmp\" being locked"));
            Assert.That(lines[1].Msg, Is.EqualTo("Script: roof.bat - exit 1").Or.EqualTo("Script: close roof.bat - exit 1"));
            Assert.That(lines[2].Msg, Is.EqualTo("Loaded seq.json with issues"));
            foreach (var line in lines) {
                Assert.That(line.Msg, Does.Not.Contain(@":\").And.Not.Contain(@"\\").And.Not.Contain("Bloggs"));
            }
        } finally {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void CameraAndHelperFailuresShownInTheAppCarryNoFolder() {
        Assert.That(NightManager.Core.Cameras.GrabResult.Fail(@"The folder couldn't be read: Access to the path 'D:\AllSky\2026-12-28' is denied.").Error,
            Is.EqualTo("The folder couldn't be read: Access to the path '2026-12-28' is denied."));
        Assert.That(NightManager.Core.Cameras.PierCamReply.Fail(@"The pier camera helper failed: Could not load C:\Plugins\The Night Manager\PierCam\ASICamera2.dll").Error,
            Is.EqualTo("The pier camera helper failed: Could not load ASICamera2.dll"));
    }

    // Things that are not paths must come through untouched wherever a text passes the scrubber.
    [TestCase("3666a23494e44a63a19eae4626d543f2")]                                   // an id
    [TestCase("6f1c2b9e-7a44-4d0e-9a57-5d2e7f4c9b10")]                               // a GUID
    [TestCase("9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08")]   // a key or fingerprint in hex
    [TestCase("QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVo/Ky8vLys9PQ==")]                   // base64, slashes and all
    [TestCase("https://example.org/a/b/c.json?x=1&y=/z")]
    [TestCase("rtsp://192.168.1.50:554/stream1")]
    [TestCase("ws://192.168.1.20:47950/v1/live")]
    [TestCase("M31_300s_0001.fits")]                                                 // a file name alone stays as it is
    [TestCase("LIGHT/M31/M31_0001.fits")]                                            // a relative name keeps its folders: nothing of the PC in it
    [TestCase("2026-12-28T19:20:23.4347+00:00")]
    [TestCase("RA 00:42:44 Dec +41:16:09, 3/5 frames, 1:1 binning")]
    public void IdsAddressesKeysAndFileNamesAreLeftAlone(string value) {
        Assert.That(PathScrubber.Scrub(value, "jsmith", "OBS-PC01"), Is.EqualTo(value));
        Assert.That(PathScrubber.Scrub("Result: " + value + " (done)", "jsmith", "OBS-PC01"), Is.EqualTo("Result: " + value + " (done)"));
    }
}

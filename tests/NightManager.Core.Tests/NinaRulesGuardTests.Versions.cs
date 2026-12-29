using System.Text.RegularExpressions;
using NightManager.Core.Updates;
using NUnit.Framework;

namespace NightManager.Core.Tests;

/// <summary>Rules 8.5 (what is said about disks) and 9.5 (one version line per NINA major).</summary>
public partial class NinaRulesGuardTests {
    private static Version VersionLine(string props, string pattern) {
        var match = Regex.Match(props, pattern);
        Assert.That(match.Success, Is.True, $"Plugin.props: no line matching {pattern}");
        return Version.Parse(match.Groups[1].Value);
    }

    [Test]
    public void TheTwoNinaBuildsAreOnSeparateVersionLines() {
        var props = File.ReadAllText(Path.Combine(Root, "Plugin.props"));
        var nina32 = VersionLine(props, @"<Version Condition=""'\$\(Version\)' == ''"">(\d+\.\d+\.\d+\.\d+)</Version>");
        var nina33 = VersionLine(props, @"<Nina33Version>(\d+\.\d+\.\d+\.\d+)</Nina33Version>");
        Assert.That((nina32.Revision, nina33.Revision), Is.EqualTo((0, 0)), "Both lines are written a.b.c.0.");
        Assert.That(new Version(nina33.Major, nina33.Minor), Is.GreaterThan(new Version(nina32.Major, nina32.Minor)),
            "The NINA 3.3 build is on its own higher line (2.6.x beside 2.5.x): a later NINA 3.2 fix must never outrank it in NINA's plugin list.");
        // The old scheme (a.b.c.1 worked out from the NINA 3.2 version) must not come back for the listed version.
        Assert.That(props, Does.Not.Match(@"<Version Condition=""[^""]*3\.3[^""]*"">\$\(Version\.Substring"));
    }

    [Test]
    public void BothBuildsReportOneReleaseLineSoNeitherIsToldToTakeTheOthersVersion() {
        // What each build reports (Plugin.props: NmReleaseVersion), against the release notice a.b.c.
        Assert.That(PluginUpdates.ReleaseVersion("2.5.7.0", "2.5.7.0"), Is.EqualTo("2.5.7.0"));
        Assert.That(PluginUpdates.ReleaseVersion("2.5.7.1", "2.6.0.0"), Is.EqualTo("2.5.7.1"));
        // A build without the stamp falls back to the version NINA lists.
        Assert.That(PluginUpdates.ReleaseVersion(null, "2.6.0.0"), Is.EqualTo("2.6.0.0"));
        Assert.That(PluginUpdates.ReleaseVersion("", "2.6.0.0"), Is.EqualTo("2.6.0.0"));

        Assert.That(PluginUpdates.IsNewer("2.5.7", "2.5.7.0"), Is.False, "NINA 3.2 on this release is current");
        Assert.That(PluginUpdates.IsNewer("2.5.7", "2.5.7.1"), Is.False, "NINA 3.3 on this release is current");
        Assert.That(PluginUpdates.IsNewer("2.5.7", "2.5.6.1"), Is.True, "the earlier NINA 3.3 build is told");
        Assert.That(PluginUpdates.IsNewer("2.5.7", "2.5.6.0"), Is.True, "the earlier NINA 3.2 build is told");
        Assert.That(PluginUpdates.IsNewer("2.5.8", "2.5.7.1"), Is.True, "the next release is announced to NINA 3.3 too");
        Assert.That(PluginUpdates.IsNewer("2.5.8", "2.6.0.0"), Is.False, "which the listed version alone would have missed");
    }

    [GeneratedRegex(@"\bVolumeLabel\b")]
    private static partial Regex DriveLabel();

    [Test]
    public void NoVolumeLabelIsReadAndDisksGoThroughTheOneReport() {
        var all = Code();
        Assert.That(all.Where(l => DriveLabel().IsMatch(l.Text)).ToList(), Is.Empty,
            "A drive's volume label never leaves the PC, so nothing reads it (rule 8.5).");
        // The storage payload is built in one place, which cuts everything to drive letters and sizes.
        var built = all.Where(l => Regex.IsMatch(l.Text, @"new\s+(StorageState|DriveSpace)\b") && !l.File.EndsWith("Snapshot.cs", StringComparison.Ordinal)).ToList();
        Assert.That(built, Is.Empty, "Build storage payloads with StorageReport (Contracts/Snapshot.cs) only." + Environment.NewLine + Listed(built));
    }

    [Test]
    public void TheDescriptionSaysWhatIsSentAboutDisksScriptsAndSyncthing() {
        var text = File.ReadAllText(Path.Combine(Root, "manifest-description.md"));
        Assert.That(text, Does.Contain("drive letters").And.Contain("Network share").And.Contain("volume label"));
        Assert.That(text, Does.Contain("named by its file name only"));
        Assert.That(text, Does.Contain("With Syncthing linked").And.Contain("With the start-sequence tick on, they are also listed by path inside NINA's sequence folder."));
    }
}

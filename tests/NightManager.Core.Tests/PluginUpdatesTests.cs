using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Settings;
using NightManager.Core.Updates;
using NUnit.Framework;

namespace NightManager.Core.Tests;

public class PluginUpdatesTests {
    private static Release Out(string version, string? notes = null) => new() { Version = version, Notes = notes };

    [TestCase("2.1.8", "2.1.7.0", true)]
    [TestCase("2.1.8", "2.1.8.0", false)]
    [TestCase("2.1.7", "2.1.8.0", false)]
    [TestCase("2.1.10", "2.1.9.0", true)] // numbers, not text
    [TestCase("2.2", "2.1.9.0", true)]
    [TestCase("3.0.0", "2.9.9.9", true)]
    [TestCase("v2.1.8", "2.1.7.0", true)]
    [TestCase("2.1.8-beta", "2.1.7.0", true)]
    [TestCase("2.1.7.1", "2.1.7.0", true)]
    public void Versions_compare_as_numbers(string latest, string own, bool newer) =>
        Assert.That(PluginUpdates.IsNewer(latest, own), Is.EqualTo(newer));

    [TestCase(null)]
    [TestCase("")]
    [TestCase("soon")]
    [TestCase("2.1.8.")]
    [TestCase("1.2.3.4.5")]
    public void Junk_is_never_newer(string? latest) =>
        Assert.That(PluginUpdates.IsNewer(latest, "2.1.7.0"), Is.False);

    [Test]
    public void Each_new_version_is_said_once() {
        const string own = "2.1.7.0";
        Assert.That(PluginUpdates.ShouldAnnounce(Out("2.1.8"), own, null), Is.True);
        Assert.That(PluginUpdates.ShouldAnnounce(Out("2.1.8"), own, "2.1.8"), Is.False); // already said
        Assert.That(PluginUpdates.ShouldAnnounce(Out("2.1.9"), own, "2.1.8"), Is.True); // the next one
        Assert.That(PluginUpdates.ShouldAnnounce(Out("2.1.8"), own, "2.1.9"), Is.False); // the server went back
        Assert.That(PluginUpdates.ShouldAnnounce(Out("2.1.7"), own, null), Is.False); // what we run
        Assert.That(PluginUpdates.ShouldAnnounce(null, own, null), Is.False); // an older server
    }

    [Test]
    public void The_notice_is_short() {
        Assert.That(PluginUpdates.Notice(Out("2.1.8")), Is.EqualTo("The Night Manager 2.1.8 is out."));
        Assert.That(PluginUpdates.Notice(Out("2.1.8", "Fixes\n the  focuser.")), Is.EqualTo("The Night Manager 2.1.8 is out: Fixes the focuser."));
        var longNotes = string.Join(' ', Enumerable.Repeat("Better guiding alerts", 20));
        var notice = PluginUpdates.Notice(Out("2.1.8", longNotes));
        Assert.That(notice, Does.EndWith("…"));
        Assert.That(notice.Length, Is.LessThanOrEqualTo("The Night Manager 2.1.8 is out: ".Length + PluginUpdates.NoticeNotesLength));
    }

    [TestCase("NM-7K3QX9", "NM-7K3-QX9")]
    [TestCase(" nm-7k3qx9 ", "NM-7K3-QX9")]
    [TestCase("NM-7K3-QX9", "NM-7K3-QX9")]
    [TestCase("ODD", "ODD")]
    [TestCase(null, null)]
    [TestCase("", null)]
    public void Support_ids_get_a_dash_in_the_middle(string? id, string? shown) =>
        Assert.That(PluginUpdates.DisplaySupportId(id), Is.EqualTo(shown));

    [Test]
    public void The_ingest_answer_reads_both_new_fields_and_old_servers_still_parse() {
        var answer = NmJson.Deserialize<IngestResponse>("""
            {"observatoryId":"o1","supportId":"NM-7K3QX9",
             "latestPlugin":{"version":"2.1.8","build":null,"notes":"Fixes.","url":"https://example.com/p","at":"2026-11-06T10:00:00.000Z"}}
            """)!;
        Assert.That(answer.SupportId, Is.EqualTo("NM-7K3QX9"));
        Assert.That(answer.LatestPlugin!.Version, Is.EqualTo("2.1.8"));
        Assert.That(answer.LatestPlugin.Url, Is.EqualTo("https://example.com/p"));
        Assert.That(answer.LatestPlugin.At, Is.Not.Null);

        var old = NmJson.Deserialize<IngestResponse>("""{"observatoryId":"o1"}""")!;
        Assert.That(old.SupportId, Is.Null);
        Assert.That(old.LatestPlugin, Is.Null);

        var none = NmJson.Deserialize<IngestResponse>("""{"supportId":"NM-7K3QX9","latestPlugin":null}""")!;
        Assert.That(none.LatestPlugin, Is.Null);
    }

    [Test]
    public void The_last_known_values_are_kept_in_the_PC_settings() {
        var dir = Path.Combine(Path.GetTempPath(), "nm-updates-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            var path = Path.Combine(dir, "settings.json");
            new InstallationSettings { SupportId = "NM-7K3QX9", LatestPlugin = Out("2.1.8", "Fixes."), AnnouncedPluginVersion = "2.1.8" }.Save(path);
            var loaded = InstallationSettings.Load(path);
            Assert.That(loaded.SupportId, Is.EqualTo("NM-7K3QX9"));
            Assert.That(loaded.LatestPlugin, Is.EqualTo(Out("2.1.8", "Fixes.")));
            Assert.That(loaded.AnnouncedPluginVersion, Is.EqualTo("2.1.8"));
        } finally {
            Directory.Delete(dir, true);
        }
    }
}

using NightManager.Core.Settings;
using NUnit.Framework;

namespace NightManager.Core.Tests;

/// <summary>Runs in both builds: the normal plugin (live) and the dev plugin (-p:NmChannel=dev).</summary>
public class ChannelTests {
    private static string Mine => InstallationSettings.IsDevChannel ? InstallationSettings.DevServiceUrl : InstallationSettings.LiveServiceUrl;
    private static string Other => InstallationSettings.IsDevChannel ? InstallationSettings.LiveServiceUrl : InstallationSettings.DevServiceUrl;

    [Test]
    public void The_addresses_are_what_each_channel_was_given() {
        // The live address must never change by accident: every public tester's PC calls it. From 2.5 it is our live
        // router (api.ninanightagent.com); the live Firebase address is what older live installations saved.
        Assert.That(InstallationSettings.LiveServiceUrl, Is.EqualTo("https://api.ninanightagent.com"));
        Assert.That(InstallationSettings.LiveSiteUrl, Is.EqualTo("https://nightmanager-77ad3.web.app"));
        Assert.That(InstallationSettings.DevServiceUrl, Is.EqualTo("https://dev-api.ninanightagent.com"));
        Assert.That(InstallationSettings.DevSiteUrl, Is.EqualTo("https://nightmanager-dev.web.app"));
        Assert.That(InstallationSettings.DefaultServiceUrl, Is.EqualTo(Mine));
        Assert.That(new InstallationSettings().ServiceUrl, Is.EqualTo(Mine));
    }

    [Test]
    public void Installing_a_channel_moves_the_PC_to_its_server() {
        Assert.That(InstallationSettings.ChannelServiceUrl(Other), Is.EqualTo(Mine));
        Assert.That(InstallationSettings.ChannelServiceUrl(Other + "/"), Is.EqualTo(Mine));
        Assert.That(InstallationSettings.ChannelServiceUrl(Mine), Is.EqualTo(Mine));
        Assert.That(new InstallationSettings { ServiceUrl = Other }.Normalized().ServiceUrl, Is.EqualTo(Mine));
    }

    [Test]
    public void The_dev_channels_old_address_is_the_dev_server() {
        // Dev build: an installation from before the move goes to the new API address. Normal build: a PC that last
        // ran any dev plugin, old or new, goes back to the live server.
        Assert.That(InstallationSettings.ChannelServiceUrl(InstallationSettings.DevSiteUrl), Is.EqualTo(Mine));
        Assert.That(InstallationSettings.ChannelServiceUrl(InstallationSettings.DevSiteUrl + "/"), Is.EqualTo(Mine));
        Assert.That(InstallationSettings.ChannelServiceUrl("https://NightManager-Dev.web.app"), Is.EqualTo(Mine));
        Assert.That(InstallationSettings.ChannelServiceUrl(InstallationSettings.DevServiceUrl), Is.EqualTo(Mine));
    }

    [Test]
    public void The_live_channels_old_address_is_the_live_server() {
        // Normal build: a live installation from before the move goes to the live router. Dev build: a PC that last
        // ran any normal plugin, old or new, goes to the dev server.
        Assert.That(InstallationSettings.ChannelServiceUrl(InstallationSettings.LiveSiteUrl), Is.EqualTo(Mine));
        Assert.That(InstallationSettings.ChannelServiceUrl(InstallationSettings.LiveSiteUrl + "/"), Is.EqualTo(Mine));
        Assert.That(InstallationSettings.ChannelServiceUrl("https://NightManager-77ad3.web.app"), Is.EqualTo(Mine));
        Assert.That(InstallationSettings.ChannelServiceUrl(InstallationSettings.LiveServiceUrl), Is.EqualTo(Mine));
        // The live router's own server names are custom addresses: kept as they are, never swapped.
        Assert.That(InstallationSettings.ChannelServiceUrl("https://api-a.ninanightagent.com"), Is.EqualTo("https://api-a.ninanightagent.com"));
    }

    [Test]
    public void An_installation_saved_with_the_old_live_address_moves_by_itself_and_stays_paired() {
        var root = Path.Combine(Path.GetTempPath(), "nm-channel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            var path = Path.Combine(root, "settings.json");
            // What a live plugin up to 2.4 wrote.
            File.WriteAllText(path, """
                {
                  "schemaVersion": 1,
                  "serviceUrl": "https://nightmanager-77ad3.web.app",
                  "installationId": "9f1c2b7e0a4d4e5f8a6b3c2d1e0f9a8b",
                  "supportId": "NM-LIVE01"
                }
                """);

            var loaded = InstallationSettings.Load(path);

            Assert.That(loaded.ServiceUrl, Is.EqualTo(Mine));
            Assert.That(loaded.InstallationId, Is.EqualTo("9f1c2b7e0a4d4e5f8a6b3c2d1e0f9a8b"));
            Assert.That(loaded.SupportId, Is.EqualTo("NM-LIVE01"));
            loaded.Save(path);
            Assert.That(File.ReadAllText(path), Does.Contain(Mine).And.Not.Contain("nightmanager-77ad3.web.app"));
        } finally {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void An_installation_saved_with_the_old_dev_address_moves_by_itself_and_stays_paired() {
        var root = Path.Combine(Path.GetTempPath(), "nm-channel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            var path = Path.Combine(root, "settings.json");
            // What a dev plugin before the move wrote.
            File.WriteAllText(path, """
                {
                  "schemaVersion": 1,
                  "serviceUrl": "https://nightmanager-dev.web.app",
                  "installationId": "3666a23494e44a63a19eae4626d543f2",
                  "remoteObservatory": true,
                  "supportId": "NM-ABC123"
                }
                """);

            var loaded = InstallationSettings.Load(path);

            Assert.That(loaded.ServiceUrl, Is.EqualTo(Mine));
            // Pairing hangs on the installation id (and the credential file beside it): both untouched.
            Assert.That(loaded.InstallationId, Is.EqualTo("3666a23494e44a63a19eae4626d543f2"));
            Assert.That(loaded.RemoteObservatory, Is.True);
            Assert.That(loaded.SupportId, Is.EqualTo("NM-ABC123"));

            // Saved again (any settings change does), the file holds the new address and loads the same.
            loaded.Save(path);
            Assert.That(File.ReadAllText(path), Does.Contain(Mine).And.Not.Contain("nightmanager-dev.web.app"));
            var again = InstallationSettings.Load(path);
            Assert.That(again.ServiceUrl, Is.EqualTo(Mine));
            Assert.That(again.InstallationId, Is.EqualTo(loaded.InstallationId));
        } finally {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void A_custom_server_is_kept_and_junk_falls_back() {
        Assert.That(InstallationSettings.ChannelServiceUrl("http://localhost:5001"), Is.EqualTo("http://localhost:5001"));
        Assert.That(InstallationSettings.ChannelServiceUrl("https://dev-api-a.ninanightagent.com"), Is.EqualTo("https://dev-api-a.ninanightagent.com"));
        Assert.That(InstallationSettings.ChannelServiceUrl("http://example.com"), Is.EqualTo(Mine)); // not https
        Assert.That(InstallationSettings.ChannelServiceUrl(null), Is.EqualTo(Mine));
    }
}

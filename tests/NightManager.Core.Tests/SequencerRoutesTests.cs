using NightManager.Core.Contracts;
using NightManager.Core.Sequencing;

namespace NightManager.Core.Tests;

public class SequencerRoutesTests {
    [Test]
    public void ReadingASettingNeedsNoDefault_ItIsOnlyLeftOutWhenItEqualsAKnownDefault() {
        Assert.That(SequencerRoutes.KeepSetting("30", null), Is.True, "before the factory is known every setting is given");
        Assert.That(SequencerRoutes.KeepSetting("30", "30"), Is.False);
        Assert.That(SequencerRoutes.KeepSetting("30", "60"), Is.True);
        Assert.That(SequencerRoutes.KeepSetting("\"Ha\"", "\"ha\""), Is.True);
    }

    [Test]
    public void TheFirstRouteWithSomethingWins_InTheOrderGiven() {
        var asked = new List<string>();
        string? Route(string name, string? gives) { asked.Add(name); return gives; }

        Assert.That(SequencerRoutes.First(() => Route("screen", null), () => Route("target", "target-root"), () => Route("running", "running-root"), () => Route("own item", "own-root")),
            Is.EqualTo("target-root"));
        Assert.That(asked, Is.EqualTo(new[] { "screen", "target" }), "later routes are not even asked");

        asked.Clear();
        Assert.That(SequencerRoutes.First(() => Route("screen", "screen-root"), () => Route("target", "target-root")), Is.EqualTo("screen-root"));
        Assert.That(asked, Is.EqualTo(new[] { "screen" }));
    }

    [Test]
    public void ARouteThatThrowsCountsAsHavingNothing_AndWithNoneThereIsNoRoot() {
        Assert.That(SequencerRoutes.First<string>(() => throw new InvalidOperationException("sequencer not open"), () => null, () => "own-root"), Is.EqualTo("own-root"));
        Assert.That(SequencerRoutes.First<string>(() => throw new NullReferenceException(), () => null), Is.Null);
        Assert.That(SequencerRoutes.First<string>(), Is.Null);
    }

    [Test]
    public void ThePlainAnswersSayWhatToDo() {
        Assert.That(SequencerRoutes.FactoryNotYet, Is.EqualTo("Available once a sequence has run since NINA opened."));
        Assert.That(SequencerRoutes.RootNotYet, Is.EqualTo("Add the Night Manager trigger to this sequence, or start it once, so the phone can read it."));
    }
}

public class SeqCatalogCacheTests {
    private string folder = null!;

    [SetUp]
    public void SetUp() => folder = Path.Combine(Path.GetTempPath(), "nm-catalog-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown() {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private static SeqCatalog Catalog(string hash = "abc123") => new() {
        Hash = hash, NinaVersion = "3.2.0.9001",
        Entities = [new SeqEntity { T = "NINA.Sequencer.SequenceItem.Utility.WaitForTimeSpan", K = "item", N = "Wait for Time Span", Cat = "Utility" }],
        Filters = ["L", "Ha"], Templates = ["Deep sky target"],
    };

    [Test]
    public void TheCatalogueIsSavedAndReadBackAsItWas() {
        var path = Path.Combine(folder, "rigs", "a", "catalog.json");
        var when = new DateTimeOffset(2026, 12, 28, 23, 40, 0, TimeSpan.Zero);

        SeqCatalogCache.Save(path, Catalog(), when);
        var loaded = SeqCatalogCache.Load(path);

        Assert.That(loaded, Is.Not.Null);
        Assert.That(loaded!.Value.SavedAt, Is.EqualTo(when));
        Assert.That(loaded.Value.Catalog.Hash, Is.EqualTo("abc123"));
        Assert.That(loaded.Value.Catalog.Entities.Single().N, Is.EqualTo("Wait for Time Span"));
        Assert.That(loaded.Value.Catalog.Filters, Is.EqualTo(new[] { "L", "Ha" }));
        Assert.That(loaded.Value.Catalog.Templates, Is.EqualTo(new[] { "Deep sky target" }));

        // A newer one replaces it; no temporary file is left behind.
        SeqCatalogCache.Save(path, Catalog("def456"), when.AddHours(1));
        Assert.That(SeqCatalogCache.Load(path)!.Value.Catalog.Hash, Is.EqualTo("def456"));
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!), Has.Length.EqualTo(1));
    }

    [Test]
    public void NoFileOrAnUnreadableOneMeansNoSavedCatalogue() {
        Assert.That(SeqCatalogCache.Load(Path.Combine(folder, "none.json")), Is.Null);
        Directory.CreateDirectory(folder);
        var broken = Path.Combine(folder, "broken.json");
        File.WriteAllText(broken, "{ not json");
        Assert.That(SeqCatalogCache.Load(broken), Is.Null);
        File.WriteAllText(broken, """{ "savedAt": "2026-12-28T23:40:00+00:00" }""");
        Assert.That(SeqCatalogCache.Load(broken), Is.Null);
    }

    [Test]
    public void TheAnswerSaysItIsFromTheLastSession() =>
        Assert.That(SeqCatalogCache.FromLastSession(165, new DateTimeOffset(2026, 12, 28, 23, 40, 0, TimeSpan.Zero)),
            Does.StartWith("Sent the sequencer catalog from the last session (165 items, saved ").And.Contain("once a sequence has run since NINA opened"));

    [Test]
    public void ABackupCountsOnlyWhenItIsOnDiskWithSomethingInIt() {
        var folder = Path.Combine(Path.GetTempPath(), "nm-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try {
            var good = Path.Combine(folder, "good.json");
            File.WriteAllText(good, "{}");
            Assert.DoesNotThrow(() => SequencerRoutes.EnsureBackedUp(good));

            // NINA's save returned without writing, or wrote nothing: the replace must not go ahead.
            var empty = Path.Combine(folder, "empty.json");
            File.WriteAllText(empty, "");
            Assert.That(() => SequencerRoutes.EnsureBackedUp(empty), Throws.InvalidOperationException.With.Message.EqualTo(SequencerRoutes.NotBackedUp));
            Assert.That(() => SequencerRoutes.EnsureBackedUp(Path.Combine(folder, "missing.json")), Throws.InvalidOperationException.With.Message.EqualTo(SequencerRoutes.NotBackedUp));
            Assert.That(SequencerRoutes.NotBackedUp, Is.EqualTo("The current sequence could not be backed up; nothing was changed."));
        } finally {
            Directory.Delete(folder, true);
        }
    }
}

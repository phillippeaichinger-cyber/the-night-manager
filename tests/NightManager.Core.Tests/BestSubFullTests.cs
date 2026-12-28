using NightManager.Core.Analysis;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;

namespace NightManager.Core.Tests;

public class BestSubRuleTests {
    private static BestSubCandidate Sub(string id, string verdict = Verdicts.Accept, int? score = 80, double? hfr = 2.0, int? stars = 300) =>
        new() { FrameId = id, Verdict = verdict, Score = score, Hfr = hfr, Stars = stars };

    [Test]
    public void KeptSubsBeatBorderlineOnesAndRejectsNeverCount() {
        Assert.That(BestSubRule.Beats(Sub("a"), null));
        Assert.That(BestSubRule.Beats(Sub("a", Verdicts.Marginal), null));
        Assert.That(BestSubRule.Beats(Sub("a", Verdicts.Reject, score: 100), null), Is.False);
        Assert.That(BestSubRule.Beats(Sub("a", Verdicts.NotGraded, score: 100), null), Is.False);
        // A kept sub with a low score still beats a borderline one with a high score (the server's order).
        Assert.That(BestSubRule.Beats(Sub("a", score: 41), Sub("b", Verdicts.Marginal, score: 69)));
        Assert.That(BestSubRule.Beats(Sub("a", Verdicts.Marginal, score: 69), Sub("b", score: 41)), Is.False);
    }

    [Test]
    public void ScoreThenSharpestThenMostStars() {
        Assert.That(BestSubRule.Beats(Sub("a", score: 90), Sub("b", score: 80)));
        Assert.That(BestSubRule.Beats(Sub("a", score: 80, hfr: 1.8), Sub("b", score: 80, hfr: 2.0)));
        Assert.That(BestSubRule.Beats(Sub("a", score: 80, hfr: 2.2), Sub("b", score: 80, hfr: 2.0)), Is.False);
        Assert.That(BestSubRule.Beats(Sub("a", hfr: 2.0), Sub("b", hfr: null)), "an HFR beats none");
        Assert.That(BestSubRule.Beats(Sub("a", stars: 400), Sub("b", stars: 300)));
        // A tie keeps the one already kept: no re-encode.
        Assert.That(BestSubRule.Beats(Sub("a"), Sub("b")), Is.False);
    }

    [Test]
    public void NightsRunNoonToNoonInLocalTime() {
        var evening = new DateTimeOffset(2026, 11, 7, 22, 0, 0, TimeSpan.Zero);
        Assert.That(BestSubRule.NightKey(evening, 0), Is.EqualTo("2026-11-07"));
        Assert.That(BestSubRule.NightKey(evening.AddHours(8), 0), Is.EqualTo("2026-11-07"), "06:00 next morning: same night");
        Assert.That(BestSubRule.NightKey(evening.AddHours(15), 0), Is.EqualTo("2026-11-08"), "13:00: the next night");
        // A site at UTC+1: 11:30 UTC is 12:30 local, already the next night.
        Assert.That(BestSubRule.NightKey(new DateTimeOffset(2026, 11, 8, 11, 30, 0, TimeSpan.Zero), 60), Is.EqualTo("2026-11-08"));
    }

    [Test]
    public void NightKeysAreStrict() {
        Assert.That(BestSubRule.IsNightKey("2026-11-07"));
        Assert.That(BestSubRule.IsNightKey("2026-13-07"), Is.False);
        Assert.That(BestSubRule.IsNightKey("../2026-11-07"), Is.False);
        Assert.That(BestSubRule.IsNightKey("20261107"), Is.False);
        Assert.That(BestSubRule.IsNightKey(null), Is.False);
    }

    [Test]
    public void TheCommandIsKnownAndAlwaysAllowed() {
        Assert.That(CommandTypes.All, Does.Contain(CommandTypes.BestSubFull));
        Assert.That(CommandProcessor.AlwaysAllowed, Does.Contain(CommandTypes.BestSubFull));
        // Every always-allowed command must be known too, or it is refused as "Unknown command".
        Assert.That(CommandProcessor.AlwaysAllowed.Except(CommandTypes.All), Is.Empty);
    }
}

public class BestSubStoreTests {
    private string folder = "";

    [SetUp]
    public void SetUp() => folder = Path.Combine(Path.GetTempPath(), "nm-best-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown() {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    private static BestSubCandidate Sub(string id, int score, double hfr = 2.0) =>
        new() { FrameId = id, Verdict = Verdicts.Accept, Score = score, Hfr = hfr, Stars = 300, Width = 2048, Height = 1365 };

    [Test]
    public void KeepsOnePicturePerNightReplacedOnlyByABetterSub() {
        var store = new BestSubStore(folder);
        Assert.That(store.ShouldKeep(Sub("a", 70), "2026-11-07"));
        Assert.That(store.Save(Sub("a", 70), "2026-11-07", [1, 2, 3]));
        Assert.That(store.ShouldKeep(Sub("b", 60), "2026-11-07"), Is.False);
        Assert.That(store.Save(Sub("b", 60), "2026-11-07", [9]), Is.False, "a worse sub never replaces the kept one");
        Assert.That(store.Save(Sub("c", 90), "2026-11-07", [4, 5]));

        Assert.That(Directory.GetFiles(folder, "*.jpg"), Has.Length.EqualTo(1));
        var found = store.Find("2026-11-07");
        Assert.That(found?.Meta?.FrameId, Is.EqualTo("c"));
        Assert.That(File.ReadAllBytes(found!.Value.Path), Is.EqualTo(new byte[] { 4, 5 }));
        // A new night starts afresh.
        Assert.That(store.ShouldKeep(Sub("d", 10), "2026-11-08"));
    }

    [Test]
    public void RemembersTheNightsBestAcrossARestart() {
        new BestSubStore(folder).Save(Sub("a", 85), "2026-11-07", [1]);
        var again = new BestSubStore(folder);
        Assert.That(again.Current("2026-11-07")?.FrameId, Is.EqualTo("a"));
        Assert.That(again.ShouldKeep(Sub("b", 80), "2026-11-07"), Is.False);
    }

    [Test]
    public void FindsTheNewestNightWhenNoneIsNamed() {
        var store = new BestSubStore(folder);
        Assert.That(store.Find(), Is.Null);
        store.Save(Sub("a", 70), "2026-11-05", [1]);
        store.Save(Sub("b", 70), "2026-11-07", [2]);
        Assert.That(store.Find()?.Night, Is.EqualTo("2026-11-07"));
        Assert.That(store.Find("2026-11-06"), Is.Null);
        Assert.That(store.Find("../../x"), Is.Null);
    }

    [Test]
    public void DeletesNightsOlderThanFourteenDays() {
        var store = new BestSubStore(folder);
        store.Save(Sub("old", 70), "2026-10-20", [1]);
        store.Save(Sub("new", 70), "2026-11-01", [2]);
        Assert.That(store.Prune(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero)), Is.EqualTo(1));
        Assert.That(store.Find("2026-10-20"), Is.Null);
        Assert.That(File.Exists(Path.Combine(folder, "2026-10-20.json")), Is.False);
        Assert.That(store.Find("2026-11-01"), Is.Not.Null);
    }
}

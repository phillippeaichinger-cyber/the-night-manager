using NightManager.Core.Analysis;
using NightManager.Core.Contracts;

namespace NightManager.Core.Tests;

public class PublicActivityTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 1, 0, 0, TimeSpan.Zero);

    [Test]
    public void AWaitIsOneLineWithItsEndTime() {
        var until = Now.AddMinutes(30);
        var lines = PublicActivity.Lines("Sequence", true, [new RunningInstruction("WaitForSunAltitude", "Wait for Sun Altitude")], "Waiting for dark", until, null);

        Assert.That(lines, Has.Count.EqualTo(1));
        Assert.That(lines[0].Source, Is.EqualTo("Sequence"));
        Assert.That(lines[0].Text, Is.EqualTo("Waiting for dark"));
        Assert.That(lines[0].Until, Is.EqualTo(until));

        // The summary says it once: headline and end time, no repeated detail.
        var activity = StatusBar.Compose(lines, "Sequence", new SequenceState { Running = true, Waiting = "Waiting for dark", WaitingUntil = until }, null);
        Assert.That(activity.State, Is.EqualTo(ActivityStates.Waiting));
        Assert.That(activity.Headline, Is.EqualTo("Waiting for dark"));
        Assert.That(activity.Detail, Is.Null);
        Assert.That(activity.Until, Is.EqualTo(until));
    }

    [Test]
    public void TheRunningInstructionIsNamed_OthersInParallelFollowAsDetail() {
        var lines = PublicActivity.Lines("Sequence", true,
            [new RunningInstruction("Center", "Slew and center"), new RunningInstruction("CoolCamera", "Cool Camera"), new RunningInstruction("Center", "Slew and center")],
            null, null, null);

        Assert.That(lines.Single().Text, Is.EqualTo("Slew and center"));
        Assert.That(lines.Single().Detail, Is.EqualTo("Cool Camera"));

        var activity = StatusBar.Compose(lines, "Sequence", new SequenceState { Running = true, TargetName = "M 31" }, null);
        Assert.That(activity.State, Is.EqualTo(ActivityStates.Busy));
        Assert.That(activity.Headline, Is.EqualTo("Slew and center"));
    }

    [Test]
    public void TakingFramesIsLeftToTheCameraAndTarget() {
        foreach (var type in new[] { "TakeExposure", "TakeManyExposures", "SmartExposure", "TakeSubframeExposure" }) {
            Assert.That(PublicActivity.Lines("Sequence", true, [new RunningInstruction(type, "Anything")], null, null, null), Is.Empty, type);
        }
        var activity = StatusBar.Compose([], "Sequence", new SequenceState { Running = true, TargetName = "M 31" }, new CameraState { State = "exposing" });
        Assert.That(activity.Headline, Is.EqualTo("Imaging M 31"));
    }

    [Test]
    public void AnInstructionWithoutANameShowsItsType_AndNothingRunningShowsNothing() {
        Assert.That(PublicActivity.Lines("Sequence", true, [new RunningInstruction("SomePluginStep", " ")], null, null, null).Single().Text, Is.EqualTo("SomePluginStep"));
        Assert.That(PublicActivity.Lines("Sequence", true, [], null, null, null), Is.Empty);
        Assert.That(PublicActivity.Lines("Sequence", true, null, null, null, null), Is.Empty);
        Assert.That(PublicActivity.Lines("Sequence", false, [new RunningInstruction("Center", "Slew and center")], "Waiting", Now, null), Is.Empty, "no sequence running: no sequence line");
        Assert.That(StatusBar.Compose([], "Sequence", new SequenceState(), null).Headline, Is.EqualTo("Idle"));
    }

    [Test]
    public void TheJobFromThePhoneIsItsOwnLine() {
        var lines = PublicActivity.Lines("Sequence", false, null, null, null, "Polar alignment", "Taking the first exposure");
        Assert.That(lines.Single().Source, Is.EqualTo(PublicActivity.OwnSource));
        Assert.That(lines.Single().Text, Is.EqualTo("Polar alignment"));
        Assert.That(lines.Single().Detail, Is.EqualTo("Taking the first exposure"));

        var activity = StatusBar.Compose(lines, "Sequence", new SequenceState(), null);
        Assert.That(activity.State, Is.EqualTo(ActivityStates.Busy));
        Assert.That(activity.Headline, Is.EqualTo("Polar alignment"));

        var both = PublicActivity.Lines("Sequence", true, [new RunningInstruction("Center", "Slew and center")], null, null, "Parking the dome");
        Assert.That(both.Select(l => l.Text), Is.EqualTo(new[] { "Slew and center", "Parking the dome" }));
    }

    [Test]
    public void AnEndTimeIsHeldWhileTheEstimateOnlyDrifts() {
        var shown = Now.AddMinutes(30);
        Assert.That(PublicActivity.Steady(shown, shown.AddSeconds(60)), Is.EqualTo(shown));
        Assert.That(PublicActivity.Steady(shown, shown.AddSeconds(-60)), Is.EqualTo(shown));
        Assert.That(PublicActivity.Steady(shown, shown.AddMinutes(5)), Is.EqualTo(shown.AddMinutes(5)));
        Assert.That(PublicActivity.Steady(null, shown), Is.EqualTo(shown));
        Assert.That(PublicActivity.Steady(shown, null), Is.Null);
    }
}

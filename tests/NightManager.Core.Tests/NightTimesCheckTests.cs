using NightManager.Core.Sequencing;
using NUnit.Framework;

namespace NightManager.Core.Tests;

public class NightTimesCheckTests {
    private static TimedInstruction Item(string held, string expected, int offset = 0, string source = "Dawn") => new() {
        Name = "Loop until time", Source = source, Held = TimeSpan.Parse(held), Expected = TimeSpan.Parse(expected), OffsetMinutes = offset,
    };

    [Test]
    public void Times_that_fit_the_profile_raise_nothing() {
        Assert.That(NightTimesCheck.Verdict("DSP Remote", false, [Item("05:31", "05:33"), Item("05:16", "05:31", offset: -15)]), Is.Null);
    }

    [Test]
    public void Times_from_another_profile_are_flagged_with_both_clocks() {
        // Held from 0°/0° (the Default profile), expected for the real site.
        var verdict = NightTimesCheck.Verdict("DSP Remote ", false, [Item("21:45", "05:31"), Item("05:30", "05:31")]);
        Assert.That(verdict, Is.Not.Null);
        Assert.That(verdict!.Value.Title, Does.Contain("another profile"));
        Assert.That(verdict.Value.Message, Does.Contain("21:45").And.Contain("05:31").And.Contain("\"DSP Remote\""));
    }

    [Test]
    public void A_profile_at_zero_zero_is_called_out_first() {
        var verdict = NightTimesCheck.Verdict("Default", true, [Item("11:51", "11:51", source: "Dusk")]);
        Assert.That(verdict!.Value.Title, Is.EqualTo("NINA's profile has no location"));
        Assert.That(NightTimesCheck.Verdict("Default", true, []), Is.Null, "no timed instructions: nothing to get wrong");
    }

    [Test]
    public void Minutes_apart_wraps_around_midnight() {
        Assert.That(NightTimesCheck.MinutesApart(TimeSpan.Parse("23:50"), TimeSpan.Parse("00:10")), Is.EqualTo(20).Within(0.001));
        Assert.That(NightTimesCheck.NoLocation(0.001, -0.004), Is.True);
        Assert.That(NightTimesCheck.NoLocation(40.8, -121.5), Is.False);
    }
}

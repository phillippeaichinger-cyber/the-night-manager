using NightManager.Core.Commands;
using NightManager.Core.Logging;
using NightManager.Core.Sequencing;
using NightManager.Core.Settings;
using NUnit.Framework;

namespace NightManager.Core.Tests;

[TestFixture]
public class LogTextTests {
    [Test]
    public void ThePrefixIsThereOnce() {
        Assert.That(LogText.ForNina("From the phone: Cooling"), Is.EqualTo("[NightManager] From the phone: Cooling"));
        Assert.That(LogText.ForNina("[NightManager] From the phone: Cooling"), Is.EqualTo("[NightManager] From the phone: Cooling"));
        Assert.That(LogText.ForNina(null), Is.EqualTo("[NightManager] "));
    }

    [Test]
    public void SignsTheLogFileLosesArePlainAscii() {
        Assert.That(LogText.ForNina("Cooling to -10 \u00B0C"), Is.EqualTo("[NightManager] Cooling to -10 deg C"));
        Assert.That(LogText.Ascii("Options \u2192 Plugins \u2192 The Night Manager"), Is.EqualTo("Options > Plugins > The Night Manager"));
        Assert.That(LogText.Ascii("Loading\u2026 5\u201310 \u201Cx\u201D"), Is.EqualTo("Loading... 5-10 \"x\""));
        Assert.That(LogText.Ascii("plain text 12.5 C"), Is.EqualTo("plain text 12.5 C"));
        Assert.That(LogText.Ascii("Caf\u00E9 rig"), Is.EqualTo("Caf\u00E9 rig"), "names keep their letters");
    }
}

[TestFixture]
public class RefusalsTests {
    private static Exception Thrown(Action act) {
        try { act(); } catch (Exception ex) { return ex; }
        throw new AssertionException("nothing was thrown");
    }

    [Test]
    public void APlainRefusalFromThePluginIsARefusal() {
        Assert.That(Refusals.IsRefusal(Thrown(() => throw new InvalidOperationException("The mount isn't confirmed parked."))), Is.True);
        Assert.That(Refusals.IsRefusal(Thrown(() => RoofRefusal())), Is.True);
    }

    private static void RoofRefusal() {
        if (RoofGuard.DomeParkRefusal(RoofGuard.ConfirmedParked(true, false)) is { } refusal) {
            throw new InvalidOperationException(refusal);
        }
        throw new AssertionException("the roof rule did not refuse");
    }

    [Test]
    public void ARealFailureIsNot() {
        Assert.That(Refusals.IsRefusal(Thrown(() => Array.Empty<int>().First())), Is.False, "thrown inside .NET");
        Assert.That(Refusals.IsRefusal(Thrown(() => throw new ArgumentException("bad"))), Is.False);
        Assert.That(Refusals.IsRefusal(Thrown(() => throw new ObjectDisposedException("x"))), Is.False, "a kind of InvalidOperationException, not a refusal");
        Assert.That(Refusals.IsRefusal(Thrown(() => throw new InvalidOperationException("wrapped", new IOException("disk")))), Is.False);
        Assert.That(Refusals.IsRefusal(new InvalidOperationException("never thrown")), Is.False);
    }
}

[TestFixture]
public class PhoneAnswersOffTests {
    [Test]
    public async Task AQuestionThePhoneCannotAnswerWaitsButIsNotShownWithAButton() {
        var phone = new PhoneControl();
        var hidden = phone.Ask("go", "Roof open?", null, "Go", null, TimeSpan.FromMilliseconds(50), "no", answerable: false);
        var shown = phone.Ask("go", "Second", null, "Go", null, null, "no");
        Assert.That(phone.State.Prompts.Select(p => p.Id), Is.EqualTo(new[] { shown.Id }));

        var (answer, timedOut) = await phone.WaitForAnswerAsync(hidden.Id, CancellationToken.None);
        Assert.That((answer, timedOut), Is.EqualTo(("no", true)), "the wait and its time limit are unchanged");
        Assert.That(phone.State.Prompts.Select(p => p.Id), Is.EqualTo(new[] { shown.Id }));
    }

    [Test]
    public void AnAlarmStaysAFullAlarmAndItsTextSaysWhenThePhoneCannotStopIt() {
        var phone = new PhoneControl();
        var alarm = phone.RaiseAlarm("Up", null);
        Assert.That(phone.State.Alarms.Select(a => a.Id), Is.EqualTo(new[] { alarm.Id }), "the alarm is shown as before");

        Assert.That(RemoteAccess.AlarmBody(null, answerable: true), Is.EqualTo("Tap \"I'm up\" to stop this alarm."));
        Assert.That(RemoteAccess.AlarmBody("Roof stuck", answerable: true), Is.EqualTo("Roof stuck"));
        Assert.That(RemoteAccess.AlarmBody(null, answerable: false), Is.EqualTo(RemoteAccess.PhoneAlarmOffNote));
        Assert.That(RemoteAccess.AlarmBody("Roof stuck ", answerable: false), Is.EqualTo("Roof stuck " + RemoteAccess.PhoneAlarmOffNote));
        Assert.That(RemoteAccess.PhoneAlarmOffNote, Does.Contain("at the PC").And.Not.Contain("Tap"));
    }
}

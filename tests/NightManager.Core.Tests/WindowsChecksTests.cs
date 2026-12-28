using NightManager.Core.Contracts;
using NightManager.Core.Readiness;

namespace NightManager.Core.Tests;

/// <summary>Windows checks before dark (docs/WINDOWS-CHECKS.md): what threatens the night, what to change, and "couldn't check".</summary>
public class WindowsChecksTests {
    // A November night in England on a PC on UK time: dark 18:30 to 05:45.
    private static readonly DateTimeOffset Dusk = new(2026, 11, 29, 18, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Dawn = new(2026, 11, 30, 5, 45, 0, TimeSpan.Zero);

    private static readonly WindowsFacts Good = new() {
        RestartPending = false, ActiveHoursStart = 17, ActiveHoursEnd = 8, ActiveHoursAutomatic = false, NoRestartWhileLoggedOn = false,
        OnMainsPower = true, SleepAfterSeconds = 0, HibernateAfterSeconds = 0, ScreenOffAfterSeconds = 600, ModernStandby = false,
        UsbSelectiveSuspend = false, TimeSyncType = "NTP", TimeServiceDisabled = false, ClockOffset = TimeSpan.FromSeconds(0.4),
    };

    private static IReadOnlyList<ReadinessItem> Check(WindowsFacts facts, TimeSpan? pcOffset = null) =>
        WindowsChecks.Evaluate(new WindowsCheckInput { Facts = facts, DarkStart = Dusk, DarkEnd = Dawn, PcUtcOffset = pcOffset ?? TimeSpan.Zero });

    private static ReadinessItem? Item(IReadOnlyList<ReadinessItem> items, string key) => items.FirstOrDefault(i => i.Key == key);

    [Test]
    public void AWellSetUpPcGetsOneQuietLine() {
        var items = Check(Good);
        Assert.That(items.Select(i => (i.Key, i.Status)), Is.EqualTo(new[] { (WindowsChecks.SummaryKey, ReadinessStatus.Ok) }));
        Assert.That(items[0].Detail, Does.Contain("No restart pending").And.Contain("sleep is off").And.Contain("clock in step"));
    }

    [Test]
    public void APendingRestartOutsideActiveHoursIsAProblemAndSaysWhen() {
        var item = Item(Check(Good with { RestartPending = true, ActiveHoursStart = 8, ActiveHoursEnd = 22 }), WindowsChecks.RestartKey)!;
        Assert.That(item.Status, Is.EqualTo(ReadinessStatus.Problem));
        Assert.That(item.Detail, Does.Contain("from about 22:00").And.Contain("08:00 to 22:00").And.Contain("Settings → Windows Update → Restart now"));
    }

    [Test]
    public void APendingRestartInsideActiveHoursOrUnderANoRestartPolicyIsAWarning() {
        Assert.That(Item(Check(Good with { RestartPending = true }), WindowsChecks.RestartKey)!.Status, Is.EqualTo(ReadinessStatus.Warning));
        var policy = Check(Good with { RestartPending = true, ActiveHoursStart = 8, ActiveHoursEnd = 17, NoRestartWhileLoggedOn = true });
        Assert.That(Item(policy, WindowsChecks.RestartKey)!.Status, Is.EqualTo(ReadinessStatus.Warning));
        Assert.That(Item(policy, WindowsChecks.ActiveHoursKey), Is.Null);
    }

    [Test]
    public void APendingRestartWithUnreadableActiveHoursIsStillAProblem() {
        var items = Check(Good with { RestartPending = true, ActiveHoursStart = null, ActiveHoursEnd = null });
        Assert.That(Item(items, WindowsChecks.RestartKey)!.Status, Is.EqualTo(ReadinessStatus.Problem));
        Assert.That(Item(items, WindowsChecks.UncheckedKey)!.Detail, Does.Contain("active hours"));
    }

    [Test]
    public void ActiveHoursThatDontCoverTheNightWarnWithHoursThatWould() {
        var item = Item(Check(Good with { ActiveHoursStart = 8, ActiveHoursEnd = 17, ActiveHoursAutomatic = true }), WindowsChecks.ActiveHoursKey)!;
        Assert.That(item.Status, Is.EqualTo(ReadinessStatus.Warning));
        Assert.That(item.Detail, Does.Contain("Active hours → set 17:00 to 07:00".Replace(" → set", ": set")).And.Contain("Manually"));
    }

    [Test]
    public void ActiveHoursAreOnThePcsOwnClock() {
        // The same night seen from a PC whose clock is two hours ahead (a remote site): 20:30 to 07:45 there.
        Assert.That(WindowsChecks.HoursOutside(new WindowsCheckInput { Facts = Good, DarkStart = Dusk, DarkEnd = Dawn, PcUtcOffset = TimeSpan.FromHours(2) }, 20, 8), Is.Empty);
        Assert.That(WindowsChecks.HoursOutside(new WindowsCheckInput { Facts = Good, DarkStart = Dusk, DarkEnd = Dawn, PcUtcOffset = TimeSpan.FromHours(2) }, 17, 6), Is.EqualTo(new[] { 6, 7 }));
        Assert.That(WindowsChecks.InActiveHours(23, 17, 8), Is.True);
        Assert.That(WindowsChecks.InActiveHours(8, 17, 8), Is.False);
        Assert.That(WindowsChecks.InActiveHours(12, 8, 17), Is.True);
        Assert.That(WindowsChecks.InActiveHours(3, 5, 5), Is.False);
    }

    [Test]
    public void SuggestsNoHoursForANightLongerThanWindowsAllows() {
        var winter = new WindowsCheckInput { Facts = Good, DarkStart = new(2026, 12, 21, 14, 0, 0, TimeSpan.Zero), DarkEnd = new(2026, 12, 22, 9, 30, 0, TimeSpan.Zero) };
        Assert.That(WindowsChecks.SuggestActiveHours(winter), Is.Null);
        Assert.That(WindowsChecks.SuggestActiveHours(new WindowsCheckInput { Facts = Good, DarkStart = Dusk, DarkEnd = Dawn }), Is.EqualTo("17:00 to 07:00"));
    }

    [Test]
    public void SleepAndHibernateTimeoutsAreProblemsWithTheSettingToChange() {
        var items = Check(Good with { SleepAfterSeconds = 1800, HibernateAfterSeconds = 10800 });
        var sleep = Item(items, WindowsChecks.SleepKey)!;
        Assert.That((sleep.Status, sleep.Title), Is.EqualTo((ReadinessStatus.Problem, "This PC goes to sleep after 30 minutes")));
        Assert.That(sleep.Detail, Does.Contain("Never").And.Contain("plugged in"));
        Assert.That(Item(items, WindowsChecks.HibernateKey)!.Title, Is.EqualTo("This PC hibernates after 3 hours"));
        Assert.That(Item(Check(Good with { OnMainsPower = false, SleepAfterSeconds = 900 }), WindowsChecks.SleepKey)!.Detail, Does.Contain("on battery"));
    }

    [Test]
    public void TheScreenTurningOffOnlyMattersWithModernStandby() {
        Assert.That(Item(Check(Good), WindowsChecks.ScreenKey), Is.Null);
        var item = Item(Check(Good with { ModernStandby = true }), WindowsChecks.ScreenKey)!;
        Assert.That(item.Status, Is.EqualTo(ReadinessStatus.Warning));
        Assert.That(item.Title, Does.Contain("10 minutes"));
        Assert.That(Item(Check(Good with { ModernStandby = true, ScreenOffAfterSeconds = 0 }), WindowsChecks.ScreenKey), Is.Null);
    }

    [Test]
    public void UsbSelectiveSuspendWarnsWithTheExactSetting() {
        var item = Item(Check(Good with { UsbSelectiveSuspend = true }), WindowsChecks.UsbKey)!;
        Assert.That(item.Status, Is.EqualTo(ReadinessStatus.Warning));
        Assert.That(item.Detail, Does.Contain("USB settings → USB selective suspend setting: Disabled"));
    }

    [Test]
    public void AClockOutByHalfAMinuteIsAProblemAFewSecondsAWarning() {
        var slow = Item(Check(Good with { ClockOffset = TimeSpan.FromSeconds(-95) }), WindowsChecks.ClockKey)!;
        Assert.That((slow.Status, slow.Title), Is.EqualTo((ReadinessStatus.Problem, "The PC's clock is 2 minutes slow")));
        var fast = Item(Check(Good with { ClockOffset = TimeSpan.FromSeconds(8) }), WindowsChecks.ClockKey)!;
        Assert.That((fast.Status, fast.Title), Is.EqualTo((ReadinessStatus.Warning, "The PC's clock is 8 seconds fast")));
        Assert.That(Item(Check(Good with { ClockOffset = TimeSpan.FromSeconds(3) }), WindowsChecks.ClockKey), Is.Null);
        Assert.That(Item(Check(Good with { TimeSyncType = "NoSync" }), WindowsChecks.ClockKey)!.Status, Is.EqualTo(ReadinessStatus.Warning));
        Assert.That(Item(Check(Good with { TimeServiceDisabled = true }), WindowsChecks.ClockKey)!.Title, Is.EqualTo("Windows isn't keeping the clock in step"));
    }

    [Test]
    public void NothingReadableSaysCouldntCheckAndRaisesNoAlarm() {
        var items = Check(new WindowsFacts());
        Assert.That(items.Select(i => (i.Key, i.Status)), Is.EqualTo(new[] { (WindowsChecks.UncheckedKey, ReadinessStatus.Tip) }));
        Assert.That(items[0].Detail, Does.Contain("restart").And.Contain("active hours").And.Contain("sleep").And.Contain("hibernate").And.Contain("USB").And.Contain("clock"));
    }

    [Test]
    public void OneUnreadableValueDoesNotHideTheOthers() {
        var items = Check(Good with { UsbSelectiveSuspend = null, SleepAfterSeconds = 600 });
        Assert.That(Item(items, WindowsChecks.SleepKey)!.Status, Is.EqualTo(ReadinessStatus.Problem));
        Assert.That(Item(items, WindowsChecks.UncheckedKey)!.Detail, Does.Contain("USB selective suspend"));
    }

    [Test]
    public void TheFindingsRideInTheReadinessReportAndItsHeadline() {
        var report = ReadinessCheck.Evaluate(new ReadinessInput {
            Phase = ReadinessPhases.BeforeDark, Now = Dusk.AddHours(-1), Connected = new HashSet<string> { "camera" }, SequenceLoaded = true, SequenceRunning = true,
            WindowsFindings = Check(Good with { SleepAfterSeconds = 1800 }),
        });
        Assert.That(report.Status, Is.EqualTo(ReadinessStatus.Problem));
        Assert.That(report.Headline, Is.EqualTo("1 problem before tonight"));
        Assert.That(report.Items[0].Key, Is.EqualTo(WindowsChecks.SleepKey));
    }
}

using NightManager.Core.Alerts;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Security;
using NightManager.Core.Sync;

namespace NightManager.Core.Tests;

public class AlertTests {
    private static ApiCredential Credential() {
        ApiCredential.TryParse("nm2_key1_0123456789abcdef0123456789abcdefXYZ", out var credential);
        return credential!;
    }

    private static AlertTestPhone Phone(string push = "accepted", string? who = "Phil", string? name = "iPhone", bool canConfirm = true,
        double? seconds = null, bool? shown = null, bool off = false, string? reason = null) => new() {
            Id = "d1", Who = who, Name = name, Platform = "ios", Push = push, Reason = reason, CanConfirm = canConfirm, NotificationsOff = off,
            ConfirmedAt = seconds is null ? null : DateTimeOffset.Parse("2026-12-01T20:00:02Z"), Seconds = seconds, Shown = shown,
        };

    // MARK: the warning in the options

    [Test]
    public void No_warning_while_a_phone_can_be_reached_or_the_server_has_not_said() {
        Assert.That(AlertReachText.For(null), Is.Null);
        Assert.That(AlertReachText.For(new AlertReach { State = "ok", Phones = 2 }), Is.Null);
        Assert.That(AlertReachText.For(new AlertReach { State = "something new" }), Is.Null);
    }

    [Test]
    public void Nobody_reachable_says_so_with_what_to_do_for_each_reason() {
        var never = AlertReachText.For(new AlertReach { State = "none", Reason = "never" })!;
        Assert.That(never.Title, Is.EqualTo("No phone can receive alerts from this PC"));
        Assert.That(never.Detail, Does.Contain("allow notifications when it asks"));
        Assert.That(never.Detail, Does.EndWith("Then press Send a test alert below."));

        var refused = AlertReachText.For(new AlertReach { State = "none", Reason = "refused" })!;
        Assert.That(refused.Detail, Does.Contain("no longer registered for notifications"));
        Assert.That(refused.Detail, Does.Contain("it offers to fix this"));

        var off = AlertReachText.For(new AlertReach { State = "none", Reason = "off" })!;
        Assert.That(off.Detail, Does.Contain("switched off"));
        Assert.That(off.Detail, Does.Contain("Settings, Notifications, The Night Manager"));
    }

    [Test]
    public void The_owner_unreachable_while_a_collaborator_is_says_that() {
        var one = AlertReachText.For(new AlertReach { State = "ownerNone", Reason = "never", Phones = 1 })!;
        Assert.That(one.Title, Is.EqualTo("The owner's phone can't receive alerts from this PC"));
        Assert.That(one.Detail, Does.Contain("One other phone still gets them."));
        var three = AlertReachText.For(new AlertReach { State = "ownerNone", Reason = "off", Phones = 3 })!;
        Assert.That(three.Detail, Does.Contain("on the owner's phone"));
        Assert.That(three.Detail, Does.Contain("3 other phones still get them."));
    }

    [Test]
    public void The_servers_answer_to_a_check_in_carries_the_state() {
        var answer = NmJson.Deserialize<IngestResponse>("""{"observatoryId":"o1","alertReach":{"state":"none","reason":"refused","phones":0,"since":"2026-11-24T08:00:00.000Z"}}""")!;
        Assert.That(answer.AlertReach!.State, Is.EqualTo("none"));
        Assert.That(answer.AlertReach.Reason, Is.EqualTo("refused"));
        Assert.That(answer.AlertReach.Since, Is.EqualTo(DateTimeOffset.Parse("2026-11-24T08:00:00Z")));
        // An older server, or one that hasn't worked it out yet.
        Assert.That(NmJson.Deserialize<IngestResponse>("""{"observatoryId":"o1"}""")!.AlertReach, Is.Null);
        Assert.That(NmJson.Deserialize<IngestResponse>("""{"observatoryId":"o1","alertReach":null}""")!.AlertReach, Is.Null);
    }

    // MARK: the test alert's steps

    [Test]
    public void Arrived_says_where_and_how_fast() {
        var result = new AlertTestResult { TestId = "t", Phones = [Phone(seconds: 2.1, shown: true)], Finished = true };
        var lines = AlertTestReport.Lines(result, waiting: false);
        Assert.That(lines.Select(l => l.ToString()), Is.EqualTo(new[] {
            "✓  The request reached The Night Manager's server from this PC.",
            "✓  The server found 1 phone.",
            "✓  Arrived on Phil's iPhone in 2 seconds.",
        }));
        Assert.That(AlertTestReport.Summary(result, false), Is.EqualTo("The alert arrived."));
    }

    [Test]
    public void How_long_it_took_reads_naturally() {
        Assert.That(AlertTestReport.Took(0.4), Is.EqualTo("in under a second"));
        Assert.That(AlertTestReport.Took(1.2), Is.EqualTo("in 1 second"));
        Assert.That(AlertTestReport.Took(7.5), Is.EqualTo("in 8 seconds"));
        Assert.That(AlertTestReport.Took(null), Is.EqualTo("just now"));
    }

    [Test]
    public void Waiting_then_not_confirmed_points_at_focus_and_notification_settings() {
        var phone = Phone();
        Assert.That(AlertTestReport.PhoneLine(phone, waiting: true).Mark, Is.EqualTo(AlertTestReport.Mark.Waiting));
        var late = AlertTestReport.PhoneLine(phone, waiting: false);
        Assert.That(late.Mark, Is.EqualTo(AlertTestReport.Mark.Failed));
        Assert.That(late.Text, Does.StartWith("Sent to Phil's iPhone, but this phone has not confirmed."));
        Assert.That(late.Text, Does.Contain("Focus modes and notification settings"));
        Assert.That(late.Text, Does.Contain("Settings, Notifications, The Night Manager"));
    }

    [Test]
    public void Each_way_a_phone_can_fail_has_its_own_plain_reason() {
        Assert.That(AlertTestReport.PhoneLine(Phone("refused", reason: "tokenInvalid"), false).Text,
            Does.Contain("no longer accepts this phone's registration"));
        Assert.That(AlertTestReport.PhoneLine(Phone("notSent", reason: "tokenInvalid"), false).Text,
            Does.Contain("no longer accepts this phone's registration"));
        Assert.That(AlertTestReport.PhoneLine(Phone("failed", reason: "pushService"), false).Text,
            Does.Contain("not the phone's fault"));
        Assert.That(AlertTestReport.PhoneLine(Phone(off: true), true).Text,
            Does.Contain("notifications are switched off for the app there"));
        var unshown = AlertTestReport.PhoneLine(Phone(seconds: 1.0, shown: false), false);
        Assert.That(unshown.Mark, Is.EqualTo(AlertTestReport.Mark.Failed));
        Assert.That(unshown.Text, Does.StartWith("Reached Phil's iPhone, but the phone could not show it"));
        // A phone that said "off" at its last start but confirms and shows it: it arrived.
        Assert.That(AlertTestReport.PhoneLine(Phone(seconds: 3, shown: true, off: true), false).Mark, Is.EqualTo(AlertTestReport.Mark.Ok));
    }

    [Test]
    public void An_older_app_cannot_confirm_and_that_is_not_called_a_failure() {
        var line = AlertTestReport.PhoneLine(Phone(canConfirm: false, who: "Alex"), waiting: false);
        Assert.That(line.Mark, Is.EqualTo(AlertTestReport.Mark.Note));
        Assert.That(line.Text, Is.EqualTo("Sent to Alex's iPhone. Its app is too old to confirm: look at the phone, and update the app."));
        var result = new AlertTestResult { TestId = "t", Phones = [Phone(seconds: 2, shown: true), Phone(canConfirm: false, who: "Alex")], Finished = true };
        Assert.That(AlertTestReport.Summary(result, false), Is.EqualTo("Arrived on 1 of 2 phones; the others can't confirm."));
    }

    [Test]
    public void Nobody_to_send_to_is_the_failure_and_people_without_phones_are_named() {
        var none = new AlertTestResult { TestId = "t", NoPhone = ["Phil"], Finished = true };
        var lines = AlertTestReport.Lines(none, false);
        Assert.That(lines, Has.Count.EqualTo(2));
        Assert.That(lines[1].Mark, Is.EqualTo(AlertTestReport.Mark.Failed));
        Assert.That(lines[1].Text, Does.StartWith("No phone is registered for this observatory."));
        Assert.That(AlertTestReport.Summary(none, false), Is.EqualTo("No phone can receive alerts from this PC."));

        var some = new AlertTestResult { TestId = "t", Phones = [Phone(seconds: 2, shown: true)], NoPhone = ["Sam"], Finished = true };
        Assert.That(AlertTestReport.Lines(some, false).Select(l => l.ToString()), Does.Contain("·  Sam has no phone registered."));
    }

    [Test]
    public void Phone_labels_read_like_people_say_them() {
        Assert.That(AlertTestReport.Label(Phone(who: "Phil", name: "iPhone")), Is.EqualTo("Phil's iPhone"));
        Assert.That(AlertTestReport.Label(Phone(who: "Phil", name: null)), Is.EqualTo("Phil's phone"));
        Assert.That(AlertTestReport.Label(Phone(who: "Phil", name: "Phil's iPhone")), Is.EqualTo("Phil's iPhone"));
        Assert.That(AlertTestReport.Label(Phone(who: null, name: "Google Pixel 9")), Is.EqualTo("Google Pixel 9"));
        Assert.That(AlertTestReport.Label(Phone(who: null, name: " ")), Is.EqualTo("a phone"));
    }

    [Test]
    public void Summary_counts_what_arrived() {
        var all = new AlertTestResult { TestId = "t", Phones = [Phone(seconds: 2, shown: true), Phone(seconds: 3, shown: true, who: "Alex")] };
        Assert.That(AlertTestReport.Summary(all, false), Is.EqualTo("The alert arrived on all 2 phones."));
        var mixed = new AlertTestResult { TestId = "t", Phones = [Phone(seconds: 2, shown: true), Phone("refused", who: "Alex")] };
        Assert.That(AlertTestReport.Summary(mixed, false), Is.EqualTo("Arrived on 1 of 2 phones."));
        var noneArrived = new AlertTestResult { TestId = "t", Phones = [Phone()] };
        Assert.That(AlertTestReport.Summary(noneArrived, true), Is.EqualTo("Sent. Waiting for the phones…"));
        Assert.That(AlertTestReport.Summary(noneArrived, false), Is.EqualTo("The alert did not arrive."));
    }

    // MARK: the calls

    private const string Sent = """
        {"testId":"T1","startedAt":"2026-12-01T20:00:00.000Z","observatoryName":"Remote site","finished":false,"noPhone":["Sam"],
         "phones":[{"id":"d1","who":"Phil","name":"iPhone","platform":"ios","thisPhone":false,"push":"accepted","reason":null,
                    "notificationsOff":false,"canConfirm":true,"confirmedAt":null,"seconds":null,"shown":null,"shownReason":null}],
         "alertReach":{"state":"ok","reason":null,"phones":1,"since":null}}
        """;
    private const string Confirmed = """
        {"testId":"T1","startedAt":"2026-12-01T20:00:00.000Z","observatoryName":"Remote site","finished":true,"noPhone":["Sam"],
         "phones":[{"id":"d1","who":"Phil","name":"iPhone","platform":"ios","thisPhone":false,"push":"accepted","reason":null,
                    "notificationsOff":false,"canConfirm":true,"confirmedAt":"2026-12-01T20:00:02.100Z","seconds":2.1,"shown":true,"shownReason":null}]}
        """;

    [Test]
    public async Task Sends_signed_from_this_pc_and_asks_until_the_phone_has_confirmed() {
        var transport = new SyncEngineTests.FakeTransport();
        transport.NextResponses.Enqueue(new ApiResult(200, Sent));
        transport.NextResponses.Enqueue(new ApiResult(200, Sent));
        transport.NextResponses.Enqueue(new ApiResult(0, null, null, "timeout"));
        transport.NextResponses.Enqueue(new ApiResult(200, Confirmed));
        var seen = new List<(string Summary, bool Waiting)>();
        var delays = 0;

        var result = await new AlertTestClient(transport, Credential()).RunAsync("rig-1", "Pier 1", "OBS-PC",
            (r, waiting) => seen.Add((AlertTestReport.Summary(r, waiting), waiting)), CancellationToken.None,
            (_, _) => { delays++; return Task.CompletedTask; });

        Assert.That(result.Finished, Is.True);
        Assert.That(result.Phones.Single().Seconds, Is.EqualTo(2.1));
        // The state the test found is kept from the first answer.
        Assert.That(result.AlertReach!.State, Is.EqualTo("ok"));
        Assert.That(transport.Requests.Select(r => r.Path), Is.EqualTo(new[] { AlertTestPaths.Start, AlertTestPaths.Result, AlertTestPaths.Result, AlertTestPaths.Result }));
        Assert.That(transport.Requests[0].Json, Is.EqualTo("""{"rigId":"rig-1","rigName":"Pier 1","machineName":"OBS-PC"}"""));
        Assert.That(transport.Requests[1].Json, Is.EqualTo("""{"testId":"T1"}"""));
        Assert.That(transport.Requests.All(r => r.Credential is not null), Is.True, "signed with the PC's credential");
        Assert.That(delays, Is.EqualTo(3));
        Assert.That(seen[0], Is.EqualTo(("Sent. Waiting for the phones…", true)));
        Assert.That(seen[^1], Is.EqualTo(("The alert arrived.", false)));
    }

    [Test]
    public async Task Gives_up_after_the_wait_and_never_asks_more_than_fifteen_times() {
        var transport = new SyncEngineTests.FakeTransport();
        for (var i = 0; i < 40; i++) {
            transport.NextResponses.Enqueue(new ApiResult(200, Sent));
        }
        AlertTestResult? last = null;
        var stillWaiting = true;

        await new AlertTestClient(transport, Credential()).RunAsync(null, null, null, (r, waiting) => { last = r; stillWaiting = waiting; },
            CancellationToken.None, (_, _) => Task.CompletedTask);

        Assert.That(transport.Requests.Count(r => r.Path == AlertTestPaths.Result), Is.EqualTo(15));
        Assert.That(stillWaiting, Is.False);
        Assert.That(AlertTestReport.PhoneLine(last!.Phones.Single(), stillWaiting).Text, Does.Contain("has not confirmed"));
    }

    [Test]
    public async Task Nobody_to_reach_needs_no_waiting() {
        var transport = new SyncEngineTests.FakeTransport();
        transport.NextResponses.Enqueue(new ApiResult(200, """{"testId":"T2","phones":[],"noPhone":["Phil"],"finished":true,"alertReach":{"state":"none","reason":"never","phones":0}}"""));
        var result = await new AlertTestClient(transport, Credential()).RunAsync(null, null, null, (_, _) => { }, CancellationToken.None);
        Assert.That(transport.Requests, Has.Count.EqualTo(1));
        Assert.That(AlertReachText.For(result.AlertReach)!.Title, Is.EqualTo("No phone can receive alerts from this PC"));
    }

    [Test]
    public void Failures_to_send_are_explained() {
        var transport = new SyncEngineTests.FakeTransport();
        var client = new AlertTestClient(transport, Credential());
        var offline = Assert.ThrowsAsync<AlertTestException>(() => client.StartAsync(null, null, null, CancellationToken.None));
        Assert.That(offline!.Message, Does.Contain("did not reach The Night Manager's server"));

        transport.NextResponses.Enqueue(new ApiResult(429, """{"error":"rate_limited","message":"That's several tests in a minute. Wait a minute and try again."}"""));
        var limited = Assert.ThrowsAsync<AlertTestException>(() => client.StartAsync(null, null, null, CancellationToken.None));
        Assert.That(limited!.Message, Is.EqualTo("That's several tests in a minute. Wait a minute and try again."));

        transport.NextResponses.Enqueue(new ApiResult(401, "{}"));
        var unlinked = Assert.ThrowsAsync<AlertTestException>(() => client.StartAsync(null, null, null, CancellationToken.None));
        Assert.That(unlinked!.Message, Does.Contain("no longer linked"));
    }
}

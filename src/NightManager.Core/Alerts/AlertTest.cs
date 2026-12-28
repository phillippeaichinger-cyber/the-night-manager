using System.Globalization;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Security;
using NightManager.Core.Sharing;
using NightManager.Core.Sync;

namespace NightManager.Core.Alerts;

public static class AlertTestPaths {
    public const string Start = "/v2/observatory/alert-test";
    public const string Result = "/v2/observatory/alert-test/result";
}

/// <summary>How a test alert went, as the server tells it (lib/alertTest.ts).</summary>
public sealed record AlertTestResult {
    public required string TestId { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public string? ObservatoryName { get; init; }
    public IReadOnlyList<AlertTestPhone> Phones { get; init; } = [];
    /// <summary>People who get this observatory's alerts but have no phone registered.</summary>
    public IReadOnlyList<string> NoPhone { get; init; } = [];
    /// <summary>Nothing more will change: every phone that can confirm has.</summary>
    public bool Finished { get; init; }
    /// <summary>The observatory's state as the test found it (only in the answer to starting one).</summary>
    public AlertReach? AlertReach { get; init; }
}

public sealed record AlertTestPhone {
    public string? Id { get; init; }
    /// <summary>The person ("Phil"); null for the starter's own phones (tests from the app).</summary>
    public string? Who { get; init; }
    /// <summary>The phone's own name ("iPhone", "Google Pixel 9").</summary>
    public string? Name { get; init; }
    public string? Platform { get; init; }
    /// <summary>accepted | refused | failed | notSent</summary>
    public string? Push { get; init; }
    /// <summary>tokenInvalid | pushService</summary>
    public string? Reason { get; init; }
    public bool NotificationsOff { get; init; }
    public bool CanConfirm { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }
    public double? Seconds { get; init; }
    /// <summary>False: it arrived but the phone could not show it.</summary>
    public bool? Shown { get; init; }
    public string? ShownReason { get; init; }
}

/// <summary>"Send a test alert" from NINA, signed with the PC's credential. Two calls, both only when the user asks.</summary>
public sealed class AlertTestClient(IApiTransport transport, ApiCredential credential) {
    /// <summary>The longest the options page waits for phones to confirm, and how often it asks meanwhile.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan AskEvery = TimeSpan.FromSeconds(2);

    public async Task<AlertTestResult> StartAsync(string? rigId, string? rigName, string? machineName, CancellationToken token) {
        var body = NmJson.Serialize(new { rigId, rigName, machineName });
        return Read(await transport.PostJsonAsync(AlertTestPaths.Start, body, credential, token).ConfigureAwait(false), "Couldn't send the test alert.");
    }

    public async Task<AlertTestResult> ResultAsync(string testId, CancellationToken token) =>
        Read(await transport.PostJsonAsync(AlertTestPaths.Result, NmJson.Serialize(new { testId }), credential, token).ConfigureAwait(false), "Couldn't read how the test went.");

    /// <summary>
    /// Sends the test, then asks how it went every <see cref="AskEvery"/> until every phone has confirmed or
    /// <see cref="Wait"/> has passed: 15 requests at the very most, and only after the button was pressed.
    /// <paramref name="progress"/> gets each state (and whether more is still awaited). A failed ask in between is
    /// skipped: the last state stands.
    /// </summary>
    public async Task<AlertTestResult> RunAsync(string? rigId, string? rigName, string? machineName, Action<AlertTestResult, bool> progress,
        CancellationToken token, Func<TimeSpan, CancellationToken, Task>? delay = null) {
        delay ??= Task.Delay;
        var result = await StartAsync(rigId, rigName, machineName, token).ConfigureAwait(false);
        var reach = result.AlertReach;
        for (var waited = TimeSpan.Zero; !result.Finished && waited < Wait; waited += AskEvery) {
            progress(result, true);
            await delay(AskEvery, token).ConfigureAwait(false);
            try {
                result = await ResultAsync(result.TestId, token).ConfigureAwait(false) with { AlertReach = reach };
            } catch (AlertTestException) {
                // One missed look doesn't end the wait.
            }
        }
        progress(result, false);
        return result;
    }

    private static AlertTestResult Read(ApiResult result, string fallback) {
        if (!result.IsSuccess) {
            throw new AlertTestException(CollaboratorsClient.Message(result) ?? (result.StatusCode switch {
                0 => "The request did not reach The Night Manager's server. Check this PC's internet connection.",
                401 or 403 => "This PC is no longer linked. Pair it again.",
                404 => "The server doesn't know test alerts yet. Try again after its next update.",
                _ => fallback,
            }));
        }
        return NmJson.Deserialize<AlertTestResult>(result.Body ?? "") ?? throw new AlertTestException(fallback);
    }
}

public sealed class AlertTestException(string message) : Exception(message);

/// <summary>The test's steps in words, each with a tick, a cross or "still waiting".</summary>
public static class AlertTestReport {
    public enum Mark { Ok, Waiting, Failed, Note }

    public sealed record Line(Mark Mark, string Text) {
        public string Symbol => Mark switch { Mark.Ok => "✓", Mark.Failed => "✗", Mark.Waiting => "…", _ => "·" };
        public override string ToString() => $"{Symbol}  {Text}";
    }

    public const string PhoneSettings = "On that phone: Settings, Notifications, The Night Manager.";

    /// <param name="waiting">Still inside the wait for phones to confirm.</param>
    public static IReadOnlyList<Line> Lines(AlertTestResult result, bool waiting) {
        var lines = new List<Line> { new(Mark.Ok, "The request reached The Night Manager's server from this PC.") };
        if (result.Phones.Count == 0) {
            lines.Add(new(Mark.Failed, "No phone is registered for this observatory. Open The Night Manager on your phone, sign in, and allow notifications."));
        } else {
            lines.Add(new(Mark.Ok, result.Phones.Count == 1 ? "The server found 1 phone." : $"The server found {result.Phones.Count} phones."));
        }
        foreach (var person in result.NoPhone) {
            if (result.Phones.Count > 0 || result.NoPhone.Count > 1) {
                lines.Add(new(Mark.Note, $"{person} has no phone registered."));
            }
        }
        foreach (var phone in result.Phones) {
            lines.Add(PhoneLine(phone, waiting));
        }
        return lines;
    }

    public static Line PhoneLine(AlertTestPhone phone, bool waiting) {
        var label = Label(phone);
        switch (phone.Push) {
            case "accepted":
                break;
            case "failed":
                return new(Mark.Failed, $"{label}: Apple's or Google's notification service did not take it just now. That is not the phone's fault. Try again in a minute.");
            default:
                // refused now, or refused earlier and not registered again since.
                return new(Mark.Failed, $"{label}: the notification service no longer accepts this phone's registration. Open The Night Manager on that phone: it offers to fix this.");
        }
        if (phone.ConfirmedAt is not null) {
            return phone.Shown == false
                ? new(Mark.Failed, $"Reached {label}, but the phone could not show it: notifications are switched off for the app. {PhoneSettings}")
                : new(Mark.Ok, $"Arrived on {label} {Took(phone.Seconds)}.");
        }
        if (phone.NotificationsOff) {
            return new(Mark.Failed, $"Sent to {label}, but notifications are switched off for the app there. {PhoneSettings}");
        }
        if (!phone.CanConfirm) {
            return new(Mark.Note, $"Sent to {label}. Its app is too old to confirm: look at the phone, and update the app.");
        }
        return waiting
            ? new(Mark.Waiting, $"Sent to {label}. Waiting for the phone to confirm…")
            : new(Mark.Failed, $"Sent to {label}, but this phone has not confirmed. Check that it is online, then its Focus modes and notification settings. {PhoneSettings}");
    }

    /// <summary>"Phil's iPhone"; "Phil's phone" when the phone has no name; the name alone without a person.</summary>
    public static string Label(AlertTestPhone phone) {
        var name = string.IsNullOrWhiteSpace(phone.Name) ? null : phone.Name.Trim();
        var who = string.IsNullOrWhiteSpace(phone.Who) ? null : phone.Who.Trim();
        if (who is null) {
            return name ?? "a phone";
        }
        // "Phil's iPhone", not "Phil's Phil's iPhone" when the phone is already named after its owner.
        if (name is not null && name.StartsWith(who, StringComparison.OrdinalIgnoreCase)) {
            return name;
        }
        return $"{who}'s {name ?? "phone"}";
    }

    public static string Took(double? seconds) {
        if (seconds is not { } s) {
            return "just now";
        }
        if (s < 1) {
            return "in under a second";
        }
        var whole = (int)Math.Round(s, MidpointRounding.AwayFromZero);
        return whole == 1 ? "in 1 second" : string.Create(CultureInfo.InvariantCulture, $"in {whole} seconds");
    }

    /// <summary>One line for the end: all arrived, some not, or nobody to send to.</summary>
    public static string Summary(AlertTestResult result, bool waiting) {
        if (result.Phones.Count == 0) {
            return "No phone can receive alerts from this PC.";
        }
        var lines = result.Phones.Select(p => PhoneLine(p, waiting)).ToList();
        if (lines.Any(l => l.Mark == Mark.Waiting)) {
            return "Sent. Waiting for the phones…";
        }
        var arrived = lines.Count(l => l.Mark == Mark.Ok);
        var failed = lines.Count(l => l.Mark == Mark.Failed);
        if (failed == 0 && arrived == lines.Count) {
            return arrived == 1 ? "The alert arrived." : $"The alert arrived on all {arrived} phones.";
        }
        if (failed == 0) {
            return arrived == 0 ? "Sent. Look at the phone to check." : $"Arrived on {arrived} of {lines.Count} phones; the others can't confirm.";
        }
        return arrived == 0 ? "The alert did not arrive." : $"Arrived on {arrived} of {lines.Count} phones.";
    }
}

using NightManager.Core.Contracts;

namespace NightManager.Core.Alerts;

/// <summary>
/// "No phone can receive alerts from this PC": the warning in the plugin's options, from what the server says with
/// every check-in (<see cref="IngestResponse.AlertReach"/>, docs/ALERT-REACH.md). No request of its own.
/// </summary>
public static class AlertReachText {
    public const string Ok = "ok";
    public const string None = "none";
    public const string OwnerNone = "ownerNone";

    public sealed record Warning(string Title, string Detail);

    /// <summary>What to show, or null while a phone can be reached (or an older server hasn't said).</summary>
    public static Warning? For(AlertReach? reach) {
        if (reach?.State is not (None or OwnerNone)) {
            return null;
        }
        var owner = reach.State == OwnerNone;
        var title = owner ? "The owner's phone can't receive alerts from this PC" : "No phone can receive alerts from this PC";
        var phone = owner ? "the owner's phone" : "your phone";
        var why = reach.Reason switch {
            "off" => $"Notifications are switched off for The Night Manager on {phone}. On the phone, open Settings, Notifications, The Night Manager and allow them.",
            "refused" => $"The phone that used to get them is no longer registered for notifications. That happens when the app is deleted or installed again, or the phone is replaced. Open The Night Manager on {phone}: it offers to fix this.",
            _ => owner
                ? "The owner has no phone with The Night Manager signed in and notifications allowed. Open the app on the phone, sign in, and allow notifications when it asks."
                : "Nobody has The Night Manager signed in on a phone with notifications allowed. Open the app on your phone, sign in, and allow notifications when it asks.",
        };
        var others = owner && reach.Phones > 0
            ? reach.Phones == 1 ? " One other phone still gets them." : $" {reach.Phones} other phones still get them."
            : "";
        return new Warning(title, $"{why}{others} Then press Send a test alert below.");
    }
}

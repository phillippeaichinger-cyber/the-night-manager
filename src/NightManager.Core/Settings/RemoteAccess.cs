using NightManager.Core.Contracts;

namespace NightManager.Core.Settings;

/// <summary>
/// What the phone may do to NINA on one rig, in plain words: for the one-time notice after the update that made
/// remote actions opt-in, and for the summary line in the options.
/// </summary>
public static class RemoteAccess {
    /// <summary>
    /// For the sequence instructions that wait for the phone (Pause point, Ask my phone, Wait for go, Wake me up, Loop
    /// until finished from phone, Pause from my phone): the issue to show when the tick they need is off, so a sequence
    /// never waits for an answer that will be refused.
    /// </summary>
    public const string PhoneControlOffIssue =
        "\"Pause and finish from the phone\" is off for this profile, so the phone can't answer this. Tick it in Options > Plugins > The Night Manager.";

    /// <summary>
    /// What the phone is told, without answer buttons, when an instruction waits for it while that tick is off: a
    /// button would only be refused.
    /// </summary>
    public const string PhoneAnswersOffNote =
        "The phone can't answer this: \"Pause and finish from the phone\" is off on the observatory PC. Tick it in NINA (Options > Plugins > The Night Manager), or deal with it at the PC.";

    /// <summary>Null when the phone's answers and pause are allowed on this rig, otherwise <see cref="PhoneControlOffIssue"/>.</summary>
    /// <summary>
    /// "Wake me up" while that tick is off: still the full alarm (waking the owner matters more than a button that is
    /// refused); its text says that "I'm up" cannot stop it from the phone.
    /// </summary>
    public const string PhoneAlarmOffNote =
        "\"I'm up\" can't stop this from the phone: \"Pause and finish from the phone\" is off on the observatory PC. Deal with it at the PC.";

    /// <summary>The alarm's text on the phone: the instruction's own message, then the note when the phone can't acknowledge it.</summary>
    public static string AlarmBody(string? body, bool answerable) =>
        answerable ? (string.IsNullOrWhiteSpace(body) ? "Tap \"I'm up\" to stop this alarm." : body)
            : string.IsNullOrWhiteSpace(body) ? PhoneAlarmOffNote : $"{body.TrimEnd()} {PhoneAlarmOffNote}";

    public static string? PhoneControlIssue(RigSettings rig) => rig.AllowPhoneControl ? null : PhoneControlOffIssue;

    /// <summary>
    /// Each thing the phone is allowed to do on this rig, in the order of the options page. Empty when nothing is.
    /// <paramref name="syncthing"/> and <paramref name="restartAllowed"/> are this PC's own switches (Syncthing's
    /// "Allow control from the app", the Launcher's "Allow restarting NINA from the app").
    /// </summary>
    public static IReadOnlyList<string> Allowed(RigSettings rig, SyncthingSettings? syncthing = null, bool restartAllowed = false) {
        var set = rig.EffectiveAllowedCommands();
        var list = new List<string>();
        void Add(bool on, string text) { if (on) list.Add(text); }
        Add(set.Contains(CommandTypes.AbortSequence), "abort the sequence");
        Add(rig.AllowPhoneControl, "pause, resume and finish the night, and answer the sequence's phone instructions");
        Add(set.Contains(CommandTypes.StopGuiding), "stop guiding");
        Add(set.Contains(CommandTypes.ParkMount), "park the mount");
        Add(set.Contains(CommandTypes.CloseDome), "close the dome or roof");
        Add(set.Contains(CommandTypes.WarmCamera), "warm the camera");
        Add(set.Contains(CommandTypes.SafeShutdown), "run a safe shutdown");
        Add(set.Contains(CommandTypes.Equipment), "control the equipment hands-on");
        Add(set.Contains(CommandTypes.Move), "move the mount and dome and start a sequence");
        Add(set.Contains(CommandTypes.SortRejects), "move rejected subs");
        Add(rig.AllowPlansFromApp, rig.AllowStartFromApp ? "send plans to NINA and start them" : "send plans to NINA");
        Add(syncthing is { Enabled: true, AllowRemoteControl: true }, "pause and resume Syncthing");
        Add(restartAllowed, "restart NINA");
        return list;
    }

    /// <summary>One line for the options page.</summary>
    public static string Summary(RigSettings rig, SyncthingSettings? syncthing = null, bool restartAllowed = false) {
        var allowed = Allowed(rig, syncthing, restartAllowed);
        return allowed.Count == 0 ? "The phone can't make NINA do anything on this profile." : "On this profile the phone can: " + string.Join("; ", allowed) + ".";
    }

    /// <summary>
    /// The one-time notice for a rig whose settings come from before remote actions were opt-in
    /// (<see cref="RigSettings.UpgradeNoticeOwed"/>): nothing was switched off for it, so it says what is on.
    /// </summary>
    /// <param name="localLink">The home Wi-Fi link was running on this PC and has been kept on.</param>
    /// <param name="guardWake">This PC's network card addresses are still sent so that a Guard can wake it.</param>
    public static string UpgradeNotice(RigSettings rig, SyncthingSettings? syncthing = null, bool restartAllowed = false, bool localLink = false, bool guardWake = false) =>
        "The Night Manager: remote actions are now off until you allow them, and your existing choices were kept. "
        + Summary(rig, syncthing, restartAllowed)
        + (localLink ? " The home Wi-Fi link (phones on this PC's own network connect to it directly) is now a tick as well, and was left on." : "")
        + (guardWake ? " This PC's network card addresses are still sent to the server so that an Observatory Guard can wake it; that is a tick now too." : "")
        + " Change this in Options > Plugins > The Night Manager.";
}

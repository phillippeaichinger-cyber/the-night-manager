using NightManager.Core.Contracts;
using NightManager.Core.Json;

namespace NightManager.Core.Plans;

/// <summary>
/// The observatory owner's plan flags as the server last sent them with an ingest answer (docs/PRO-GATES.md §6),
/// kept in a file so they still apply with the internet down and after NINA restarts.
/// <para>
/// A flag the server never sent counts as included. A paying user is never locked out because the server couldn't be
/// reached, a new installation works before its first answer, and an older server that sends no flags changes
/// nothing. The price is that a PC that has never once reached the server gets the Pro parts: without the server
/// there is no app to use them from except field mode, so it is small.
/// </para>
/// </summary>
public sealed record PlanFeatures {
    public const string FileName = "features.json";

    public const string PowerPorts = "powerPorts";
    public const string SequenceReset = "sequenceReset";
    public const string DrawHorizon = "drawHorizon";
    public const string Syncthing = "syncthing";
    public const string NightTools = "nightTools";
    public const string Startup = "startup";
    /// <summary>Cloud zoom (docs/CLOUD-ZOOM.md): the newest sub is only kept in memory for zooming when the plan has it.</summary>
    public const string Zoom = "zoom";

    /// <summary>Nothing received yet: everything counts as included.</summary>
    public static readonly PlanFeatures Unknown = new();

    public IReadOnlyDictionary<string, bool> Flags { get; init; } = new Dictionary<string, bool>();
    /// <summary>When the server last sent them; null: never.</summary>
    public DateTimeOffset? ReceivedAt { get; init; }

    public bool Known => ReceivedAt is not null;

    /// <summary>False only when the server has said, in so many words, that the owner's plan doesn't include it.</summary>
    public bool Has(string flag) => !Flags.TryGetValue(flag, out var on) || on;

    /// <summary>
    /// The flags after an answer from the server. An answer without flags (an older server) leaves them as they were;
    /// a flag missing from an answer keeps its last value, because the server only sends what it's sure of.
    /// </summary>
    public PlanFeatures With(IReadOnlyDictionary<string, bool>? received, DateTimeOffset now) {
        if (received is null) return this;
        var merged = new Dictionary<string, bool>(Flags);
        foreach (var (flag, on) in received) merged[flag] = on;
        return new PlanFeatures { Flags = merged, ReceivedAt = now };
    }

    public bool SameFlags(PlanFeatures other) =>
        Flags.Count == other.Flags.Count && Flags.All(pair => other.Flags.TryGetValue(pair.Key, out var on) && on == pair.Value);

    public static PlanFeatures Load(string path) {
        try {
            return File.Exists(path) ? NmJson.Deserialize<PlanFeatures>(File.ReadAllText(path)) ?? Unknown : Unknown;
        } catch (Exception) {
            // A damaged file is the same as none: nothing is locked.
            return Unknown;
        }
    }

    public void Save(string path) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temporary, NmJson.Serialize(this));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>
/// The Pro line on the PC, the same one the server draws (backend lib/proGates.ts): what a command needs, and what is
/// never refused. Used where the server isn't in the way: commands sent straight from the phone (field mode), loop
/// progress and the dusk reset, and the port list in the live state.
/// </summary>
public static class PlanGate {
    /// <summary>Never refused, whatever the plan and with the internet down: stopping, parking, closing, warming.</summary>
    public static readonly IReadOnlySet<string> EmergencyCommands = new HashSet<string> {
        CommandTypes.Ping, CommandTypes.AbortSequence, CommandTypes.StopGuiding, CommandTypes.ParkMount, CommandTypes.CloseDome,
        CommandTypes.WarmCamera, CommandTypes.SafeShutdown, CommandTypes.Acknowledge,
    };

    public static readonly IReadOnlySet<string> EmergencyActions = new HashSet<string> {
        "job.stop", "camera.stop", "camera.warm", "focuser.stop", "guider.stop",
        "mount.stop", "mount.park", "dome.close", "dome.park", "polar.stop", "lineup.stop",
    };

    private static readonly Dictionary<string, string> Messages = new() {
        [PlanFeatures.PowerPorts] = "Power box ports are part of Pro: switching a port on, setting its level and power-cycling it. Switching a port off always works. The observatory owner can upgrade in the app's Settings.",
        [PlanFeatures.DrawHorizon] = "Draw horizon is part of Pro. The observatory owner can upgrade in the app's Settings.",
        [PlanFeatures.SequenceReset] = "Resetting a sequence from the phone is part of Pro. The observatory owner can upgrade in the app's Settings.",
        [PlanFeatures.Syncthing] = "Syncthing control is part of Pro. The observatory owner can upgrade in the app's Settings.",
        [PlanFeatures.NightTools] = "This is part of Pro. The observatory owner can upgrade in the app's Settings.",
    };

    public static string Message(string flag) => Messages.TryGetValue(flag, out var text) ? text : "This is part of Pro. The observatory owner can upgrade in the app's Settings.";

    /// <summary>A <c>switch.set</c> that turns a port off: the last resort when a device no longer listens, so never refused.</summary>
    public static bool IsSwitchOff(IReadOnlyDictionary<string, string>? args) {
        var value = (args is not null && args.TryGetValue("value", out var v) ? v : string.Empty)?.Trim().ToLowerInvariant() ?? string.Empty;
        return value is "false" or "off"
            || value.Length > 0 && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) && number == 0;
    }

    public static bool IsEmergency(string type, IReadOnlyDictionary<string, string>? args) {
        if (EmergencyCommands.Contains(type)) return true;
        if (type is not (CommandTypes.Equipment or CommandTypes.Move)) return false;
        var action = Action(args);
        return EmergencyActions.Contains(action) || action == "switch.set" && IsSwitchOff(args);
    }

    /// <summary>The plan flag a command needs, or null when it's free.</summary>
    public static string? Feature(string type, IReadOnlyDictionary<string, string>? args) {
        if (IsEmergency(type, args)) return null;
        if (CommandTypes.Sync.Contains(type)) return PlanFeatures.Syncthing;
        if (type is CommandTypes.CheckReadiness or CommandTypes.AdviseExposure or CommandTypes.SetFilterBandwidths or CommandTypes.SetReadoutModes
            or CommandTypes.AdviseFocus or CommandTypes.BestSubFull) {
            return PlanFeatures.NightTools;
        }
        if (type is not (CommandTypes.Equipment or CommandTypes.Move)) return null;
        return Action(args) switch {
            "switch.set" or "switch.cycle" => PlanFeatures.PowerPorts,
            "horizon.set" => PlanFeatures.DrawHorizon,
            "sequence.reset" => PlanFeatures.SequenceReset,
            _ => null,
        };
    }

    /// <summary>Ids of commands that came straight from a phone on the PC's own network (field mode) start with this.</summary>
    public const string LocalPrefix = "local-";

    /// <summary>
    /// The check for a command the plugin is about to run. Only commands the server never saw are checked here: the
    /// server checked the others against the plan as it is this minute, which the cached flags may lag behind.
    /// </summary>
    public static string? RefusalForLocal(RemoteCommand command, PlanFeatures features) =>
        command.Id.StartsWith(LocalPrefix, StringComparison.Ordinal) ? Refusal(command.Type, command.Args, features) : null;

    /// <summary>Why this command is refused on the owner's plan; null: it goes ahead.</summary>
    public static string? Refusal(string type, IReadOnlyDictionary<string, string>? args, PlanFeatures features) =>
        Feature(type, args) is { } flag && !features.Has(flag) ? Message(flag) : null;

    /// <summary>
    /// The power box as the live state carries it. Without Power box ports in the plan: no readings and no port list,
    /// only the ports that are on, by name, because switching one off is an emergency action and stays possible.
    /// </summary>
    public static SwitchesState? Ports(SwitchesState? switches, PlanFeatures features) {
        if (switches is null || features.Has(PlanFeatures.PowerPorts)) return switches;
        return switches with {
            Locked = true,
            Items = switches.Items.Where(i => i.Writable && i.Value is double value && value != 0)
                .Select(i => new SwitchItem { Index = i.Index, Name = i.Name, Value = i.Value, Writable = true, Kind = i.Kind, Caution = i.Caution }).ToList(),
        };
    }

    private static string Action(IReadOnlyDictionary<string, string>? args) => args is not null && args.TryGetValue("action", out var action) ? action ?? string.Empty : string.Empty;
}

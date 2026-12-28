using NightManager.Core.Commands;
using NightManager.Core.Contracts;

namespace NightManager.Core.Power;

/// <summary>
/// <c>switch.cycle</c>: one port off, a wait, then back to what it was, each step confirmed by reading the value back.
/// Power-cycling a single port fixes most hung USB devices without anyone at the site.
/// </summary>
public static class SwitchCycle {
    public const double DefaultSeconds = 5;
    public const double MinSeconds = 2;
    public const double MaxSeconds = 60;

    /// <summary>How long a port gets to report its new value (a box's driver may poll every few seconds).</summary>
    public static readonly TimeSpan ConfirmLimit = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(500);

    public sealed record Request(int Index, TimeSpan Off, bool Anyway);

    /// <summary>The command's port, wait and "anyway", or why it can't be read.</summary>
    public static (Request? Request, string? Error) Parse(RemoteCommand command) {
        if (EquipmentActions.Number(command, "index") is not double index || index != Math.Floor(index) || index < short.MinValue || index > short.MaxValue) {
            return (null, "Which port?");
        }
        var seconds = EquipmentActions.Number(command, "seconds") ?? DefaultSeconds;
        if (seconds < MinSeconds || seconds > MaxSeconds) {
            return (null, $"The wait must be {MinSeconds:0}–{MaxSeconds:0} seconds.");
        }
        return (new Request((int)index, TimeSpan.FromSeconds(seconds), EquipmentActions.Flag(command, "anyway") == true), null);
    }

    /// <summary>Why this port can't be cycled now, or null when it may.</summary>
    public static string? Refusal(SwitchItem? port, bool exposing, bool anyway) {
        if (port is null) return "That port isn't on the power box any more. Look again in the app.";
        if (!port.Writable) return $"{port.Name} is a reading, not a port that can be switched.";
        if (port.Value is not double value) return $"NINA doesn't know whether {port.Name} is on: switch it from NINA.";
        if (IsOff(port, value)) return $"{port.Name} is already off. Switch it on instead.";
        if (exposing && !anyway) {
            return "A sequence is exposing on this rig. Cycling a port now can spoil the frame or stop the night: confirm the second warning in the app to do it anyway.";
        }
        return null;
    }

    /// <summary>The value that means off: the port's minimum (0 for an on/off port).</summary>
    public static double OffValue(SwitchItem port) => port.Min ?? 0;

    public static bool IsOff(SwitchItem port, double value) => Matches(port, value, OffValue(port));

    /// <summary>A read-back counts when it's within half a step (or 0.5 % of the range) of what was set.</summary>
    public static bool Matches(SwitchItem port, double? read, double target) {
        if (read is not double r) return false;
        var range = Math.Abs((port.Max ?? 1) - (port.Min ?? 0));
        var tolerance = Math.Max(Math.Max((port.Step ?? 0) / 2, range * 0.005), 1e-6);
        return Math.Abs(r - target) <= tolerance;
    }

    /// <summary>What a value reads as: "on", "off", "60 %".</summary>
    public static string Describe(SwitchItem port, double value) {
        if (IsOff(port, value)) return "off";
        if (PowerPorts.Kind(port.Writable, port.Min, port.Max, port.Step) == PowerPorts.Boolean) return "on";
        return port.Unit == "%" ? $"{PowerPorts.Format(value)} %" : PowerPorts.Format(value);
    }

    /// <summary>The steps the phone sees (Step n of 4).</summary>
    public const int Steps = 4;

    /// <summary>The device, as the cycle needs it: set a value, and read the port's value now.</summary>
    public interface IPort {
        Task Set(double value, CancellationToken token);
        double? Read();
    }

    /// <summary>
    /// Runs the cycle. Once the port is off it is always put back, even when the job is stopped or the read-back fails,
    /// so the phone never leaves a port dark by accident. <paramref name="step"/> reports (step, title) for the phone.
    /// </summary>
    public static async Task<string> Run(SwitchItem port, TimeSpan off, IPort device, Action<int, string> step,
            Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken token = default) {
        delay ??= Task.Delay;
        var previous = port.Value ?? port.Max ?? 1;
        var offValue = OffValue(port);
        var seconds = $"{off.TotalSeconds:0} s";

        step(1, $"Switching {port.Name} off");
        token.ThrowIfCancellationRequested();
        await device.Set(offValue, token);
        var wentOff = await Confirm(port, device, offValue, delay, token, restoring: false);
        if (!wentOff.Ok) {
            // It may be off without saying so: put it back before giving up.
            await Restore(port, previous, device, delay);
            if (wentOff.Cancelled) return $"Stopped: {port.Name} set back to {Describe(port, previous)}.";
            return Fail($"{port.Name} didn't report off within {ConfirmLimit.TotalSeconds:0} s; it was set back to {Describe(port, previous)}. Check it in NINA.");
        }

        step(2, $"{port.Name} off, waiting {seconds}");
        var stopped = false;
        try {
            await delay(off, token);
        } catch (OperationCanceledException) {
            stopped = true;
        }

        step(3, $"Switching {port.Name} {Back(port, previous)}");
        var back = await Restore(port, previous, device, delay);
        if (!back) {
            return Fail($"{port.Name} didn't report {Back(port, previous)} within {ConfirmLimit.TotalSeconds:0} s. Check it in NINA: it may still be off.");
        }
        step(4, $"{port.Name} {Back(port, previous)}");
        return stopped
            ? $"Stopped early: {port.Name} {Back(port, previous)}."
            : $"{port.Name} {Back(port, previous)} after {seconds}.";
    }

    /// <summary>"back on", or "back to 60 %" for a variable port.</summary>
    private static string Back(SwitchItem port, double value) => Describe(port, value) is "on" ? "back on" : $"back to {Describe(port, value)}";

    /// <summary>Sets the port back (twice if the first doesn't take), never cancelled: true once it reads back.</summary>
    private static async Task<bool> Restore(SwitchItem port, double value, IPort device, Func<TimeSpan, CancellationToken, Task> delay) {
        for (var attempt = 0; attempt < 2; attempt++) {
            try {
                await device.Set(value, CancellationToken.None);
            } catch (Exception) when (attempt == 0) {
                continue;
            }
            if ((await Confirm(port, device, value, delay, CancellationToken.None, restoring: true)).Ok) return true;
        }
        return false;
    }

    private static async Task<(bool Ok, bool Cancelled)> Confirm(SwitchItem port, IPort device, double target,
            Func<TimeSpan, CancellationToken, Task> delay, CancellationToken token, bool restoring) {
        var waited = TimeSpan.Zero;
        while (true) {
            if (Matches(port, device.Read(), target)) return (true, false);
            if (waited >= ConfirmLimit) return (false, false);
            try {
                await delay(PollEvery, token);
            } catch (OperationCanceledException) when (!restoring) {
                return (false, true);
            }
            waited += PollEvery;
        }
    }

    private static string Fail(string message) => throw new InvalidOperationException(message);
}

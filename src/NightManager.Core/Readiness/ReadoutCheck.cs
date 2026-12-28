using NightManager.Core.Cameras;
using NightManager.Core.Contracts;

namespace NightManager.Core.Readiness;

/// <summary>One of tonight's targets and the filters it uses, in order (from Target Scheduler's plan or the sequence).</summary>
public sealed record ReadoutPlanTarget(string? Name, IReadOnlyList<string?> Filters);

public sealed record ReadoutCheckInput {
    /// <summary>The camera's readout modes (NINA's list).</summary>
    public IReadOnlyList<string>? Modes { get; init; }
    /// <summary>NINA's "readout mode for sequences", by name: what tonight's lights are taken in.</summary>
    public string? SequenceMode { get; init; }
    /// <summary>The user's preferences for this setup (chosen in the app), by mode name.</summary>
    public string? Broadband { get; init; }
    public string? Narrowband { get; init; }
    /// <summary>Tonight's targets in order; empty when the plan isn't known.</summary>
    public IReadOnlyList<ReadoutPlanTarget> Tonight { get; init; } = [];
    /// <summary>A filter wheel is connected (without one, "no filter" is a colour camera's broadband).</summary>
    public bool HasFilterWheel { get; init; }
    /// <summary>The wheel's filter now: stands in when the plan's filters aren't known.</summary>
    public string? CurrentFilter { get; init; }
}

/// <summary>
/// Is the camera in the readout mode the user prefers for tonight's first filter? Only ever a warning: Night Manager
/// never changes the mode (NINA keeps one "readout mode for sequences" for the whole sequence).
/// </summary>
public static class ReadoutCheck {
    public const string Key = "camera.readout";

    public static IReadOnlyList<ReadinessItem> Evaluate(ReadoutCheckInput input) {
        var items = new List<ReadinessItem>();
        var modes = input.Modes;
        if (!ReadoutModes.HasChoice(modes)) return items;

        // A preference that isn't one of this camera's modes (another camera, a driver update) counts as not set.
        string? Usable(string? preference, FilterBand band) {
            if (string.IsNullOrWhiteSpace(preference)) return null;
            if (ReadoutModes.IndexOf(modes, preference) is int index) return modes![index];
            items.Add(new ReadinessItem {
                Key = Key, Status = ReadinessStatus.Tip,
                Title = $"Your {ReadoutModes.BandName(band)} readout preference \"{preference.Trim()}\" isn't one of this camera's modes",
                Detail = $"It reports: {string.Join(", ", modes!)}. Choose again in the app.",
            });
            return null;
        }
        var broadband = Usable(input.Broadband, FilterBand.Broadband);
        var narrowband = Usable(input.Narrowband, FilterBand.Narrowband);
        if (broadband is null && narrowband is null) return items;
        var current = input.SequenceMode is { } s ? ReadoutModes.IndexOf(modes, s) is int i ? modes![i] : null : null;
        if (current is null) return items;
        string? Preference(FilterBand band) => band switch {
            FilterBand.Broadband => broadband,
            FilterBand.Narrowband => narrowband,
            _ => null,
        };

        // Tonight's filters in order; without a plan, the filter in the wheel now.
        var lines = new List<(string? Target, string? Filter, FilterBand Band)>();
        foreach (var target in input.Tonight) {
            foreach (var filter in target.Filters.DefaultIfEmpty(null)) {
                var name = string.IsNullOrWhiteSpace(filter) ? input.HasFilterWheel ? null : "" : filter.Trim();
                if (name is null) continue;
                lines.Add((target.Name, name.Length == 0 ? null : name, ReadoutModes.Band(name)));
            }
        }
        if (lines.Count == 0) {
            if (input.HasFilterWheel && string.IsNullOrWhiteSpace(input.CurrentFilter)) return items;
            var filter = input.HasFilterWheel ? input.CurrentFilter!.Trim() : null;
            lines.Add((null, filter, ReadoutModes.Band(filter)));
        }

        var first = lines.FirstOrDefault(l => Preference(l.Band) is not null);
        if (first == default) return items;
        var wanted = Preference(first.Band)!;
        var what = First(first.Target, first.Filter);
        var band = ReadoutModes.BandName(first.Band);
        if (!string.Equals(wanted, current, StringComparison.Ordinal)) {
            items.Add(new ReadinessItem {
                Key = Key, Status = ReadinessStatus.Warning,
                Title = $"Camera is in {current} mode; your {band} preference is {wanted} ({what})",
                Detail = "Change NINA's readout mode for sequences (Equipment → Camera) if that's not what you want. Night Manager never changes it.",
            });
        } else {
            items.Add(new ReadinessItem {
                Key = Key, Status = ReadinessStatus.Ok,
                Title = $"Camera in {current} mode, as you prefer for {band}",
                Detail = char.ToUpperInvariant(what[0]) + what[1..] + ".",
            });
        }

        // Later tonight, the other kind of filter with a different preference: one mode can't suit both.
        var later = lines.SkipWhile(l => l != first).Skip(1)
            .FirstOrDefault(l => l.Band != first.Band && Preference(l.Band) is { } p && !string.Equals(p, current, StringComparison.Ordinal));
        if (later != default) {
            items.Add(new ReadinessItem {
                Key = Key + ".later", Status = ReadinessStatus.Tip,
                Title = $"Later tonight {Later(later.Target, later.Filter)} is {ReadoutModes.BandName(later.Band)}: your preference there is {Preference(later.Band)}",
                Detail = $"NINA takes the whole sequence in one readout mode ({current} now). Change it between targets if you want both.",
            });
        }
        return items;
    }

    private static string First(string? target, string? filter) =>
        target is { Length: > 0 } t ? $"first target {t}, {filter ?? "no filter"}" : filter is null ? "no filter" : $"filter {filter}";

    private static string Later(string? target, string? filter) =>
        target is { Length: > 0 } t ? $"{t} ({filter ?? "no filter"})" : filter ?? "no filter";
}

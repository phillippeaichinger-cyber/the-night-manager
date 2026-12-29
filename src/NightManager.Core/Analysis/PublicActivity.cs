using NightManager.Core.Contracts;

namespace NightManager.Core.Analysis;

/// <summary>One instruction the sequencer says is running: its type (stable) and its name as NINA shows it.</summary>
public sealed record RunningInstruction(string? TypeName, string? Name);

/// <summary>
/// The activity lines for the app, from what NINA gives every plugin: the instructions that are running, what a
/// wait instruction waits for and until when, and this plugin's own job from the phone. NINA's status bar text
/// itself isn't offered to plugins, so its exact words (and its per-second countdowns) are not mirrored.
/// </summary>
public static class PublicActivity {
    /// <summary>The source name of the plugin's own line.</summary>
    public const string OwnSource = "Night Manager";

    /// <summary>Taking frames is shown by the app from the camera and the target, not as a line of its own.</summary>
    private static readonly HashSet<string> Exposures = new(StringComparer.Ordinal) {
        "TakeExposure", "TakeManyExposures", "SmartExposure", "TakeSubframeExposure",
    };

    /// <summary>An end time that moves less than this between reads is kept, so nothing is sent for a small drift.</summary>
    public static readonly TimeSpan Drift = TimeSpan.FromSeconds(90);

    public static IReadOnlyList<ActivityLine> Lines(string sequenceSource, bool sequenceRunning, IEnumerable<RunningInstruction>? running,
        string? waiting, DateTimeOffset? waitingUntil, string? job, string? jobStep = null) {
        var lines = new List<ActivityLine>();
        if (sequenceRunning) {
            if (!string.IsNullOrWhiteSpace(waiting)) {
                lines.Add(new ActivityLine { Source = sequenceSource, Text = waiting.Trim(), Until = waitingUntil });
            } else {
                var steps = (running ?? []).Where(r => r is not null && !Exposures.Contains(r.TypeName ?? ""))
                    .Select(r => string.IsNullOrWhiteSpace(r.Name) ? r.TypeName : r.Name!.Trim())
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
                if (steps.Count > 0) {
                    // Instructions running side by side (a parallel block): the first leads, the rest follow as detail.
                    lines.Add(new ActivityLine { Source = sequenceSource, Text = steps[0]!, Detail = steps.Count > 1 ? string.Join(" · ", steps.Skip(1).Take(3)) : null });
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(job)) {
            lines.Add(new ActivityLine { Source = OwnSource, Text = job.Trim(), Detail = string.IsNullOrWhiteSpace(jobStep) ? null : jobStep.Trim() });
        }
        return lines;
    }

    /// <summary>The end time to show: the one already shown while the new estimate is close to it, else the new one.</summary>
    public static DateTimeOffset? Steady(DateTimeOffset? shown, DateTimeOffset? estimate) =>
        shown is { } held && estimate is { } now && (held - now).Duration() < Drift ? held : estimate;
}

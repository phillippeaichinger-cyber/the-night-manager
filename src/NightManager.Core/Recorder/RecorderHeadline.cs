using System.Globalization;
using NightManager.Core.Contracts;

namespace NightManager.Core.Recorder;

/// <summary>
/// The one-line explanation at the top of the recorder screen, worked out once in the plugin so both apps say the
/// same thing: what failed, and the most telling thing that changed in the minutes before
/// ("Guide star lost 2 min after clouds rose to 60%").
/// </summary>
public static class RecorderHeadline {
    private sealed record Candidate(long T, string Text, int Weight);

    /// <summary>The headline and the changes found before the failure (oldest first, at most 4).</summary>
    public static (string Headline, IReadOnlyList<RecordingCause> Causes) Build(
        RecordingTrigger trigger,
        IReadOnlyList<RecorderSample> samples,
        IReadOnlyList<RecorderStar> star,
        IReadOnlyList<RecorderEvent> events,
        IReadOnlyList<RecorderDevice> devices,
        IReadOnlyList<RecorderLogLine> log) {
        var what = Phrase(trigger);
        var before = Candidates(trigger, samples.Where(s => s.T <= trigger.T).ToList(), star.Where(s => s.T <= trigger.T).ToList(),
            events.Where(e => e.T <= trigger.T).ToList(), devices.Where(d => d.T <= trigger.T).ToList(), log.Where(l => l.T <= trigger.T).ToList());
        var causes = before.OrderByDescending(c => c.Weight).ThenByDescending(c => c.T).Take(4).OrderBy(c => c.T)
            .Select(c => new RecordingCause { T = c.T, Text = Capitalise(c.Text) }).ToList();
        if (before.Count == 0) {
            return trigger.Kind == RecorderKinds.Crash
                ? ($"{what}, with nothing unusual in the minutes before", causes)
                : ($"{what}, with nothing unusual in the 10 minutes before", causes);
        }
        var best = before.OrderByDescending(c => c.Weight).ThenByDescending(c => c.T).First();
        return ($"{what} {Ago(trigger.T - best.T)} {best.Text}", causes);
    }

    /// <summary>What failed, in a few words.</summary>
    public static string Phrase(RecordingTrigger trigger) => trigger.Kind switch {
        RecorderKinds.StarLost => "Guide star lost",
        RecorderKinds.Crash => "NINA stopped unexpectedly",
        EventKinds.SafetyChanged => "Observatory turned unsafe",
        EventKinds.AutofocusFinished => "Autofocus failed",
        EventKinds.MeridianFlipFinished => "Meridian flip failed",
        EventKinds.GuidingDegraded => "Guiding went bad",
        EventKinds.CoolingLost => "Camera cooling couldn't hold",
        EventKinds.NoFrames => "Images stopped arriving",
        EventKinds.DownloadTimeout => "Camera download timed out",
        EventKinds.ImageSaveFailed => "An image couldn't be saved",
        _ => trigger.Title.TrimEnd('.', '!'),
    };

    private static string Ago(long ms) {
        var seconds = Math.Max(0, ms / 1000.0);
        if (seconds < 10) {
            return "just after";
        }
        if (seconds < 90) {
            return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(seconds / 5) * 5:0} s after");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(seconds / 60):0} min after");
    }

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static List<Candidate> Candidates(RecordingTrigger trigger, List<RecorderSample> samples, List<RecorderStar> star,
        List<RecorderEvent> events, List<RecorderDevice> devices, List<RecorderLogLine> log) {
        var list = new List<Candidate>();
        var t = trigger.T;
        var weather = trigger.Kind is RecorderKinds.StarLost or EventKinds.GuidingDegraded or EventKinds.SafetyChanged or EventKinds.AutofocusFinished
            || trigger.Kind == EventKinds.SequenceItemFailed && trigger.Title.Contains("Center", StringComparison.OrdinalIgnoreCase)
            || trigger.Kind == EventKinds.SequenceItemFailed && trigger.Title.Contains("Plate", StringComparison.OrdinalIgnoreCase);
        var hardware = !weather;

        // A USB or serial device going away is the most direct explanation for kit failing.
        foreach (var d in devices.Where(d => d.State == DeviceStates.Removed && t - d.T <= 5 * 60_000)) {
            list.Add(new(d.T, $"{UsbName(d)} was unplugged or lost power", hardware ? 90 : 60));
        }
        foreach (var d in devices.Where(d => d.State == DeviceStates.Disconnected && d.Source == "nina" && t - d.T <= 5 * 60_000 && t - d.T > 2_000)) {
            list.Add(new(d.T, $"the {d.Name ?? d.Device} disconnected", hardware ? 80 : 55));
        }

        // Clouds: cover rising by 20 points or more to at least 50%.
        var clouds = samples.Where(s => s.Cloud is not null).ToList();
        if (clouds.Count >= 2) {
            var last = clouds[^1].Cloud!.Value;
            var low = clouds.Min(s => s.Cloud!.Value);
            if (last >= 50 && last - low >= 20) {
                var crossed = clouds.First(s => s.Cloud >= low + (last - low) / 2);
                list.Add(new(crossed.T, string.Create(CultureInfo.InvariantCulture, $"clouds rose to {last:0}%"), weather ? 95 : 50));
            }
        }

        // The guide star fading (PHD2's SNR halving) is clouds or dew seen through the guide camera.
        if (star.Count(s => s.Snr is not null) >= 6) {
            var snr = star.Where(s => s.Snr is not null).ToList();
            var early = Median(snr.Take(snr.Count / 2).Select(s => s.Snr!.Value));
            var late = Median(snr.Skip(snr.Count - Math.Max(3, snr.Count / 6)).Select(s => s.Snr!.Value));
            if (early >= 8 && late <= early * 0.5) {
                var faded = snr.Skip(snr.Count / 2).Where(s => s.Snr <= early * 0.6).DefaultIfEmpty(snr[^1]).First();
                list.Add(new(faded.T, string.Create(CultureInfo.InvariantCulture, $"the guide star faded (SNR {early:0} to {late:0})"), weather ? 85 : 40));
            }
        }

        // Wind: gusts of 10 m/s or more in the last 5 minutes.
        var gusts = samples.Where(s => t - s.T <= 5 * 60_000 && (s.Gust ?? s.Wind) is not null).ToList();
        if (gusts.Count > 0) {
            var peak = gusts.MaxBy(s => s.Gust ?? s.Wind)!;
            var speed = peak.Gust ?? peak.Wind ?? 0;
            if (speed >= 10) {
                list.Add(new(peak.T, string.Create(CultureInfo.InvariantCulture, $"gusts reached {speed:0} m/s"), weather ? 80 : 45));
            }
        }

        // Rain, dew.
        if (samples.FirstOrDefault(s => s.Rain > 0) is { } rain) {
            list.Add(new(rain.T, "rain was detected", 92));
        }
        if (samples.FirstOrDefault(s => s.AirTemp is double a && s.DewPoint is double d && a - d <= 1.0) is { } dew) {
            list.Add(new(dew.T, "the air reached its dew point", weather ? 70 : 30));
        }

        // The safety monitor going unsafe explains a stop, unless the stop is the unsafe report itself.
        if (trigger.Kind != EventKinds.SafetyChanged && samples.Zip(samples.Skip(1)).FirstOrDefault(p => p.First.Safe == true && p.Second.Safe == false) is { First: not null } flip) {
            list.Add(new(flip.Second.T, "the safety monitor reported unsafe", 75));
        }

        // Guiding RMS more than doubling.
        var rms = samples.Where(s => s.Rms is > 0).ToList();
        if (trigger.Kind != EventKinds.GuidingDegraded && rms.Count >= 6) {
            var early = Median(rms.Take(rms.Count / 2).Select(s => s.Rms!.Value));
            var lastRms = rms[^1].Rms!.Value;
            if (lastRms >= 2 * early && lastRms >= 1.0) {
                var rose = rms.Skip(rms.Count / 2).FirstOrDefault(s => s.Rms >= 1.5 * early) ?? rms[^1];
                list.Add(new(rose.T, string.Create(CultureInfo.InvariantCulture, $"guiding worsened to {lastRms:0.0}″ RMS"), weather ? 50 : 35));
            }
        }

        // A NINA error shortly before (the newest distinct one), when nothing else explains it better.
        if (log.Where(l => l.Level == "ERROR" && t - (l.TLast ?? l.T) <= 2 * 60_000).OrderByDescending(l => l.TLast ?? l.T).FirstOrDefault() is { } error) {
            list.Add(new(error.TLast ?? error.T, $"NINA logged \"{Clip(error.Msg, 70)}\"", 40));
        }

        // A meridian flip or a failed item just before.
        if (trigger.Kind != EventKinds.MeridianFlipFinished && events.LastOrDefault(e => e.Kind == EventKinds.MeridianFlipFinished && t - e.T <= 5 * 60_000) is { } flipEvent) {
            list.Add(new(flipEvent.T, "a meridian flip", 45));
        }
        return list;
    }

    private static string UsbName(RecorderDevice d) => string.IsNullOrWhiteSpace(d.Name) ? "a USB device" : $"the {d.Name}";

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    private static double Median(IEnumerable<double> values) {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }
}

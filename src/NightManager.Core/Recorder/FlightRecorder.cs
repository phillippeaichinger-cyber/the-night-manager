using NightManager.Core.Contracts;

namespace NightManager.Core.Recorder;

public sealed record RecorderOptions {
    /// <summary>How much the rings keep.</summary>
    public TimeSpan Keep { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>A recording covers this long before the failure …</summary>
    public TimeSpan Before { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>… and this long after it (the recording is made when this has passed).</summary>
    public TimeSpan After { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>At most one sample this often (snapshots come every ~10 s, more often on changes).</summary>
    public TimeSpan SampleEvery { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>At most one guide step this often.</summary>
    public TimeSpan GuideEvery { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>The guide star counts as lost once PHD2 has reported it lost for this long.</summary>
    public TimeSpan StarLostAfter { get; init; } = TimeSpan.FromSeconds(10);

    // Fixed capacities: the recorder never grows past these, whatever NINA does.
    public int MaxSamples { get; init; } = 200;
    public int MaxGuide { get; init; } = 1000;
    public int MaxStar { get; init; } = 1000;
    public int MaxEvents { get; init; } = 200;
    public int MaxDevices { get; init; } = 100;
    public int MaxSubs { get; init; } = 60;
    public int MaxLog { get; init; } = 300;
}

/// <summary>Who made the recording (for support).</summary>
public sealed record RecordingContext(string? RigName, string? PluginVersion, string? NinaVersion, string? SessionId);

/// <summary>A recording to send, with its night slot (1…5).</summary>
public sealed record DueRecording(Recording Recording, int Slot, string NightKey);

/// <summary>
/// The flight recorder: fixed-size rings of what the plugin already sees (snapshots, guide steps, events, device
/// changes, subs and NINA's warnings and errors), the last ~15 minutes only. Nothing is polled for it and nothing is
/// written anywhere in normal running. A failure arms it; a minute later the 11 minutes around the failure are
/// frozen into one <see cref="Recording"/>. Thread-safe: callers come from NINA's threads and the plugin's timer.
/// </summary>
public sealed class FlightRecorder {
    private const int MaxText = 300;

    private readonly object gate = new();
    private readonly RecorderOptions options;
    private readonly TimeRing<RecorderSample> samples;
    private readonly TimeRing<RecorderGuideStep> guide;
    private readonly TimeRing<RecorderStar> star;
    private readonly TimeRing<RecorderEvent> events;
    private readonly TimeRing<RecorderDevice> devices;
    private readonly TimeRing<RecorderSub> subs;
    private readonly TimeRing<RecorderLogLine> log;
    private long lastGuide;
    private long? starLostSince;
    private bool starLostRaised;
    private Armed? armed;
    private long changes;

    private sealed class Armed {
        public required RecordingTrigger Trigger { get; init; }
        public required long Due { get; init; }
        public required int Slot { get; init; }
        public required string NightKey { get; init; }
        public List<RecordingTrigger> Also { get; } = [];
    }

    public FlightRecorder(RecorderOptions? options = null) {
        this.options = options ?? new RecorderOptions();
        samples = new(this.options.MaxSamples, s => s.T);
        guide = new(this.options.MaxGuide, s => s.T);
        star = new(this.options.MaxStar, s => s.T);
        events = new(this.options.MaxEvents, e => e.T);
        devices = new(this.options.MaxDevices, d => d.T);
        subs = new(this.options.MaxSubs, s => s.T);
        log = new(this.options.MaxLog, l => l.TLast ?? l.T);
    }

    public RecorderLimiter Limiter { get; } = new();

    /// <summary>"arcsec" once the guider's pixel scale is known, else "px".</summary>
    public string GuideUnit { get; set; } = "arcsec";

    /// <summary>True between a failure and its recording being made.</summary>
    public bool IsArmed {
        get { lock (gate) { return armed is not null; } }
    }

    /// <summary>Goes up with every change (the checkpoint is only rewritten when something new came in).</summary>
    public long Changes => Interlocked.Read(ref changes);

    public static long Ms(DateTimeOffset at) => at.ToUnixTimeMilliseconds();

    // MARK: Feeding

    /// <summary>A sample from the snapshot the plugin just built (no device is asked for anything).</summary>
    public void AddSnapshot(ObservatorySnapshot snapshot, DateTimeOffset now) {
        var sample = SampleFrom(snapshot, now);
        lock (gate) {
            if (samples.TryLast(out var last) && sample.T - last.T < options.SampleEvery.TotalMilliseconds && last.Safe == sample.Safe) {
                return;
            }
            samples.Add(sample);
            Prune(sample.T);
        }
        Interlocked.Increment(ref changes);
    }

    public static RecorderSample SampleFrom(ObservatorySnapshot s, DateTimeOffset now) => new() {
        T = Ms(now),
        Rms = R(s.Guider?.RmsTotal, 2),
        RmsRa = R(s.Guider?.RmsRa, 2),
        RmsDec = R(s.Guider?.RmsDec, 2),
        Guiding = s.Guider?.Connected == true ? s.Guider.State == "guiding" : null,
        CamTemp = s.Camera?.Connected == true ? R(s.Camera.Temperature, 1) : null,
        CoolerPower = s.Camera?.Connected == true ? R(s.Camera.CoolerPower, 0) : null,
        FocTemp = s.Focuser?.Connected == true ? R(s.Focuser.Temperature, 1) : null,
        FocPos = s.Focuser?.Connected == true ? s.Focuser.Position : null,
        AirTemp = s.Weather?.Connected == true ? R(s.Weather.Temperature, 1) : null,
        Humidity = s.Weather?.Connected == true ? R(s.Weather.Humidity, 0) : null,
        DewPoint = s.Weather?.Connected == true ? R(s.Weather.DewPoint, 1) : null,
        Wind = s.Weather?.Connected == true ? R(s.Weather.WindSpeed, 1) : null,
        Gust = s.Weather?.Connected == true ? R(s.Weather.WindGust, 1) : null,
        Cloud = s.Weather?.Connected == true ? R(s.Weather.CloudCover, 0) : null,
        Rain = s.Weather?.Connected == true ? R(s.Weather.RainRate, 1) : null,
        Sqm = s.Weather?.Connected == true ? R(s.Weather.SkyQuality, 2) : null,
        Safe = s.Safety?.Connected == true ? s.Safety.IsSafe : null,
        Alt = s.Mount?.Connected == true ? R(s.Mount.Altitude, 1) : null,
    };

    public void AddGuideStep(DateTimeOffset now, double ra, double dec) {
        if (!double.IsFinite(ra) || !double.IsFinite(dec)) {
            return;
        }
        var t = Ms(now);
        lock (gate) {
            if (t - lastGuide < options.GuideEvery.TotalMilliseconds) {
                return;
            }
            lastGuide = t;
            guide.Add(new(t, Math.Round(ra, 2), Math.Round(dec, 2)));
            starLostSince = null;
            starLostRaised = false;
        }
        Interlocked.Increment(ref changes);
    }

    /// <summary>A guide step as PHD2 saw it: the star's SNR and mass. A good step also ends a "star lost" spell.</summary>
    public void AddStar(DateTimeOffset now, double? snr, double? mass) {
        lock (gate) {
            star.Add(new(Ms(now), R(snr, 1), R(mass, 0)));
            starLostSince = null;
            starLostRaised = false;
        }
        Interlocked.Increment(ref changes);
    }

    /// <summary>
    /// PHD2 says the star is lost (it says so every frame while it is). A brief loss (a plane, a gust) is noted; one
    /// lasting <see cref="RecorderOptions.StarLostAfter"/> is a failure.
    /// </summary>
    public void StarLost(DateTimeOffset now, double? snr) {
        var t = Ms(now);
        bool raise;
        lock (gate) {
            star.Add(new(t, R(snr, 1) ?? 0, null));
            if (starLostSince is null) {
                starLostSince = t;
                AddEventLocked(new RecorderEvent { T = t, Kind = RecorderKinds.StarLost, Sev = Severity.Warning, Title = "PHD2 lost the guide star" });
            }
            raise = !starLostRaised && t - starLostSince.Value >= options.StarLostAfter.TotalMilliseconds;
            if (raise) {
                starLostRaised = true;
            }
        }
        Interlocked.Increment(ref changes);
        if (raise) {
            Trigger(new RecordingTrigger { T = starLostSince ?? t, Kind = RecorderKinds.StarLost, Title = "Guide star lost", Sev = Severity.Warning,
                Msg = "PHD2 couldn't find the guide star for more than 10 s." }, "starLost", now);
        }
    }

    /// <summary>Every event the plugin raises; failures arm the recorder.</summary>
    public void AddEvent(EventItem e) {
        var t = Ms(e.Timestamp);
        lock (gate) {
            AddEventLocked(new RecorderEvent { T = t, Kind = e.Kind, Sev = e.Severity, Title = Clip(e.Title)!, Msg = Clip(e.Message) });
            if (e.Kind is EventKinds.DeviceConnected or EventKinds.DeviceDisconnected) {
                var device = e.Data is not null && e.Data.TryGetValue("device", out var d) ? d as string : null;
                devices.Add(new RecorderDevice {
                    T = t,
                    Device = device ?? "device",
                    Name = Clip(e.Title?.Replace(" connected", "").Replace(" disconnected", "")),
                    State = e.Kind == EventKinds.DeviceConnected ? DeviceStates.Connected : DeviceStates.Disconnected,
                    Source = "nina",
                });
            }
        }
        Interlocked.Increment(ref changes);
        if (RecorderTriggers.Key(e) is { } key) {
            Trigger(new RecordingTrigger { T = t, Kind = e.Kind, Title = Clip(e.Title)!, Msg = Clip(e.Message), Sev = e.Severity }, key, e.Timestamp);
        }
    }

    /// <summary>Windows' USB/serial notifications: a device plugged in or gone.</summary>
    public void AddUsb(DateTimeOffset now, string name, bool added) {
        lock (gate) {
            devices.Add(new RecorderDevice { T = Ms(now), Device = "usb", Name = Clip(name), State = added ? DeviceStates.Added : DeviceStates.Removed, Source = "usb" });
        }
        Interlocked.Increment(ref changes);
    }

    public void AddSub(RecorderSub sub) {
        lock (gate) {
            subs.Add(sub with { Target = Clip(sub.Target), Filter = Clip(sub.Filter), Hfr = R(sub.Hfr, 2), Rms = R(sub.Rms, 2) });
        }
        Interlocked.Increment(ref changes);
    }

    /// <summary>
    /// Whether NINA's log lines are kept for a recording (the user's tick). Turning it off forgets the lines held, so
    /// nothing of them reaches a recording made afterwards: not its log, and not its headline or causes.
    /// </summary>
    public bool KeepNinaLog {
        get => keepNinaLog;
        set {
            lock (gate) {
                if (keepNinaLog && !value) {
                    log.Clear();
                    Interlocked.Increment(ref changes);
                }
                keepNinaLog = value;
            }
        }
    }
    private bool keepNinaLog = true;

    /// <summary>A checkpoint from an earlier run with the NINA log lines it held taken out (the tick is off now).</summary>
    public static Recording WithoutNinaLog(Recording recording) => recording with { Log = [] };

    /// <summary>A NINA warning or error. The same line again within 10 minutes is folded into the earlier one.</summary>
    public void AddLog(RecorderLogLine line) {
        var msg = Clip(line.Msg)!;
        lock (gate) {
            if (!keepNinaLog) {
                return;
            }
            for (var back = 0; back < 12; back++) {
                if (!log.TryFromEnd(back, out var seen)) {
                    break;
                }
                if (seen.Msg == msg && seen.Src == line.Src && line.T - (seen.TLast ?? seen.T) <= 10 * 60_000) {
                    log.ReplaceFromEnd(back, seen with { N = seen.N + 1, TLast = line.T });
                    Interlocked.Increment(ref changes);
                    return;
                }
            }
            log.Add(line with { Msg = msg, Src = Clip(line.Src) });
        }
        Interlocked.Increment(ref changes);
    }

    // MARK: Triggers

    /// <summary>
    /// A failure. The first one arms the recorder (if tonight's limit allows); others within the minute after it are
    /// folded into the same recording.
    /// </summary>
    public void Trigger(RecordingTrigger trigger, string key, DateTimeOffset now) {
        lock (gate) {
            if (armed is not null) {
                if (armed.Also.Count < 5 && armed.Trigger.Kind + armed.Trigger.Title != trigger.Kind + trigger.Title) {
                    armed.Also.Add(trigger);
                }
                return;
            }
            if (!Limiter.TryTake(key, now, out var slot)) {
                return;
            }
            armed = new Armed {
                Trigger = trigger,
                Due = Math.Max(trigger.T, Ms(now)) + (long)options.After.TotalMilliseconds,
                Slot = slot,
                NightKey = Limiter.NightKey,
            };
        }
    }

    /// <summary>The recording, once the minute after the failure has passed (call from the plugin's tick).</summary>
    public DueRecording? TakeDue(DateTimeOffset now, RecordingContext context) {
        lock (gate) {
            if (armed is null || Ms(now) < armed.Due) {
                return null;
            }
            var a = armed;
            armed = null;
            var recording = BuildLocked(a.Trigger, a.Also, a.Trigger.T - (long)options.Before.TotalMilliseconds, a.Due, context, crash: false);
            return new DueRecording(recording, a.Slot, a.NightKey);
        }
    }

    /// <summary>Everything in the rings, for the on-disk checkpoint that survives NINA crashing.</summary>
    public Recording Checkpoint(DateTimeOffset now, RecordingContext context) {
        lock (gate) {
            var trigger = new RecordingTrigger { T = Ms(now), Kind = RecorderKinds.Checkpoint, Title = "Checkpoint" };
            return BuildLocked(trigger, [], Ms(now) - (long)options.Keep.TotalMilliseconds, Ms(now), context, crash: false, headline: "");
        }
    }

    /// <summary>
    /// The recording for a NINA that stopped without closing, from the checkpoint it left: the failure is placed at the
    /// last thing it recorded. <paramref name="lateLog"/> adds the NINA log lines written after the checkpoint.
    /// </summary>
    public static Recording FromCrash(Recording checkpoint, IReadOnlyList<RecorderLogLine> lateLog, string id, RecorderOptions? options = null) {
        options ??= new RecorderOptions();
        var log = checkpoint.Log.Concat(lateLog.Where(l => l.T > (checkpoint.Log.Count > 0 ? checkpoint.Log.Max(x => x.TLast ?? x.T) : 0))).TakeLast(options.MaxLog).ToList();
        var last = new[] {
            checkpoint.Samples.Count > 0 ? checkpoint.Samples[^1].T : 0,
            checkpoint.Guide.Count > 0 ? checkpoint.Guide[^1].T : 0,
            checkpoint.Events.Count > 0 ? checkpoint.Events[^1].T : 0,
            log.Count > 0 ? log.Max(l => l.TLast ?? l.T) : 0,
            checkpoint.To,
        }.Max();
        var trigger = new RecordingTrigger {
            T = last, Kind = RecorderKinds.Crash, Title = "NINA stopped unexpectedly", Sev = Severity.Critical,
            Msg = "NINA closed without shutting down properly (a crash, a forced close or the PC losing power). This is what it recorded last.",
        };
        var from = last - (long)options.Before.TotalMilliseconds;
        T[] Window<T>(IEnumerable<T> items, Func<T, long> time) => items.Where(i => time(i) >= from && time(i) <= last).ToArray();
        var samples = Window(checkpoint.Samples, s => s.T);
        var star = Window(checkpoint.Star, s => s.T);
        var events = Window(checkpoint.Events, s => s.T);
        var devices = Window(checkpoint.Devices, s => s.T);
        var lines = Window(log, s => s.TLast ?? s.T);
        var (headline, causes) = RecorderHeadline.Build(trigger, samples, star, events, devices, lines);
        return checkpoint with {
            Id = id,
            From = from,
            To = last,
            Trigger = trigger,
            Also = [],
            Headline = headline,
            Causes = causes,
            Crash = true,
            Samples = samples,
            Guide = Window(checkpoint.Guide, s => s.T),
            Star = star,
            Events = events,
            Devices = devices,
            Subs = Window(checkpoint.Subs, s => s.T),
            Log = lines,
        };
    }

    // MARK: Internals

    private Recording BuildLocked(RecordingTrigger trigger, IReadOnlyList<RecordingTrigger> also, long from, long to, RecordingContext context, bool crash, string? headline = null) {
        var s = samples.Between(from, to);
        var st = star.Between(from, to);
        var ev = events.Between(from, to);
        var dv = devices.Between(from, to);
        var lg = log.Between(from, to);
        IReadOnlyList<RecordingCause> causes = [];
        if (headline is null) {
            (headline, causes) = RecorderHeadline.Build(trigger, s, st, ev, dv, lg);
        }
        return new Recording {
            Id = Guid.NewGuid().ToString("N"),
            RigName = context.RigName,
            PluginVersion = context.PluginVersion,
            NinaVersion = context.NinaVersion,
            SessionId = context.SessionId,
            GuideUnit = GuideUnit,
            From = from,
            To = to,
            Trigger = trigger,
            Also = also.ToList(),
            Headline = headline,
            Causes = causes,
            Crash = crash,
            Samples = s,
            Guide = guide.Between(from, to),
            Star = st,
            Events = ev,
            Devices = dv,
            Subs = subs.Between(from, to),
            Log = lg,
        };
    }

    private void AddEventLocked(RecorderEvent e) {
        events.Add(e);
        Prune(e.T);
    }

    private void Prune(long now) {
        var cutoff = now - (long)options.Keep.TotalMilliseconds;
        samples.DropBefore(cutoff);
        guide.DropBefore(cutoff);
        star.DropBefore(cutoff);
        events.DropBefore(cutoff);
        devices.DropBefore(cutoff);
        subs.DropBefore(cutoff);
        log.DropBefore(cutoff);
    }

    private static double? R(double? value, int digits) =>
        value is double v && double.IsFinite(v) ? Math.Round(v, digits) : null;

    private static string? Clip(string? text) => EventText.Clip(text, MaxText);
}

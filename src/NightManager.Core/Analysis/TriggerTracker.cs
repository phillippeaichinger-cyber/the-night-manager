using System.Globalization;
using NightManager.Core.Contracts;

namespace NightManager.Core.Analysis;

/// <summary>A trigger on a running container, as the plugin reads it from NINA (settings as invariant text).</summary>
public sealed record ArmedTrigger {
    /// <summary>The trigger's full type name ("NINA.Sequencer.Trigger.Autofocus.AutofocusAfterTimeTrigger").</summary>
    public required string Type { get; init; }
    public required string Name { get; init; }
    /// <summary>Its simple public properties (numbers, switches, words), formatted with the invariant culture.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
}

/// <summary>What the rest of the snapshot says, for the triggers that depend on it.</summary>
public sealed record TriggerContext {
    public bool MountConnected { get; init; }
    public double? HoursToMeridian { get; init; }
    public double? FocuserTemperature { get; init; }
    public string? CurrentFilter { get; init; }
    public bool GuiderConnected { get; init; }
    /// <summary>guiding | idle | disconnected</summary>
    public string? GuiderState { get; init; }
}

/// <summary>PHD2 finished settling (its event server's SettleDone).</summary>
public sealed record SettleResult(DateTimeOffset DoneAt, double? Seconds, bool Ok, string? Error);

/// <summary>
/// Works out how close each armed trigger is to firing from our own readings (subs' HFR, autofocus runs, dithers,
/// the mount's time to the meridian, focuser temperature) and keeps a short history of how fires went. NINA's own
/// public counters are used where a trigger exposes them (exposures since the last fire, centre-after-drift's last
/// solve); everything else is marked as an estimate. Thread-safe.
/// </summary>
public sealed class TriggerTracker {
    private const int FrameMemory = 300;
    private static readonly TimeSpan NightMemory = TimeSpan.FromHours(18);
    /// <summary>A flip time that moves less than this between reads is kept, so the snapshot stays unchanged.</summary>
    private static readonly TimeSpan FlipJitter = TimeSpan.FromSeconds(90);
    private const double TemperatureHysteresis = 0.15;
    private const int KeepDithers = 3;

    private readonly object gate = new();
    private readonly List<(DateTimeOffset At, string? Filter, double Hfr)> frames = [];
    private readonly List<TriggerOutcome> recent = [];
    private readonly Dictionary<string, double> lastDrift = new(StringComparer.Ordinal);
    private int framesSinceAutofocus;
    private int framesSinceDither;
    private DateTimeOffset? lastAutofocusAt;
    private double? lastAutofocusTemperature;
    private string? lastAutofocusFilter;
    private bool autofocusSeen;
    private DateTimeOffset? autofocusStartedAt;
    private double? hfrBeforeAutofocus;
    private DateTimeOffset? heldFlipAt;
    private double? shownTemperatureDelta;
    private SettleResult? pendingSettle;

    // MARK: What happened

    public void OnLightFrame(DateTimeOffset at, string? filter, double? hfr) {
        lock (gate) {
            framesSinceAutofocus++;
            framesSinceDither++;
            if (hfr is not double h || !double.IsFinite(h) || h <= 0) {
                return;
            }
            frames.Add((at, Norm(filter), h));
            if (frames.Count > FrameMemory) {
                frames.RemoveRange(0, frames.Count - FrameMemory);
            }
            // The first sub after an autofocus with its filter: the honest "after" for the run.
            var index = recent.FindIndex(o => o.Kind == "autofocus");
            if (index >= 0 && recent[index] is { HfrAfterFrom: not "sub", Ok: true } af && at - (af.EndedAt ?? af.At) < TimeSpan.FromMinutes(30)
                && SameFilter(af.Filter, filter)) {
                recent[index] = Describe(af with { HfrAfter = Math.Round(h, 2), HfrAfterFrom = "sub" });
            }
        }
    }

    public void OnAutofocusStarted(DateTimeOffset at, string? filter) {
        lock (gate) {
            autofocusStartedAt = at;
            var before = frames.Where(f => at - f.At < TimeSpan.FromMinutes(90) && SameFilter(f.Filter, filter)).TakeLast(3).Select(f => f.Hfr).ToList();
            hfrBeforeAutofocus = before.Count == 0 ? null : Math.Round(Median(before), 2);
        }
    }

    /// <summary>A run ended (with its report, without one, or given up on).</summary>
    public void OnAutofocusFinished(DateTimeOffset at, AutofocusState? run, bool failed) {
        lock (gate) {
            var curve = failed ? TriggerCurve.Failed : CurveQuality(run);
            var ok = curve is not TriggerCurve.Failed;
            var started = run?.StartedAt ?? autofocusStartedAt ?? at;
            var outcome = new TriggerOutcome {
                Kind = "autofocus",
                At = started,
                EndedAt = at,
                Ok = ok,
                Text = "",
                Position = run?.Final is { } final ? (int)Math.Round(final.Position) : null,
                HfrBefore = hfrBeforeAutofocus,
                HfrAfter = (run?.FinalHfr ?? run?.Final?.Value) is double best && best > 0 ? Math.Round(best, 2) : null,
                HfrAfterFrom = "curve",
                Curve = curve,
                Filter = run?.Filter,
                DurationSeconds = run?.DurationSeconds ?? Math.Round((at - started).TotalSeconds),
            };
            Add(Describe(outcome));
            autofocusStartedAt = null;
            hfrBeforeAutofocus = null;
            if (ok) {
                autofocusSeen = true;
                lastAutofocusAt = at;
                lastAutofocusTemperature = run?.Temperature;
                lastAutofocusFilter = run?.Filter;
                framesSinceAutofocus = 0;
                shownTemperatureDelta = null;
                // New focus: HFR before the run no longer describes the optics.
                frames.Clear();
            }
        }
    }

    /// <summary>Focuser temperature when the run ended, if the run itself didn't say.</summary>
    public void SetAutofocusTemperature(double? temperature) {
        lock (gate) {
            lastAutofocusTemperature ??= temperature;
        }
    }

    public void OnDither(DateTimeOffset at) {
        lock (gate) {
            framesSinceDither = 0;
            var outcome = new TriggerOutcome { Kind = "dither", At = at, Text = "" };
            if (pendingSettle is { } s && at - s.DoneAt < TimeSpan.FromSeconds(90) && s.DoneAt <= at) {
                outcome = outcome with { SettleSeconds = s.Seconds, SettleOk = s.Ok, Ok = s.Ok };
                pendingSettle = null;
            }
            Add(Describe(outcome));
        }
    }

    public void OnFlipStarted(DateTimeOffset at) {
        lock (gate) {
            Add(Describe(new TriggerOutcome { Kind = "flip", At = at, Text = "" }));
        }
    }

    public void OnFlipFinished(DateTimeOffset at, bool success) {
        lock (gate) {
            var index = recent.FindIndex(o => o.Kind == "flip");
            if (index >= 0 && recent[index].EndedAt is null && at - recent[index].At < TimeSpan.FromHours(1)) {
                recent[index] = Describe(recent[index] with { EndedAt = at, Ok = success });
            } else {
                Add(Describe(new TriggerOutcome { Kind = "flip", At = at, EndedAt = at, Ok = success, Text = "" }));
            }
            heldFlipAt = null;
        }
    }

    /// <summary>PHD2 settled: belongs to the dither or flip just before it.</summary>
    public void OnSettle(SettleResult settle) {
        lock (gate) {
            var index = recent.FindIndex(o => o.Kind is "dither" or "flip");
            if (index >= 0 && recent[index] is { SettleSeconds: null, SettleOk: null } o
                && settle.DoneAt >= o.At && settle.DoneAt - o.At < TimeSpan.FromMinutes(o.Kind == "flip" ? 20 : 5)) {
                var updated = o with { SettleSeconds = settle.Seconds, SettleOk = settle.Ok };
                if (o.Kind == "dither") {
                    updated = updated with { Ok = settle.Ok };
                }
                recent[index] = Describe(updated);
                return;
            }
            // NINA's "dithered" comes after PHD2 has settled: keep it for the dither that's about to be reported.
            pendingSettle = settle;
        }
    }

    // MARK: Status

    /// <summary>The section for the snapshot: null when nothing is armed and nothing happened tonight.</summary>
    public TriggersState? Build(DateTimeOffset now, IReadOnlyList<ArmedTrigger>? armed, TriggerContext context) {
        lock (gate) {
            recent.RemoveAll(o => now - o.At > NightMemory);
            if (lastAutofocusAt is { } last && now - last > NightMemory) {
                lastAutofocusAt = null;
                autofocusSeen = false;
            }
            var statuses = new List<TriggerStatus>();
            foreach (var trigger in armed ?? []) {
                try {
                    statuses.Add(Status(now, trigger, context));
                } catch (Exception) {
                    statuses.Add(new TriggerStatus { Kind = TriggerKinds.Other, Name = trigger.Name, Text = "Armed" });
                }
            }
            if (!statuses.Any(s => s.Kind == TriggerKinds.MeridianFlip)) {
                heldFlipAt = null;
            }
            return statuses.Count == 0 && recent.Count == 0 ? null : new TriggersState { Armed = statuses, Recent = recent.ToList() };
        }
    }

    public static string KindOf(string type) {
        // Only NINA's own triggers are measured: another plugin's type of the same name may mean something else.
        if (!type.StartsWith("NINA.Sequencer.", StringComparison.Ordinal)) {
            return TriggerKinds.Other;
        }
        var name = type[(type.LastIndexOf('.') + 1)..];
        return name switch {
            _ when name.Contains("MeridianFlip", StringComparison.Ordinal) => TriggerKinds.MeridianFlip,
            "AutofocusAfterHFRIncreaseTrigger" => TriggerKinds.AfterHfr,
            "AutofocusAfterTimeTrigger" => TriggerKinds.AfterTime,
            "AutofocusAfterTemperatureChangeTrigger" => TriggerKinds.AfterTemperature,
            "AutofocusAfterFilterChange" => TriggerKinds.AfterFilter,
            "AutofocusAfterExposures" => TriggerKinds.AfterExposures,
            "DitherAfterExposures" => TriggerKinds.Dither,
            "CenterAfterDriftTrigger" => TriggerKinds.CenterDrift,
            "RestoreGuiding" => TriggerKinds.RestoreGuiding,
            "SynchronizeDomeTrigger" => TriggerKinds.DomeSync,
            "ReconnectTrigger" or "ReconnectOnDownloadFailure" => TriggerKinds.Reconnect,
            _ => TriggerKinds.Other,
        };
    }

    private TriggerStatus Status(DateTimeOffset now, ArmedTrigger trigger, TriggerContext context) {
        var kind = KindOf(trigger.Type);
        var s = trigger.Settings;
        var name = string.IsNullOrWhiteSpace(trigger.Name) ? trigger.Type[(trigger.Type.LastIndexOf('.') + 1)..] : trigger.Name;
        var basic = new TriggerStatus { Kind = kind, Name = name };
        switch (kind) {
            case TriggerKinds.MeridianFlip:
                return Flip(now, basic, s, context);
            case TriggerKinds.AfterHfr:
                return Hfr(basic, s, context);
            case TriggerKinds.AfterTime: {
                var minutes = Num(s, "Amount");
                var rule = minutes is double m ? Inv($"Every {F(m)} min") : null;
                if (!autofocusSeen || lastAutofocusAt is not { } since) {
                    return basic with { Rule = rule, Text = "No autofocus seen yet tonight", Estimate = true };
                }
                var fireAt = minutes is double mm ? since.AddMinutes(mm) : (DateTimeOffset?)null;
                return basic with { Rule = rule, Since = since, FireAt = fireAt, Estimate = true, Due = fireAt <= now, Threshold = minutes, Unit = "min" };
            }
            case TriggerKinds.AfterTemperature: {
                var amount = Num(s, "Amount");
                var rule = amount is double a ? Inv($"When the temperature changes {F(a)} °C") : null;
                if (!autofocusSeen) {
                    return basic with { Rule = rule, Text = "No autofocus seen yet tonight", Estimate = true };
                }
                if (lastAutofocusTemperature is not double reference || context.FocuserTemperature is not double current) {
                    return basic with { Rule = rule, Text = "Needs the focuser's temperature to measure", Estimate = true };
                }
                var delta = Math.Abs(current - reference);
                if (shownTemperatureDelta is not double shown || Math.Abs(shown - delta) >= TemperatureHysteresis) {
                    shownTemperatureDelta = Math.Round(delta, 1);
                }
                var value = shownTemperatureDelta.Value;
                return basic with {
                    Rule = rule, Value = value, Threshold = amount, Unit = "°C", Estimate = true,
                    Text = amount is double t ? Inv($"{value:0.0} °C of {F(t)} °C since autofocus") : Inv($"{value:0.0} °C since autofocus"),
                    Progress = Fraction(value, amount), Due = amount is double t2 && value >= t2,
                };
            }
            case TriggerKinds.AfterFilter: {
                const string rule = "When the filter changes";
                if (!autofocusSeen || lastAutofocusFilter is null) {
                    return basic with { Rule = rule, Text = autofocusSeen ? "Fires at the next filter change" : "No autofocus seen yet tonight", Estimate = true };
                }
                if (context.CurrentFilter is { } now2 && !SameFilter(now2, lastAutofocusFilter)) {
                    return basic with { Rule = rule, Text = $"Now {now2}, last autofocus with {lastAutofocusFilter}", Due = true, Progress = 1, Estimate = true };
                }
                return basic with { Rule = rule, Text = $"Last autofocus with {lastAutofocusFilter}", Progress = 0, Estimate = true };
            }
            case TriggerKinds.AfterExposures:
                return Count(basic, s, "Autofocus every", framesSinceAutofocus);
            case TriggerKinds.Dither:
                return Count(basic, s, "Dither every", framesSinceDither);
            case TriggerKinds.CenterDrift:
                return Drift(now, basic, trigger, s);
            case TriggerKinds.RestoreGuiding:
                if (!context.GuiderConnected) {
                    return basic with { Rule = "Restarts guiding if it stops", Text = "No guider connected" };
                }
                return context.GuiderState == "guiding"
                    ? basic with { Rule = "Restarts guiding if it stops", Text = "Guiding" }
                    : basic with { Rule = "Restarts guiding if it stops", Text = "Not guiding: it restarts guiding before the next sub", Due = true };
            case TriggerKinds.DomeSync:
                return basic with { Rule = "Keeps the dome on the telescope", Text = "Armed" };
            case TriggerKinds.Reconnect:
                return basic with {
                    Rule = s.TryGetValue("SelectedDevice", out var device) && !string.IsNullOrWhiteSpace(device) ? $"Reconnects the {device} if it drops" : "Reconnects equipment that drops",
                    Text = "Armed",
                };
            default:
                return basic with { Text = "Armed" };
        }
    }

    private TriggerStatus Flip(DateTimeOffset now, TriggerStatus basic, IReadOnlyDictionary<string, string> s, TriggerContext context) {
        var after = Num(s, "MinutesAfterMeridian") ?? 0;
        var max = Num(s, "MaxMinutesAfterMeridian") is double mx && mx >= after ? mx : after;
        var pause = Num(s, "PauseTimeBeforeMeridian") ?? 0;
        var rule = (max > after ? Inv($"Flips {F(after)}–{F(max)} min after the meridian") : Inv($"Flips {F(after)} min after the meridian"))
            + (pause > 0 ? Inv($", pauses {F(pause)} min before it") : "");
        var flip = basic with { Rule = rule, Estimate = true };
        var lastFlip = recent.FirstOrDefault(o => o.Kind == "flip");
        if (!context.MountConnected || context.HoursToMeridian is not double hours || !double.IsFinite(hours)) {
            return flip with { Text = "Needs the mount connected to estimate" };
        }
        // Past the meridian may read as "23.5 h to go": treat the far side of the clock as just past.
        if (hours > 12) {
            hours -= 24;
        }
        if (lastFlip is { Ok: true } done && now - (done.EndedAt ?? done.At) < TimeSpan.FromHours(4) && (hours <= 0 || hours > 6)) {
            heldFlipAt = null;
            return flip with { Text = "Flipped", Done = true, Since = done.EndedAt ?? done.At, Progress = 1 };
        }
        if (lastFlip is { EndedAt: null } running && now - running.At < TimeSpan.FromHours(1)) {
            return flip with { Text = "Flipping now", Due = true, Since = running.At, Progress = 1 };
        }
        var meridian = now.AddHours(hours);
        if (hours * 60 + max < 0) {
            heldFlipAt = null;
            return flip with { Text = "Past the flip window", Since = meridian };
        }
        var estimate = Minute(meridian.AddMinutes(after));
        if (heldFlipAt is not { } held || (held - estimate).Duration() >= FlipJitter) {
            heldFlipAt = estimate;
        }
        var fireAt = heldFlipAt.Value;
        return flip with { FireAt = fireAt, FireBy = Minute(meridian.AddMinutes(max)).Max(fireAt), Due = fireAt <= now };
    }

    private TriggerStatus Hfr(TriggerStatus basic, IReadOnlyDictionary<string, string> s, TriggerContext context) {
        var amount = Num(s, "Amount");
        var sample = Math.Max(3, (int)Math.Round(Num(s, "SampleSize") ?? 10));
        var rule = amount is double a ? Inv($"When HFR rises {F(a)}% (trend of {sample} subs)") : Inv($"When HFR rises (trend of {sample} subs)");
        var filter = Norm(context.CurrentFilter) ?? frames.LastOrDefault().Filter;
        var series = frames.Where(f => SameFilter(f.Filter, filter)).Select(f => f.Hfr).ToList();
        var since = autofocusSeen ? "autofocus" : "the start";
        if (series.Count < 3) {
            return basic with { Rule = rule, Estimate = true, Progress = 0, Text = Inv($"Measuring: {series.Count} {(series.Count == 1 ? "sub" : "subs")} since {since}") };
        }
        var reference = series[0];
        var window = series.TakeLast(sample).ToList();
        var percent = Math.Round((Trend(window) - reference) / reference * 100, 1);
        var shown = Math.Round(percent);
        var sign = shown > 0 ? "+" : "";
        return basic with {
            Rule = rule, Value = percent, Threshold = amount, Unit = "%", Estimate = true,
            Text = amount is double t ? Inv($"HFR {sign}{shown:0}% of {F(t)}%") : Inv($"HFR {sign}{shown:0}% since {since}"),
            Progress = Fraction(Math.Max(0, percent), amount), Due = amount is double t2 && percent >= t2,
        };
    }

    private static TriggerStatus Count(TriggerStatus basic, IReadOnlyDictionary<string, string> s, string what, int ours) {
        var every = Num(s, "AfterExposures");
        var rule = every is double e ? Inv($"{what} {F(e)} {(e == 1 ? "sub" : "subs")}") : null;
        // NINA's own counter when the trigger shows it; ours otherwise.
        var nina = Num(s, "ProgressExposures");
        var value = nina ?? ours;
        return basic with {
            Rule = rule, Value = value, Threshold = every, Unit = "subs", Estimate = nina is null,
            Text = every is double n ? Inv($"{F(value)} of {F(n)} subs") : Inv($"{F(value)} subs"),
            Progress = Fraction(value, every), Due = every is double n2 && value >= n2,
        };
    }

    private TriggerStatus Drift(DateTimeOffset now, TriggerStatus basic, ArmedTrigger trigger, IReadOnlyDictionary<string, string> s) {
        var limit = Num(s, "DistanceArcMinutes");
        var every = Num(s, "AfterExposures");
        var cadence = every is double e ? Inv($"solves every {F(e)} {(e == 1 ? "sub" : "subs")}") : "plate-solves subs";
        var rule = limit is double l ? Inv($"Re-centres after {F(l)}′ of drift ({cadence})") : Inv($"Re-centres after drift ({cadence})");
        var last = Num(s, "LastDistanceArcMinutes");
        if (last is not double drift || drift <= 0) {
            return basic with { Rule = rule, Text = $"Needs a plate solve to measure ({cadence})" };
        }
        drift = Math.Round(drift, 2);
        NoteDrift(now, trigger, drift, limit);
        return basic with {
            Rule = rule, Value = drift, Threshold = limit, Unit = "′",
            Text = limit is double t ? Inv($"{drift:0.0}′ of {t:0.0}′") : Inv($"{drift:0.0}′ off"),
            Progress = Fraction(drift, limit), Due = limit is double t2 && drift >= t2,
        };
    }

    /// <summary>A new solve from centre after drift: a fire when it's past the limit, the result on the solve after.</summary>
    private void NoteDrift(DateTimeOffset now, ArmedTrigger trigger, double drift, double? limit) {
        var key = trigger.Type + "\u001f" + trigger.Name;
        if (lastDrift.TryGetValue(key, out var previous) && Math.Abs(previous - drift) < 0.005) {
            return;
        }
        lastDrift[key] = drift;
        var index = recent.FindIndex(o => o.Kind is "centerDrift" or "flip");
        if (index >= 0 && recent[index] is { Kind: "centerDrift", Ok: null } open) {
            // The solve after a re-centre: how far off it ended up.
            recent[index] = Describe(open with { Ok = limit is not double l || drift < l, EndedAt = now, AfterArcmin = drift });
        } else if (index >= 0 && recent[index] is { Kind: "flip", Ok: true, OffsetArcmin: null } flip && now - (flip.EndedAt ?? flip.At) < TimeSpan.FromHours(1)) {
            // The first solve after a flip: how well it re-centred.
            recent[index] = Describe(flip with { OffsetArcmin = drift });
        }
        if (limit is double max && drift >= max) {
            Add(Describe(new TriggerOutcome { Kind = "centerDrift", At = now, OffsetArcmin = drift, Text = "" }));
        }
    }

    // MARK: Outcomes

    private void Add(TriggerOutcome outcome) {
        recent.Insert(0, outcome);
        // Dithers come every few subs: only the latest few are kept, so they don't push the flips and autofocus runs out.
        var dithers = 0;
        recent.RemoveAll(o => o.Kind == "dither" && ++dithers > KeepDithers);
        if (recent.Count > TriggerOutcome.Keep) {
            recent.RemoveRange(TriggerOutcome.Keep, recent.Count - TriggerOutcome.Keep);
        }
    }

    /// <summary>The outcome in words (without the time, which the app shows in front).</summary>
    public static TriggerOutcome Describe(TriggerOutcome o) => o with { Text = o.Kind switch {
        "flip" => FlipText(o),
        "autofocus" => AutofocusText(o),
        "centerDrift" => DriftText(o),
        "dither" => "Dithered" + SettleText(o),
        _ => o.Text,
    } };

    private static string FlipText(TriggerOutcome o) {
        if (o.EndedAt is null) {
            return "Flipping";
        }
        if (o.Ok == false) {
            return "Flip failed";
        }
        var parts = new List<string> { o.EndedAt is { } end && end - o.At >= TimeSpan.FromMinutes(1) ? Inv($"Flip completed in {Math.Round((end - o.At).TotalMinutes):0} min") : "Flip completed" };
        if (o.OffsetArcmin is double off) {
            parts.Add(Inv($"first solve after it {off:0.0}′ off"));
        }
        return string.Join(", ", parts) + SettleText(o);
    }

    private static string SettleText(TriggerOutcome o) => o.SettleOk switch {
        true when o.SettleSeconds is double s => Inv($", guiding settled in {s:0} s"),
        true => ", guiding settled",
        false => ", guiding did not settle",
        _ => "",
    };

    private static string AutofocusText(TriggerOutcome o) {
        var curve = o.Curve switch {
            TriggerCurve.Good => "Good curve",
            TriggerCurve.RanOffEnd => "Curve ran off one end",
            TriggerCurve.FewPoints => "Too few points for a sure curve",
            TriggerCurve.PoorFit => "Ragged curve",
            _ => "Autofocus failed",
        };
        if (o.Curve == TriggerCurve.Failed) {
            return curve;
        }
        string? hfr = (o.HfrBefore, o.HfrAfter, o.HfrAfterFrom) switch {
            (double b, double a, "sub") => Inv($"HFR {b:0.00} → {a:0.00}"),
            (double b, double a, _) => Inv($"HFR {b:0.00} before, best on the curve {a:0.00}"),
            (null, double a, "sub") => Inv($"HFR {a:0.00} after"),
            (null, double a, _) => Inv($"best HFR on the curve {a:0.00}"),
            (double b, null, _) => Inv($"HFR {b:0.00} before"),
            _ => null,
        };
        var parts = new List<string> { curve };
        if (hfr is not null) {
            parts.Add(hfr);
        }
        if (o.Position is int p) {
            parts.Add(Inv($"position {p}"));
        }
        return string.Join(", ", parts);
    }

    private static string DriftText(TriggerOutcome o) {
        var drift = o.OffsetArcmin is double d ? Inv($"Drifted {d:0.0}′") : "Drifted";
        return o.Ok switch {
            null => $"{drift}: re-centring",
            _ when o.AfterArcmin is double next => Inv($"{drift}: re-centred, next solve {next:0.0}′ off"),
            true => $"{drift}: re-centred",
            false => $"{drift}: still off after re-centring",
        };
    }

    /// <summary>How believable an autofocus curve is, from its points and fit.</summary>
    public static string CurveQuality(AutofocusState? run) {
        if (run is null || run.Status == AutofocusStatus.Failed) {
            return TriggerCurve.Failed;
        }
        var points = run.Points.Where(p => p.Value > 0).OrderBy(p => p.Position).ToList();
        if (points.Count == 0) {
            // No curve to judge (Hocus Focus without a report, or no report yet): a result is a result.
            return run.Final is null && !(run.FinalHfr > 0) ? TriggerCurve.Failed : TriggerCurve.Good;
        }
        if (points.Count < 5) {
            return TriggerCurve.FewPoints;
        }
        var best = points.IndexOf(points.MinBy(p => p.Value)!);
        if (best == 0 || best == points.Count - 1) {
            return TriggerCurve.RanOffEnd;
        }
        if (run.Final is { } final && (final.Position < points[0].Position || final.Position > points[^1].Position)) {
            return TriggerCurve.RanOffEnd;
        }
        if (run.Fit?.RSquared is double r2 && r2 < 0.8) {
            return TriggerCurve.PoorFit;
        }
        return TriggerCurve.Good;
    }

    // MARK: Helpers

    /// <summary>The least-squares line through the values, read at the last one.</summary>
    internal static double Trend(IReadOnlyList<double> values) {
        var n = values.Count;
        if (n < 2) {
            return values.Count == 1 ? values[0] : 0;
        }
        double mx = (n - 1) / 2.0, my = values.Average(), sxy = 0, sxx = 0;
        for (var i = 0; i < n; i++) {
            sxy += (i - mx) * (values[i] - my);
            sxx += (i - mx) * (i - mx);
        }
        var slope = sxx == 0 ? 0 : sxy / sxx;
        return my + slope * (n - 1 - mx);
    }

    private static double Median(List<double> values) {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    private static double? Fraction(double value, double? threshold) =>
        threshold is double t && t > 0 ? Math.Round(Math.Clamp(value / t, 0, 1) * 20) / 20 : null;

    private static double? Num(IReadOnlyDictionary<string, string> s, string key) =>
        s.TryGetValue(key, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    /// <summary>Numbers in the texts always with a decimal point (a Spanish PC would otherwise show "1,2 °C").</summary>
    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
    private static string F(double v) => v.ToString(v == Math.Round(v) ? "0" : "0.#", CultureInfo.InvariantCulture);

    private static DateTimeOffset Minute(DateTimeOffset t) => new(t.UtcTicks - t.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);

    private static string? Norm(string? filter) => string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();

    private static bool SameFilter(string? a, string? b) => string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);
}

internal static class TriggerTimeExtensions {
    public static DateTimeOffset Max(this DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;
}

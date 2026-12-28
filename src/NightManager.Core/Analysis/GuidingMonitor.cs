namespace NightManager.Core.Analysis;

/// <summary>
/// Live guiding statistics in arcseconds over the last <see cref="Steps"/> guide steps (NINA's graph window).
/// <see cref="Window"/> is the configured window size, so the app can say "last 100 steps".
/// </summary>
public sealed record GuidingStats(double RmsRa, double RmsDec, double RmsTotal, double PeakRa, double PeakDec, int Steps, DateTimeOffset At) {
    public int Window { get; init; }
}

/// <summary>
/// RMS from the guider's individual corrections (NINA's guide-step event, raw RA/Dec distances in pixels), computed
/// the way PHD2 and NINA show it: per axis the population standard deviation (the mean is taken out, so a star that
/// sits steadily off the lock point doesn't count as bad guiding), Total in quadrature, over the last N steps
/// (N = NINA's "PHD2 history size", 100 by default), leaving out the steps from a dither until the guider has
/// settled. NINA 3.2 only pushes the guider's own RMS to plugins on connect/state changes, so it reads 0 while
/// guiding; computing it from the steps works the same on every NINA version.
/// </summary>
public sealed class GuidingMonitor {
    /// <summary>No steps for this long: not guiding any more, no figure.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    /// <summary>A dither that never reports "settled" stops pausing the figure after this long.</summary>
    public static readonly TimeSpan LongestDither = TimeSpan.FromMinutes(3);

    private readonly object gate = new();
    private readonly LinkedList<(DateTimeOffset At, double Ra, double Dec)> steps = new();
    private int historySize;
    private DateTimeOffset? ditherSince;

    public GuidingMonitor(int historySize = 100) {
        HistorySize = historySize;
    }

    /// <summary>Arcseconds per guide-camera pixel (from the guider's info). Below or at 0, stats are not reported.</summary>
    public double PixelScale { get; set; }

    /// <summary>How many steps the figure covers (NINA's PHD2 history size; 100 unless the profile says otherwise).</summary>
    public int HistorySize {
        get => Volatile.Read(ref historySize);
        set => Volatile.Write(ref historySize, Math.Clamp(value <= 0 ? 100 : value, 10, 2000));
    }

    /// <summary>True between a dither starting and the guider settling: steps aren't counted.</summary>
    public bool IsDithering(DateTimeOffset now) {
        lock (gate) {
            return Dithering(now);
        }
    }

    public void AddStep(double raPixels, double decPixels, DateTimeOffset at) {
        if (!double.IsFinite(raPixels) || !double.IsFinite(decPixels)) {
            return;
        }
        lock (gate) {
            if (Dithering(at)) {
                return;
            }
            steps.AddLast((at, raPixels, decPixels));
            while (steps.Count > HistorySize) {
                steps.RemoveFirst();
            }
        }
    }

    /// <summary>A dither started (PHD2's SettleBegin): steps stop counting until <see cref="Settled"/>.</summary>
    public void DitherStarted(DateTimeOffset at) {
        lock (gate) {
            ditherSince = at;
            RemoveFrom(at);
        }
    }

    /// <summary>The guider settled after a dither. Steps from <paramref name="since"/> (the dither's start, when known) are dropped.</summary>
    public void Settled(DateTimeOffset at, DateTimeOffset? since = null) {
        lock (gate) {
            var from = since ?? ditherSince;
            ditherSince = null;
            if (from is { } start) {
                RemoveBetween(start - TimeSpan.FromSeconds(1), at);
            }
        }
    }

    /// <summary>Guiding stopped or the guider disconnected: forget the old corrections.</summary>
    public void Reset() {
        lock (gate) {
            steps.Clear();
            ditherSince = null;
        }
    }

    /// <summary>Current stats, or null when there are no recent steps (not guiding) or no pixel scale.</summary>
    public GuidingStats? Current(DateTimeOffset now) {
        lock (gate) {
            if (steps.Count < 2 || PixelScale <= 0 || !double.IsFinite(PixelScale) || now - steps.Last!.Value.At > StaleAfter) {
                return null;
            }
            return Compute(steps.Select(s => (s.Ra, s.Dec)).ToList(), PixelScale, steps.Last.Value.At, HistorySize);
        }
    }

    /// <summary>
    /// RMS as PHD2 and NINA show it, for any run of steps (pixels in, arcseconds out at <paramref name="scale"/>):
    /// population standard deviation per axis, Total in quadrature, peaks as the largest distance from zero.
    /// </summary>
    public static GuidingStats? Compute(IReadOnlyList<(double Ra, double Dec)> run, double scale, DateTimeOffset at, int window = 0) {
        if (run.Count < 2 || scale <= 0 || !double.IsFinite(scale)) {
            return null;
        }
        double meanRa = 0, meanDec = 0, peakRa = 0, peakDec = 0;
        foreach (var (ra, dec) in run) {
            meanRa += ra;
            meanDec += dec;
            peakRa = Math.Max(peakRa, Math.Abs(ra));
            peakDec = Math.Max(peakDec, Math.Abs(dec));
        }
        meanRa /= run.Count;
        meanDec /= run.Count;
        double varRa = 0, varDec = 0;
        foreach (var (ra, dec) in run) {
            varRa += (ra - meanRa) * (ra - meanRa);
            varDec += (dec - meanDec) * (dec - meanDec);
        }
        var rmsRa = Math.Sqrt(varRa / run.Count) * scale;
        var rmsDec = Math.Sqrt(varDec / run.Count) * scale;
        return new GuidingStats(
            Math.Round(rmsRa, 3),
            Math.Round(rmsDec, 3),
            Math.Round(Math.Sqrt(rmsRa * rmsRa + rmsDec * rmsDec), 3),
            Math.Round(peakRa * scale, 3),
            Math.Round(peakDec * scale, 3),
            run.Count,
            at) { Window = window > 0 ? window : run.Count };
    }

    private bool Dithering(DateTimeOffset now) {
        if (ditherSince is { } since && now - since > LongestDither) {
            ditherSince = null; // never heard "settled": count steps again
        }
        return ditherSince is not null;
    }

    private void RemoveFrom(DateTimeOffset from) {
        while (steps.Last is { } last && last.Value.At >= from) {
            steps.RemoveLast();
        }
    }

    private void RemoveBetween(DateTimeOffset from, DateTimeOffset to) {
        var node = steps.First;
        while (node is not null) {
            var next = node.Next;
            if (node.Value.At >= from && node.Value.At <= to) {
                steps.Remove(node);
            }
            node = next;
        }
    }
}

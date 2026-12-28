namespace NightManager.Core.Analysis;

/// <summary>
/// One quiet stretch of guiding (docs/NIGHT-ANALYSIS.md §2): where the mount pointed and how fast the star drifted in
/// declination with the guider's corrections added back, i.e. what it would have done without guiding.
/// </summary>
public sealed record DriftSegment {
    public required DateTimeOffset At { get; init; }
    /// <summary>Minutes the stretch lasted.</summary>
    public required double Min { get; init; }
    /// <summary>Hour angle at the middle of the stretch, hours (−12…12).</summary>
    public required double Ha { get; init; }
    public double? Dec { get; init; }
    public double? Alt { get; init; }
    /// <summary>east | west | null</summary>
    public string? Pier { get; init; }
    public required int Steps { get; init; }
    /// <summary>Uncorrected Dec drift, arcseconds per minute, in the guider's Dec sense.</summary>
    public required double Drift { get; init; }
    /// <summary>
    /// How far the mount's own declination moved over the stretch, arcseconds, north positive. Guiding moves the mount
    /// after the star, so its sign is the drift's sign in the sky, which the guider's Dec (north may be up or down on
    /// its chip) cannot give. The server needs it to take refraction's drift off the right way round. Null when the
    /// mount reports no declination.
    /// </summary>
    public double? DecMove { get; init; }
}

/// <summary>The night's drift rows, sent with the session's totals; the server fits polar alignment from them.</summary>
public sealed record PolarDriftData {
    public int Version { get; init; } = 1;
    public double? Latitude { get; init; }
    /// <summary>The mount's Dec guide rate used, arcseconds per second.</summary>
    public double? GuideRate { get; init; }
    /// <summary>The mount didn't say its guide rate: 0.5× sidereal was assumed.</summary>
    public bool RateAssumed { get; init; }
    /// <summary>Site air for the refraction term, when a weather device reports it: pressure (hPa) and temperature (°C).</summary>
    public double? Pressure { get; init; }
    public double? Temperature { get; init; }
    /// <summary>Site elevation, metres (standard air at that height stands in for a measured pressure).</summary>
    public double? Elevation { get; init; }
    public IReadOnlyList<DriftSegment> Segments { get; init; } = [];
}

/// <summary>Where the mount points as a guide step comes in.</summary>
/// <param name="HourAngle">Hours, sidereal time minus right ascension.</param>
/// <param name="GuideRate">Mount Dec guide rate, arcsec/s (null or 0: unknown).</param>
/// <param name="PixelScale">Guide camera arcsec per pixel.</param>
public readonly record struct DriftContext(double? HourAngle, double? Declination, double? Altitude, string? Pier, double? GuideRate, double PixelScale);

/// <summary>
/// Cuts guide steps into stretches of 4–10 minutes, never across a dither, settle, slew, flip or a gap, and works out
/// each stretch's uncorrected Dec drift: the guider's net Dec movement plus every Dec correction it sent (pulse length ×
/// guide rate). A handful of numbers per stretch: light on the PC. Not thread-safe (guide steps arrive one at a time).
/// </summary>
public sealed class DecDriftRecorder {
    /// <summary>0.5× sidereal, the usual ASCOM default, when the mount doesn't say.</summary>
    public const double AssumedGuideRate = 7.52;

    private readonly TimeSpan minLength;
    private readonly TimeSpan maxLength;
    private readonly TimeSpan settle;
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);
    private const int MinSteps = 15;
    /// <summary>A Dec error this big (pixels) is a dither or a lost star, not drift.</summary>
    private const double MaxErrorPixels = 5;

    private Stretch? current;
    private DateTimeOffset ignoreUntil = DateTimeOffset.MinValue;

    public DecDriftRecorder(TimeSpan? minLength = null, TimeSpan? maxLength = null, TimeSpan? settle = null) {
        this.minLength = minLength ?? TimeSpan.FromMinutes(4);
        this.maxLength = maxLength ?? TimeSpan.FromMinutes(10);
        this.settle = settle ?? TimeSpan.FromSeconds(60);
    }

    /// <summary>True once a step had to use <see cref="AssumedGuideRate"/>.</summary>
    public bool RateAssumed { get; private set; }

    /// <summary>A guide step: Dec error in guide pixels and the Dec pulse sent (ms; signed or not). Returns a finished stretch, if any.</summary>
    public DriftSegment? AddStep(DateTimeOffset at, double decPixels, double decPulseMs, DriftContext context) {
        if (!double.IsFinite(decPixels) || !double.IsFinite(decPulseMs) || context.PixelScale <= 0 || !double.IsFinite(context.PixelScale)
            || context.HourAngle is not double ha || !double.IsFinite(ha)) {
            return Break(at);
        }
        if (Math.Abs(decPixels) > MaxErrorPixels) {
            return Break(at);
        }
        if (at < ignoreUntil) {
            return null;
        }

        DriftSegment? finished = null;
        if (current is { } s) {
            var slewed = Math.Abs(WrapHours(ha - s.LastHa)) > 0.1 || (context.Declination is double dec && s.Dec is double d0 && Math.Abs(dec - d0) > 0.1);
            if (at - s.LastAt > MaxGap || slewed || context.Pier != s.Pier) {
                finished = Close();
                ignoreUntil = DateTimeOffset.MinValue;
            } else if (at - s.Start >= maxLength) {
                // Long and quiet: this stretch ends here and the next begins with this step.
                finished = Close();
            }
        }

        var known = context.GuideRate is double r && r > 0 && double.IsFinite(r);
        var rate = known ? context.GuideRate!.Value : AssumedGuideRate;
        if (!known) RateAssumed = true;
        current ??= new Stretch(at, decPixels * context.PixelScale, ha, context.Declination, context.Altitude, context.Pier);
        current.Add(at, decPixels * context.PixelScale, decPulseMs, rate, ha, context.Declination);
        return finished;
    }

    /// <summary>A dither, settle, slew or flip (or guiding stopped): the stretch ends, and steps are ignored while it settles.</summary>
    public DriftSegment? Break(DateTimeOffset at) {
        var finished = Close();
        ignoreUntil = at + settle;
        return finished;
    }

    private DriftSegment? Close() {
        var s = current;
        current = null;
        if (s is null) return null;
        var length = s.LastAt - s.Start;
        if (length < minLength || s.Steps < MinSteps) return null;
        var minutes = length.TotalMinutes;
        return new DriftSegment {
            At = s.Start,
            Min = Math.Round(minutes, 2),
            Ha = Math.Round(WrapHours(s.StartHa + WrapHours(s.LastHa - s.StartHa) / 2), 4),
            Dec = s.Dec is double dec ? Math.Round(dec, 3) : null,
            Alt = s.Alt is double alt ? Math.Round(alt, 1) : null,
            Pier = s.Pier,
            Steps = s.Steps,
            Drift = Math.Round(s.DriftArcsec() / minutes, 4),
            DecMove = s.Dec is double first && s.LastDec is double last ? Math.Round((last - first) * 3600, 1) : null,
        };
    }

    private static double WrapHours(double h) {
        h %= 24;
        if (h > 12) h -= 24;
        if (h < -12) h += 24;
        return h;
    }

    private sealed class Stretch(DateTimeOffset start, double firstArcsec, double ha, double? dec, double? alt, string? pier) {
        public DateTimeOffset Start { get; } = start;
        public double StartHa { get; } = ha;
        public double? Dec { get; } = dec;
        public double? Alt { get; } = alt;
        public string? Pier { get; } = pier;
        public DateTimeOffset LastAt { get; private set; } = start;
        public double LastHa { get; private set; } = ha;
        public double? LastDec { get; private set; } = dec;
        public int Steps { get; private set; }
        private readonly double first = firstArcsec;
        private double last = firstArcsec;
        // Corrections in arcsec: by the error's sign (unsigned pulses), and by the pulse's own sign (signed pulses).
        private double byErrorSign, byPulseSign, pulseTimesError, lastByError, lastByPulse;
        private bool signed;

        public void Add(DateTimeOffset at, double errorArcsec, double pulseMs, double rate, double ha, double? declination = null) {
            if (declination is double d && double.IsFinite(d)) LastDec = d;
            var move = Math.Abs(pulseMs) / 1000 * rate;
            lastByError = move * Math.Sign(errorArcsec);
            lastByPulse = move * Math.Sign(pulseMs);
            byErrorSign += lastByError;
            byPulseSign += lastByPulse;
            pulseTimesError += pulseMs * errorArcsec;
            signed |= pulseMs < 0;
            last = errorArcsec;
            LastAt = at;
            LastHa = ha;
            Steps++;
        }

        /// <summary>
        /// The star's own Dec movement: d_last − d_first plus the corrections sent before the last step (each moved it
        /// back towards zero). Signed pulses: their sign against the error's tells which way "+" moved it.
        /// </summary>
        public double DriftArcsec() {
            var corrections = signed
                ? (pulseTimesError >= 0 ? 1 : -1) * (byPulseSign - lastByPulse)
                : byErrorSign - lastByError;
            return last - first + corrections;
        }
    }
}

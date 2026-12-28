using NightManager.Core.Contracts;
using NightManager.Core.Live;

namespace NightManager.HubSoak;

/// <summary>What happened on the simulated rig since the last snapshot.</summary>
public sealed record SimulatedTick(ObservatorySnapshot Snapshot, IReadOnlyList<IngestItem> Items, (DateTimeOffset From, DateTimeOffset To)? Dither);

/// <summary>
/// A rig imaging through a night, made up but shaped like the real thing: exposures through a filter cycle with a
/// frame record at the end of each, guiding with a wandering RMS and a dither every few frames, a cooled camera whose
/// temperature and cooler power wobble, a mount tracking across the sky, a focuser that follows the temperature and
/// runs an autofocus now and then, weather that drifts, a safety monitor that goes unsafe once, no rotator, a dome.
/// Deterministic for a seed (the times are the caller's).
/// </summary>
public sealed class RigSimulator {
    private static readonly string[] Filters = ["L", "R", "G", "B", "Ha"];
    private readonly Random random;
    private readonly DateTimeOffset startedAt;
    private readonly double exposureSeconds;
    private readonly string sessionId = Guid.NewGuid().ToString("N");

    private int frames, accepted, filterIndex;
    private DateTimeOffset exposureStart;
    private double cameraTemp = -10, coolerPower = 41, rms = 0.62, rmsRa = 0.41, rmsDec = 0.46;
    private double ra = 0.7123, dec = 41.269, alt = 55.2, az = 120.4, meridian = 2.5;
    private double focuserTemp = 4.3, humidity = 71, wind = 2.1, gust = 4.0, cloud = 5, ambient = 3.1, sqm = 21.30;
    private int focuser = 12400, guideSteps;
    private DateTimeOffset? ditherUntil, autofocusUntil, unsafeFrom, unsafeUntil;
    private bool unsafeOpen;
    private DateTimeOffset nextGuideStep;

    /// <param name="unsafeSpell">Whether to simulate 25 s of "unsafe" six minutes in (a critical alert). Off against a real
    /// server, where it would be a real alert for the test observatory.</param>
    public RigSimulator(int seed, DateTimeOffset start, double exposureSeconds = 20, bool unsafeSpell = true) {
        random = new Random(seed);
        startedAt = start;
        this.exposureSeconds = exposureSeconds;
        exposureStart = start;
        nextGuideStep = start.AddSeconds(1);
        if (unsafeSpell) {
            unsafeFrom = start.AddMinutes(6);
            unsafeUntil = start.AddMinutes(6).AddSeconds(25);
        }
    }

    public string SessionId => sessionId;
    public int Frames => frames;

    /// <summary>Guide steps due up to now (about one every two seconds while guiding, none while dithering settles).</summary>
    public IReadOnlyList<LiveGuideStep> GuideSteps(DateTimeOffset now) {
        var steps = new List<LiveGuideStep>();
        while (nextGuideStep <= now) {
            if (ditherUntil is null || nextGuideStep >= ditherUntil) {
                var raError = Gaussian() * rmsRa;
                var decError = Gaussian() * rmsDec;
                steps.Add(new LiveGuideStep(nextGuideStep, raError, decError, Math.Round(-raError * 120), Math.Round(-decError * 90)));
                guideSteps++;
            }
            nextGuideStep = nextGuideStep.AddSeconds(1.5 + random.NextDouble());
        }
        return steps;
    }

    /// <summary>The rig's state now, and what was produced on the way (frames, events).</summary>
    public SimulatedTick Next(DateTimeOffset now) {
        var items = new List<IngestItem>();
        (DateTimeOffset, DateTimeOffset)? dither = null;

        // The exposure in progress ends: a frame record, then the next filter.
        if (now >= exposureStart.AddSeconds(exposureSeconds)) {
            frames++;
            var good = random.NextDouble() > 0.1;
            if (good) accepted++;
            items.Add(new FrameItem {
                Id = Guid.NewGuid().ToString("N"), Timestamp = now, SessionId = sessionId, FileName = $"M31_{Filters[filterIndex]}_{frames:0000}.fits",
                ImageType = "LIGHT", Target = "M 31", Filter = Filters[filterIndex], ExposureSeconds = exposureSeconds, Gain = 100, Offset = 50, Binning = "1x1",
                CameraTemperature = Math.Round(cameraTemp, 1), Hfr = Math.Round(2.1 + random.NextDouble() * 0.4, 2), Stars = 380 + random.Next(60),
            });
            filterIndex = (filterIndex + 1) % Filters.Length;
            exposureStart = now;
            if (frames % 5 == 0) {
                ditherUntil = now.AddSeconds(6);
                dither = (now, now.AddSeconds(6));
            }
            if (frames % 12 == 0) {
                autofocusUntil = now.AddSeconds(15);
                items.Add(Event(now, "autofocusStarted", Severity.Info, "Autofocus started", $"After {frames} frames."));
            }
        }
        if (ditherUntil is { } settled && now >= settled) ditherUntil = null;
        if (autofocusUntil is { } focused && now >= focused) {
            autofocusUntil = null;
            focuser = 12400 + (int)Math.Round((focuserTemp - 4.3) * -22);
            items.Add(Event(now, "autofocusFinished", Severity.Info, "Autofocus finished", $"Position {focuser}."));
        }
        var unsafeNow = unsafeFrom is { } from && unsafeUntil is { } until && now >= from && now < until;
        if (unsafeNow && !unsafeOpen) {
            unsafeOpen = true;
            items.Add(Event(now, "unsafe", Severity.Critical, "Unsafe conditions", "The safety monitor reports unsafe.", "unsafe", "open"));
        } else if (!unsafeNow && unsafeOpen) {
            unsafeOpen = false;
            items.Add(Event(now, "safe", Severity.Info, "Safe again", "The safety monitor reports safe.", "unsafe", "resolve"));
        }

        // Readings wander a little each time.
        cameraTemp = Clamp(cameraTemp + Gaussian() * 0.05, -10.4, -9.6);
        coolerPower = Clamp(coolerPower + Gaussian() * 0.6, 30, 55);
        rms = Clamp(rms + Gaussian() * 0.03, 0.35, 1.4);
        rmsRa = rms * 0.66;
        rmsDec = rms * 0.74;
        var elapsed = (now - startedAt).TotalHours;
        alt = 55.2 + elapsed * 9;
        az = 120.4 + elapsed * 14;
        meridian = 2.5 - elapsed;
        ra = 0.7123 + Gaussian() * 0.00002;
        dec = 41.269 + Gaussian() * 0.0002;
        focuserTemp = 4.3 - elapsed * 1.5 + Gaussian() * 0.02;
        if (autofocusUntil is not null) focuser += random.Next(-40, 41);
        humidity = Clamp(humidity + Gaussian() * 0.2, 40, 95);
        wind = Clamp(wind + Gaussian() * 0.15, 0, 9);
        gust = Math.Max(wind, Clamp(gust + Gaussian() * 0.3, 0, 14));
        cloud = Clamp(cloud + Gaussian() * 0.4, 0, 30);
        ambient = 3.1 - elapsed * 1.2 + Gaussian() * 0.03;
        sqm = Clamp(sqm + Gaussian() * 0.004, 20.8, 21.6);

        var filter = Filters[filterIndex];
        var ends = exposureStart.AddSeconds(exposureSeconds);
        var progress = Math.Round(Math.Clamp((now - exposureStart).TotalSeconds / exposureSeconds, 0, 1) * 20) / 20;
        var snapshot = new ObservatorySnapshot {
            Activity = new NinaActivity {
                State = ActivityStates.Imaging,
                Headline = autofocusUntil is not null ? "Autofocus" : "Imaging M 31",
                Detail = $"{filter} {exposureSeconds:0} s", Until = ends, Progress = progress,
            },
            Sequence = new SequenceState { Running = true, TargetName = "M 31", Title = "Soak night" },
            Camera = new CameraState {
                Connected = true, State = "exposing", Temperature = cameraTemp, TargetTemperature = -10, CoolerPower = coolerPower, CoolerOn = true,
                ExposureStartedAt = exposureStart, ExposureEndsAt = ends,
            },
            FilterWheel = new FilterWheelState { Connected = true, CurrentFilter = filter },
            Mount = new MountState {
                Connected = true, RightAscension = ra, Declination = dec, Altitude = alt, Azimuth = az, SideOfPier = "east", Tracking = true, Slewing = false,
                AtPark = false, HoursToMeridian = meridian,
            },
            Guider = new GuiderState {
                Connected = true, State = ditherUntil is not null ? "dithering" : "guiding", RmsTotal = rms, RmsRa = rmsRa, RmsDec = rmsDec, PixelScale = 1.29,
                RmsUnit = "arcsec", RmsSteps = Math.Min(guideSteps, 100), RmsWindow = 100,
            },
            Focuser = new FocuserState { Connected = true, Position = focuser, Temperature = focuserTemp, Moving = autofocusUntil is not null },
            Dome = new DomeState { Connected = true, Azimuth = az, Shutter = "open", Slewing = false },
            Weather = new WeatherState {
                Connected = true, CloudCover = cloud, Humidity = humidity, WindSpeed = wind, WindGust = gust, RainRate = 0, Temperature = ambient,
                DewPoint = ambient - 4.3, SkyQuality = sqm,
            },
            Safety = new SafetyState { Connected = true, IsSafe = !unsafeNow },
            Session = new SessionSummary { Id = sessionId, StartedAt = startedAt, Frames = frames, Accepted = accepted, IntegrationSeconds = accepted * exposureSeconds },
        };
        return new SimulatedTick(snapshot, items, dither);
    }

    private static EventItem Event(DateTimeOffset now, string kind, string severity, string title, string message, string? incident = null, string? phase = null) => new() {
        Id = Guid.NewGuid().ToString("N"), Timestamp = now, Kind = kind, Severity = severity, Title = title, Message = message, IncidentKey = incident, IncidentPhase = phase,
    };

    private double Gaussian() {
        var u = 1.0 - random.NextDouble();
        var v = random.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u)) * Math.Cos(2.0 * Math.PI * v);
    }

    private static double Clamp(double value, double low, double high) => Math.Min(high, Math.Max(low, value));
}

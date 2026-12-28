using NightManager.Core.Cameras;
using NUnit.Framework;

namespace NightManager.Core.Tests;

public class PierCameraTests {
    [Test]
    public void The_ZWO_driver_is_for_pier_cameras_only_and_night_exposures_stay_short() {
        var zwo = new CameraSettings { Kind = CameraSourceKind.Zwo, AllSky = true, MaxNightExposureSeconds = 60 }.Normalized();
        Assert.That(zwo.AllSky, Is.False); // moved to the pier section
        Assert.That(zwo.MaxNightExposureSeconds, Is.EqualTo(PierExposure.MaxNightCapSeconds));
        var folder = new CameraSettings { Kind = CameraSourceKind.Folder, AllSky = true }.Normalized();
        Assert.That(folder.AllSky, Is.True); // all-sky cameras keep working as they do
        Assert.That(new CameraSettings { Kind = CameraSourceKind.Zwo, MaxNightExposureSeconds = double.NaN }.Normalized().MaxNightExposureSeconds,
            Is.EqualTo(PierExposure.DefaultMaxNightSeconds));
    }

    [Test]
    public void Exposure_finds_the_light_and_never_passes_the_night_cap() {
        // Dark pier, no lamp: keeps lengthening, but stops at the cap.
        var us = PierExposure.StartMicroseconds(dark: true, 2);
        for (var i = 0; i < 6; i++) us = PierExposure.Next(us, median: 3, saturated: 0, dark: true, 2);
        Assert.That(us, Is.EqualTo(2_000_000));
        // An IR lamp comes on and the frame burns out: cuts hard.
        Assert.That(PierExposure.Next(us, median: 250, saturated: 0.6, dark: true, 2), Is.EqualTo(400_000));
        // Daylight: from 1 ms down to tens of microseconds, never below the floor.
        us = PierExposure.StartMicroseconds(dark: false, 2);
        for (var i = 0; i < 8; i++) us = PierExposure.Next(us, median: 255, saturated: 0.9, dark: false, 2);
        Assert.That(us, Is.EqualTo(PierExposure.DayMinMicroseconds));
        // On target: about the same again.
        Assert.That(PierExposure.Next(10_000, median: 70, saturated: 0, dark: false, 2), Is.EqualTo(10_000));
        Assert.That(PierExposure.Good(70, 0), Is.True);
        Assert.That(PierExposure.Good(5, 0), Is.False);
    }

    [Test]
    public void A_frame_is_cleaned_shrunk_and_stretched() {
        const int w = 400, h = 300;
        var raw = new byte[w * h];
        var rng = new Random(1);
        for (var i = 0; i < raw.Length; i++) raw[i] = (byte)(20 + rng.Next(4)); // a dim, flat pier
        for (var y = 100; y < 200; y++) for (var x = 150; x < 250; x++) raw[y * w + x] = 60; // the scope, a little brighter
        raw[50 * w + 50] = 255; // a hot pixel
        var r = PierFrame.Process(raw, w, h, 1, maxWidth: 200);
        Assert.That(r.Width, Is.EqualTo(200));
        Assert.That(r.Height, Is.EqualTo(150));
        Assert.That(r.Median, Is.EqualTo(21).Within(2));
        Assert.That(r.Saturated, Is.LessThan(0.001)); // only the hot pixel
        // Stretched: the scope now stands out clearly against the pier.
        var scope = r.Pixels[75 * 200 + 100];
        var pier = r.Pixels[20 * 200 + 20];
        Assert.That(scope - pier, Is.GreaterThan(100));
        // The hot pixel is gone (its block isn't brighter than its surroundings).
        Assert.That(r.Pixels[25 * 200 + 25], Is.LessThanOrEqualTo(pier + 30));
    }

    [Test]
    public void Colour_frames_keep_their_three_channels() {
        const int w = 64, h = 48;
        var raw = new byte[w * h * 3];
        for (var i = 0; i < raw.Length; i += 3) { raw[i] = 30; raw[i + 1] = 80; raw[i + 2] = 120; }
        var r = PierFrame.Process(raw, w, h, 3, maxWidth: 640);
        Assert.That(r.Channels, Is.EqualTo(3));
        Assert.That(r.Pixels.Length, Is.EqualTo(w * h * 3));
        Assert.That(r.Pixels[2], Is.GreaterThan(r.Pixels[0])); // red stays redder than blue
    }

    // MARK: Timing around the imaging camera (ZWO pier pictures broke imaging downloads, 7 Nov 2026)

    private static readonly DateTimeOffset T0 = new(2026, 11, 7, 21, 40, 0, TimeSpan.Zero);
    private static readonly TimeSpan NightBudget = PierTiming.Budget(dark: true, maxNightSeconds: 2);

    [Test]
    public void Pier_waits_while_the_imaging_camera_downloads() {
        Assert.That(PierTiming.WaitReason(true, "Download", null, null, T0, NightBudget), Does.Contain("downloading"));
        Assert.That(PierTiming.WaitReason(true, "Reading", null, null, T0, NightBudget), Does.Contain("downloading"));
    }

    [Test]
    public void Pier_waits_when_the_exposure_ends_before_the_picture_would_be_done() {
        Assert.That(PierTiming.WaitReason(true, "Exposing", T0.AddSeconds(8), null, T0, NightBudget), Does.Contain("about to download"));
        Assert.That(PierTiming.WaitReason(true, "Exposing", T0.AddSeconds(120), null, T0, NightBudget), Is.Null);
    }

    [Test]
    public void Pier_waits_a_minute_after_a_kit_error() {
        Assert.That(PierTiming.WaitReason(false, null, null, T0.AddSeconds(-20), T0, NightBudget), Does.Contain("equipment problem"));
        Assert.That(PierTiming.WaitReason(true, "Idle", null, T0.AddSeconds(-90), T0, NightBudget), Is.Null);
    }

    [Test]
    public void Pier_goes_when_nothing_is_imaging() {
        Assert.That(PierTiming.WaitReason(false, null, null, null, T0, NightBudget), Is.Null);
        Assert.That(PierTiming.WaitReason(true, "Idle", null, null, T0, NightBudget), Is.Null);
        // A stale end time from an exposure long finished doesn't hold it up.
        Assert.That(PierTiming.WaitReason(true, "Exposing", T0.AddMinutes(-5), null, T0, NightBudget), Is.Null);
    }

    [Test]
    public void Pier_deadline_ends_a_margin_before_the_imaging_exposure() {
        Assert.That(PierTiming.Deadline(T0.AddSeconds(10), T0, NightBudget), Is.EqualTo(TimeSpan.FromSeconds(4)));
        Assert.That(PierTiming.Deadline(T0.AddSeconds(15), T0, NightBudget), Is.EqualTo(NightBudget)); // 7 s budget < 9 s left
        Assert.That(PierTiming.Deadline(T0.AddSeconds(300), T0, NightBudget), Is.EqualTo(NightBudget));
        Assert.That(PierTiming.Deadline(null, T0, NightBudget), Is.EqualTo(NightBudget));
    }

    [Test]
    public void Pier_requests_round_trip_as_json() {
        var request = new PierCamRequest { Op = "capture", Name = "ZWO ASI120MC", InUse = ["ZWO ASI6200MM Pro"], Dark = true, DeadlineMilliseconds = 9000 };
        var back = NightManager.Core.Json.NmJson.Deserialize<PierCamRequest>(NightManager.Core.Json.NmJson.Serialize(request))!;
        Assert.That(back.Name, Is.EqualTo("ZWO ASI120MC"));
        Assert.That(back.InUse, Is.EqualTo(new[] { "ZWO ASI6200MM Pro" }));
        Assert.That(back.DeadlineMilliseconds, Is.EqualTo(9000));
    }

    [Test]
    public void Pier_camera_only_starts_while_the_imaging_camera_is_idle() {
        var closed = new PierGuard { CameraOpen = false };
        Assert.That(PierTiming.WaitReason(true, "Exposing", T0.AddSeconds(150), null, T0, NightBudget, closed), Does.Contain("idle"));
        Assert.That(PierTiming.WaitReason(true, "Idle", null, null, T0, NightBudget, closed), Is.Null);
        Assert.That(PierTiming.WaitReason(false, null, null, null, T0, NightBudget, closed), Is.Null);
        Assert.That(PierTiming.WaitReason(true, "Exposing", T0.AddSeconds(150), null, T0, NightBudget, closed with { CameraOpen = true }), Is.Null);
    }

    [Test]
    public void One_pier_picture_per_imaging_exposure() {
        var end = T0.AddSeconds(150);
        var guard = new PierGuard { CameraOpen = true, LastPictureDuringExposureEnding = end };
        Assert.That(PierTiming.WaitReason(true, "Exposing", end, null, T0, NightBudget, guard), Does.Contain("one pier picture"));
        Assert.That(PierTiming.WaitReason(true, "Exposing", end.AddSeconds(185), null, T0, NightBudget, guard), Is.Null);
    }

    [Test]
    public void A_failure_just_after_a_pier_picture_pauses_it_for_the_night() {
        Assert.That(PierTiming.FailureFollowsPicture(T0, T0.AddSeconds(12)), Is.True);
        Assert.That(PierTiming.FailureFollowsPicture(T0, T0.AddMinutes(3)), Is.False);
        Assert.That(PierTiming.FailureFollowsPicture(null, T0), Is.False);
        var paused = new PierGuard { CameraOpen = true, PausedUntil = T0.AddHours(12) };
        Assert.That(PierTiming.WaitReason(false, null, null, null, T0.AddHours(3), NightBudget, paused), Does.Contain("paused for tonight"));
        Assert.That(PierTiming.WaitReason(false, null, null, null, T0.AddHours(13), NightBudget, paused), Is.Null);
    }
}

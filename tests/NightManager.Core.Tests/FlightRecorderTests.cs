using System.Diagnostics;
using System.Text;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Recorder;

namespace NightManager.Core.Tests;

public class FlightRecorderTests {
    private static readonly DateTimeOffset T0 = new(2026, 11, 7, 22, 0, 0, TimeSpan.Zero);
    private static readonly RecordingContext Context = new("Main rig", "2.1.6.0", "3.2.0.9001", "s1");

    private static ObservatorySnapshot Snapshot(double rms = 0.7, double cloud = 10, double gust = 3, bool safe = true, double camTemp = -10) => new() {
        Camera = new CameraState { Connected = true, Temperature = camTemp, CoolerPower = 42 },
        Guider = new GuiderState { Connected = true, State = "guiding", RmsTotal = rms, RmsRa = rms * 0.7, RmsDec = rms * 0.7 },
        Focuser = new FocuserState { Connected = true, Temperature = 6.4, Position = 12345 },
        Weather = new WeatherState { Connected = true, Temperature = 6.1, Humidity = 81, DewPoint = 3.0, WindSpeed = gust / 2, WindGust = gust, CloudCover = cloud, RainRate = 0, SkyQuality = 20.8 },
        Safety = new SafetyState { Connected = true, IsSafe = safe },
        Mount = new MountState { Connected = true, Altitude = 52.3 },
    };

    private static EventItem Ev(DateTimeOffset at, string kind, string severity, string title, Dictionary<string, object?>? data = null) => new() {
        Id = Guid.NewGuid().ToString("N"), Timestamp = at, Kind = kind, Severity = severity, Title = title, Data = data,
    };

    private static EventItem CameraLost(DateTimeOffset at) =>
        Ev(at, EventKinds.DeviceDisconnected, Severity.Critical, "Camera disconnected", new() { ["device"] = "camera" });

    /// <summary>A realistic busy night: snapshots every 10 s, guide steps every 2 s, a sub every 5 min, log spam.</summary>
    private static void Feed(FlightRecorder recorder, DateTimeOffset from, TimeSpan length, Func<double, ObservatorySnapshot>? snapshot = null, double snrFrom = 30, double snrTo = 30) {
        var steps = (int)(length.TotalSeconds / 2);
        for (var i = 0; i <= steps; i++) {
            var at = from.AddSeconds(i * 2);
            var f = steps == 0 ? 1 : (double)i / steps;
            recorder.AddGuideStep(at, Math.Sin(i) * 0.5, Math.Cos(i) * 0.4);
            recorder.AddStar(at, snrFrom + (snrTo - snrFrom) * f, 12000);
            if (i % 5 == 0) {
                recorder.AddSnapshot((snapshot ?? (_ => Snapshot()))(f), at);
            }
            if (i % 150 == 0) {
                recorder.AddSub(new RecorderSub { T = FlightRecorder.Ms(at), Type = "LIGHT", Target = "M31", Filter = "Ha", Exposure = 300, Hfr = 2.1, Stars = 900, Rms = 0.7, Verdict = "accept", FrameId = $"f{i}" });
            }
            if (i % 3 == 0) {
                recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(at), Level = "ERROR", Src = "ASIFocuser.cs", Msg = "EAF Communication error to get Temperature EAF_ERROR_CLOSED" });
            }
            if (i % 30 == 0) {
                recorder.AddEvent(Ev(at, EventKinds.Dithered, Severity.Info, "Dithered"));
            }
        }
    }

    // MARK: NINA log lines (the user's tick)

    [Test]
    public void WithTheLogTickOffNoNinaLogLineReachesARecording() {
        var recorder = new FlightRecorder();
        var at = T0;
        recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(at), Level = "ERROR", Src = "A.cs", Msg = "kept while the tick is on" });
        Assert.That(recorder.Checkpoint(at.AddSeconds(1), Context).Log, Has.Count.EqualTo(1));

        // Unticked: what was held is forgotten, and later lines are not kept.
        recorder.KeepNinaLog = false;
        recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(at.AddSeconds(2)), Level = "WARNING", Src = "B.cs", Msg = "never kept" });
        recorder.AddEvent(Ev(at.AddSeconds(3), EventKinds.Dithered, Severity.Info, "Dithered"));
        var off = recorder.Checkpoint(at.AddSeconds(4), Context);
        Assert.That(off.Log, Is.Empty);
        Assert.That(off.Events, Is.Not.Empty, "the rest of the report still goes");
        Assert.That(RecordingCodec.Encode(off).Length, Is.GreaterThan(0));

        // Ticked again: lines from then on.
        recorder.KeepNinaLog = true;
        recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(at.AddSeconds(5)), Level = "ERROR", Src = "C.cs", Msg = "kept again" });
        Assert.That(recorder.Checkpoint(at.AddSeconds(6), Context).Log.Select(l => l.Msg), Is.EqualTo(new[] { "kept again" }));
    }

    [Test]
    public void ACrashReportFromACheckpointCarriesNoLogLinesWhenTheTickIsOff() {
        var recorder = new FlightRecorder();
        recorder.AddEvent(Ev(T0, EventKinds.Dithered, Severity.Info, "Dithered"));
        recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(T0.AddSeconds(1)), Level = "ERROR", Src = "A.cs", Msg = "Unhandled exception in the camera driver" });
        var checkpoint = recorder.Checkpoint(T0.AddSeconds(2), Context);
        Assert.That(checkpoint.Log, Is.Not.Empty);

        var crash = FlightRecorder.FromCrash(FlightRecorder.WithoutNinaLog(checkpoint), [], "crash1");
        Assert.That(crash.Log, Is.Empty);
        Assert.That(crash.Headline, Does.Not.Contain("exception"));
        Assert.That(crash.Causes.Select(c => c.Text), Has.None.Contains("exception"));
        Assert.That(crash.Events, Is.Not.Empty);
    }

    [Test]
    public void TheLogLinesTickIsOnUnlessUnticked() {
        Assert.That(new NightManager.Core.Settings.RigSettings().SendNinaLogLines, Is.True);
    }

    // MARK: Ring

    [Test]
    public void Ring_never_grows_and_keeps_the_newest() {
        var ring = new TimeRing<RecorderGuideStep>(4, s => s.T);
        for (var i = 0; i < 10; i++) {
            ring.Add(new(i, i, 0));
        }
        Assert.That(ring.Count, Is.EqualTo(4));
        Assert.That(ring.Between(0, 100).Select(s => s.T), Is.EqualTo(new long[] { 6, 7, 8, 9 }));
        ring.DropBefore(8);
        Assert.That(ring.Between(0, 100).Select(s => s.T), Is.EqualTo(new long[] { 8, 9 }));
        Assert.That(ring.TryFromEnd(1, out var older) && older.T == 8);
        ring.Add(new(10, 0, 0));
        ring.Add(new(11, 0, 0));
        ring.Add(new(12, 0, 0));
        Assert.That(ring.Between(9, 11).Select(s => s.T), Is.EqualTo(new long[] { 9, 10, 11 }));
    }

    // MARK: Bounds

    [Test]
    public void Two_hours_of_a_busy_night_stays_bounded_and_small() {
        var recorder = new FlightRecorder();
        var feed = Stopwatch.StartNew();
        Feed(recorder, T0, TimeSpan.FromHours(2));
        feed.Stop();
        var end = T0.AddHours(2);
        var checkpoint = recorder.Checkpoint(end, Context);
        var json = Encoding.UTF8.GetByteCount(NmJson.Serialize(checkpoint));
        var encode = Stopwatch.StartNew();
        var gz = RecordingCodec.Encode(checkpoint);
        encode.Stop();
        TestContext.Out.WriteLine($"15-min buffer: {checkpoint.Samples.Count} samples, {checkpoint.Guide.Count} guide, {checkpoint.Star.Count} star, {checkpoint.Log.Count} log lines; JSON {json / 1024} KB, gzip {gz.Length / 1024} KB; feeding 2 h took {feed.ElapsedMilliseconds} ms; one gzip {encode.Elapsed.TotalMilliseconds:0.0} ms");
        Assert.Multiple(() => {
            // 15 minutes kept, never more than the fixed capacities.
            Assert.That(checkpoint.Guide.Count, Is.LessThanOrEqualTo(1000).And.GreaterThan(400));
            Assert.That(checkpoint.Samples.Count, Is.InRange(80, 95));
            Assert.That(checkpoint.Guide.Min(g => g.T), Is.GreaterThanOrEqualTo(FlightRecorder.Ms(end.AddMinutes(-15))));
            // The EAF spam folds into one line with a count.
            Assert.That(checkpoint.Log, Has.Count.EqualTo(1));
            Assert.That(checkpoint.Log[0].N, Is.GreaterThan(100));
            Assert.That(json, Is.LessThan(200 * 1024));
            Assert.That(gz.Length, Is.LessThan(64 * 1024));
        });
    }

    [Test]
    public void Memory_held_is_well_under_two_megabytes_at_full_capacity() {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var before = GC.GetTotalMemory(true);
        var recorder = new FlightRecorder(new RecorderOptions { Keep = TimeSpan.FromDays(1) });
        var at = T0;
        // Fill every ring to capacity with the largest items allowed (300-character texts).
        var text = new string('x', 400);
        for (var i = 0; i < 2000; i++) {
            at = at.AddSeconds(1);
            recorder.AddGuideStep(at, 0.1, 0.2);
            recorder.AddStar(at, 20, 1000);
            recorder.AddSnapshot(Snapshot(), at.AddSeconds(i * 10));
            recorder.AddEvent(Ev(at, EventKinds.Dithered, Severity.Info, text + i));
            recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(at), Level = "WARNING", Src = "X.cs", Msg = text + i });
            recorder.AddSub(new RecorderSub { T = FlightRecorder.Ms(at), Target = text, Filter = "Ha" });
            recorder.AddUsb(at, text, i % 2 == 0);
        }
        var after = GC.GetTotalMemory(true);
        var held = after - before;
        TestContext.Out.WriteLine($"Recorder at full capacity holds about {held / 1024} KB");
        GC.KeepAlive(recorder);
        Assert.That(held, Is.LessThan(2 * 1024 * 1024));
    }

    // MARK: Triggers

    [Test]
    public void A_failure_freezes_ten_minutes_before_and_one_after() {
        var recorder = new FlightRecorder();
        Feed(recorder, T0, TimeSpan.FromMinutes(20));
        var failure = T0.AddMinutes(20);
        recorder.AddEvent(CameraLost(failure));
        Assert.That(recorder.IsArmed);
        Feed(recorder, failure.AddSeconds(2), TimeSpan.FromSeconds(58));
        Assert.That(recorder.TakeDue(failure.AddSeconds(30), Context), Is.Null, "waits for the minute after");
        var due = recorder.TakeDue(failure.AddSeconds(61), Context);
        Assert.That(due, Is.Not.Null);
        var r = due!.Recording;
        Assert.Multiple(() => {
            Assert.That(due.Slot, Is.EqualTo(1));
            Assert.That(r.Trigger.Kind, Is.EqualTo(EventKinds.DeviceDisconnected));
            Assert.That(r.From, Is.EqualTo(FlightRecorder.Ms(failure.AddMinutes(-10))));
            Assert.That(r.To, Is.EqualTo(FlightRecorder.Ms(failure.AddMinutes(1))));
            Assert.That(r.Samples.First().T, Is.GreaterThanOrEqualTo(r.From));
            Assert.That(r.Guide.Last().T, Is.GreaterThan(FlightRecorder.Ms(failure)), "includes the minute after");
            Assert.That(r.Devices.Single().State, Is.EqualTo(DeviceStates.Disconnected));
            Assert.That(r.Subs, Is.Not.Empty);
            Assert.That(r.RigName, Is.EqualTo("Main rig"));
            Assert.That(recorder.IsArmed, Is.False);
        });
    }

    [Test]
    public void Failures_in_the_minute_after_are_folded_into_one_recording() {
        var recorder = new FlightRecorder();
        recorder.AddEvent(CameraLost(T0));
        recorder.AddEvent(Ev(T0.AddSeconds(5), EventKinds.SequenceItemFailed, Severity.Critical, "Take exposure failed", new() { ["item"] = "Take exposure" }));
        recorder.AddEvent(Ev(T0.AddSeconds(8), EventKinds.SequenceItemFailed, Severity.Critical, "Take exposure failed", new() { ["item"] = "Take exposure" }));
        var due = recorder.TakeDue(T0.AddMinutes(2), Context)!;
        Assert.That(due.Recording.Also.Select(a => a.Title), Is.EqualTo(new[] { "Take exposure failed", "Take exposure failed" }));
        Assert.That(recorder.Limiter.Count, Is.EqualTo(1));
    }

    [Test]
    public void At_most_five_a_night_and_repeats_are_skipped() {
        var recorder = new FlightRecorder();
        var at = T0;
        var made = 0;
        string[] devices = ["camera", "mount", "focuser", "filterWheel", "guider", "rotator", "dome"];
        foreach (var device in devices) {
            recorder.AddEvent(Ev(at, EventKinds.DeviceDisconnected, Severity.Critical, $"{device} disconnected", new() { ["device"] = device }));
            if (recorder.TakeDue(at.AddMinutes(2), Context) is not null) {
                made++;
            }
            // The same failure again within 30 min: a repeat.
            recorder.AddEvent(Ev(at.AddMinutes(10), EventKinds.DeviceDisconnected, Severity.Critical, $"{device} disconnected", new() { ["device"] = device }));
            Assert.That(recorder.TakeDue(at.AddMinutes(12), Context), Is.Null);
            at = at.AddMinutes(40);
        }
        Assert.That(made, Is.EqualTo(RecorderLimiter.MaxPerNight));
        Assert.That(recorder.Limiter.Skipped, Is.EqualTo(devices.Length + 2));
        // The next night starts again.
        var tomorrow = T0.AddDays(1);
        recorder.AddEvent(CameraLost(tomorrow));
        var next = recorder.TakeDue(tomorrow.AddMinutes(2), Context);
        Assert.That(next?.Slot, Is.EqualTo(1));
        Assert.That(next!.NightKey, Is.EqualTo("20261108"));
    }

    [Test]
    public void Night_key_runs_noon_to_noon_utc() {
        Assert.That(RecorderLimiter.NightOf(new DateTimeOffset(2026, 11, 8, 3, 0, 0, TimeSpan.Zero)), Is.EqualTo("20261107"));
        Assert.That(RecorderLimiter.NightOf(new DateTimeOffset(2026, 11, 7, 13, 0, 0, TimeSpan.Zero)), Is.EqualTo("20261107"));
        Assert.That(RecorderLimiter.NightOf(new DateTimeOffset(2026, 11, 7, 11, 0, 0, TimeSpan.Zero)), Is.EqualTo("20261106"));
    }

    [Test]
    public void Only_failures_trigger() {
        Assert.Multiple(() => {
            Assert.That(RecorderTriggers.Key(CameraLost(T0)), Is.EqualTo("device:camera"));
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.DeviceDisconnected, Severity.Info, "Camera disconnected", new() { ["device"] = "camera" })), Is.Null, "disconnecting by hand when idle");
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.SafetyChanged, Severity.Critical, "Unsafe", new() { ["isSafe"] = false })), Is.EqualTo("unsafe"));
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.SafetyChanged, Severity.Info, "Safe", new() { ["isSafe"] = true })), Is.Null);
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.AutofocusFinished, Severity.Warning, "Autofocus didn't report", new() { ["failed"] = true })), Is.EqualTo("autofocus"));
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.AutofocusFinished, Severity.Info, "Autofocus finished")), Is.Null);
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.MeridianFlipFinished, Severity.Critical, "Flip FAILED", new() { ["success"] = false })), Is.EqualTo("flip"));
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.SequenceItemFailed, Severity.Info, "Center failed, retrying", new() { ["item"] = "Center" })), Is.Null, "a retry isn't a failure yet");
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.SequenceItemFailed, Severity.Warning, "Center failed", new() { ["item"] = "Center" })), Is.EqualTo("item:Center"));
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.UserAlarm, Severity.Critical, "Alarm")), Is.Null, "phone instructions never count");
            Assert.That(RecorderTriggers.Key(new EventItem { Id = "x", Timestamp = T0, Kind = EventKinds.GuidingDegraded, Severity = Severity.Info, Title = "Recovered", IncidentPhase = "resolve" }), Is.Null);
            Assert.That(RecorderTriggers.Key(Ev(T0, EventKinds.Dithered, Severity.Info, "Dithered")), Is.Null);
        });
    }

    [Test]
    public void A_brief_star_loss_is_noted_a_long_one_is_a_failure() {
        var recorder = new FlightRecorder();
        recorder.StarLost(T0, 2);
        recorder.StarLost(T0.AddSeconds(3), 2);
        recorder.AddStar(T0.AddSeconds(5), 25, 9000);
        recorder.StarLost(T0.AddSeconds(20), 2);
        Assert.That(recorder.IsArmed, Is.False, "lost for a few seconds, then found again");
        recorder.StarLost(T0.AddSeconds(26), 1);
        recorder.StarLost(T0.AddSeconds(31), 1);
        Assert.That(recorder.IsArmed);
        var r = recorder.TakeDue(T0.AddMinutes(3), Context)!.Recording;
        Assert.That(r.Trigger.Kind, Is.EqualTo(RecorderKinds.StarLost));
        Assert.That(r.Trigger.T, Is.EqualTo(FlightRecorder.Ms(T0.AddSeconds(20))), "placed where the loss began");
        Assert.That(r.Events.Count(e => e.Kind == RecorderKinds.StarLost), Is.EqualTo(2));
    }

    // MARK: Headline

    [Test]
    public void Headline_blames_rising_clouds_for_a_lost_star() {
        var recorder = new FlightRecorder();
        // Clouds from 10% to 60% over 10 minutes; the star fades.
        Feed(recorder, T0, TimeSpan.FromMinutes(10), f => Snapshot(cloud: f < 0.6 ? 10 : 10 + (f - 0.6) / 0.4 * 50), snrFrom: 30, snrTo: 30);
        var lost = T0.AddMinutes(10).AddSeconds(5);
        recorder.StarLost(lost, 1);
        recorder.StarLost(lost.AddSeconds(12), 1);
        var r = recorder.TakeDue(lost.AddMinutes(2), Context)!.Recording;
        TestContext.Out.WriteLine(r.Headline);
        Assert.That(r.Headline, Does.StartWith("Guide star lost").And.Contain("after clouds rose to 60%"));
        Assert.That(r.Causes.Select(c => c.Text), Has.Some.Contains("Clouds rose"));
    }

    [Test]
    public void Headline_blames_a_usb_device_going_away_for_lost_kit() {
        var recorder = new FlightRecorder();
        Feed(recorder, T0, TimeSpan.FromMinutes(5));
        var at = T0.AddMinutes(5);
        recorder.AddUsb(at.AddSeconds(-40), UsbDevices.Describe(@"\\?\USB#VID_03C3&PID_120A#5&2b3f&0&3#{a5dcbf10-6530-11d2-901f-00c04fb951ed}")!, added: false);
        recorder.AddEvent(CameraLost(at));
        var r = recorder.TakeDue(at.AddMinutes(2), Context)!.Recording;
        Assert.That(r.Headline, Is.EqualTo("Camera disconnected 40 s after the ZWO USB device (03C3:120A) was unplugged or lost power"));
    }

    [Test]
    public void Headline_says_so_when_nothing_changed() {
        var recorder = new FlightRecorder();
        Feed(recorder, T0, TimeSpan.FromMinutes(10));
        var at = T0.AddMinutes(10);
        recorder.AddEvent(Ev(at, EventKinds.AutofocusFinished, Severity.Warning, "Autofocus didn't report a result", new() { ["failed"] = true }));
        var r = recorder.TakeDue(at.AddMinutes(2), Context)!.Recording;
        Assert.That(r.Headline, Does.StartWith("Autofocus failed"));
        // The EAF errors in the log are the only thing there: they're mentioned.
        Assert.That(r.Headline, Does.Contain("NINA logged"));
    }

    [Test]
    public void Headline_with_nothing_at_all() {
        var recorder = new FlightRecorder();
        recorder.AddEvent(Ev(T0, EventKinds.MeridianFlipFinished, Severity.Critical, "Meridian flip FAILED", new() { ["success"] = false }));
        var r = recorder.TakeDue(T0.AddMinutes(2), Context)!.Recording;
        Assert.That(r.Headline, Is.EqualTo("Meridian flip failed, with nothing unusual in the 10 minutes before"));
    }

    [Test]
    public void Headline_mentions_gusts_for_bad_guiding() {
        var recorder = new FlightRecorder();
        Feed(recorder, T0, TimeSpan.FromMinutes(10), f => Snapshot(gust: f > 0.8 ? 14 : 3, rms: f > 0.8 ? 2.4 : 0.7));
        var at = T0.AddMinutes(10).AddSeconds(30);
        recorder.AddEvent(new EventItem { Id = "g", Timestamp = at, Kind = EventKinds.GuidingDegraded, Severity = Severity.Warning, Title = "Guiding degraded", IncidentKey = "guiding", IncidentPhase = "open" });
        var r = recorder.TakeDue(at.AddMinutes(2), Context)!.Recording;
        Assert.That(r.Headline, Does.StartWith("Guiding went bad").And.Contain("after gusts reached 14 m/s"));
    }

    // MARK: Files

    [Test]
    public void Gzip_round_trip_keeps_every_track() {
        var recorder = new FlightRecorder();
        Feed(recorder, T0, TimeSpan.FromMinutes(12));
        recorder.AddEvent(CameraLost(T0.AddMinutes(11)));
        var r = recorder.TakeDue(T0.AddMinutes(13), Context)!.Recording;
        var back = RecordingCodec.Decode(RecordingCodec.Encode(r))!;
        Assert.Multiple(() => {
            Assert.That(back.Headline, Is.EqualTo(r.Headline));
            Assert.That(back.Guide, Is.EqualTo(r.Guide));
            Assert.That(back.Star, Is.EqualTo(r.Star));
            Assert.That(back.Samples.Count, Is.EqualTo(r.Samples.Count));
            Assert.That(back.Samples[3], Is.EqualTo(r.Samples[3]));
            Assert.That(back.Log[0].N, Is.EqualTo(r.Log[0].N));
        });
        Assert.That(RecordingCodec.Decode([1, 2, 3]), Is.Null);
    }

    [Test]
    public void Json_field_names_match_what_the_apps_read() {
        var recorder = new FlightRecorder();
        Feed(recorder, T0, TimeSpan.FromMinutes(1));
        recorder.AddUsb(T0.AddSeconds(30), "ZWO USB device (03C3:120A)", false);
        recorder.AddEvent(CameraLost(T0.AddSeconds(40)));
        var r = recorder.TakeDue(T0.AddMinutes(3), Context)!.Recording;
        var json = NmJson.Serialize(r);
        foreach (var name in new[] { "\"v\":1", "\"guideUnit\":\"arcsec\"", "\"trigger\":{", "\"headline\":", "\"causes\":", "\"samples\":[{\"t\":", "\"camTemp\":", "\"cloud\":", "\"gust\":", "\"safe\":true",
                     "\"guide\":[{\"t\":", "\"ra\":", "\"dec\":", "\"star\":[{\"t\":", "\"snr\":", "\"events\":[", "\"devices\":[", "\"state\":\"usbRemoved\"", "\"source\":\"usb\"", "\"subs\":[", "\"frameId\":", "\"log\":[", "\"n\":", "\"tLast\":", "\"crash\":false" }) {
            Assert.That(json, Does.Contain(name), name);
        }
        var (item, bytes) = RecordingUpload.Build(r, 2);
        var wire = NmJson.Serialize<IngestItem>(item);
        Assert.That(wire, Does.Contain("\"type\":\"recording\"").And.Contain("\"slot\":2").And.Contain("\"headline\":").And.Contain("\"triggerKind\":\"device.disconnected\""));
        Assert.That(item.Bytes, Is.EqualTo(bytes.Length));
    }

    [Test]
    public void Oversized_recordings_are_thinned_to_fit_the_upload_limit() {
        var recorder = new FlightRecorder(new RecorderOptions { GuideEvery = TimeSpan.Zero, MaxGuide = 50_000, MaxLog = 5000, Keep = TimeSpan.FromHours(2) });
        var random = new Random(1);
        for (var i = 0; i < 40_000; i++) {
            var at = T0.AddMilliseconds(i * 100);
            recorder.AddGuideStep(at, random.NextDouble(), random.NextDouble());
            if (i % 10 == 0) {
                recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(at), Level = "ERROR", Src = "A.cs", Msg = Guid.NewGuid().ToString() + new string('y', 200) + i });
            }
        }
        var big = recorder.Checkpoint(T0.AddMinutes(70), Context);
        Assert.That(RecordingCodec.Encode(big).Length, Is.GreaterThan(64 * 1024));
        var fitted = RecordingCodec.EncodeWithin(big, 64 * 1024);
        Assert.That(fitted.Length, Is.LessThanOrEqualTo(64 * 1024));
        Assert.That(RecordingCodec.Decode(fitted)!.Guide, Is.Not.Empty);
    }

    [Test]
    public void Crash_checkpoint_becomes_a_recording_on_the_next_start() {
        var folder = Path.Combine(TestContext.CurrentContext.WorkDirectory, "recorder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var file = new RecorderCheckpointFile(Path.Combine(folder, "recorder.json.gz"));
        var recorder = new FlightRecorder();
        Feed(recorder, T0, TimeSpan.FromMinutes(14), f => Snapshot(gust: f > 0.9 ? 16 : 4));
        file.Save(recorder.Checkpoint(T0.AddMinutes(14), Context));
        Assert.That(new FileInfo(file.Path).Length, Is.LessThan(64 * 1024));

        var leftover = file.TakeLeftover(DateTimeOffset.UtcNow, TimeSpan.FromHours(12));
        Assert.That(leftover, Is.Not.Null);
        Assert.That(File.Exists(file.Path), Is.False, "taken once");
        var late = new[] { new RecorderLogLine { T = FlightRecorder.Ms(T0.AddMinutes(14).AddSeconds(20)), Level = "ERROR", Src = "Camera.cs", Msg = "Access violation in camera driver" } };
        var crash = FlightRecorder.FromCrash(leftover!, late, "crash1");
        Assert.Multiple(() => {
            Assert.That(crash.Crash);
            Assert.That(crash.Trigger.Kind, Is.EqualTo(RecorderKinds.Crash));
            Assert.That(crash.Trigger.T, Is.EqualTo(late[0].T), "the last thing NINA wrote");
            Assert.That(crash.From, Is.EqualTo(crash.Trigger.T - 600_000));
            Assert.That(crash.Log.Select(l => l.Msg), Has.Member("Access violation in camera driver"));
            Assert.That(crash.Headline, Does.StartWith("NINA stopped unexpectedly"));
        });
        Assert.That(file.TakeLeftover(DateTimeOffset.UtcNow, TimeSpan.FromHours(12)), Is.Null);
    }

    // MARK: NINA log

    private const string Header = "----------------------------------------------------------------------\n--------------N.I.N.A. - Nighttime Imaging 'N' Astronomy--------------\nDATE|LEVEL|SOURCE|MEMBER|LINE|MESSAGE\n";

    [Test]
    public void Log_parser_keeps_warnings_and_errors_with_short_continuations() {
        var parser = new NinaLogParser();
        var zone = TimeZoneInfo.Utc;
        var lines = new[] {
            "2026-10-03T19:20:23.4347|INFO|Profile.cs|Load|12|Loaded profile",
            "2026-10-03T19:20:23.4347|ERROR|ProfileService.cs|Migrate|445|Failed to migrate profile C:\\x.profile due to ",
            "System.IO.IOException: The file is in use",
            "   at System.IO.File.Open()",
            "2026-10-03T19:20:26.9055|WARNING|LoggerExtensions.cs|SRWarning|20|[Session Reporter] Backend error 413",
            "2026-10-03T19:20:27.0000|DEBUG|X.cs|Y|1|noise",
        };
        var found = lines.Select(l => parser.Feed(l, zone)).Where(l => l is not null).Select(l => l!).ToList();
        Assert.That(found, Has.Count.EqualTo(2));
        Assert.That(found[0].Msg, Is.EqualTo("Failed to migrate profile x.profile due to System.IO.IOException: The file is in use"));
        Assert.That(found[0].Src, Is.EqualTo("ProfileService.cs"));
        Assert.That(found[0].T, Is.EqualTo(new DateTimeOffset(2026, 10, 3, 19, 20, 23, 434, TimeSpan.Zero).ToUnixTimeMilliseconds() + 0));
        Assert.That(found[1].Level, Is.EqualTo("WARNING"));
        Assert.That(NinaLogParser.ParseHeader("DATE|LEVEL|SOURCE|MEMBER|LINE|MESSAGE", zone), Is.Null);
        Assert.That(NinaLogParser.ParseHeader("--------------------------Version 3.2.0.9001--------------------------", zone), Is.Null);
    }

    [Test]
    public void Log_times_are_read_in_the_pc_time_zone() {
        var zone = TimeZoneInfo.CreateCustomTimeZone("CET", TimeSpan.FromHours(1), "CET", "CET");
        var parsed = NinaLogParser.ParseHeader("2026-11-07T23:30:00.0000|ERROR|A.cs|B|1|x", zone)!.Value;
        Assert.That(parsed.At.UtcDateTime, Is.EqualTo(new DateTime(2026, 11, 7, 22, 30, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void Log_tail_reads_only_new_lines_and_survives_partial_writes() {
        var folder = Path.Combine(TestContext.CurrentContext.WorkDirectory, "logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var pid = 14620;
        File.WriteAllText(Path.Combine(folder, "20261001-192023-3.2.0.9001.999-202610.log"), "old run\n");
        var path = Path.Combine(folder, $"20261003-192023-3.2.0.9001.{pid}-202610.log");
        File.WriteAllText(path, Header + "2026-10-03T19:20:23.4347|ERROR|A.cs|B|1|before we started\n");
        var tail = new NinaLogTail(folder, pid, TimeZoneInfo.Utc);
        var first = tail.ReadNew(T0);
        Assert.That(tail.File, Is.EqualTo(path));
        Assert.That(first.Select(l => l.Msg), Is.EqualTo(new[] { "before we started" }), "a small file is read from the start");

        Assert.That(tail.ReadNew(T0.AddSeconds(10)), Is.Empty, "nothing new");
        using (var w = new StreamWriter(path, append: true)) {
            w.Write("2026-10-03T19:21:00.0000|INFO|A.cs|B|1|fine\n2026-10-03T19:21:01.0000|ERROR|ASIFocuser.cs|B|1|EAF Communication error");
        }
        var partial = tail.ReadNew(T0.AddSeconds(20));
        using (var w = new StreamWriter(path, append: true)) {
            w.Write(" EAF_ERROR_CLOSED\n2026-10-03T19:21:02.0000|WARNING|C.cs|D|1|second\n");
        }
        var rest = tail.ReadNew(T0.AddSeconds(30));
        Assert.That(partial, Is.Empty, "a line still being written waits for its end");
        Assert.That(rest.Select(l => l.Msg), Is.EqualTo(new[] { "EAF Communication error EAF_ERROR_CLOSED", "second" }));

        // The crashed run's last words, from the end of the previous log.
        Assert.That(NinaLogTail.FindPrevious(folder, pid, DateTime.UtcNow.AddHours(-1)), Does.Contain(".999-"));
        Assert.That(NinaLogTail.ReadEnd(path, 4096, TimeZoneInfo.Utc).Select(l => l.Msg), Has.Member("second"));
    }

    [Test]
    public void Log_tail_skips_ahead_when_the_log_floods() {
        var folder = Path.Combine(TestContext.CurrentContext.WorkDirectory, "flood-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "20261003-192023-3.2.0.9001.1-202610.log");
        File.WriteAllText(path, Header);
        var tail = new NinaLogTail(folder, 1, TimeZoneInfo.Utc);
        tail.ReadNew(T0);
        var line = "2026-10-03T19:21:01.0000|ERROR|ASIFocuser.cs|B|1|EAF Communication error to get Position EAF_ERROR_CLOSED\n";
        File.AppendAllText(path, string.Concat(Enumerable.Repeat(line, 30_000)) + "2026-10-03T19:21:02.0000|ERROR|Z.cs|B|1|last\n");
        var watch = Stopwatch.StartNew();
        var read = tail.ReadNew(T0.AddSeconds(10));
        watch.Stop();
        TestContext.Out.WriteLine($"Read {read.Count} lines of a {new FileInfo(path).Length / 1024} KB burst in {watch.ElapsedMilliseconds} ms");
        Assert.That(read.Count, Is.LessThan(30_000).And.GreaterThan(1000));
        Assert.That(read[^1].Msg, Is.EqualTo("last"));
    }

    [Test]
    public void Real_nina_log_lines_parse() {
        // Lines as they appear in a real NINA 3.2 log (Oct 2026).
        var parser = new NinaLogParser();
        var real = new[] {
            "2026-10-03T19:20:26.9060|WARNING|LoggerExtensions.cs|SRWarning|20|[Session Reporter] Failed to add column ArchivedSession.DeviceId: SQLite Error 1: 'duplicate column name: DeviceId'.",
            "2026-10-04T01:12:09.1180|ERROR|ASIFilterWheel.cs|get_Position|120|EFW Communication error to get position EFW_ERROR_REMOVED",
            "2026-10-04T01:12:10.0000|INFO|X.cs|Y|1|z",
        };
        var found = real.Select(l => parser.Feed(l, TimeZoneInfo.Utc)).Where(l => l is not null).ToList();
        Assert.That(found.Select(l => l!.Src), Is.EqualTo(new[] { "LoggerExtensions.cs", "ASIFilterWheel.cs" }));
    }

    // MARK: Signals

    [Test]
    public void Usb_paths_name_the_vendor() {
        Assert.Multiple(() => {
            Assert.That(UsbDevices.Describe(@"\\?\USB#VID_03C3&PID_120A#5&2b3f&0&3#{a5dcbf10-6530-11d2-901f-00c04fb951ed}"), Is.EqualTo("ZWO USB device (03C3:120A)"));
            Assert.That(UsbDevices.Describe(@"\\?\USB#VID_0403&PID_6001#A10K1234#{a5dcbf10-6530-11d2-901f-00c04fb951ed}"), Is.EqualTo("FTDI serial adapter (0403:6001)"));
            Assert.That(UsbDevices.Describe(@"\\?\USB#VID_ABCD&PID_0001#x#{a5dcbf10}"), Is.EqualTo("USB device (ABCD:0001)"));
            Assert.That(UsbDevices.Describe("COM5"), Is.EqualTo("serial port COM5"));
            Assert.That(UsbDevices.Describe(@"\\?\STORAGE#Volume#x"), Is.Null);
        });
        var debounce = new UsbDevices.Debounce();
        Assert.That(debounce.IsNew("a", false, T0));
        Assert.That(debounce.IsNew("a", false, T0.AddSeconds(1)), Is.False);
        Assert.That(debounce.IsNew("a", true, T0.AddSeconds(1)));
        Assert.That(debounce.IsNew("a", false, T0.AddSeconds(4)));
    }

    [Test]
    public void Phd2_guide_steps_and_star_lost_are_read() {
        var step = Phd2Star.Read("{\"Event\":\"GuideStep\",\"Timestamp\":1762552800.5,\"Host\":\"PC\",\"Inst\":1,\"Frame\":12,\"RADistanceRaw\":0.3,\"SNR\":24.5,\"StarMass\":12000}", T0);
        var lost = Phd2Star.Read("{\"Event\":\"StarLost\",\"Timestamp\":1762552802.5,\"Frame\":13,\"SNR\":2.1,\"StarMass\":300,\"Status\":-1}", T0);
        Assert.That(step, Is.EqualTo(new Phd2StarSignal(DateTimeOffset.FromUnixTimeMilliseconds(1762552800500), false, 24.5, 12000)));
        Assert.That(lost!.Value.Lost);
        Assert.That(Phd2Star.Read("{\"Event\":\"SettleDone\",\"Status\":0}", T0), Is.Null);
        Assert.That(Phd2Star.Read("{\"Event\":\"GuideStep\",broken", T0), Is.Null);
    }

    /// <summary>
    /// The demo recording the apps use for their tests and screenshots (clouds roll in, the guide star fades and is
    /// lost). Set NM_RECORDER_FIXTURE to a path to write it there as plain JSON.
    /// </summary>
    public static Recording DemoRecording() {
        var recorder = new FlightRecorder();
        var start = new DateTimeOffset(2026, 11, 7, 23, 50, 0, TimeSpan.Zero);
        var random = new Random(7);
        for (var s = 0; s <= 11 * 60; s += 2) {
            var at = start.AddSeconds(s);
            var f = s / 600.0;
            var cloudy = Math.Clamp((f - 0.45) / 0.5, 0, 1);
            var lost = s >= 600 && s < 640;
            if (!lost) {
                var wobble = 0.35 + cloudy * 0.9;
                recorder.AddGuideStep(at, (random.NextDouble() - 0.5) * 2 * wobble, (random.NextDouble() - 0.5) * 2 * wobble * 0.8);
                recorder.AddStar(at, Math.Max(3, 32 - cloudy * 26 + random.NextDouble() * 3), 14000 - cloudy * 9000);
            } else {
                recorder.StarLost(at, 1.5);
            }
            if (s % 10 == 0) {
                recorder.AddSnapshot(Snapshot(rms: Math.Round(0.55 + cloudy * 0.9 + random.NextDouble() * 0.05, 2), cloud: Math.Round(8 + cloudy * 54), gust: Math.Round(3 + random.NextDouble() * 2 + cloudy * 2, 1), camTemp: -10 + (random.NextDouble() < 0.1 ? 0.1 : 0)), at);
            }
            if (s % 90 == 0 && s < 600) {
                recorder.AddEvent(Ev(at, EventKinds.Dithered, Severity.Info, "Dithered"));
            }
            if (s % 300 == 0 && s <= 600) {
                var verdict = s == 600 ? "reject" : "accept";
                recorder.AddSub(new RecorderSub { T = FlightRecorder.Ms(at), Type = "LIGHT", Target = "NGC 7000", Filter = "Ha", Exposure = 300, Hfr = s == 600 ? 3.4 : 2.1, Stars = s == 600 ? 210 : 1450, Rms = s == 600 ? 1.4 : 0.6, Verdict = verdict, FrameId = $"demo{s}" });
            }
        }
        recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(start.AddSeconds(512)), Level = "WARNING", Src = "PHD2Guider.cs", Msg = "PHD2 settle took longer than expected" });
        recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(start.AddSeconds(604)), Level = "ERROR", Src = "PHD2Guider.cs", Msg = "PHD2 error:timed-out waiting for guider to settle" });
        recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(start.AddSeconds(612)), Level = "ERROR", Src = "SequenceItem.cs", Msg = "Instruction Dither failed after 1 attempt. Error behavior is set to ContinueOnError. Continuing." });
        recorder.AddLog(new RecorderLogLine { T = FlightRecorder.Ms(start.AddSeconds(616)), Level = "ERROR", Src = "PHD2Guider.cs", Msg = "PHD2 error:timed-out waiting for guider to settle" });
        var due = recorder.TakeDue(start.AddMinutes(12), new RecordingContext("Esprit 100", "2.1.9.0", "3.2.0.9001", "demo-session"))!;
        return due.Recording with { Id = "demo-recording" };
    }

    [Test]
    public void Demo_recording_reads_well() {
        var demo = DemoRecording();
        TestContext.Out.WriteLine(demo.Headline);
        foreach (var cause in demo.Causes) {
            TestContext.Out.WriteLine($"  {DateTimeOffset.FromUnixTimeMilliseconds(cause.T):HH:mm:ss} {cause.Text}");
        }
        var gz = RecordingCodec.Encode(demo);
        TestContext.Out.WriteLine($"Demo: {demo.Samples.Count} samples, {demo.Guide.Count} guide steps, {demo.Star.Count} star readings, {demo.Log.Count} log lines; JSON {NmJson.Serialize(demo).Length / 1024} KB, gzip {gz.Length / 1024} KB");
        Assert.That(demo.Headline, Does.StartWith("Guide star lost").And.Contain("clouds rose to 62%"));
        Assert.That(gz.Length, Is.LessThan(48 * 1024));
        if (Environment.GetEnvironmentVariable("NM_RECORDER_FIXTURE") is { Length: > 0 } path) {
            File.WriteAllText(path, NmJson.Serialize(demo));
        }
    }

    [Test]
    public void Feeding_costs_microseconds() {
        var recorder = new FlightRecorder();
        var snapshot = Snapshot();
        var watch = Stopwatch.StartNew();
        const int N = 100_000;
        for (var i = 0; i < N; i++) {
            var at = T0.AddSeconds(i);
            recorder.AddGuideStep(at, 0.1, 0.2);
            recorder.AddSnapshot(snapshot, at);
        }
        watch.Stop();
        var perCall = watch.Elapsed.TotalMilliseconds * 1000 / (2 * N);
        TestContext.Out.WriteLine($"{perCall:0.00} µs per add");
        Assert.That(perCall, Is.LessThan(50));
    }
}

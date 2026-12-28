using NightManager.Core.Analysis;
using NightManager.Core.Sessions;

namespace NightManager.Core.Tests;

public class DecDriftRecorderTests {
    private static readonly DateTimeOffset T0 = new(2026, 11, 6, 21, 0, 0, TimeSpan.Zero);
    private const double Scale = 1.5;
    private const double Rate = 7.5;

    /// <summary>
    /// A simulated guider: the star drifts <paramref name="driftArcsecPerMin"/> in Dec; each 2 s step it measures the
    /// error and sends a pulse cancelling 70 % of it (signed, or as a bare length).
    /// </summary>
    private static List<DriftSegment> Guide(DecDriftRecorder recorder, double driftArcsecPerMin, TimeSpan length, bool signedPulses, double? rate = Rate, int startSecond = 0) {
        var segments = new List<DriftSegment>();
        var error = 0.0; // arcsec
        for (var s = startSecond; s < startSecond + length.TotalSeconds; s += 2) {
            var at = T0.AddSeconds(s);
            var pulseArcsec = -0.7 * error;
            var pulseMs = Math.Abs(pulseArcsec) / Rate * 1000;
            var context = new DriftContext(-1 + s / 3600.0, 40, 55, "east", rate, Scale);
            // NINA-style signed: positive pulse goes with positive error (the correction moves it back).
            var sent = signedPulses ? pulseMs * Math.Sign(error) : pulseMs;
            if (recorder.AddStep(at, error / Scale, sent, context) is { } done) segments.Add(done);
            error += pulseArcsec + driftArcsecPerMin / 30;
        }
        return segments;
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Recovers_the_uncorrected_drift_with_signed_or_bare_pulses(bool signed) {
        var recorder = new DecDriftRecorder();
        var segments = Guide(recorder, 0.8, TimeSpan.FromMinutes(25), signed);
        if (recorder.Break(T0.AddMinutes(26)) is { } last) segments.Add(last);
        Assert.That(segments, Has.Count.EqualTo(3)); // 10 + 10 + 5 minutes
        foreach (var segment in segments) {
            Assert.That(segment.Drift, Is.EqualTo(0.8).Within(0.03));
            Assert.That(segment.Pier, Is.EqualTo("east"));
        }
        Assert.That(segments[0].Ha, Is.EqualTo(-1 + 5 / 60.0).Within(0.01));
        Assert.That(recorder.RateAssumed, Is.False);
    }

    [Test]
    public void Negative_drift_and_an_assumed_guide_rate() {
        var recorder = new DecDriftRecorder();
        var segments = Guide(recorder, -0.5, TimeSpan.FromMinutes(11), signedPulses: false, rate: null);
        Assert.That(segments, Has.Count.EqualTo(1));
        // The simulated mount really guides at 7.5″/s; 7.52 is assumed: close enough.
        Assert.That(segments[0].Drift, Is.EqualTo(-0.5).Within(0.03));
        Assert.That(recorder.RateAssumed, Is.True);
    }

    [Test]
    public void Short_stretches_dithers_and_gaps_give_nothing() {
        var recorder = new DecDriftRecorder();
        Assert.That(Guide(recorder, 0.5, TimeSpan.FromMinutes(3), true), Is.Empty);
        Assert.That(recorder.Break(T0.AddMinutes(3)), Is.Null);
        // Steps while settling after the break are ignored.
        Assert.That(recorder.AddStep(T0.AddMinutes(3).AddSeconds(10), 0.1, 10, new DriftContext(0, 40, 50, "east", Rate, Scale)), Is.Null);
        // A dither-sized error ends the stretch too.
        var r2 = new DecDriftRecorder();
        Guide(r2, 0.5, TimeSpan.FromMinutes(5), true);
        Assert.That(r2.AddStep(T0.AddMinutes(5), 8, 0, new DriftContext(-1, 40, 55, "east", Rate, Scale)), Is.Not.Null);
    }

    [Test]
    public void A_flip_changes_the_pier_and_starts_a_new_stretch() {
        var recorder = new DecDriftRecorder();
        Guide(recorder, 0.5, TimeSpan.FromMinutes(6), true);
        var context = new DriftContext(-1 + 360 / 3600.0, 40, 55, "west", Rate, Scale);
        Assert.That(recorder.AddStep(T0.AddSeconds(362), 0, 0, context)?.Pier, Is.EqualTo("east"));
    }

    [Test]
    public void Session_totals_carry_the_drift_rows() {
        var tracker = new SessionTracker(null, newId: () => "S1");
        tracker.OnSequenceStarted(T0);
        var segment = new DriftSegment { At = T0, Min = 10, Ha = 0.5, Steps = 300, Drift = 0.3, Pier = "east" };
        for (var i = 0; i < SessionTracker.MaxDriftSegments + 5; i++) tracker.AddDriftSegment(segment, 52.4, 7.5, false);
        var ended = tracker.Tick(T0.AddHours(30), null);
        var totals = ended.OfType<NightManager.Core.Contracts.SessionItem>().Single().Totals;
        Assert.That(totals.PolarDrift!.Segments, Has.Count.EqualTo(SessionTracker.MaxDriftSegments));
        Assert.That(totals.PolarDrift.Latitude, Is.EqualTo(52.4));
        var json = NightManager.Core.Json.NmJson.Serialize(totals);
        Assert.That(json, Does.Contain("\"polarDrift\":{\"version\":1"));
        Assert.That(json, Does.Contain("\"drift\":0.3"));
    }

    [Test]
    public void A_stretch_carries_how_far_the_mounts_declination_moved() {
        // The mount follows the star: its own declination creeps north by 0.8″ a minute while guiding corrects.
        var recorder = new DecDriftRecorder();
        DriftSegment? done = null;
        for (var s = 0; s <= 12 * 60 && done is null; s += 2) {
            var context = new DriftContext(-1 + s / 3600.0, 40 + 0.8 / 60 * s / 3600, 55, "east", Rate, Scale);
            done = recorder.AddStep(T0.AddSeconds(s), 0.1 / Scale, 20, context);
        }
        Assert.That(done, Is.Not.Null);
        Assert.That(done!.DecMove, Is.EqualTo(8).Within(0.3), "ten minutes at 0.8″ a minute");
        // A mount that reports no declination: no figure, and the stretch still counts.
        recorder = new DecDriftRecorder();
        done = null;
        for (var s = 0; s <= 12 * 60 && done is null; s += 2) {
            done = recorder.AddStep(T0.AddSeconds(s), 0.1 / Scale, 20, new DriftContext(-1 + s / 3600.0, null, 55, "east", Rate, Scale));
        }
        Assert.That(done!.DecMove, Is.Null);
    }

    [Test]
    public void Polar_alignment_runs_are_heard_as_first_and_last_readings() {
        var log = new PolarAlignmentLog();
        var t = T0;
        Assert.That(log.Note(t, null, null, null), Is.False);
        log.Note(t, -9.5, 3.1, 10.0);
        log.Note(t.AddSeconds(40), -4.0, 2.0, 4.5);
        log.Note(t.AddMinutes(3), -0.4, 0.3, 0.5);
        // Twenty minutes on: another run.
        log.Note(t.AddMinutes(25), 0.6, 0.2, null);
        Assert.That(log.Runs, Has.Count.EqualTo(2));
        var first = log.Runs[0];
        Assert.Multiple(() => {
            Assert.That(first.Readings, Is.EqualTo(3));
            Assert.That(first.FirstTotal, Is.EqualTo(10.0));
            Assert.That(first.FirstAlt, Is.EqualTo(-9.5));
            Assert.That(first.LastTotal, Is.EqualTo(0.5));
            Assert.That(first.LastAt, Is.EqualTo(t.AddMinutes(3)));
            Assert.That(log.Runs[1].FirstTotal, Is.EqualTo(Math.Sqrt(0.36 + 0.04)).Within(0.01));
            // A night that began two hours later carries both; one a day later carries none.
            Assert.That(log.For(t.AddHours(2)), Has.Count.EqualTo(2));
            Assert.That(log.For(t.AddHours(30)), Is.Empty);
        });
    }
}

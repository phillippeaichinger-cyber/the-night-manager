using NightManager.Core.Analysis;

namespace NightManager.Core.Tests;

public class GuidingMonitorTests {
    private static readonly DateTimeOffset T0 = new(2026, 10, 12, 20, 0, 0, TimeSpan.Zero);

    [Test]
    public void Computes_rms_and_peaks_in_arcseconds() {
        // Rig B's guide camera: 0.8251″/px.
        var monitor = new GuidingMonitor { PixelScale = 0.8251 };
        double[] ra = [0.5, -0.5, 0.5, -0.5];
        double[] dec = [0.3, -0.3, 0.3, -0.3];
        for (var i = 0; i < ra.Length; i++) {
            monitor.AddStep(ra[i], dec[i], T0.AddSeconds(i * 2));
        }

        var stats = monitor.Current(T0.AddSeconds(8))!;
        Assert.Multiple(() => {
            Assert.That(stats.RmsRa, Is.EqualTo(0.413).Within(0.001), "mean 0: the same as before");
            Assert.That(stats.RmsDec, Is.EqualTo(0.248).Within(0.001));
            Assert.That(stats.RmsTotal, Is.EqualTo(Math.Sqrt(0.41255 * 0.41255 + 0.24753 * 0.24753)).Within(0.002));
            Assert.That(stats.PeakRa, Is.EqualTo(0.413).Within(0.001));
            Assert.That(stats.Steps, Is.EqualTo(4));
        });
    }

    [Test]
    public void Only_the_last_history_size_steps_count_and_stale_guiding_reads_as_none() {
        var monitor = new GuidingMonitor(historySize: 10) { PixelScale = 1 };
        monitor.AddStep(5, 5, T0);              // a bad step, pushed out by the next ten
        for (var i = 1; i <= 10; i++) {
            monitor.AddStep(i % 2 == 0 ? 0.2 : -0.2, i % 2 == 0 ? 0.1 : -0.1, T0.AddSeconds(i * 2));
        }

        var stats = monitor.Current(T0.AddSeconds(20))!;
        Assert.Multiple(() => {
            Assert.That(stats.RmsRa, Is.EqualTo(0.2).Within(0.001), "the old step fell out of the window");
            Assert.That(stats.Steps, Is.EqualTo(10));
            Assert.That(stats.Window, Is.EqualTo(10));
        });
        Assert.That(monitor.Current(T0.AddMinutes(10)), Is.Null, "no corrections for minutes: not guiding");
    }

    [Test]
    public void A_star_sitting_off_the_lock_point_is_not_bad_guiding() {
        // Dec drifting/backlash: every step 0.5 px north, steady. PHD2 and NINA take the mean out: RMS 0.
        var monitor = new GuidingMonitor { PixelScale = 1 };
        for (var i = 0; i < 20; i++) {
            monitor.AddStep(i % 2 == 0 ? 0.3 : -0.3, 0.5, T0.AddSeconds(i * 2));
        }

        var stats = monitor.Current(T0.AddSeconds(40))!;
        Assert.Multiple(() => {
            Assert.That(stats.RmsDec, Is.EqualTo(0).Within(0.001));
            Assert.That(stats.RmsRa, Is.EqualTo(0.3).Within(0.001));
            Assert.That(stats.PeakDec, Is.EqualTo(0.5).Within(0.001));
        });
    }

    [Test]
    public void Steps_during_a_dither_until_settled_are_left_out() {
        var monitor = new GuidingMonitor { PixelScale = 1 };
        for (var i = 0; i < 10; i++) {
            monitor.AddStep(i % 2 == 0 ? 0.2 : -0.2, 0, T0.AddSeconds(i * 2));
        }
        monitor.DitherStarted(T0.AddSeconds(20));
        monitor.AddStep(4, 3, T0.AddSeconds(22)); // the dither's big corrections
        monitor.AddStep(-2, 1, T0.AddSeconds(24));
        Assert.That(monitor.IsDithering(T0.AddSeconds(24)), Is.True);
        monitor.Settled(T0.AddSeconds(26));
        monitor.AddStep(0.2, 0, T0.AddSeconds(28));

        var stats = monitor.Current(T0.AddSeconds(28))!;
        Assert.That(stats.Steps, Is.EqualTo(11));
        Assert.That(stats.RmsRa, Is.LessThan(0.25));
    }

    [Test]
    public void A_settle_reported_afterwards_removes_the_dither_steps() {
        // Not PHD2 (or its "settle begin" was missed): the settle's start comes with its end.
        var monitor = new GuidingMonitor { PixelScale = 1 };
        monitor.AddStep(0.2, 0, T0);
        monitor.AddStep(-0.2, 0, T0.AddSeconds(2));
        monitor.AddStep(5, 5, T0.AddSeconds(4));
        monitor.AddStep(-3, 2, T0.AddSeconds(6));
        monitor.Settled(T0.AddSeconds(7), since: T0.AddSeconds(4));
        monitor.AddStep(0.2, 0, T0.AddSeconds(8));

        Assert.That(monitor.Current(T0.AddSeconds(8))!.Steps, Is.EqualTo(3));
    }

    [Test]
    public void A_dither_that_never_settles_stops_pausing() {
        var monitor = new GuidingMonitor { PixelScale = 1 };
        monitor.DitherStarted(T0);
        monitor.AddStep(1, 1, T0.AddMinutes(4));
        monitor.AddStep(-1, -1, T0.AddMinutes(4).AddSeconds(2));
        Assert.That(monitor.Current(T0.AddMinutes(4).AddSeconds(2)), Is.Not.Null);
    }

    [Test]
    public void Needs_a_pixel_scale_and_resets_when_guiding_stops() {
        var monitor = new GuidingMonitor();
        monitor.AddStep(1, 1, T0);
        monitor.AddStep(1, 1, T0.AddSeconds(2));
        Assert.That(monitor.Current(T0.AddSeconds(2)), Is.Null, "no scale yet: don't report pixels as arcseconds");

        monitor.PixelScale = 1.2;
        Assert.That(monitor.Current(T0.AddSeconds(2)), Is.Not.Null);
        monitor.Reset();
        Assert.That(monitor.Current(T0.AddSeconds(2)), Is.Null);
    }
}

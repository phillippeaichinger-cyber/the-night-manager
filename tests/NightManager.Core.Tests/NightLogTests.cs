using System.Text.Json.Nodes;
using NightManager.Core.Live;

namespace NightManager.Core.Tests;

public class NightLogTests {
    // 20:00:00 UTC: a block boundary.
    private static readonly DateTimeOffset T0 = new(2026, 11, 11, 20, 0, 0, TimeSpan.Zero);

    private static NightLog Filled(string? folder = null, int minutes = 25) {
        var log = new NightLog(folder);
        for (var s = 0; s < minutes * 60; s += 2) {
            log.Add(new LiveGuideStep(T0.AddSeconds(s), 0.3, -0.2, 120, -40));
        }
        return log;
    }

    [Test]
    public void Nothing_is_sent_until_the_clouds_blocks_are_known() {
        var log = Filled();
        Assert.That(log.DueBlocks(T0.AddMinutes(25), "arcsec"), Is.Null);
    }

    [Test]
    public void Only_finished_blocks_go_and_each_only_once() {
        var log = Filled();
        log.CloudHas([]);
        var now = T0.AddMinutes(25);

        var update = log.DueBlocks(now, "arcsec")!;
        Assert.That(update.Select(k => k.Key), Is.EqualTo(new[] { $"{T0.ToUnixTimeMilliseconds()}", $"{T0.AddMinutes(10).ToUnixTimeMilliseconds()}" }),
            "20:00 and 20:10 are finished; 20:20 is still going");
        var first = update[$"{T0.ToUnixTimeMilliseconds()}"]!;
        Assert.That(first["s"]!.AsArray(), Has.Count.EqualTo(300));
        Assert.That(first["s"]![0]!.ToJsonString(), Is.EqualTo($"[{T0.ToUnixTimeMilliseconds()},0.3,-0.2,120,-40]"));
        Assert.That(first["u"]!.GetValue<string>(), Is.EqualTo("arcsec"));

        log.Sent(update);
        Assert.That(log.DueBlocks(now, "arcsec"), Is.Null, "sent: not again");
    }

    [Test]
    public void Blocks_the_cloud_already_holds_are_skipped_and_old_ones_removed() {
        var log = Filled();
        var old = T0.AddHours(-40).ToUnixTimeMilliseconds();
        log.CloudHas([$"{T0.ToUnixTimeMilliseconds()}", $"{old}"]);

        var update = log.DueBlocks(T0.AddMinutes(25), "arcsec")!;
        Assert.Multiple(() => {
            Assert.That(update.ContainsKey($"{T0.ToUnixTimeMilliseconds()}"), Is.False);
            Assert.That(update.ContainsKey($"{T0.AddMinutes(10).ToUnixTimeMilliseconds()}"), Is.True);
            Assert.That(update.ContainsKey($"{old}"), Is.True);
            Assert.That(update[$"{old}"], Is.Null, "older than a day and a half: removed");
        });
    }

    [Test]
    public void Dithers_travel_with_their_block() {
        var log = Filled();
        log.Dithered(T0.AddMinutes(4), T0.AddMinutes(4).AddSeconds(20));
        log.CloudHas([]);
        var block = log.DueBlocks(T0.AddMinutes(25), "arcsec")![$"{T0.ToUnixTimeMilliseconds()}"]!;
        Assert.That(block["d"]!.ToJsonString(), Is.EqualTo($"[[{T0.AddMinutes(4).ToUnixTimeMilliseconds()},{T0.AddMinutes(4).AddSeconds(20).ToUnixTimeMilliseconds()}]]"));
    }

    [Test]
    public void Recent_dithers_are_the_ones_that_ended_in_the_last_fifteen_minutes() {
        var log = Filled();
        var now = T0.AddMinutes(25);
        (DateTimeOffset From, DateTimeOffset To) P(double fromMin, double toMin) => (T0.AddMinutes(fromMin), T0.AddMinutes(toMin));
        var tooOld = P(9, 9.9);            // ended just over 15 minutes ago
        var straddles = P(9.5, 10.5);      // began before the window, ended inside it
        var onTheEdge = P(9.8, 10);        // ended exactly 15 minutes ago: still in
        var middle = P(18, 18.3);
        var justNow = P(24.8, 25);         // ended this instant
        var ahead = P(25.1, 25.4);         // a clock ahead of ours: not yet
        // Out of order on purpose (after a restart the loaded ones sit in front of tonight's).
        foreach (var (from, to) in new[] { middle, tooOld, justNow, ahead, onTheEdge, straddles }) {
            log.Dithered(from, to);
        }
        (long, long) Ms((DateTimeOffset From, DateTimeOffset To) p) => (p.From.ToUnixTimeMilliseconds(), p.To.ToUnixTimeMilliseconds());

        Assert.Multiple(() => {
            Assert.That(log.RecentDithers(now), Is.EqualTo(new[] { Ms(onTheEdge), Ms(straddles), Ms(middle), Ms(justNow) }), "oldest first");
            Assert.That(log.RecentDithers(now, max: 2), Is.EqualTo(new[] { Ms(middle), Ms(justNow) }), "the newest are kept");
            Assert.That(log.RecentDithers(now, TimeSpan.FromMinutes(5)), Is.EqualTo(new[] { Ms(justNow) }));
            Assert.That(log.RecentDithers(now, max: 0), Is.Empty);
            Assert.That(new NightLog(null).RecentDithers(now), Is.Empty);
        });

        // The same values the night block carries in "d".
        log.CloudHas([]);
        var block = log.DueBlocks(now, "arcsec")![$"{T0.AddMinutes(10).ToUnixTimeMilliseconds()}"]!;
        var inBlock = block["d"]!.AsArray().Select(d => (d![0]!.GetValue<long>(), d[1]!.GetValue<long>())).ToList();
        Assert.That(inBlock, Is.SupersetOf(new[] { Ms(straddles), Ms(middle) }));
    }

    [Test]
    public void Recent_gives_the_last_fifteen_minutes() {
        var log = Filled();
        var recent = log.Recent(T0.AddMinutes(25), TimeSpan.FromMinutes(15));
        Assert.That(recent, Has.Count.EqualTo(450));
        Assert.That(recent[0]![0]!.GetValue<long>(), Is.EqualTo(T0.AddMinutes(10).ToUnixTimeMilliseconds()));
        Assert.That(log.Recent(T0.AddMinutes(25), TimeSpan.FromMinutes(15), max: 100), Has.Count.EqualTo(100));
    }

    [Test]
    public void A_restart_reads_the_night_back_from_disk() {
        var folder = Path.Combine(Path.GetTempPath(), "nm-nightlog-" + Guid.NewGuid().ToString("N"));
        try {
            var log = Filled(folder);
            log.Dithered(T0.AddMinutes(4), T0.AddMinutes(5));
            log.Flush(T0.AddMinutes(25));

            var again = new NightLog(folder);
            again.Load(T0.AddMinutes(26));
            Assert.That(again.Count, Is.EqualTo(log.Count));
            again.CloudHas([]);
            var block = again.DueBlocks(T0.AddMinutes(26), "arcsec")![$"{T0.ToUnixTimeMilliseconds()}"]!;
            Assert.That(block["d"], Is.Not.Null);
        } finally {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Test]
    public void A_very_busy_block_is_thinned_to_the_limit() {
        var log = new NightLog(null);
        for (var ms = 0; ms < 600_000; ms += 250) {
            log.Add(new LiveGuideStep(T0.AddMilliseconds(ms), 0.1, 0.1));
        }
        log.CloudHas([]);
        var block = log.DueBlocks(T0.AddMinutes(11), "px")![$"{T0.ToUnixTimeMilliseconds()}"]!;
        Assert.That(block["s"]!.AsArray(), Has.Count.LessThanOrEqualTo(NightLog.MaxBlockSteps));
    }

    [Test]
    public void Minute_readings_travel_with_their_block_and_survive_a_restart() {
        var folder = Path.Combine(Path.GetTempPath(), "nm-nightlog-" + Guid.NewGuid().ToString("N"));
        try {
            var log = Filled(folder);
            log.AddSample(T0.AddMinutes(1), new JsonObject { ["cameraTemp"] = -10.1, ["guidingRms"] = 0.62 });
            log.AddSample(T0.AddMinutes(1).AddSeconds(20), new JsonObject { ["cameraTemp"] = -9 }); // same minute: ignored
            log.AddSample(T0.AddMinutes(2), new JsonObject { ["cameraTemp"] = -10.0 });
            log.Flush(T0.AddMinutes(25));

            var again = new NightLog(folder);
            again.Load(T0.AddMinutes(26));
            again.CloudHas([]);
            var m = again.DueBlocks(T0.AddMinutes(26), "arcsec")![$"{T0.ToUnixTimeMilliseconds()}"]!["m"]!.AsArray();
            Assert.That(m, Has.Count.EqualTo(2));
            Assert.That(m[0]!["t"]!.GetValue<long>(), Is.EqualTo(T0.AddMinutes(1).ToUnixTimeMilliseconds()));
            Assert.That(m[0]!["guidingRms"]!.GetValue<double>(), Is.EqualTo(0.62));
        } finally {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Test]
    public void The_archive_holds_the_whole_night_as_gzip_json() {
        var log = Filled(minutes: 25);
        log.AddSample(T0.AddMinutes(3), new JsonObject { ["humidity"] = 80 });
        var night = NightLog.NightOf(T0.ToUnixTimeMilliseconds());
        Assert.That(night, Is.EqualTo("20261111"));

        var archive = log.Archive(night, "R1", "arcsec")!.Value;
        using var gzip = new System.IO.Compression.GZipStream(new MemoryStream(archive.Bytes), System.IO.Compression.CompressionMode.Decompress);
        var root = JsonNode.Parse(gzip)!;
        Assert.Multiple(() => {
            Assert.That(root["night"]!.GetValue<string>(), Is.EqualTo("20261111"));
            Assert.That(root["rig"]!.GetValue<string>(), Is.EqualTo("R1"));
            Assert.That(root["blocks"]!.AsObject(), Has.Count.EqualTo(3), "unfinished blocks count too: the night is over");
            Assert.That(archive.Steps, Is.EqualTo(750));
            Assert.That(root["blocks"]![$"{T0.ToUnixTimeMilliseconds()}"]!["m"]!.AsArray(), Has.Count.EqualTo(1));
        });
        Assert.That(log.Archive("20261120", "R1", "arcsec"), Is.Null, "a night with no guiding");
    }

    [Test]
    public void A_long_catch_up_goes_a_few_blocks_at_a_time_oldest_first() {
        var log = Filled(minutes: 120); // twelve blocks, eleven finished at 22:00:30
        log.CloudHas([]);
        var now = T0.AddMinutes(120).AddSeconds(30);
        var first = log.DueBlocks(now, "arcsec")!;
        Assert.That(first.Select(k => k.Key), Is.EqualTo(Enumerable.Range(0, NightLog.MaxBlocksPerSend)
            .Select(b => $"{T0.AddMinutes(10 * b).ToUnixTimeMilliseconds()}")));
        Assert.That(first[$"{T0.ToUnixTimeMilliseconds()}"]!["s"]!.AsArray(), Has.Count.EqualTo(300));
        log.Sent(first);

        var second = log.DueBlocks(now, "arcsec")!;
        Assert.That(second.Select(k => k.Key), Is.EqualTo(Enumerable.Range(6, 6)
            .Select(b => $"{T0.AddMinutes(10 * b).ToUnixTimeMilliseconds()}")), "the rest, still oldest first (22:00 is unfinished)");
        log.Sent(second);
        Assert.That(log.DueBlocks(now, "arcsec"), Is.Null);
    }

    [Test]
    public void A_full_log_is_trimmed_in_chunks_never_below_the_limit() {
        var log = new NightLog(null);
        for (var i = 0; i < NightLog.MaxSteps + 6000; i++) {
            log.Add(new LiveGuideStep(T0.AddMilliseconds(i * 100), 0.1, 0.1));
        }
        Assert.That(log.Count, Is.InRange(NightLog.MaxSteps, NightLog.MaxSteps + 5000));
        Assert.That(log.LastStepAt, Is.EqualTo(T0.AddMilliseconds((NightLog.MaxSteps + 5999) * 100)), "the newest kept");
    }
}

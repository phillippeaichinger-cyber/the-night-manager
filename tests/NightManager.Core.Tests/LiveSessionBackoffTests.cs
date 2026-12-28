using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Live;

namespace NightManager.Core.Tests;

public class LiveSessionBackoffTests {
    private static readonly DateTimeOffset Start = new(2026, 12, 11, 22, 16, 0, TimeSpan.Zero);

    [Test]
    public void Refusals_wait_30_s_doubling_to_15_minutes_and_a_session_starts_again() {
        var backoff = new LiveSessionBackoff(() => 0);
        var waits = Enumerable.Range(0, 7).Select(_ => backoff.Refused(Start, null).TotalSeconds).ToList();
        Assert.That(waits, Is.EqualTo(new double[] { 30, 60, 120, 240, 480, 900, 900 }));
        Assert.That(backoff.NotBefore, Is.EqualTo(Start.AddSeconds(900)));
        Assert.That(backoff.MayAsk(Start.AddSeconds(899)), Is.False);
        Assert.That(backoff.MayAsk(Start.AddSeconds(900)), Is.True);

        backoff.Succeeded();
        Assert.That(backoff.MayAsk(Start), Is.True);
        Assert.That(backoff.Refusing, Is.False);
        Assert.That(backoff.Refused(Start, null), Is.EqualTo(TimeSpan.FromSeconds(30)));
    }

    [Test]
    public void Jitter_only_adds_up_to_a_quarter() {
        var high = new LiveSessionBackoff(() => 0.999999);
        var first = high.Refused(Start, null);
        Assert.That(first, Is.GreaterThan(TimeSpan.FromSeconds(37)).And.LessThan(TimeSpan.FromSeconds(37.5)));
        for (var i = 0; i < 10; i++) high.Refused(Start, null);
        Assert.That(high.Refused(Start, null), Is.LessThan(TimeSpan.FromMinutes(18.75)));
    }

    [Test]
    public void Retry_after_is_honoured_up_to_an_hour() {
        var backoff = new LiveSessionBackoff(() => 0);
        Assert.That(backoff.Refused(Start, TimeSpan.FromMinutes(10)), Is.EqualTo(TimeSpan.FromMinutes(10)));
        Assert.That(backoff.Refused(Start, TimeSpan.FromHours(5)), Is.EqualTo(TimeSpan.FromHours(1)));
        Assert.That(backoff.Refused(Start, TimeSpan.Zero), Is.EqualTo(TimeSpan.FromSeconds(30)), "a Retry-After of nothing (or in the past) uses the backoff");
    }

    [Test]
    public void Retry_after_gets_up_to_30_s_more_at_random_never_less() {
        Assert.That(new LiveSessionBackoff(() => 0).Refused(Start, TimeSpan.FromSeconds(3595)), Is.EqualTo(TimeSpan.FromSeconds(3595)));
        Assert.That(new LiveSessionBackoff(() => 0.5).Refused(Start, TimeSpan.FromSeconds(3595)), Is.EqualTo(TimeSpan.FromSeconds(3610)));
        Assert.That(new LiveSessionBackoff(() => 1).Refused(Start, TimeSpan.FromSeconds(3595)), Is.EqualTo(TimeSpan.FromSeconds(3625)));
        var top = new LiveSessionBackoff(() => 0.999999);
        Assert.That(top.Refused(Start, TimeSpan.FromHours(5)), Is.GreaterThan(TimeSpan.FromHours(1)).And.LessThan(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(30)),
            "the hour's cap applies to the server's value; the spread comes on top");
        var wait = top.Refused(Start, TimeSpan.FromSeconds(1));
        Assert.That(wait, Is.GreaterThan(TimeSpan.FromSeconds(30)).And.LessThan(TimeSpan.FromSeconds(31)));
        Assert.That(top.NotBefore, Is.EqualTo(Start + wait), "the lane waits exactly what Refused returns");
    }

    [Test]
    public async Task The_lane_never_asks_before_the_servers_retry_after_and_logs_the_real_time() {
        var time = new FakeTimeProvider(Start);
        var asked = 0;
        var log = new HubLinkTests.RecordingLog();
        using var link = new LiveLink(_ => { asked++; return Task.FromResult(new LiveSessionAnswer(null, 429, TimeSpan.FromSeconds(3595))); },
            log, new LiveSessionRetryTests.SignInOnly(), time, new LiveSessionBackoff(() => 1));
        LiveSessionRetryTests.Place(link);

        await Publish(link);
        time.Advance(TimeSpan.FromSeconds(3624));
        await Publish(link);
        Assert.That(asked, Is.EqualTo(1), "not before 3595 s plus the spread drawn (30 s here)");
        time.Advance(TimeSpan.FromSeconds(1));
        await Publish(link);
        Assert.That(asked, Is.EqualTo(2));
        Assert.That(log.Lines.Single(l => l.Level == "Info").Message, Does.Contain("Trying again in 61 min, at 23:16 UTC"));
    }

    [Test]
    public void Other_failures_keep_the_streams_pace() {
        var backoff = new LiveSessionBackoff(() => 0);
        var waits = Enumerable.Range(0, 8).Select(_ => backoff.Failed(Start).TotalSeconds).ToList();
        Assert.That(waits, Is.EqualTo(new double[] { 2, 4, 8, 16, 32, 64, 120, 120 }));
        Assert.That(backoff.Refusing, Is.False);
    }

    private sealed class Server {
        public readonly List<DateTimeOffset> Asked = [];
        public Func<int, LiveSessionAnswer> Answer = _ => new LiveSessionAnswer(null, 429);
    }

    private static (LiveLink Link, Server Server, FakeTimeProvider Time, HubLinkTests.RecordingLog Log) Lane() {
        var time = new FakeTimeProvider(Start);
        var server = new Server();
        var log = new HubLinkTests.RecordingLog();
        var link = new LiveLink(_ => {
            server.Asked.Add(time.GetUtcNow());
            return Task.FromResult(server.Answer(server.Asked.Count));
        }, log, new LiveSessionRetryTests.SignInOnly(), time, new LiveSessionBackoff(() => 0));
        LiveSessionRetryTests.Place(link);
        return (link, server, time, log);
    }

    private static Task<bool> Publish(LiveLink link) => link.PublishAsync(new JsonObject { ["t"] = 1 }, CancellationToken.None);

    [Test]
    public async Task After_a_refusal_the_lane_waits_before_asking_again() {
        var (link, server, time, _) = Lane();
        using var owned = link;

        Assert.That(await Publish(link), Is.False);
        Assert.That(await link.NightKeysAsync(CancellationToken.None), Is.Null);
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.That(await Publish(link), Is.False);
        Assert.That(server.Asked, Has.Count.EqualTo(1), "nothing more for 30 s, whoever asks");

        time.Advance(TimeSpan.FromSeconds(1));
        await Publish(link);
        Assert.That(server.Asked, Has.Count.EqualTo(2));
        time.Advance(TimeSpan.FromSeconds(59));
        await Publish(link);
        Assert.That(server.Asked, Has.Count.EqualTo(2), "refused again: the wait doubled to 60 s");

        server.Answer = _ => new LiveSessionAnswer(new LiveSession { CustomToken = "custom", DatabaseUrl = "https://db.example.firebasedatabase.app", ApiKey = "key" }, 200);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await Publish(link), Is.True, "a session arrives once the wait is over");
        Assert.That(server.Asked, Has.Count.EqualTo(3));
        Assert.That(server.Asked[1] - server.Asked[0], Is.EqualTo(TimeSpan.FromSeconds(30)));
        Assert.That(server.Asked[2] - server.Asked[1], Is.EqualTo(TimeSpan.FromSeconds(60)));
    }

    [Test]
    public async Task The_servers_retry_after_is_honoured() {
        var (link, server, time, _) = Lane();
        using var owned = link;
        server.Answer = n => n == 1 ? new LiveSessionAnswer(null, 429, TimeSpan.FromMinutes(10)) : new LiveSessionAnswer(null, 429);

        await Publish(link);
        time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        await Publish(link);
        Assert.That(server.Asked, Has.Count.EqualTo(1));
        time.Advance(TimeSpan.FromSeconds(1));
        await Publish(link);
        Assert.That(server.Asked, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task A_refusal_is_logged_once_with_when_it_tries_again() {
        var (link, server, time, log) = Lane();
        using var owned = link;

        await Publish(link);
        time.Advance(TimeSpan.FromSeconds(30));
        await Publish(link);
        Assert.That(server.Asked, Has.Count.EqualTo(2));

        var shown = log.Lines.Where(l => l.Level is "Info" or "Warning" or "Error").ToList();
        Assert.That(shown, Has.Count.EqualTo(1), string.Join("\n", log.Lines));
        Assert.That(shown[0].Message, Does.Contain("refused a new session").And.Contain("Trying again in 30 s, at 22:16 UTC"));
        Assert.That(log.Lines.Count(l => l.Level == "Debug" && l.Message.Contains("Trying again in 1 min")), Is.EqualTo(1), "the second refusal only in the debug log");

        server.Answer = _ => new LiveSessionAnswer(new LiveSession { CustomToken = "custom", DatabaseUrl = "https://db.example.firebasedatabase.app", ApiKey = "key" }, 200);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.That(await Publish(link), Is.True);
        Assert.That(log.Lines.Count(l => l.Level == "Info" && l.Message.Contains("accepted the session again")), Is.EqualTo(1));
    }

    [Test]
    public async Task A_server_error_waits_too_but_at_the_streams_pace() {
        var (link, server, time, log) = Lane();
        using var owned = link;
        server.Answer = _ => new LiveSessionAnswer(null, 503);

        await Publish(link);
        await Publish(link);
        Assert.That(server.Asked, Has.Count.EqualTo(1));
        time.Advance(TimeSpan.FromSeconds(2));
        await Publish(link);
        Assert.That(server.Asked, Has.Count.EqualTo(2));
        Assert.That(log.Lines.Where(l => l.Level != "Debug"), Is.Empty, "server errors stay in the debug log, as before");
    }
}

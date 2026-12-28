using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Live;

namespace NightManager.Core.Tests;

/// <summary>
/// After our server has given a session (and counted it), the sign-in with Firebase can still fail: no answer, an error,
/// a page that isn't JSON, a token that isn't text. Every one of those must make the next caller wait too.
/// </summary>
public class LiveSessionSignInTests {
    private static readonly DateTimeOffset Start = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
    private static readonly LiveSession Session = new() { CustomToken = "custom", DatabaseUrl = "https://db.example.firebasedatabase.app", ApiKey = "key" };

    private sealed class SignIn(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            request.RequestUri!.ToString().Contains("signInWithCustomToken") ? answer(token) : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }

    private static HttpResponseMessage Text(HttpStatusCode status, string body, string type = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    private sealed record Lane(LiveLink Link, List<DateTimeOffset> Asked, FakeTimeProvider Time, LiveSessionBackoff Backoff);

    private static Lane Make(Func<CancellationToken, Task<HttpResponseMessage>> signIn, Func<LiveSessionAnswer>? server = null) {
        var time = new FakeTimeProvider(Start);
        var asked = new List<DateTimeOffset>();
        var backoff = new LiveSessionBackoff(() => 0);
        var link = new LiveLink(_ => {
            lock (asked) asked.Add(time.GetUtcNow());
            return Task.FromResult(server?.Invoke() ?? new LiveSessionAnswer(Session, 200));
        }, null, new SignIn(signIn), time, backoff);
        LiveSessionRetryTests.Place(link);
        return new Lane(link, asked, time, backoff);
    }

    private static Task<bool> Publish(LiveLink link) => link.PublishAsync(new JsonObject { ["t"] = 1 }, CancellationToken.None);

    [Test]
    public async Task A_sign_in_that_gets_no_answer_closes_the_gate() {
        var lane = Make(_ => throw new HttpRequestException("Name or service not known"));
        using var owned = lane.Link;

        Assert.That(await lane.Link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(await lane.Link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(await Publish(lane.Link), Is.False);
        Assert.That(await lane.Link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(lane.Asked, Has.Count.EqualTo(1), "one session from the server per wait, not one per caller");

        lane.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.That(await lane.Link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(lane.Asked, Has.Count.EqualTo(2));
        lane.Time.Advance(TimeSpan.FromSeconds(3));
        Assert.That(await lane.Link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(lane.Asked, Has.Count.EqualTo(2), "the wait doubled to 4 s");
    }

    [Test]
    public async Task A_sign_in_error_closes_the_gate() {
        var lane = Make(_ => Task.FromResult(Text(HttpStatusCode.InternalServerError, """{"error":{"code":500}}""")));
        using var owned = lane.Link;

        for (var i = 0; i < 3; i++) Assert.That(await lane.Link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(lane.Asked, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task A_sign_in_page_that_is_not_json_closes_the_gate_and_still_reaches_the_caller() {
        var lane = Make(_ => Task.FromResult(Text(HttpStatusCode.OK, "<html>Log in to the hotel Wi-Fi</html>", "text/html")));
        using var owned = lane.Link;

        Assert.CatchAsync<JsonException>(() => Publish(lane.Link), "the parse error goes to the caller, as before");
        Assert.That(await lane.Link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(await Publish(lane.Link), Is.False);
        Assert.That(lane.Asked, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task A_token_that_is_not_text_closes_the_gate() {
        var lane = Make(_ => Task.FromResult(Text(HttpStatusCode.OK, """{"idToken":5,"refreshToken":"refresh-1"}""")));
        using var owned = lane.Link;

        Assert.That(await lane.Link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(await lane.Link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(lane.Asked, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Callers_at_the_same_moment_share_one_request() {
        var lane = Make(_ => Task.FromResult(Text(HttpStatusCode.OK, "{}")), () => new LiveSessionAnswer(null, 503));
        using var owned = lane.Link;

        var all = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => lane.Link.NightKeysAsync(CancellationToken.None)));
        Assert.That(all, Is.All.Null);
        Assert.That(lane.Asked, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task A_valid_token_is_used_while_a_refusal_is_waited_out() {
        var lane = Make(_ => Task.FromResult(Text(HttpStatusCode.OK, """{"idToken":"id-1","refreshToken":"refresh-1"}""")));
        using var owned = lane.Link;

        Assert.That(await Publish(lane.Link), Is.True);
        lane.Backoff.Refused(lane.Time.GetUtcNow(), TimeSpan.FromMinutes(30));
        lane.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.That(await Publish(lane.Link), Is.True, "the token from before still works");
        Assert.That(lane.Asked, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Cancelling_does_not_close_the_gate() {
        var lane = Make(async token => { await Task.Delay(Timeout.Infinite, token); return Text(HttpStatusCode.OK, "{}"); });
        using var owned = lane.Link;
        using var stop = new CancellationTokenSource();

        var pending = lane.Link.NightKeysAsync(stop.Token);
        stop.Cancel();
        Assert.CatchAsync<OperationCanceledException>(() => pending);
        Assert.That(lane.Backoff.MayAsk(lane.Time.GetUtcNow()), Is.True, "stopping the lane is not a failure");
    }
}

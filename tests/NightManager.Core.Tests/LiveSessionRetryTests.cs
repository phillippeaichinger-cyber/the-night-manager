using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Live;

namespace NightManager.Core.Tests;

/// <summary>
/// The live lane's session request (<c>POST /v2/live/session</c>) after a failure: every caller (two streams, the night
/// log, live publishing) used to ask again straight away, so one failure became a burst a fraction of a second apart.
/// Uses only the original constructor, so it also runs against code from before the fix.
/// </summary>
public class LiveSessionRetryTests {
    internal sealed class SignInOnly : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(request.RequestUri!.ToString().Contains("signInWithCustomToken")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"idToken":"id-1","refreshToken":"refresh-1"}""", Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NoContent));
    }

    internal static void Place(LiveLink link) {
        typeof(LiveLink).GetProperty(nameof(LiveLink.ObservatoryId))!.SetValue(link, "obs1");
        typeof(LiveLink).GetProperty(nameof(LiveLink.RigId))!.SetValue(link, "rig1");
    }

    [Test]
    public async Task A_failed_session_is_not_asked_for_again_at_once_by_every_caller() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 22, 16, 0, TimeSpan.Zero));
        var asked = 0;
        using var link = new LiveLink(_ => { asked++; return Task.FromResult<LiveSession?>(null); }, handler: new SignInOnly(), time: time);
        Place(link);

        Assert.That(await link.PublishAsync(new JsonObject { ["t"] = 1 }, CancellationToken.None), Is.False);
        Assert.That(await link.PublishAsync(new JsonObject { ["t"] = 2 }, CancellationToken.None), Is.False);
        Assert.That(await link.NightKeysAsync(CancellationToken.None), Is.Null);
        Assert.That(asked, Is.EqualTo(1), "one request, then a wait shared by every caller");

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.That(await link.PublishAsync(new JsonObject { ["t"] = 3 }, CancellationToken.None), Is.False);
        Assert.That(asked, Is.EqualTo(2), "asked again once the wait is over");
    }
}

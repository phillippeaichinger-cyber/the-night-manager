using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Security;
using NightManager.Core.Sync;

namespace NightManager.Core.Tests;

/// <summary>A2: a PC clock outside the server's ±5 minutes is corrected for, with one retry, never "pair again".</summary>
public class ClockSkewTests {
    private static readonly DateTimeOffset PcNow = new(2026, 12, 4, 20, 0, 0, TimeSpan.Zero);
    private FakeTimeProvider time = null!;
    private Handler handler = null!;
    private HttpApiTransport transport = null!;
    private ApiCredential credential = null!;

    [SetUp]
    public void SetUp() {
        time = new FakeTimeProvider(PcNow);
        handler = new Handler();
        transport = new HttpApiTransport(new Uri("https://api.example.test"), "test", time, handler);
        ApiCredential.TryParse("nm2_key1_0123456789abcdef0123456789abcdefXYZ", out var parsed);
        credential = parsed!;
    }

    [TearDown]
    public void TearDown() => transport.Dispose();

    private static string Skew(DateTimeOffset server) => $"{{\"error\":\"clock_skew\",\"message\":\"Request timestamp outside the allowed window; check the PC clock\",\"serverTime\":\"{server.UtcDateTime:O}\"}}";

    [Test]
    public async Task NewServer_ClockSkew_SignsAgainOnceWithTheServersTime_AndKeepsTheOffset() {
        var server = PcNow.AddMinutes(10);
        handler.Answers.Enqueue((HttpStatusCode.Unauthorized, Skew(server), null));
        handler.Answers.Enqueue((HttpStatusCode.OK, "{}", null));

        var result = await transport.PostJsonAsync("/v2/ingest", "{}", credential, CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(handler.Timestamps, Has.Count.EqualTo(2));
        Assert.That(DateTimeOffset.Parse(handler.Timestamps[0]), Is.EqualTo(PcNow));
        Assert.That(DateTimeOffset.Parse(handler.Timestamps[1]), Is.EqualTo(server));
        Assert.That(result.ClockCorrection, Is.EqualTo(TimeSpan.FromMinutes(10)));

        // The next request is signed with the corrected time straight away: one call.
        handler.Answers.Enqueue((HttpStatusCode.OK, "{}", null));
        time.Advance(TimeSpan.FromMinutes(1));
        await transport.PostJsonAsync("/v2/ingest", "{}", credential, CancellationToken.None);
        Assert.That(handler.Timestamps, Has.Count.EqualTo(3));
        Assert.That(DateTimeOffset.Parse(handler.Timestamps[2]), Is.EqualTo(server.AddMinutes(1)));
    }

    [Test]
    public async Task OldServer_ClockMessage_UsesTheDateHeader() {
        var server = PcNow.AddMinutes(-8);
        handler.Answers.Enqueue((HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\",\"message\":\"Request timestamp outside the allowed window; check the PC clock\"}", server));
        handler.Answers.Enqueue((HttpStatusCode.OK, "{}", null));

        var result = await transport.PostJsonAsync("/v2/ingest", "{}", credential, CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(DateTimeOffset.Parse(handler.Timestamps[1]), Is.EqualTo(server));
        Assert.That(transport.ClockOffset, Is.EqualTo(TimeSpan.FromMinutes(-8)));
    }

    [Test]
    public async Task StillRefused_AfterOneRetry_StopsThere_AndSaysClockSkew() {
        handler.Answers.Enqueue((HttpStatusCode.Unauthorized, Skew(PcNow.AddMinutes(10)), null));
        handler.Answers.Enqueue((HttpStatusCode.Unauthorized, Skew(PcNow.AddMinutes(20)), null));
        handler.Answers.Enqueue((HttpStatusCode.OK, "{}", null)); // never reached

        var result = await transport.PostJsonAsync("/v2/ingest", "{}", credential, CancellationToken.None);

        Assert.That(handler.Timestamps, Has.Count.EqualTo(2)); // never more than one retry
        Assert.That(result.StatusCode, Is.EqualTo(401));
        Assert.That(result.ClockSkew, Is.True);
    }

    [Test]
    public async Task RevokedOrBadSignature_IsNotAClockProblem_NoRetry() {
        handler.Answers.Enqueue((HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\",\"message\":\"Unknown or revoked credential\"}", PcNow.AddMinutes(30)));

        var result = await transport.PostJsonAsync("/v2/ingest", "{}", credential, CancellationToken.None);

        Assert.That(handler.Timestamps, Has.Count.EqualTo(1));
        Assert.That(result.ClockSkew, Is.False);
        Assert.That(result.IsUnauthorized, Is.True);
        Assert.That(transport.ClockOffset, Is.EqualTo(TimeSpan.Zero));
    }

    [Test]
    public async Task Unsigned_Requests_AreNeverRetried() {
        handler.Answers.Enqueue((HttpStatusCode.Unauthorized, Skew(PcNow.AddMinutes(10)), null));

        var result = await transport.PostJsonAsync("/v2/pair/start", "{}", null, CancellationToken.None);

        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(result.ClockSkew, Is.False);
    }

    private sealed class Handler : HttpMessageHandler {
        public Queue<(HttpStatusCode Status, string Body, DateTimeOffset? Date)> Answers { get; } = new();

        public List<string> Timestamps { get; } = [];

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            Calls++;
            if (request.Headers.TryGetValues(RequestSigner.TimestampHeader, out var values)) {
                Timestamps.Add(values.Single());
            }

            var (status, body, date) = Answers.Dequeue();
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.Date = date;
            return Task.FromResult(response);
        }
    }
}

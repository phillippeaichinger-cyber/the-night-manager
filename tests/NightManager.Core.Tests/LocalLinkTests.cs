using System.Net;
using NightManager.Core.LocalLink;

namespace NightManager.Core.Tests;

public class LocalLinkAddressTests {
    private static LocalAddress Nic(string ip, int prefix = 24, AdapterKind kind = AdapterKind.Ethernet, string name = "Ethernet", string description = "Intel(R) Ethernet") =>
        new(name, description, kind, IPAddress.Parse(ip), prefix);

    [Test]
    public void ListensOnlyOnPhysicalPrivateAdapters() {
        var all = new[] {
            Nic("192.168.1.20"),
            Nic("192.168.50.7", kind: AdapterKind.Wireless, name: "Wi-Fi", description: "Intel Wi-Fi 6"),
            Nic("100.101.102.103", 10, AdapterKind.Other, "Tailscale", "Tailscale Tunnel"),
            Nic("10.8.0.2", kind: AdapterKind.Ethernet, name: "OpenVPN Data Channel Offload", description: "OpenVPN DCO"),
            Nic("10.147.17.5", kind: AdapterKind.Ethernet, name: "ZeroTier One [abc]", description: "ZeroTier Virtual Port"),
            Nic("172.20.0.1", kind: AdapterKind.Tunnel, name: "wg0", description: "WireGuard Tunnel"),
            Nic("127.0.0.1", 8, AdapterKind.Loopback, "Loopback", "Loopback"),
            Nic("81.2.3.4", kind: AdapterKind.Ethernet),
        };
        Assert.That(AddressPolicy.Listenable(all).Select(a => a.Address.ToString()), Is.EqualTo(new[] { "192.168.1.20", "192.168.50.7" }));
    }

        [TestCase("192.168.1.42", true)]      // a phone on the same home Wi-Fi
    [TestCase("192.168.2.42", false)]     // another subnet (a different router, a guest network)
    [TestCase("100.88.1.9", false)]       // Tailscale
    [TestCase("10.0.0.5", false)]         // private, but not this network
    [TestCase("81.2.3.4", false)]         // the internet
    [TestCase("127.0.0.1", false)]
    [TestCase("::ffff:192.168.1.42", true)]
    public void AnswersOnlyTheSameHomeNetwork(string remote, bool allowed) =>
        Assert.That(AddressPolicy.Allows(IPAddress.Parse(remote), Nic("192.168.1.20")), Is.EqualTo(allowed));

    [Test]
    public void NeverAnswersOnAVpnAdapter() =>
        Assert.That(!AddressPolicy.Allows(IPAddress.Parse("100.64.0.9"), Nic("100.64.0.1", 10, AdapterKind.Other, "Tailscale", "Tailscale Tunnel")));

    [Test]
    public void Ipv6LinkLocalOnTheSameLink() {
        var nic = Nic("fe80::1", 64);
        Assert.That(AddressPolicy.Allows(IPAddress.Parse("fe80::abcd"), nic));
        Assert.That(!AddressPolicy.Allows(IPAddress.Parse("2a02:a45c::1"), nic));
    }
}

public class LocalLinkPreviewTests {
    [Test]
    public void PreviewsAreCappedAtTheLongEdgeAndNeverEnlarged() {
        Assert.That(PreviewPolicy.PreviewSize(6248, 4176), Is.EqualTo((2560, 1711)));   // IMX571 (26 MP)
        Assert.That(PreviewPolicy.PreviewSize(4176, 6248), Is.EqualTo((1711, 2560)));   // portrait
        Assert.That(PreviewPolicy.PreviewSize(1920, 1080), Is.EqualTo((1920, 1080)));   // small sensors stay as they are
        Assert.That(PreviewPolicy.PreviewSize(9576, 6388, maxEdge: 10_000), Is.EqualTo((2560, 1708))); // the cap can't be raised
    }

    [Test]
    public void ZoomCropsAreNativePixelsInsideTheFrame() {
        Assert.That(PreviewPolicy.Crop(6248, 4176, 0.5, 0.5), Is.EqualTo(new PixelRect(2612, 1576, 1024, 1024)));
        Assert.That(PreviewPolicy.Crop(6248, 4176, 0, 0), Is.EqualTo(new PixelRect(0, 0, 1024, 1024)));            // corner: kept inside
        Assert.That(PreviewPolicy.Crop(6248, 4176, 1, 1), Is.EqualTo(new PixelRect(5224, 3152, 1024, 1024)));
        Assert.That(PreviewPolicy.Crop(800, 600, 0.5, 0.5), Is.EqualTo(new PixelRect(0, 0, 800, 600)));           // small frame: all of it
        Assert.That(PreviewPolicy.Crop(6248, 4176, 0.5, 0.5, edge: 5000)!.Value.Width, Is.EqualTo(1024));         // the cap can't be raised
        Assert.That(PreviewPolicy.Crop(6248, 4176, double.NaN, 0.5), Is.Null);
    }
}

public class LocalLinkServerTests {
    private sealed class Source : ILocalLinkSource {
        public string HelloJson() => "{\"rigId\":\"R1\"}";
        public (string FrameId, byte[] Jpeg)? LatestPreview() => ("f1", [0xFF, 0xD8, 0xFF]);
        public byte[]? Crop(string frameId, double x, double y) => frameId == "f1" && x is >= 0 and <= 1 ? [1, 2, 3] : null;
        public List<string?> BestAsked { get; } = [];
        /// <summary>A reply too big for the socket's buffers, for the phone that stops reading.</summary>
        public byte[]? BigBest { get; init; }
        public (string FrameId, byte[] Jpeg)? BestSubFull(string? night) {
            BestAsked.Add(night);
            return night is null or "2026-11-07" ? ("best1", BigBest ?? [0xFF, 0xD8, 0xFF, 0xE0]) : null;
        }
        public List<(string Type, IReadOnlyDictionary<string, string> Args)> Commands { get; } = [];
        public Task<(bool Ok, string Message)> Command(string type, IReadOnlyDictionary<string, string> args) {
            Commands.Add((type, args));
            return Task.FromResult((true, "Test shot 5 s…"));
        }
    }

    private static readonly byte[] Key = LocalLinkIdentity.CreateKey();
    private static readonly byte[] ControlKey = LocalLinkIdentity.CreateKey();

    private static (LocalLinkServer Server, string Fingerprint) Start(Func<System.Net.IPAddress, System.Net.IPAddress, bool>? allows = null, Source? source = null,
        LocalLinkLimits? limits = null, TimeProvider? time = null) {
        var cert = LocalLinkIdentity.CreateCertificate("test-pc");
        var server = new LocalLinkServer(cert, Key, source ?? new Source(), allows ?? ((_, _) => true), controlKey: ControlKey, limits: limits, time: time);
        // A port the system says is free. A port picked by the test itself can lie in a range Windows keeps back (its
        // own dynamic ports from 49152, and ranges reserved by Hyper-V): there every bind is refused, the server
        // listens on nothing and the test fails with "127.0.0.1:0".
        server.Start([System.Net.IPAddress.Loopback], FreePort());
        Assert.That(server.Port, Is.GreaterThan(0), "the test's local link server could not listen on this machine");
        return (server, LocalLinkIdentity.Fingerprint(cert));
    }

    private static int FreePort() {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        try {
            return ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        } finally {
            probe.Stop();
        }
    }

    /// <summary>A phone: pins the certificate by fingerprint and signs the request.</summary>
    private static HttpClient Phone(string fingerprint) => new(new HttpClientHandler {
        ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null && LocalLinkIdentity.Fingerprint(cert) == fingerprint,
    });

    private static HttpRequestMessage Signed(int port, string target, byte[]? key = null, long? ts = null) {
        var when = ts ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{port}{target}");
        request.Headers.TryAddWithoutValidation("Authorization", $"NM-Local ts={when},sig={LocalLinkServer.Sign(key ?? Key, when, "GET", target)}");
        return request;
    }

    [Test]
    public async Task AnswersSignedRequestsOnly() {
        var (server, fingerprint) = Start();
        using var _ = server;
        using var phone = Phone(fingerprint);
        var hello = await phone.SendAsync(Signed(server.Port, "/v1/hello"));
        Assert.That((int)hello.StatusCode, Is.EqualTo(200));
        Assert.That(await hello.Content.ReadAsStringAsync(), Does.Contain("R1"));

        Assert.That((int)(await phone.SendAsync(Signed(server.Port, "/v1/hello", key: LocalLinkIdentity.CreateKey()))).StatusCode, Is.EqualTo(401));
        Assert.That((int)(await phone.SendAsync(Signed(server.Port, "/v1/hello", ts: DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600))).StatusCode, Is.EqualTo(401));
        Assert.That((int)(await phone.GetAsync($"https://127.0.0.1:{server.Port}/v1/hello")).StatusCode, Is.EqualTo(401));

        var preview = await phone.SendAsync(Signed(server.Port, "/v1/preview"));
        Assert.That(preview.Headers.GetValues("X-NM-Frame").Single(), Is.EqualTo("f1"));
        Assert.That((await phone.SendAsync(Signed(server.Port, "/v1/crop?frame=f1&x=0.5&y=0.5"))).IsSuccessStatusCode);
        Assert.That((int)(await phone.SendAsync(Signed(server.Port, "/v1/crop?frame=nope&x=0.5&y=0.5"))).StatusCode, Is.EqualTo(404));
    }

    [Test]
    public async Task TakesCommandsOnlyWithTheControlKeyAndOnlyOnce() {
        var source = new Source();
        var (server, fingerprint) = Start(source: source);
        using var _ = server;
        using var phone = Phone(fingerprint);
        const string target = "/v1/command?type=equipment&action=camera.shot&seconds=5";

        // A viewer has the link key but not the control key.
        Assert.That((int)(await phone.SendAsync(Signed(server.Port, target))).StatusCode, Is.EqualTo(403));

        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        HttpRequestMessage Controlled() {
            var request = Signed(server.Port, target, ts: ts);
            request.Headers.TryAddWithoutValidation("X-NM-Control", LocalLinkServer.Sign(ControlKey, ts, "GET", target));
            return request;
        }
        var ok = await phone.SendAsync(Controlled());
        Assert.That((int)ok.StatusCode, Is.EqualTo(200));
        Assert.That(source.Commands.Single().Type, Is.EqualTo("equipment"));
        Assert.That(source.Commands.Single().Args["action"], Is.EqualTo("camera.shot"));
        Assert.That(source.Commands.Single().Args["seconds"], Is.EqualTo("5"));
        // The same request again (captured on the network) is refused.
        Assert.That((int)(await phone.SendAsync(Controlled())).StatusCode, Is.EqualTo(403));
        Assert.That(source.Commands, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ServesTheFullSizeBestSubOfANight() {
        var source = new Source();
        var (server, fingerprint) = Start(source: source);
        using var _ = server;
        using var phone = Phone(fingerprint);

        var best = await phone.SendAsync(Signed(server.Port, "/v1/best?night=2026-11-07"));
        Assert.That((int)best.StatusCode, Is.EqualTo(200));
        Assert.That(best.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/jpeg"));
        Assert.That(best.Headers.GetValues("X-NM-Frame").Single(), Is.EqualTo("best1"));
        Assert.That((await best.Content.ReadAsByteArrayAsync()).Length, Is.EqualTo(4));
        Assert.That((await phone.SendAsync(Signed(server.Port, "/v1/best"))).IsSuccessStatusCode, "no night: the newest");
        Assert.That((int)(await phone.SendAsync(Signed(server.Port, "/v1/best?night=2026-11-01"))).StatusCode, Is.EqualTo(404));
        // Not a night key (it becomes a file name on the PC): refused before the source is asked.
        Assert.That((int)(await phone.SendAsync(Signed(server.Port, "/v1/best?night=..%2F..%2Fsecret"))).StatusCode, Is.EqualTo(404));
        Assert.That(source.BestAsked, Is.EqualTo(new string?[] { "2026-11-07", null, "2026-11-01" }));
        // Signed like everything else.
        Assert.That((int)(await phone.SendAsync(Signed(server.Port, "/v1/best", key: LocalLinkIdentity.CreateKey()))).StatusCode, Is.EqualTo(401));
    }

    [Test]
    public void DropsConnectionsFromOtherNetworks() {
        var (server, fingerprint) = Start((_, _) => false);
        using var _ = server;
        using var phone = Phone(fingerprint);
        Assert.ThrowsAsync<HttpRequestException>(() => phone.SendAsync(Signed(server.Port, "/v1/hello")));
    }

    [Test]
    public async Task StreamsLiveUpdatesOverAWebSocket() {
        var (server, fingerprint) = Start();
        using var _ = server;
        using var socket = new System.Net.WebSockets.ClientWebSocket();
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && LocalLinkIdentity.Fingerprint(new System.Security.Cryptography.X509Certificates.X509Certificate2(cert)) == fingerprint;
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        socket.Options.SetRequestHeader("Authorization", $"NM-Local ts={ts},sig={LocalLinkServer.Sign(Key, ts, "GET", "/v1/live")}");
        await socket.ConnectAsync(new Uri($"wss://127.0.0.1:{server.Port}/v1/live"), CancellationToken.None);
        for (var i = 0; i < 50 && server.LiveClients == 0; i++) await Task.Delay(20);
        await server.PublishAsync("{\"t\":1}");
        var buffer = new byte[256];
        var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
        Assert.That(System.Text.Encoding.UTF8.GetString(buffer, 0, result.Count), Is.EqualTo("{\"t\":1}"));
    }

    // MARK: Limits: connections at once, the header deadline, failed signatures

    /// <summary>A bare connection from one of this machine's loopback addresses (127.0.0.x), as another device would be.</summary>
    private static async Task<System.Net.Sockets.TcpClient> Connect(int port, string from) {
        var client = new System.Net.Sockets.TcpClient(new IPEndPoint(IPAddress.Parse(from), 0));
        await client.ConnectAsync(IPAddress.Loopback, port);
        return client;
    }

    /// <summary>True when the server closed the connection within the time given; false when it is still held open.</summary>
    private static async Task<bool> ClosedByServer(System.Net.Sockets.TcpClient client, int withinMs) {
        for (var waited = 0; waited <= withinMs; waited += 20) {
            try {
                if (client.Client.Poll(0, System.Net.Sockets.SelectMode.SelectRead) && client.Client.Available == 0) return true;
            } catch {
                return true;
            }
            await Task.Delay(20);
        }
        return false;
    }

    /// <summary>A phone at a given loopback address.</summary>
    private static HttpClient PhoneAt(string from, string fingerprint) => new(new SocketsHttpHandler {
        SslOptions = new System.Net.Security.SslClientAuthenticationOptions {
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && LocalLinkIdentity.Fingerprint(new System.Security.Cryptography.X509Certificates.X509Certificate2(cert)) == fingerprint,
        },
        ConnectCallback = async (context, token) => {
            var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Parse(from), 0));
            await socket.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        },
    });

    private static async Task<int?> Status(HttpClient phone, HttpRequestMessage request) {
        try {
            using var response = await phone.SendAsync(request);
            return (int)response.StatusCode;
        } catch (HttpRequestException) {
            return null; // closed before an answer
        }
    }

    [Test]
    public async Task HandlesAtMostFourConnectionsFromOneAddressAndSixteenInAll() {
        var (server, _) = Start();
        using var _s = server;
        var held = new List<System.Net.Sockets.TcpClient>();
        try {
            // Four from one address are taken (they sit in the TLS handshake); the fifth is closed as it arrives.
            for (var i = 0; i < 4; i++) held.Add(await Connect(server.Port, "127.0.0.11"));
            Assert.That(await ClosedByServer(held[3], 200), Is.False);
            using (var fifth = await Connect(server.Port, "127.0.0.11")) {
                Assert.That(await ClosedByServer(fifth, 2000), Is.True, "the fifth from one address");
            }
            // Other addresses are still served, up to sixteen in all.
            foreach (var from in new[] { "127.0.0.12", "127.0.0.13", "127.0.0.14" }) {
                for (var i = 0; i < 4; i++) held.Add(await Connect(server.Port, from));
            }
            Assert.That(await ClosedByServer(held[^1], 200), Is.False, "the sixteenth is taken");
            using (var seventeenth = await Connect(server.Port, "127.0.0.15")) {
                Assert.That(await ClosedByServer(seventeenth, 2000), Is.True, "the seventeenth");
            }
            // A place given back is free again.
            held[^1].Dispose();
            held.RemoveAt(held.Count - 1);
            System.Net.Sockets.TcpClient? again = null;
            for (var i = 0; i < 100 && again is null; i++) {
                await Task.Delay(20);
                var attempt = await Connect(server.Port, "127.0.0.15");
                if (await ClosedByServer(attempt, 100)) attempt.Dispose(); else again = attempt;
            }
            Assert.That(again, Is.Not.Null, "a new connection is taken once one has gone");
            held.Add(again!);
        } finally {
            foreach (var client in held) client.Dispose();
        }
    }

    [Test]
    public async Task ARequestHeaderThatTricklesInIsCutAtTheDeadline() {
        var (server, _) = Start(limits: new LocalLinkLimits { HeaderTimeout = TimeSpan.FromMilliseconds(400) });
        using var _s = server;
        using var client = await Connect(server.Port, "127.0.0.1");
        using var ssl = new System.Net.Security.SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("test-pc");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var closed = Task.Run(async () => {
            try { return await ssl.ReadAsync(new byte[16]) == 0; } catch { return true; }
        });
        // One byte every 100 ms: each read succeeds, so only a deadline for the whole header ends it.
        foreach (var b in "GET /v1/hello HTTP/1.1\r\nX-Slow: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"u8.ToArray()) {
            if (closed.IsCompleted) break;
            try { await ssl.WriteAsync(new[] { b }); } catch { break; }
            await Task.Delay(100);
        }
        Assert.That(await Task.WhenAny(closed, Task.Delay(5000)), Is.SameAs(closed), "the connection is closed");
        Assert.That(clock.ElapsedMilliseconds, Is.InRange(300, 3000));
        Assert.That(new LocalLinkLimits().HeaderTimeout, Is.EqualTo(TimeSpan.FromSeconds(5)));
    }

    [Test]
    public async Task FiveWrongSignaturesBlockThatAddressForFiveMinutes_OthersAreStillServed() {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var (server, fingerprint) = Start(time: time);
        using var _s = server;
        using var bad = PhoneAt("127.0.0.21", fingerprint);
        using var good = PhoneAt("127.0.0.22", fingerprint);

        for (var i = 0; i < 5; i++) {
            Assert.That(await Status(bad, Signed(server.Port, "/v1/hello", key: LocalLinkIdentity.CreateKey())), Is.EqualTo(401), $"failure {i + 1}");
        }
        // The sixth is closed before the TLS handshake, right signature or not; another phone is still answered.
        Assert.That(await Status(bad, Signed(server.Port, "/v1/hello", key: LocalLinkIdentity.CreateKey())), Is.Null);
        Assert.That(await Status(bad, Signed(server.Port, "/v1/hello")), Is.Null);
        Assert.That(await Status(good, Signed(server.Port, "/v1/hello")), Is.EqualTo(200));

        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.That(await Status(bad, Signed(server.Port, "/v1/hello")), Is.Null, "still blocked");
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.That(await Status(bad, Signed(server.Port, "/v1/hello")), Is.EqualTo(200), "the block has run out");
    }

    [Test]
    public async Task ManyWrongSignaturesOverallCloseTheLinkToEveryoneForAMinute() {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var (server, fingerprint) = Start(time: time, limits: new LocalLinkLimits { GlobalFailures = 6, FailuresPerAddress = 100 });
        using var _s = server;
        using var first = PhoneAt("127.0.0.31", fingerprint);
        using var second = PhoneAt("127.0.0.32", fingerprint);
        using var good = PhoneAt("127.0.0.33", fingerprint);

        for (var i = 0; i < 6; i++) {
            Assert.That(await Status(i % 2 == 0 ? first : second, Signed(server.Port, "/v1/hello", key: LocalLinkIdentity.CreateKey())), Is.EqualTo(401));
        }
        Assert.That(await Status(good, Signed(server.Port, "/v1/hello")), Is.Null, "paused for everyone");
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.That(await Status(good, Signed(server.Port, "/v1/hello")), Is.EqualTo(200));
    }

    [Test]
    public async Task APhoneThatStopsReadingAReplyLosesItsPlace() {
        // One place only, and a reply far bigger than the socket buffers: the phone asks, then reads nothing.
        var source = new Source { BigBest = new byte[48 * 1024 * 1024] };
        var (server, fingerprint) = Start(source: source, limits: new LocalLinkLimits { MaxConnections = 1, MaxPerAddress = 1, WriteTimeout = TimeSpan.FromMilliseconds(400) });
        using var _ = server;
        using var stalled = new System.Net.Sockets.TcpClient();
        await stalled.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        using var tls = new System.Net.Security.SslStream(stalled.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync("test-pc");
        var when = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ask = $"GET /v1/best HTTP/1.1\r\nHost: x\r\nAuthorization: NM-Local ts={when},sig={LocalLinkServer.Sign(Key, when, "GET", "/v1/best")}\r\n\r\n";
        await tls.WriteAsync(System.Text.Encoding.ASCII.GetBytes(ask));
        await tls.FlushAsync();

        // While it holds the only place nobody else gets in; after the write deadline the place is free again.
        using var phone = Phone(fingerprint);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        HttpResponseMessage? answer = null;
        while (answer is null && DateTime.UtcNow < deadline) {
            await Task.Delay(200);
            try {
                answer = await phone.SendAsync(Signed(server.Port, "/v1/hello"));
            } catch (HttpRequestException) {
                // still held
            }
        }
        Assert.That(answer?.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
    }
}

public class LocalLinkGateTests {
    private static readonly IPAddress A = IPAddress.Parse("192.168.1.10"), B = IPAddress.Parse("192.168.1.11");

    private static (LocalLinkGate Gate, Microsoft.Extensions.Time.Testing.FakeTimeProvider Time) Create(LocalLinkLimits? limits = null) {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 28, 22, 0, 0, TimeSpan.Zero));
        return (new LocalLinkGate(limits ?? new LocalLinkLimits(), time), time);
    }

    [Test]
    public void TheDefaultsAreTheOnesPromised() {
        var limits = new LocalLinkLimits();
        Assert.That((limits.MaxConnections, limits.MaxPerAddress), Is.EqualTo((16, 4)));
        Assert.That((limits.FailuresPerAddress, limits.FailureWindow, limits.BlockFor), Is.EqualTo((5, TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5))));
        Assert.That((limits.GlobalFailures, limits.GlobalWindow, limits.PauseFor), Is.EqualTo((30, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60))));
    }

    [Test]
    public void PlacesAreCountedPerAddressAndInAll_AndGivenBack() {
        var (gate, _) = Create();
        for (var i = 0; i < 4; i++) Assert.That(gate.TryEnter(A), Is.True);
        Assert.That(gate.TryEnter(A), Is.False, "fifth from one address");
        Assert.That(gate.TryEnter(IPAddress.Parse("::ffff:192.168.1.10")), Is.False, "the same address, written the IPv6 way");
        foreach (var other in new[] { "192.168.1.11", "192.168.1.12", "192.168.1.13" }) {
            for (var i = 0; i < 4; i++) Assert.That(gate.TryEnter(IPAddress.Parse(other)), Is.True);
        }
        Assert.That(gate.Open, Is.EqualTo(16));
        Assert.That(gate.TryEnter(IPAddress.Parse("192.168.1.14")), Is.False, "seventeenth");
        gate.Leave(A);
        Assert.That(gate.TryEnter(IPAddress.Parse("192.168.1.14")), Is.True);
        // Leaving more often than entering can't free places that were never taken.
        gate.Leave(IPAddress.Parse("192.168.1.99"));
        Assert.That(gate.Open, Is.EqualTo(16));
    }

    [Test]
    public void FailuresCountWithinAMinuteOnly() {
        var (gate, time) = Create();
        for (var i = 0; i < 4; i++) gate.AuthenticationFailed(A);
        time.Advance(TimeSpan.FromSeconds(61));
        gate.AuthenticationFailed(A); // the four are too old to count with this one
        Assert.That(gate.TryEnter(A), Is.True);
        for (var i = 0; i < 4; i++) gate.AuthenticationFailed(A);
        Assert.That(gate.TryEnter(A), Is.False, "five within the minute");
        Assert.That(gate.TryEnter(B), Is.True, "another address is not affected");
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.That(gate.TryEnter(A), Is.True, "the block ends");
    }

    [Test]
    public void ThirtyFailuresInAMinutePauseEveryoneForAMinute() {
        var (gate, time) = Create();
        for (var i = 0; i < 29; i++) gate.AuthenticationFailed(IPAddress.Parse($"192.168.1.{100 + i}"));
        Assert.That(gate.TryEnter(B), Is.True);
        gate.AuthenticationFailed(IPAddress.Parse("192.168.1.200"));
        Assert.That(gate.TryEnter(B), Is.False);
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.That(gate.TryEnter(B), Is.False);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(gate.TryEnter(B), Is.True);
    }

    [Test]
    public void PhonesThatSignedCorrectlyBeforeCannotPauseTheLinkForEveryone() {
        // Ten of the observatory's own phones, each with an old key after the key changed: 40 failures in a minute.
        var (gate, time) = Create();
        var phones = Enumerable.Range(0, 10).Select(i => IPAddress.Parse($"192.168.1.{50 + i}")).ToList();
        foreach (var phone in phones) gate.Authenticated(phone);
        time.Advance(TimeSpan.FromHours(1));
        for (var round = 0; round < 4; round++) {
            foreach (var phone in phones) gate.AuthenticationFailed(phone);
        }
        Assert.That(gate.TryEnter(B), Is.True, "the link stays open to everyone else");
        gate.Leave(B);

        // Each of them is still blocked by its own count.
        gate.AuthenticationFailed(phones[0]);
        Assert.That(gate.TryEnter(phones[0]), Is.False);
    }

    [Test]
    public void AnAddressIsOnlyKnownForAWhile_AndStrangersStillPauseTheLink() {
        var (gate, time) = Create(new LocalLinkLimits { GlobalFailures = 3, FailuresPerAddress = 100 });
        gate.Authenticated(A);
        // Known: its failures do not count toward the pause.
        for (var i = 0; i < 5; i++) gate.AuthenticationFailed(A);
        Assert.That(gate.TryEnter(B), Is.True);
        gate.Leave(B);

        // Twelve hours without a correct signature: it counts like any other address again.
        time.Advance(TimeSpan.FromHours(12));
        for (var i = 0; i < 3; i++) gate.AuthenticationFailed(A);
        Assert.That(gate.TryEnter(B), Is.False);
    }

    [Test]
    public void AKnownPhonesFailuresDoNotHelpStrangersReachThePause() {
        var (gate, _) = Create(new LocalLinkLimits { GlobalFailures = 4, FailuresPerAddress = 100 });
        gate.Authenticated(A);
        for (var i = 0; i < 10; i++) gate.AuthenticationFailed(A);
        for (var i = 0; i < 3; i++) gate.AuthenticationFailed(IPAddress.Parse($"192.168.1.{100 + i}"));
        Assert.That(gate.TryEnter(B), Is.True, "three strangers' failures: one short of the pause");
        gate.Leave(B);
        gate.AuthenticationFailed(IPAddress.Parse("192.168.1.103"));
        Assert.That(gate.TryEnter(B), Is.False);
    }
}

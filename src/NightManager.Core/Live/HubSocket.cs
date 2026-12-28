using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using NightManager.Core.Security;

namespace NightManager.Core.Live;

/// <summary>One thing read from the hub's socket: a text message, or the close (code and reason) that ends it.</summary>
public sealed record HubFrame(string? Text, int? CloseCode = null, string? CloseReason = null) {
    public bool IsClose => Text is null;
}

/// <summary>The hub's socket as <see cref="HubLink"/> uses it (a seam: tests script one, the plugin uses a WebSocket).</summary>
public interface IHubSocket : IDisposable {
    /// <summary>One text message. Never called twice at once.</summary>
    Task SendAsync(string text, CancellationToken token);

    /// <summary>The next message or the close. Never called twice at once.</summary>
    Task<HubFrame> ReceiveAsync(CancellationToken token);

    /// <summary>Says goodbye (a normal close); the hub's own close then arrives through <see cref="ReceiveAsync"/>.</summary>
    Task CloseAsync(CancellationToken token);

    void Abort();
}

public interface IHubConnector {
    /// <summary>Opens the rig's socket with the signed headers. Throws <see cref="HubRefusedException"/> when the hub answers with an HTTP status instead.</summary>
    Task<IHubSocket> ConnectAsync(Uri uri, SignedHeaders headers, CancellationToken token);
}

/// <summary>The hub refused the upgrade with a plain HTTP answer (400, 401, 403, 503…).</summary>
public sealed class HubRefusedException(int status) : Exception($"HTTP {status}") {
    public int Status { get; } = status;
}

/// <summary>The real thing: a <see cref="ClientWebSocket"/>, signed exactly as <c>POST /v2/ingest</c> is.</summary>
public sealed class WebSocketHubConnector : IHubConnector {
    /// <summary>The hub's largest message to a rig is a command (48 KB); anything far beyond that is not the hub.</summary>
    public const int MaxMessageBytes = 1024 * 1024;

    private readonly string? userAgent;

    public WebSocketHubConnector(string? userAgent = null) {
        this.userAgent = userAgent;
    }

    public async Task<IHubSocket> ConnectAsync(Uri uri, SignedHeaders headers, CancellationToken token) {
        var socket = new ClientWebSocket();
        try {
            socket.Options.SetRequestHeader(RequestSigner.KeyHeader, headers.KeyId);
            socket.Options.SetRequestHeader(RequestSigner.TimestampHeader, headers.Timestamp);
            socket.Options.SetRequestHeader(RequestSigner.SignatureHeader, headers.Signature);
            if (!string.IsNullOrEmpty(userAgent)) {
                socket.Options.SetRequestHeader("User-Agent", userAgent);
            }
            // Pings from the hub are answered by the socket itself while it is being read; this adds our own.
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            socket.Options.CollectHttpResponseDetails = true;
            await socket.ConnectAsync(uri, token).ConfigureAwait(false);
            return new Socket(socket);
        } catch (WebSocketException) when ((int)socket.HttpStatusCode is not (0 or 101)) {
            var status = (int)socket.HttpStatusCode;
            socket.Dispose();
            throw new HubRefusedException(status);
        } catch {
            socket.Dispose();
            throw;
        }
    }

    private sealed class Socket(ClientWebSocket socket) : IHubSocket {
        public Task SendAsync(string text, CancellationToken token) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, token);

        public async Task<HubFrame> ReceiveAsync(CancellationToken token) {
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try {
                while (true) {
                    using var message = new MemoryStream();
                    ValueWebSocketReceiveResult part;
                    do {
                        part = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                        if (part.MessageType == WebSocketMessageType.Close) {
                            return new HubFrame(null, (int?)socket.CloseStatus ?? 1005, socket.CloseStatusDescription);
                        }
                        message.Write(buffer, 0, part.Count);
                        if (message.Length > MaxMessageBytes) {
                            throw new InvalidDataException("A message from the hub was too large.");
                        }
                    } while (!part.EndOfMessage);
                    if (part.MessageType == WebSocketMessageType.Text) {
                        return new HubFrame(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                    }
                    // Binary frames are not part of the protocol: skipped.
                }
            } finally {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public Task CloseAsync(CancellationToken token) =>
            socket.State is WebSocketState.Open or WebSocketState.CloseReceived
                ? socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", token)
                : Task.CompletedTask;

        public void Abort() => socket.Abort();

        public void Dispose() => socket.Dispose();
    }
}

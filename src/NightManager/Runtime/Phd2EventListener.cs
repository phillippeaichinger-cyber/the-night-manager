using NightManager.Core.Analysis;
using System.IO;
using System.Net.Sockets;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// A listener on PHD2's event server (the documented JSON-lines stream, port 4400 by default) for settle results.
    /// PHD2 takes several clients at once, so NINA's own connection is untouched; we never send PHD2 anything.
    /// Connects only while <paramref name="target"/> names a server (the guider is PHD2 and connected).
    /// </summary>
    internal sealed class Phd2EventListener {
        private static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

        private readonly Func<(string Host, int Port)?> target;
        private readonly Action<SettleResult> settled;
        private readonly Action<NightManager.Core.Recorder.Phd2StarSignal> star;
        private readonly Action<DateTimeOffset> began;
        private Task loop;

        /// <param name="star">Each guide step's star SNR and every star-lost alert (for the flight recorder).</param>
        /// <param name="began">A dither (or any settle) started: the live RMS pauses until it's settled.</param>
        public Phd2EventListener(Func<(string Host, int Port)?> target, Action<SettleResult> settled, Action<NightManager.Core.Recorder.Phd2StarSignal> star = null,
                                 Action<DateTimeOffset> began = null) {
            this.target = target;
            this.settled = settled;
            this.star = star;
            this.began = began;
        }

        public bool Stopped => loop is null || loop.IsCompleted;

        public void Start(CancellationToken token) => loop = Task.Run(() => RunAsync(token), token);

        private async Task RunAsync(CancellationToken token) {
            var failures = 0;
            while (!token.IsCancellationRequested) {
                try {
                    if (target() is { } server) {
                        await ListenAsync(server.Host, server.Port, token);
                        failures = 0;
                    }
                } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    return;
                } catch (Exception ex) {
                    // PHD2 not running, or on another PC that doesn't let us in: try again later, quietly.
                    if (failures++ == 0) {
                        NinaLog.Instance.Debug($"PHD2 event server not reachable: {ex.Message}");
                    }
                }
                try {
                    await Task.Delay(Retry, token);
                } catch (OperationCanceledException) {
                    return;
                }
            }
        }

        private async Task ListenAsync(string host, int port, CancellationToken token) {
            using var client = new TcpClient();
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                connect.CancelAfter(ConnectTimeout);
                await client.ConnectAsync(host, port, connect.Token);
            }
            NinaLog.Instance.Info($"Listening to PHD2's events at {host}:{port} for settle times");
            using var reader = new StreamReader(client.GetStream());
            var parser = new Phd2Settle();
            while (!token.IsCancellationRequested) {
                var line = await reader.ReadLineAsync(token);
                if (line is null) {
                    return;
                }
                if (line.Length > 64 * 1024) {
                    continue;
                }
                if (star is not null && NightManager.Core.Recorder.Phd2Star.Read(line, DateTimeOffset.UtcNow) is { } signal) {
                    try {
                        star(signal);
                    } catch (Exception ex) {
                        NinaLog.Instance.Debug($"Star reading not recorded: {ex.Message}");
                    }
                }
                var wasSettling = parser.SettlingSince is not null;
                var settle = parser.Feed(line, DateTimeOffset.UtcNow);
                if (!wasSettling && parser.SettlingSince is { } since && began is not null) {
                    try {
                        began(since);
                    } catch (Exception ex) {
                        NinaLog.Instance.Debug($"Settle start not recorded: {ex.Message}");
                    }
                }
                if (settle is not null) {
                    try {
                        settled(settle);
                    } catch (Exception ex) {
                        NinaLog.Instance.Debug($"Settle not recorded: {ex.Message}");
                    }
                }
                // Stop listening when the guider is no longer PHD2 or got disconnected.
                if (target() is null) {
                    return;
                }
            }
        }
    }
}

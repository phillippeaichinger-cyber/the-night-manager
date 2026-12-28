#nullable enable
using NightManager.Core.Cameras;
using NightManager.Core.Json;
using System.Diagnostics;
using System.IO;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Runs the pier camera helper (PierCam\NightManager.PierCam.exe next to the plugin) and talks to it, one request at a
    /// time. ZWO's driver is never loaded inside NINA by Night Manager: NINA's own ZWO imaging camera shares it, and
    /// pier pictures taken through it broke imaging downloads (7 Nov 2026). The helper is started on first use, kept
    /// running (so the pier camera stays open), restarted if it dies, and stopped with the plugin.
    /// </summary>
    internal sealed class PierCamHost : IDisposable {
        private readonly SemaphoreSlim one = new(1, 1);
        private readonly string exePath;
        private readonly string driverPath;
        private Process? helper;

        public PierCamHost() {
            var pluginFolder = Path.GetDirectoryName(typeof(PierCamHost).Assembly.Location) ?? string.Empty;
            exePath = Path.Combine(pluginFolder, "PierCam", "NightManager.PierCam.exe");
            driverPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "External", "x64", "ASI", "ASICamera2.dll");
        }

        /// <param name="queueWait">
        /// How long to wait for a request already going (a picture being taken) before giving up with a plain message;
        /// null waits for it (pictures and opening queue up behind each other).
        /// </param>
        public async Task<PierCamReply> AskAsync(PierCamRequest request, TimeSpan timeout, CancellationToken token, TimeSpan? queueWait = null) {
            // One request at a time.
            if (!await one.WaitAsync(queueWait ?? Timeout.InfiniteTimeSpan, token).ConfigureAwait(false)) {
                return PierCamReply.Fail("The pier camera is busy with another request: try again in a moment");
            }
            try {
                if (!File.Exists(exePath)) {
                    return PierCamReply.Fail("The pier camera helper is missing: reinstall the plugin");
                }
                var process = Start();
                await process.StandardInput.WriteLineAsync(NmJson.Serialize(request)).ConfigureAwait(false);
                await process.StandardInput.FlushAsync().ConfigureAwait(false);
                string? line;
                try {
                    line = await process.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(timeout, token).ConfigureAwait(false);
                } catch (TimeoutException) {
                    Stop(); // stuck: a fresh helper next time
                    return PierCamReply.Fail("The pier camera didn't answer in time");
                }
                if (line is null) {
                    Stop();
                    return PierCamReply.Fail("The pier camera helper stopped");
                }
                return NmJson.Deserialize<PierCamReply>(line) ?? PierCamReply.Fail("The pier camera helper gave no answer");
            } catch (OperationCanceledException) {
                Stop();
                throw;
            } catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) {
                Stop();
                return PierCamReply.Fail($"The pier camera helper failed: {ex.Message}");
            } finally {
                one.Release();
            }
        }

        private Process Start() {
            if (helper is { HasExited: false } running) {
                return running;
            }
            helper?.Dispose();
            var info = new ProcessStartInfo(exePath) {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            };
            info.ArgumentList.Add(driverPath);
            info.ArgumentList.Add(Environment.ProcessId.ToString());
            helper = Process.Start(info) ?? throw new InvalidOperationException("couldn't start it");
            return helper;
        }

        private void Stop() {
            var process = helper;
            helper = null;
            if (process is null) {
                return;
            }
            try {
                process.StandardInput.Close(); // the helper closes the camera and exits
                if (!process.WaitForExit(3000)) {
                    process.Kill();
                }
            } catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) {
                // already gone
            }
            process.Dispose();
        }

        public void Dispose() {
            Stop();
            one.Dispose();
        }
    }
}

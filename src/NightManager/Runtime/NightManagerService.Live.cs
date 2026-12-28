using System.IO;
using NightManager.Core.Settings;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Live;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The live lane: while someone has the app open on this observatory, exact telemetry (guide steps, temperatures,
    /// mount, NINA's status) goes out every second; with nobody watching nothing is streamed. Commands arrive by
    /// nudge within a second, so check-ins only keep the record fresh (every 1–2 minutes).
    /// </summary>
    public sealed partial class NightManagerService {
        private static readonly TimeSpan LiveTick = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan LiveKeepAlive = TimeSpan.FromSeconds(10);
        /// <summary>Even with the lane up, look for commands this often (a nudge could be missed).</summary>
        private static readonly TimeSpan CommandSafetyNet = TimeSpan.FromMinutes(2);

        /// <summary>
        /// The Firebase lane's sender: its own telemetry state (what was sent there), apart from the Local link's and the
        /// hub's (each destination tracks what it was sent; see <see cref="LivePublisher"/>).
        /// </summary>
        private LivePublisher livePublisher;
        /// <summary>Recent guide steps sent once when a phone starts watching (its graph is full straight away).</summary>
        private static readonly TimeSpan HistoryOnJoin = TimeSpan.FromMinutes(15);
        /// <summary>The night's guide steps (on disk, finished ten-minute blocks to the cloud).</summary>
        private NightLog nightLog;
        private DateTimeOffset nextNightSend = DateTimeOffset.MinValue;
        private DateTimeOffset nextNightFlush = DateTimeOffset.MinValue;
        private int nightSending;
        /// <summary>Finished blocks go this often; after a failed send the wait doubles, up to <see cref="NightSendBackoffMax"/>.</summary>
        private static readonly TimeSpan NightSendEvery = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan NightSendBackoffMax = TimeSpan.FromMinutes(10);
        private TimeSpan nightSendBackoff = NightSendEvery;
        /// <summary>Guide steps alone wait this long (PHD2 rarely steps faster): about half the requests.</summary>
        private static readonly TimeSpan StepBatch = TimeSpan.FromSeconds(2);
        /// <summary>Slow or metered internet: nothing goes more often than this.</summary>
        private static readonly TimeSpan LowBandwidthTick = TimeSpan.FromSeconds(5);
        private LiveLink live;
        private CancellationTokenSource liveLifetime;
        private Timer liveTimer;
        private int livePublishing;
        private volatile bool nudgePending = true;
        private DateTimeOffset lastCommandCheck = DateTimeOffset.MinValue;

        /// <summary>Someone has the app open on this observatory right now.</summary>
        public bool IsWatched => live?.IsWatched == true;

        private void StartLive(CancellationToken token) {
            if (!Settings.Enabled) {
                return;
            }
            live = new LiveLink(LiveSessionAsync, NinaLog.Instance);
            livePublisher = new LivePublisher(live) {
                KeepAlive = LiveKeepAlive,
                StepBatch = StepBatch,
                MinInterval = () => Installation?.LowBandwidth == true ? LowBandwidthTick : TimeSpan.Zero,
                History = RecentGuiding,
                Dithers = RecentDithers,
            };
            live.WatchedChanged += OnWatchedChanged;
            live.WatcherJoined += OnWatcherJoined;
            if (nightLog is null && dataDirectory is not null) {
                nightLog = new NightLog(Path.Combine(dataDirectory, "night-log"));
                nightLog.Load(DateTimeOffset.UtcNow);
            }
            live.Nudged += OnNudged;
            sync.CheckCommands = ShouldCheckCommands;
            liveLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var lane = live;
            _ = Task.Run(async () => {
                // Wait for pairing and the first check-in (the backend only issues lane tokens to known rigs).
                while (!liveLifetime.IsCancellationRequested && (CurrentCredential() is null || sync.ObservatoryId is null)) {
                    await Task.Delay(TimeSpan.FromSeconds(10), liveLifetime.Token).ConfigureAwait(false);
                }
                var observatory = sync.ObservatoryId;
                if (observatory is not null) {
                    await lane.RunAsync(observatory, RigId, liveLifetime.Token).ConfigureAwait(false);
                }
            }, liveLifetime.Token);
        }

        private void StopLive() {
            liveTimer?.Dispose();
            liveTimer = null;
            liveLifetime?.Cancel();
            nightLog?.Flush(DateTimeOffset.UtcNow);
            // Forget this rig's night log: after a profile change the next start opens the new rig's own folder.
            nightLog = null;
            nextNightSend = DateTimeOffset.MinValue;
            nextNightFlush = DateTimeOffset.MinValue;
            nightSendBackoff = NightSendEvery;
            if (live is not null) {
                live.WatchedChanged -= OnWatchedChanged;
                live.WatcherJoined -= OnWatcherJoined;
                live.Nudged -= OnNudged;
                live.Dispose();
                live = null;
                livePublisher = null;
            }
            if (sync is not null) {
                sync.CheckCommands = null;
            }
        }

        /// <summary>
        /// The live lane's session. A refusal (429) comes back with its status and Retry-After: the lane then waits
        /// before asking again and logs it once (<see cref="LiveSessionBackoff"/>).
        /// </summary>
        private async Task<LiveSessionAnswer> LiveSessionAsync(CancellationToken token) {
            var current = CurrentCredential();
            if (current is null) {
                return new LiveSessionAnswer(null, 0);
            }
            var body = NmJson.Serialize(new { rigId = RigId });
            var result = await transport.PostJsonAsync("/v2/live/session", body, current, token).ConfigureAwait(false);
            if (!result.IsSuccess || result.Body is null) {
                return new LiveSessionAnswer(null, result.StatusCode, result.RetryAfter);
            }
            return new LiveSessionAnswer(NmJson.Deserialize<LiveSession>(result.Body), result.StatusCode);
        }

        private void OnWatchedChanged(object sender, bool watched) {
            NinaLog.Instance.Info(watched ? "Someone is watching: streaming live telemetry." : "Nobody watching: live telemetry paused.");
            if (watched && DataOn(DataFeatures.Live)) {
                livePublisher?.Telemetry.Reset();
                liveTimer ??= new Timer(_ => PublishLive(), null, TimeSpan.Zero, LiveTick);
            } else {
                liveTimer?.Dispose();
                liveTimer = null;
            }
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Another phone started watching: next update carries everything, with the last 15 minutes of guiding.</summary>
        private void OnWatcherJoined(object sender, EventArgs e) {
            livePublisher?.RequestFull();
        }

        /// <summary>The last 15 minutes of guide steps for a destination's full update (null while guide steps are off).</summary>
        private System.Text.Json.Nodes.JsonArray RecentGuiding(DateTimeOffset now) =>
            nightLog is { } log && DataOn(DataFeatures.Guiding) ? log.Recent(now, HistoryOnJoin) : null;

        /// <summary>The dithers of the last 15 minutes for a destination's guider section (<c>dz</c>; null while guide steps are off).</summary>
        private IReadOnlyList<(long From, long To)> RecentDithers(DateTimeOffset now) =>
            nightLog is { } log && DataOn(DataFeatures.Guiding) ? log.RecentDithers(now) : null;

        private void OnNudged(object sender, EventArgs e) {
            nudgePending = true;
            sync?.Wake();
        }

        /// <summary>Look for commands after a nudge, while the lane is down, and every couple of minutes anyway.</summary>
        private bool ShouldCheckCommands() {
            var now = DateTimeOffset.UtcNow;
            if (nudgePending || live?.IsConnected != true || now - lastCommandCheck >= CommandSafetyNet) {
                nudgePending = false;
                lastCommandCheck = now;
                return true;
            }
            return false;
        }

        private void PublishLive() {
            var snapshot = lastSnapshot;
            var lane = live;
            var publisher = livePublisher;
            if (snapshot is null || lane is null || publisher is null || !lane.IsWatched || !DataOn(DataFeatures.Live) || Interlocked.Exchange(ref livePublishing, 1) == 1) {
                return;
            }
            _ = Task.Run(async () => {
                try {
                    // The pacing (low bandwidth, guide steps alone waiting two seconds), the full update for a phone
                    // that just joined and its 15 minutes of guiding are the publisher's (shared with the other
                    // destinations, each with its own state).
                    await publisher.PublishAsync(snapshot, DateTimeOffset.UtcNow, liveLifetime?.Token ?? CancellationToken.None).ConfigureAwait(false);
                } catch (Exception ex) {
                    NinaLog.Instance.Debug($"Live telemetry not sent: {ex.Message}");
                } finally {
                    Volatile.Write(ref livePublishing, 0);
                }
            });
        }

        /// <summary>
        /// Every guide step goes into the night log (the whole night's guiding, ready when the app opens); the live
        /// graph gets it too while someone watches. Arcseconds when the guider's pixel scale is known.
        /// </summary>
        private void AddLiveGuideStep(double raPixels, double decPixels, double raPulseMs, double decPulseMs) {
            var recording = DataOn(DataFeatures.Guiding);
            guideRecording.Observe(recording, DateTimeOffset.UtcNow);
            if (!recording) {
                return;
            }
            var scale = collector.GuideSteps.PixelScale > 0 ? collector.GuideSteps.PixelScale : 1;
            var step = new LiveGuideStep(DateTimeOffset.UtcNow, raPixels * scale, decPixels * scale,
                double.IsFinite(raPulseMs) ? raPulseMs : 0, double.IsFinite(decPulseMs) ? decPulseMs : 0);
            nightLog?.Add(step);
            if (live?.IsWatched == true) livePublisher?.AddGuideStep(step);
            if (localLink?.LiveClients > 0) AddLocalGuideStep(step);
            // The hub's stream gets every step, watched or not (it takes them only while connected).
            hub?.AddGuideStep(step);
        }

        /// <summary>Quiet this long after the last guide step: the night is over, its copy goes to the cloud.</summary>
        private static readonly TimeSpan NightOverAfter = TimeSpan.FromHours(3);
        private string ArchivedPath => Path.Combine(dataDirectory, "night-log", "archived.txt");

        /// <summary>
        /// The night's 14-day copy (Pro; the server skips it for free owners): once nothing has guided for 3 hours or the
        /// night (noon to noon UTC) has turned. Sent again if guiding came back the same night after it went.
        /// </summary>
        private void MaybeArchiveNight(NightLog log, DateTimeOffset now) {
            if (sync is null || !DataOn(DataFeatures.Guiding) || log.LastStepAt is not { } last) {
                return;
            }
            var night = NightLog.NightOf(NightLog.Ms(last));
            var over = now - last >= NightOverAfter || NightLog.NightOf(NightLog.Ms(now)) != night;
            if (!over) {
                return;
            }
            try {
                var done = File.Exists(ArchivedPath) ? File.ReadAllText(ArchivedPath).Trim() : "";
                var stamp = $"{night} {NightLog.Ms(last)}";
                if (done == stamp) {
                    return;
                }
                var unit = collector.GuideSteps.PixelScale > 0 ? "arcsec" : "px";
                if (log.Archive(night, RigId, unit) is not { } archive) {
                    return;
                }
                var item = new NightLogItem {
                    Id = Guid.NewGuid().ToString("N"),
                    Timestamp = now,
                    Night = night,
                    From = archive.From,
                    To = archive.To,
                    Bytes = archive.Bytes.Length,
                    Steps = archive.Steps,
                };
                sync.Enqueue(item, archive.Bytes);
                sync.Wake();
                File.WriteAllText(ArchivedPath, stamp);
                NinaLog.Instance.Info($"Night log {night}: {archive.Steps} guide steps ({archive.Bytes.Length / 1024} KB) sent for the 14-day copy");
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Night log copy not sent: {ex.Message}");
            }
        }

        /// <summary>
        /// From the plugin's tick: the night log to disk once a minute, finished ten-minute blocks to the cloud every
        /// half minute (one small write per block, watched or not, so the morning after still has the whole night).
        /// </summary>
        private void TickNightLog(DateTimeOffset now) {
            var log = nightLog;
            var lane = live;
            if (log is null) {
                return;
            }
            if (now >= nextNightFlush) {
                nextNightFlush = now + TimeSpan.FromMinutes(1);
                // A reading a minute while imaging or guiding (the night charts); the cloud blocks carry them.
                if (lastSnapshot is { } snapshot && (snapshot.Sequence?.Running == true || snapshot.Guider?.State == "guiding")) {
                    log.AddSample(now, NightLog.SampleFrom(snapshot));
                }
                log.Flush(now);
                MaybeArchiveNight(log, now);
            }
            if (lane is null || now < nextNightSend || !DataOn(DataFeatures.Guiding) || Interlocked.Exchange(ref nightSending, 1) == 1) {
                return;
            }
            nextNightSend = now + nightSendBackoff;
            var unit = collector.GuideSteps.PixelScale > 0 ? "arcsec" : "px";
            _ = Task.Run(async () => {
                try {
                    var token = liveLifetime?.Token ?? CancellationToken.None;
                    if (!log.KnowsCloud) {
                        if (await lane.NightKeysAsync(token).ConfigureAwait(false) is not { } keys) {
                            NightSendFailed(now);
                            return;
                        }
                        log.CloudHas(keys);
                    }
                    if (log.DueBlocks(now, unit) is not { } update) {
                        nightSendBackoff = NightSendEvery;
                        return;
                    }
                    if (await lane.PublishNightAsync(update, token).ConfigureAwait(false)) {
                        log.Sent(update);
                        nightSendBackoff = NightSendEvery;
                    } else {
                        NightSendFailed(now);
                    }
                } catch (Exception ex) {
                    NightSendFailed(now);
                    NinaLog.Instance.Debug($"Night guiding not sent: {ex.Message}");
                } finally {
                    Volatile.Write(ref nightSending, 0);
                }
            });
        }

        /// <summary>A failed send: wait twice as long before the next (up to ten minutes), back to normal once one goes.</summary>
        private void NightSendFailed(DateTimeOffset now) {
            var wait = nightSendBackoff + nightSendBackoff;
            nightSendBackoff = wait > NightSendBackoffMax ? NightSendBackoffMax : wait;
            nextNightSend = now + nightSendBackoff;
        }
    }
}

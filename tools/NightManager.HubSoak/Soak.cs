using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Live;
using NightManager.Core.Logging;
using NightManager.Core.Outbox;

namespace NightManager.HubSoak;

public sealed record SoakOptions {
    public double Minutes { get; init; } = 10;
    public int Seed { get; init; } = 1;
    /// <summary>Where the captures (JSON lines) and the report go; null: a new folder under the temp folder.</summary>
    public string? Output { get; init; }
    /// <summary>Restart the hub (SIGTERM, start again with empty memory) this many minutes in; null: never.</summary>
    public double? RestartAtMinutes { get; init; }
    public bool LowBandwidth { get; init; }
    public double CommandEverySeconds { get; init; } = 45;
    public Action<string> Say { get; init; } = Console.WriteLine;
}

public sealed record SoakReport(bool Passed, IReadOnlyList<string> Failures, string Text, string Folder, JsonObject Numbers);

/// <summary>
/// The soak: a simulated rig streams through the plugin's real <see cref="HubLink"/> to a hub on this PC while the
/// same snapshots go through a second sender in Firebase format (the Realtime Database lane with a phone watching all
/// night). A test watcher on the hub's phone socket checks sequence continuity, and at the end the two lanes are
/// compared: state, section by section; guide steps; records (hub against the simulated ingest); commands (each run
/// once); night blocks (hub against the night log). The seed of the 14-night dual-send comparison.
/// </summary>
public static class Soak {
    private const string Rig = "Main";

    public static async Task<SoakReport?> RunAsync(SoakOptions o, CancellationToken token) {
        var say = o.Say;
        var hub = LocalHub.TryStart(out var whyNot, say);
        if (hub is null) {
            say("Soak not run: " + whyNot);
            return null;
        }
        var folder = o.Output ?? Path.Combine(Path.GetTempPath(), "nm-hubsoak-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        var work = Path.Combine(Path.GetTempPath(), "nm-hubsoak-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var failures = new List<string>();
        void Check(bool ok, string what) {
            if (!ok) failures.Add(what);
        }
        try {
            var outbox = new DurableOutbox(Path.Combine(work, "outbox"));
            var hubQueue = outbox.AddDestination("hub", () => true);
            var night = new NightLog(null);
            var reference = new LiveCapture("firebase");
            var hubCapture = new LiveCapture("hub");
            reference.JournalTo(Path.Combine(folder, "firebase.jsonl"));
            hubCapture.JournalTo(Path.Combine(folder, "hub.jsonl"));

            // The Firebase lane as the plugin runs it while someone watches: guide steps alone wait two seconds.
            var firebase = new LivePublisher(new CaptureSink(reference)) {
                KeepAlive = TimeSpan.FromSeconds(10), StepBatch = TimeSpan.FromSeconds(2),
                History = now => night.Recent(now, TimeSpan.FromMinutes(15)),
            };
            firebase.RequestFull();

            var executor = new CountingExecutor();
            var processor = new CommandProcessor(executor, () => new HashSet<string> { CommandTypes.ParkMount }, Path.Combine(work, "processed-commands.txt"));
            var enqueued = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var results = new ConcurrentBag<CommandResultItem>();
            void Enqueue(IngestItem item) {
                var json = NightManager.Core.Json.NmJson.Serialize<IngestItem>(item);
                enqueued[item.Id] = HubMessages.KindOf(json) ?? "?";
                outbox.Enqueue(item);
            }
            void Run(RemoteCommand command) => _ = Task.Run(async () => {
                foreach (var result in await processor.ProcessAsync([command], stop.Token)) {
                    results.Add(result);
                    Enqueue(result);
                }
            });

            ObservatorySnapshot? current = null;
            long reads = 0;
            var log = new SoakLog(Path.Combine(folder, "link.log"));
            var link = new HubLink(new HubLinkOptions {
                HubUrl = hub.Url, RigId = Rig, Credential = () => hub.Credential,
                Snapshot = () => {
                    Interlocked.Increment(ref reads);
                    return Volatile.Read(ref current);
                },
                LowBandwidth = () => o.LowBandwidth, NightLog = () => night, Records = hubQueue,
                OnCommand = command => {
                    Run(command);
                    return true;
                },
            }, log: log);

            await using var watcher = new TestWatcher(hub.Url, () => hub.MintToken(), LocalHub.ObservatoryId, Rig, hubCapture);
            watcher.Start();
            Check(await watcher.WaitAsync(() => watcher.Subscribed, 10), "the test watcher could not subscribe");
            var linkTask = Task.Run(() => link.RunAsync(stop.Token));

            var started = DateTimeOffset.UtcNow;
            var sim = new RigSimulator(o.Seed, started);
            var ingested = new List<string>();
            var issued = new List<(string Id, string Type, bool AlsoViaIngest)>();
            DateTimeOffset publishedAt = DateTimeOffset.MinValue, firebaseAt = DateTimeOffset.MinValue, ingestAt = started, commandAt = started.AddSeconds(20),
                sampleAt = started, statusAt = started.AddSeconds(60);
            long readsAtPublish = 0;
            int snapshots = 0, unsampled = 0, restarts = 0;
            var restartAt = o.RestartAtMinutes is { } m ? started.AddMinutes(m) : (DateTimeOffset?)null;
            var end = started.AddMinutes(o.Minutes);
            say($"Soak: {o.Minutes:0.#} minutes, seed {o.Seed}{(o.LowBandwidth ? ", low bandwidth" : "")}{(restartAt is null ? "" : $", hub restart at {o.RestartAtMinutes:0.#} min")}. Output: {folder}");

            while (DateTimeOffset.UtcNow < end && !token.IsCancellationRequested) {
                var now = DateTimeOffset.UtcNow;
                foreach (var step in sim.GuideSteps(now)) {
                    night.Add(step);
                    firebase.AddGuideStep(step);
                    link.AddGuideStep(step);
                }

                // The next snapshot, once a second, and only when the hub lane has taken the one before (or is down):
                // so both lanes are handed every snapshot and "the same input" is exact.
                var taken = Interlocked.Read(ref reads) > readsAtPublish;
                if (now - publishedAt >= TimeSpan.FromSeconds(1) && (current is null || taken || now - publishedAt >= TimeSpan.FromSeconds(3))) {
                    if (current is not null && !taken) unsampled++;
                    var tick = sim.Next(now);
                    Volatile.Write(ref current, tick.Snapshot);
                    readsAtPublish = Interlocked.Read(ref reads);
                    publishedAt = now;
                    snapshots++;
                    if (tick.Dither is { } dither) night.Dithered(dither.From, dither.To);
                    foreach (var item in tick.Items) Enqueue(item);
                    await firebase.PublishAsync(tick.Snapshot, now, stop.Token);
                    firebaseAt = now;
                } else if (current is not null && now - firebaseAt >= TimeSpan.FromSeconds(1)) {
                    // The Firebase lane's own one-second timer: guide steps that waited, the keep-alive.
                    await firebase.PublishAsync(current, now, stop.Token);
                    firebaseAt = now;
                }

                if (now >= sampleAt && current is not null) {
                    sampleAt = now.AddMinutes(1);
                    night.AddSample(now, NightLog.SampleFrom(current));
                }
                // The simulated check-in: every two seconds /v2/ingest takes what is queued, whatever the hub does.
                if (now - ingestAt >= TimeSpan.FromSeconds(2)) {
                    ingestAt = now;
                    var entries = outbox.Peek(200, long.MaxValue);
                    ingested.AddRange(entries.Select(e => e.Item.Id));
                    outbox.Complete(entries);
                }
                if (now >= commandAt && end - now > TimeSpan.FromSeconds(20)) {
                    commandAt = now.AddSeconds(o.CommandEverySeconds);
                    var n = issued.Count;
                    var id = $"soak-{o.Seed}-{n:000}";
                    var type = n % 2 == 0 ? CommandTypes.Ping : CommandTypes.ParkMount;
                    var both = n % 3 == 0;
                    var (status, body) = await hub.IssueCommandAsync(Rig, id, type);
                    Check(status == 200, $"the hub refused command {id}: {status} {body}");
                    issued.Add((id, type, both));
                    if (both) {
                        // Dual delivery: the check-in answer hands the plugin the same command.
                        Run(new RemoteCommand { Id = id, Type = type, RigId = Rig, IssuedAt = now, ExpiresAt = now.AddMinutes(2), IssuedBy = "soak@example.org" });
                    }
                }
                if (restartAt is { } at && now >= at) {
                    restartAt = null;
                    restarts++;
                    say($"[{(now - started).TotalMinutes:0.0} min] restarting the hub (SIGTERM, then start again with empty memory)");
                    hub.Stop(graceful: true);
                    await Task.Delay(3000, token);
                    hub.Start();
                }
                if (now >= statusAt) {
                    statusAt = now.AddSeconds(60);
                    var s = link.Stats;
                    say($"[{(now - started).TotalMinutes:0.0} min] snapshots {snapshots}, hub updates sent {s.TelemetrySent}, watcher got {watcher.Tels} (gaps {watcher.Gaps}), records acked {s.RecordsAcked}/{enqueued.Count}, "
                        + $"night blocks {s.NightBlocksAcked}, commands {s.CommandsReceived}, frames {sim.Frames}");
                }
                await Task.Delay(100, token);
            }

            // Let both lanes finish with the last snapshot: the hub its tick, Firebase its two-second step batch.
            say("Settling ...");
            var finalReads = Interlocked.Read(ref reads);
            await watcher.WaitAsync(() => Interlocked.Read(ref reads) >= finalReads + 2, 10);
            await Task.Delay(2500, token);
            foreach (var step in sim.GuideSteps(DateTimeOffset.UtcNow.AddSeconds(-3))) {
            }
            await firebase.PublishAsync(current!, DateTimeOffset.UtcNow, stop.Token);
            {
                var entries = outbox.Peek(1000, long.MaxValue);
                ingested.AddRange(entries.Select(e => e.Item.Id));
                outbox.Complete(entries);
            }
            await watcher.WaitAsync(() => hubQueue.Count == 0 && results.Count >= issued.Count, 20);
            await Task.Delay(1500, token);
            {
                var entries = outbox.Peek(1000, long.MaxValue);
                ingested.AddRange(entries.Select(e => e.Item.Id));
                outbox.Complete(entries);
            }
            await watcher.WaitAsync(() => hubQueue.Count == 0, 20);
            var loopEnd = DateTimeOffset.UtcNow;

            // What the night log says the hub should hold by now (a fresh destination of its own: nothing sent, all due).
            var expectedBlocks = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
            night.CloudHas([], "expected");
            while (night.DueBlocks(loopEnd, "arcsec", NightLog.MaxBlocksPerSend, "expected", removeOld: false) is { } due) {
                foreach (var (key, value) in due) expectedBlocks[key] = value!.DeepClone();
                night.Sent(due, "expected");
            }
            var hubBlocks = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
            for (var tries = 0; tries < 50; tries++) {
                hubBlocks = await watcher.NightBlocksAsync();
                if (expectedBlocks.Keys.All(hubBlocks.ContainsKey)) break;
                await Task.Delay(1000, token);
            }

            var stats = link.Stats;
            var state = await hub.StateAsync(Rig);
            var stored = await watcher.StoredRecordsAsync();
            var commandStates = new Dictionary<string, string>();
            foreach (var (id, _, _) in issued) {
                commandStates[id] = (await hub.CommandAsync(Rig, id))?["st"]?.GetValue<string>() ?? "unknown";
            }
            reference.Close();
            hubCapture.Close();

            // MARK: Checks
            var compared = LiveComparer.Compare(reference, hubCapture);
            var exact = restarts == 0 && !o.LowBandwidth;
            Check(watcher.TelBeforeState == 0, $"the watcher got {watcher.TelBeforeState} updates before the rig's state");
            Check(watcher.Gaps == 0, $"the watcher saw {watcher.Gaps} sequence gaps");
            Check(compared.FinalStateEqual, "the final state differs: " + string.Join("; ", compared.FinalDifferences.Take(5)));
            Check(compared.StepsMissingOnHub == 0, $"{compared.StepsMissingOnHub} guide steps the Firebase lane carried never reached the hub's watcher");
            if (exact) {
                Check(compared.ValuesMissingOnHub == 0, $"{compared.ValuesMissingOnHub} section values the Firebase lane showed never appeared on the hub (in order)");
                Check(unsampled == 0, $"{unsampled} snapshots were not taken by the hub link in time");
                Check(stats.Connects == 1, $"the link connected {stats.Connects} times (expected once)");
                Check(log.Warnings == 0, $"the link logged {log.Warnings} warnings");
                Check(state?["seq"]?.GetValue<long>() == stats.TelemetrySent, $"the hub counted {state?["seq"]} updates, the plugin sent {stats.TelemetrySent}");
                Check(watcher.Epochs == 1, $"the watcher saw {watcher.Epochs} hub epochs");
            }
            Check(stats.TelemetryFailed <= restarts, $"{stats.TelemetryFailed} updates failed to send");
            Check(stats.RecordsSetAside == 0, $"{stats.RecordsSetAside} records were set aside");
            Check(hubQueue.Count == 0, $"{hubQueue.Count} records are still waiting for the hub");

            // Records: ingest got every item exactly once; the hub holds each at most once, and (without a restart
            // that empties its memory) all of them.
            Check(ingested.Count == ingested.Distinct().Count(), "ingest was handed an item twice");
            Check(ingested.ToHashSet().SetEquals(enqueued.Keys), $"ingest got {ingested.Distinct().Count()} of {enqueued.Count} items");
            var storedIds = stored.Select(r => r["id"]!.GetValue<string>()).ToList();
            Check(storedIds.Count == storedIds.Distinct().Count(), "the hub stored a record twice");
            Check(storedIds.All(enqueued.ContainsKey), "the hub holds a record that was never queued");
            if (restarts == 0) {
                Check(storedIds.ToHashSet().SetEquals(enqueued.Keys), $"the hub holds {storedIds.Count} of {enqueued.Count} records");
                Check(stored.All(r => r["k"]!.GetValue<string>() == enqueued[r["id"]!.GetValue<string>()]), "a record's kind differs");
            }
            var pushed = watcher.Records.Select(r => r["id"]!.GetValue<string>()).ToList();
            Check(pushed.Count == pushed.Distinct().Count(), "a record was pushed to the watcher twice");

            // Commands: each ran once and produced one result, whichever way it came.
            foreach (var (id, type, _) in issued) {
                var n = results.Count(r => r.CommandId == id);
                Check(n == 1, $"command {id} ({type}) produced {n} results");
                Check(commandStates[id] == "done" || restarts > 0, $"the hub has command {id} as \"{commandStates[id]}\"");
            }
            var parks = issued.Count(c => c.Type == CommandTypes.ParkMount);
            Check(executor.Parks == parks, $"the mount was parked {executor.Parks} times for {parks} park commands");

            // Night blocks: what the hub holds is what the night log would send.
            foreach (var (key, block) in expectedBlocks) {
                if (!hubBlocks.TryGetValue(key, out var held)) {
                    Check(false, $"night block {key} is not on the hub");
                } else {
                    Check(JsonNode.DeepEquals(JsonNode.Parse(held.ToJsonString()), JsonNode.Parse(block.ToJsonString())), $"night block {key} differs on the hub");
                }
            }

            var numbers = new JsonObject {
                ["minutes"] = Math.Round((loopEnd - started).TotalMinutes, 2), ["seed"] = o.Seed, ["lowBandwidth"] = o.LowBandwidth, ["hubRestarts"] = restarts,
                ["snapshots"] = snapshots, ["snapshotsNotTakenByHubLink"] = unsampled,
                ["firebaseUpdates"] = reference.Updates, ["hubUpdatesSent"] = stats.TelemetrySent, ["hubFullSnapshots"] = stats.FullSnapshotsSent,
                ["hubSeq"] = state?["seq"]?.GetValue<long>(), ["watcherTels"] = watcher.Tels, ["watcherStates"] = watcher.States, ["watcherGaps"] = watcher.Gaps,
                ["telBeforeState"] = watcher.TelBeforeState, ["hubEpochs"] = watcher.Epochs,
                ["finalStateEqual"] = compared.FinalStateEqual, ["sectionValuesMissingOnHub"] = compared.ValuesMissingOnHub,
                ["guideStepsFirebase"] = compared.ReferenceSteps, ["guideStepsHub"] = compared.HubSteps, ["guideStepsMissingOnHub"] = compared.StepsMissingOnHub,
                ["records"] = enqueued.Count, ["recordsIngest"] = ingested.Distinct().Count(), ["recordsHub"] = storedIds.Count, ["recordsAcked"] = stats.RecordsAcked,
                ["recordsDuplicateAcks"] = stats.RecordsDuplicate, ["commands"] = issued.Count, ["commandsAlsoViaIngest"] = issued.Count(c => c.AlsoViaIngest),
                ["commandResults"] = results.Count, ["nightBlocksExpected"] = expectedBlocks.Count, ["nightBlocksHub"] = hubBlocks.Count,
                ["linkConnects"] = stats.Connects, ["linkWarnings"] = log.Warnings, ["hubErrors"] = stats.Errors, ["resyncs"] = stats.Resyncs,
            };
            var text = string.Join(Environment.NewLine, new[] {
                failures.Count == 0 ? "SOAK PASSED" : $"SOAK FAILED ({failures.Count})",
            }.Concat(failures.Select(f => "  FAILED: " + f)).Concat([
                $"ran {(loopEnd - started).TotalMinutes:0.0} min, {snapshots} snapshots, {sim.Frames} frames",
                $"telemetry: Firebase lane {reference.Updates} updates; hub lane sent {stats.TelemetrySent} ({stats.FullSnapshotsSent} full), hub seq {state?["seq"]}, watcher got {watcher.Tels} + {watcher.States} states, gaps {watcher.Gaps}",
                compared.Describe(),
                $"records: queued {enqueued.Count}, ingest {ingested.Distinct().Count()}, hub {storedIds.Count} (acked {stats.RecordsAcked}, duplicate acks {stats.RecordsDuplicate})",
                $"commands: issued {issued.Count} ({issued.Count(c => c.AlsoViaIngest)} also through the simulated check-in), results {results.Count}, parks {executor.Parks}",
                $"night blocks: expected {expectedBlocks.Count}, on the hub {hubBlocks.Count}",
                $"link: connects {stats.Connects}, warnings {log.Warnings}, hub errors {stats.Errors}, resyncs {stats.Resyncs}",
            ]));
            File.WriteAllText(Path.Combine(folder, "report.txt"), text + Environment.NewLine);
            File.WriteAllText(Path.Combine(folder, "report.json"), numbers.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            say(text);

            stop.Cancel();
            try {
                await linkTask.WaitAsync(TimeSpan.FromSeconds(5));
            } catch (Exception) {
            }
            log.Dispose();
            return new SoakReport(failures.Count == 0, failures, text, folder, numbers);
        } finally {
            stop.Cancel();
            hub.Dispose();
            try {
                Directory.Delete(work, recursive: true);
            } catch (Exception) {
            }
        }
    }

    private sealed class CountingExecutor : ICommandExecutor {
        public int Parks;
        public Task AbortSequenceAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopGuidingAsync(CancellationToken token) => Task.CompletedTask;
        public Task ParkMountAsync(CancellationToken token) {
            Interlocked.Increment(ref Parks);
            return Task.CompletedTask;
        }
        public Task CloseDomeAsync(CancellationToken token) => Task.CompletedTask;
        public Task WarmCameraAsync(CancellationToken token) => Task.CompletedTask;
        public bool IsAvailable(string commandType) => true;
        public bool MountConfirmedParked() => true;
    }

    /// <summary>The link's log lines, as NINA's log would get them, in a file; warnings counted.</summary>
    private sealed class SoakLog(string path) : INmLog, IDisposable {
        private readonly StreamWriter writer = new(path, append: false) { AutoFlush = true };
        public int Warnings;
        private void Write(string level, string message) {
            lock (writer) writer.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {level,-7} {message}");
        }
        public void Debug(string message) => Write("DEBUG", message);
        public void Info(string message) => Write("INFO", message);
        public void Warning(string message) {
            Interlocked.Increment(ref Warnings);
            Write("WARNING", message);
        }
        public void Error(string message, Exception? exception = null) {
            Interlocked.Increment(ref Warnings);
            Write("ERROR", message + (exception is null ? "" : " " + exception.Message));
        }
        public void Dispose() {
            lock (writer) writer.Dispose();
        }
    }
}

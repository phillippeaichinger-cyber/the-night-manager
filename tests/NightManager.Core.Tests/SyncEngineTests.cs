using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Outbox;
using NightManager.Core.Security;
using NightManager.Core.Sync;

namespace NightManager.Core.Tests;

public class SyncEngineTests {
    private string root = null!;
    private FakeTimeProvider time = null!;
    private FakeTransport transport = null!;
    private DurableOutbox outbox = null!;
    private ApiCredential? credential;

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-sync-" + Guid.NewGuid().ToString("N"));
        time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 12, 22, 0, 0, TimeSpan.Zero));
        transport = new FakeTransport();
        outbox = new DurableOutbox(root);
        ApiCredential.TryParse("nm2_key1_0123456789abcdef0123456789abcdefXYZ", out credential);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private SyncEngine CreateEngine() => new(
        outbox,
        transport,
        () => credential,
        () => new ClientInfo { RigId = "rig-1", RigName = "Pier 1", SetupId = "rig-1", RigRole = "main", PluginVersion = "2.0.0.0" },
        new SyncOptions(),
        time);

    [Test]
    public async Task NotPaired_SendsNothing() {
        credential = null;
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Event("e1"));

        var outcome = await engine.FlushOnceAsync(CancellationToken.None);

        Assert.That(outcome, Is.EqualTo(FlushOutcome.NotPaired));
        Assert.That(transport.Requests, Is.Empty);
        Assert.That(engine.Status.State, Is.EqualTo(SyncState.NotPaired));
    }

    [Test]
    public void SendingSwitchedOff_QueuesNothing() {
        var sending = false;
        var engine = CreateEngine();
        engine.Accepting = () => sending;
        engine.Enqueue(OutboxTests.Event("e1"));
        Assert.That(outbox.Count, Is.EqualTo(0));

        sending = true;
        engine.Enqueue(OutboxTests.Event("e2"));
        Assert.That(outbox.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Success_SendsSignedBatchAndCompletesItems() {
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Event("e1"));
        engine.UpdateSnapshot(new ObservatorySnapshot { Safety = new SafetyState { Connected = true, IsSafe = true } });
        transport.NextResponses.Enqueue(new ApiResult(200, NmJson.Serialize(new IngestResponse { ObservatoryName = "Sierra Remote" })));

        var outcome = await engine.FlushOnceAsync(CancellationToken.None);

        Assert.That(outcome, Is.EqualTo(FlushOutcome.Sent));
        var request = transport.Requests.Single();
        Assert.That(request.Path, Is.EqualTo(ApiPaths.Ingest));
        Assert.That(request.Credential, Is.SameAs(credential));
        var batch = NmJson.Deserialize<IngestBatch>(request.Json)!;
        Assert.That(batch.Items.Select(i => i.GetType()), Is.EqualTo(new[] { typeof(EventItem), typeof(SnapshotItem) }));
        Assert.That(outbox.Count, Is.Zero);
        Assert.That(engine.Status.State, Is.EqualTo(SyncState.Online));
        Assert.That(engine.Status.ObservatoryName, Is.EqualTo("Sierra Remote"));
    }

    [Test]
    public async Task LockedRig_IsReportedInStatus() {
        var engine = CreateEngine();
        engine.UpdateSnapshot(new ObservatorySnapshot());
        transport.NextResponses.Enqueue(new ApiResult(200, "{\"rigLocked\":true,\"observatoryName\":\"Home\"}"));

        await engine.FlushOnceAsync(CancellationToken.None);

        Assert.That(engine.Status.State, Is.EqualTo(SyncState.Online));
        Assert.That(engine.Status.LastError, Is.EqualTo(SyncEngine.RigLockedMessage));
    }

    [Test]
    public async Task ServerError_KeepsItemsForRetry() {
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Event("e1"));
        transport.NextResponses.Enqueue(new ApiResult(503, null));

        var outcome = await engine.FlushOnceAsync(CancellationToken.None);

        Assert.That(outcome, Is.EqualTo(FlushOutcome.TransientFailure));
        Assert.That(outbox.Count, Is.EqualTo(1));
        Assert.That(engine.Status.State, Is.EqualTo(SyncState.Offline));

        transport.NextResponses.Enqueue(new ApiResult(200, "{}"));
        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.Sent));
        Assert.That(outbox.Count, Is.Zero);
    }

    [Test]
    public async Task NetworkFailure_IsTransient() {
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Event("e1"));
        transport.NextResponses.Enqueue(new ApiResult(0, null, null, "No such host"));

        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.TransientFailure));
        Assert.That(engine.Status.LastError, Is.EqualTo("No such host"));
        Assert.That(outbox.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Unauthorized_StopsAndKeepsData() {
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Event("e1"));
        transport.NextResponses.Enqueue(new ApiResult(401, "{\"error\":\"revoked\"}"));

        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.Unauthorized));
        Assert.That(engine.Status.State, Is.EqualTo(SyncState.Unauthorized));
        Assert.That(outbox.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task ClockStillRefused_IsAClockProblem_NeverPairAgain_AndKeepsData() {
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Event("e1"));
        transport.NextResponses.Enqueue(new ApiResult(401, "{\"error\":\"clock_skew\"}") { ClockSkew = true, ClockCorrection = TimeSpan.FromMinutes(12) });

        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.TransientFailure));
        Assert.That(engine.Status.State, Is.EqualTo(SyncState.Offline)); // not Unauthorized ("Unlinked: pair again")
        Assert.That(engine.Status.LastError, Does.Contain("clock").And.Contain("Windows time settings"));
        Assert.That(engine.Status.LastError, Does.Not.Contain("air again"));
        Assert.That(outbox.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task CorrectedClock_SendsAndSaysHowFarOffTheClockIs() {
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Event("e1"));
        transport.NextResponses.Enqueue(new ApiResult(200, "{}") { ClockCorrection = TimeSpan.FromMinutes(-7.2) });

        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.Sent));
        Assert.That(engine.Status.State, Is.EqualTo(SyncState.Online));
        Assert.That(engine.Status.LastError, Is.EqualTo("Your PC's clock is 7 minutes off. Night Manager corrected for it, but please fix the Windows time settings."));
        Assert.That(SyncEngine.ClockMessage(TimeSpan.FromSeconds(20)), Is.Null); // a few seconds isn't "off"
    }

    [Test]
    public async Task BadRequest_DropsBatchSoQueueNeverWedges() {
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Event("poison"));
        transport.NextResponses.Enqueue(new ApiResult(400, "{\"error\":\"bad\"}"));

        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.Rejected));
        Assert.That(outbox.Count, Is.Zero);
    }

    [Test]
    public async Task Zoom_pictures_go_each_to_its_own_link_and_only_those_the_server_granted() {
        var engine = CreateEngine();
        var pictures = new[] {
            new NightManager.Core.Analysis.ZoomPicture("overview", 0, 0, 0, 1600, 1069, [9, 9, 9, 9]),
            new NightManager.Core.Analysis.ZoomPicture("0-3-2", 0, 3, 2, 512, 512, [1, 1, 1]),
            new NightManager.Core.Analysis.ZoomPicture("0-4-2", 0, 4, 2, 512, 512, [2, 2]),
        };
        var (item, blob) = NightManager.Core.Analysis.ZoomPack.Build("z1", time.GetUtcNow(), "req1", "f1", null, new NightManager.Core.Analysis.ZoomGrid(6248, 4176), "s-f1", pictures);
        engine.Enqueue(item, blob);
        // The server granted the overview and one tile (the day's cap took the other), named a tile the item doesn't
        // have, and a link for an item that isn't in this batch: only the two real ones are sent, once each.
        transport.NextResponses.Enqueue(new ApiResult(200, NmJson.Serialize(new IngestResponse {
            Uploads = [
                new BlobUpload { ItemId = "z1#0-4-2", Url = "https://storage.example/zoom/0-4-2" },
                new BlobUpload { ItemId = "z1#overview", Url = "https://storage.example/zoom/overview" },
                new BlobUpload { ItemId = "z1#0-9-9", Url = "https://storage.example/zoom/none" },
                new BlobUpload { ItemId = "other#0-3-2", Url = "https://storage.example/zoom/other" },
            ]
        })));

        await engine.FlushOnceAsync(CancellationToken.None);

        Assert.That(transport.Uploads.Select(u => u.Upload.Url), Is.EqualTo(new[] { "https://storage.example/zoom/0-4-2", "https://storage.example/zoom/overview" }));
        Assert.That(transport.Uploads[0].Bytes, Is.EqualTo(new byte[] { 2, 2 }));
        Assert.That(transport.Uploads[1].Bytes, Is.EqualTo(new byte[] { 9, 9, 9, 9 }));
        Assert.That(outbox.Count, Is.Zero);
        // No cut-out part files are left beside the outbox's own.
        Assert.That(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories), Is.Empty);
    }

    [Test]
    public async Task Thumbnails_AreUploadedToSignedUrlsFromResponse() {
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Frame("f1"), new byte[] { 9, 9, 9 });
        engine.Enqueue(OutboxTests.Frame("f2"), new byte[] { 8 });
        transport.NextResponses.Enqueue(new ApiResult(200, NmJson.Serialize(new IngestResponse {
            Uploads = [new BlobUpload { ItemId = "f2", Url = "https://storage.example/f2" }]
        })));

        await engine.FlushOnceAsync(CancellationToken.None);

        var upload = transport.Uploads.Single();
        Assert.That(upload.Upload.Url, Is.EqualTo("https://storage.example/f2"));
        Assert.That(upload.Bytes, Is.EqualTo(new byte[] { 8 }));
        Assert.That(outbox.Count, Is.Zero);
    }

    [Test]
    public async Task Commands_InResponseAreRaised() {
        var engine = CreateEngine();
        engine.UpdateSnapshot(new ObservatorySnapshot());
        IReadOnlyList<RemoteCommand>? received = null;
        engine.CommandsReceived += (_, commands) => received = commands;
        transport.NextResponses.Enqueue(new ApiResult(200, NmJson.Serialize(new IngestResponse {
            Commands = [new RemoteCommand { Id = "c1", Type = CommandTypes.AbortSequence, IssuedAt = time.GetUtcNow(), ExpiresAt = time.GetUtcNow().AddMinutes(5) }]
        })));

        await engine.FlushOnceAsync(CancellationToken.None);

        Assert.That(received, Has.Count.EqualTo(1));
        Assert.That(received![0].Type, Is.EqualTo(CommandTypes.AbortSequence));
    }

    [Test]
    public async Task Snapshot_IsCoalescedAndPacedByHeartbeat() {
        var engine = CreateEngine();
        engine.UpdateSnapshot(new ObservatorySnapshot());
        transport.RespondOkForever = true;

        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.Sent));

        // Unchanged state right after sending: nothing to do.
        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.NothingToSend));

        // Many changes within the pacing window coalesce into a single snapshot.
        engine.UpdateSnapshot(new ObservatorySnapshot { Camera = new CameraState { Temperature = -5 } });
        engine.UpdateSnapshot(new ObservatorySnapshot { Camera = new CameraState { Temperature = -6 } });
        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.NothingToSend));

        // Wobbling readings must not make a check-in every few seconds: a status-only change waits 20 s.
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.NothingToSend));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.Sent));
        var snapshot = (SnapshotItem)NmJson.Deserialize<IngestBatch>(transport.Requests.Last().Json)!.Items.Single();
        Assert.That(snapshot.Snapshot.Camera!.Temperature, Is.EqualTo(-6));

        // With no changes, the heartbeat still proves the observatory is alive.
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.Sent));
    }

    [Test]
    public async Task RunLoop_RetriesAfterBackoffAndDeliversQueuedData() {
        var engine = CreateEngine();
        engine.Enqueue(OutboxTests.Event("e1"));
        transport.NextResponses.Enqueue(new ApiResult(503, null));
        transport.RespondOkForever = true;
        using var cts = new CancellationTokenSource();

        var loop = engine.RunAsync(cts.Token);
        await WaitUntil(() => transport.Requests.Count >= 1);
        Assert.That(outbox.Count, Is.EqualTo(1));

        // Advance fake time gradually: the loop registers its backoff timer asynchronously.
        await WaitUntil(() => {
            time.Advance(TimeSpan.FromSeconds(1));
            return outbox.Count == 0;
        });

        cts.Cancel();
        await loop;
        Assert.That(transport.Requests, Has.Count.GreaterThanOrEqualTo(2));
    }

    private static async Task WaitUntil(Func<bool> condition) {
        for (var i = 0; i < 200 && !condition(); i++) {
            await Task.Delay(10);
        }

        Assert.That(condition(), Is.True, "Condition not reached in time.");
    }

    internal sealed class FakeTransport : IApiTransport {
        public List<(string Path, string Json, ApiCredential? Credential)> Requests { get; } = [];

        public List<(BlobUpload Upload, byte[] Bytes)> Uploads { get; } = [];

        public Queue<ApiResult> NextResponses { get; } = new();

        public bool RespondOkForever { get; set; }

        public Task<ApiResult> PostJsonAsync(string path, string json, ApiCredential? credential, CancellationToken token) {
            lock (Requests) {
                Requests.Add((path, json, credential));
                var result = NextResponses.Count > 0 ? NextResponses.Dequeue() : RespondOkForever ? new ApiResult(200, "{}") : new ApiResult(0, null, null, "No response scripted");
                return Task.FromResult(result);
            }
        }

        public Task<ApiResult> UploadBlobAsync(BlobUpload upload, string filePath, string contentType, CancellationToken token) {
            Uploads.Add((upload, File.ReadAllBytes(filePath)));
            return Task.FromResult(new ApiResult(200, null));
        }
    }
}

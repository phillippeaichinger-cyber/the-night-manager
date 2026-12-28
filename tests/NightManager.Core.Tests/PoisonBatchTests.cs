using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Contracts;
using NightManager.Core.Outbox;
using NightManager.Core.Security;
using NightManager.Core.Sync;

namespace NightManager.Core.Tests;

/// <summary>
/// A batch the server fails on (500) every time used to block the queue for good (a NINA 3.3 tester, 12–26 Nov 2026).
/// The engine halves the batch down to the item at fault and sets it aside, but only once a status-only probe has
/// shown the server healthy, so an outage never costs good items.
/// </summary>
public class PoisonBatchTests {
    private string root = null!;
    private DurableOutbox outbox = null!;
    private ServerStub server = null!;
    private ApiCredential? credential;

    [SetUp]
    public void SetUp() {
        root = Path.Combine(Path.GetTempPath(), "nm-poison-" + Guid.NewGuid().ToString("N"));
        outbox = new DurableOutbox(root);
        server = new ServerStub();
        ApiCredential.TryParse("nm2_key1_0123456789abcdef0123456789abcdefXYZ", out credential);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private SyncEngine Engine() {
        var engine = new SyncEngine(outbox, server, () => credential,
            () => new ClientInfo { RigId = "rig-1", RigName = "Pier 1", SetupId = "rig-1", RigRole = "main", PluginVersion = "2.3.1.0" },
            new SyncOptions(), new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 22, 0, 0, TimeSpan.Zero)));
        engine.UpdateSnapshot(new ObservatorySnapshot { Safety = new SafetyState { Connected = true, IsSafe = true } });
        return engine;
    }

    private static async Task Drain(SyncEngine engine, int flushes) {
        for (var i = 0; i < flushes; i++) {
            await engine.FlushOnceAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task OneBadItem_IsSetAside_AndTheRestArrive() {
        var engine = Engine();
        for (var i = 0; i < 40; i++) {
            engine.Enqueue(OutboxTests.Event(i == 17 ? "poison" : $"good{i}"));
        }
        server.FailsOn = "poison";

        await Drain(engine, 40);

        Assert.That(outbox.Count, Is.EqualTo(0));
        Assert.That(server.Delivered, Has.Count.EqualTo(39));
        Assert.That(server.Delivered, Does.Not.Contain("poison"));
        Assert.That(Directory.GetFiles(outbox.SetAsideDirectory).Single(), Does.Contain("poison"));
        // Back to full batches and heartbeats afterwards.
        server.Requests.Clear();
        engine.Enqueue(OutboxTests.Event("later1"));
        engine.Enqueue(OutboxTests.Event("later2"));
        await engine.FlushOnceAsync(CancellationToken.None);
        Assert.That(server.Requests.Single(), Does.Contain("later1").And.Contain("later2"));
    }

    [Test]
    public async Task ServerDownForEverything_NothingIsSetAside() {
        var engine = Engine();
        for (var i = 0; i < 40; i++) {
            engine.Enqueue(OutboxTests.Event($"good{i}"));
        }
        server.Down = true;

        await Drain(engine, 60);

        Assert.That(outbox.Count, Is.EqualTo(40));
        Assert.That(Directory.Exists(outbox.SetAsideDirectory) ? Directory.GetFiles(outbox.SetAsideDirectory) : [], Is.Empty);

        // When it comes back, everything goes.
        server.Down = false;
        await Drain(engine, 20);
        Assert.That(outbox.Count, Is.EqualTo(0));
        Assert.That(server.Delivered, Has.Count.EqualTo(40));
    }

    [Test]
    public async Task ServerDown_NarrowingBacksOffLikeAnyOtherFailure() {
        var engine = Engine();
        for (var i = 0; i < 40; i++) {
            engine.Enqueue(OutboxTests.Event($"good{i}"));
        }
        server.Down = true;

        // Every 500 in a row, halving steps included, waits at least the backoff for that many failures (−20% jitter):
        // a real outage is never hit every 2 s while the batch is being halved.
        var outcomes = new List<FlushOutcome>();
        for (var failures = 1; failures <= 12; failures++) {
            var outcome = await engine.FlushOnceAsync(CancellationToken.None);
            outcomes.Add(outcome);
            var floor = 0.8 * Math.Min(300, 2 * Math.Pow(2, failures - 1));
            Assert.That(engine.DelayAfter(outcome).TotalSeconds, Is.GreaterThanOrEqualTo(Math.Max(1, floor)), $"after 500 number {failures} ({outcome})");
        }
        Assert.That(outcomes, Does.Contain(FlushOutcome.Narrowing), "the halving still happens");

        // Back up: one success resets the wait.
        server.Down = false;
        Assert.That(await engine.FlushOnceAsync(CancellationToken.None), Is.EqualTo(FlushOutcome.Sent));
        Assert.That(engine.DelayAfter(FlushOutcome.Sent), Is.EqualTo(new SyncOptions().MinFlushInterval));
    }

    [Test]
    public async Task AWobbleThatClears_SetsNothingAside() {
        var engine = Engine();
        for (var i = 0; i < 10; i++) {
            engine.Enqueue(OutboxTests.Event($"good{i}"));
        }
        server.FailNext = 3;

        await Drain(engine, 20);

        Assert.That(outbox.Count, Is.EqualTo(0));
        Assert.That(server.Delivered, Has.Count.EqualTo(10));
        Assert.That(Directory.Exists(outbox.SetAsideDirectory) ? Directory.GetFiles(outbox.SetAsideDirectory) : [], Is.Empty);
    }

    /// <summary>Answers 500 to any batch holding the bad item (or to everything while down), 200 otherwise.</summary>
    private sealed class ServerStub : IApiTransport {
        public string? FailsOn { get; set; }
        public bool Down { get; set; }
        public int FailNext { get; set; }
        public List<string> Requests { get; } = [];
        public List<string> Delivered { get; } = [];

        public Task<ApiResult> PostJsonAsync(string path, string json, ApiCredential? credential, CancellationToken token) {
            Requests.Add(json);
            if (Down || (FailsOn is not null && json.Contains($"\"{FailsOn}\"", StringComparison.Ordinal)) || FailNext-- > 0) {
                return Task.FromResult(new ApiResult(500, "{\"error\":\"internal\"}"));
            }
            foreach (var part in json.Split("\"id\":\"").Skip(1)) {
                var id = part[..part.IndexOf('"')];
                if (id.StartsWith("good", StringComparison.Ordinal) || id.StartsWith("later", StringComparison.Ordinal)) {
                    Delivered.Add(id);
                }
            }
            return Task.FromResult(new ApiResult(200, "{}"));
        }

        public Task<ApiResult> UploadBlobAsync(BlobUpload upload, string filePath, string contentType, CancellationToken token) =>
            Task.FromResult(new ApiResult(200, null));
    }
}

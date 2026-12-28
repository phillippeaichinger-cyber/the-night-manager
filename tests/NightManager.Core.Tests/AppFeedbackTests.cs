using Microsoft.Extensions.Time.Testing;
using NightManager.Core.Analysis;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Outbox;
using NightManager.Core.Security;
using NightManager.Core.Sequencing;
using NightManager.Core.Sync;

namespace NightManager.Core.Tests;

/// <summary>The owner's 5 Nov feedback: stale status lines, stuck autofocus, sequence messages, Start sequence.</summary>
public class AppFeedbackTests {
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 20, 0, 0, TimeSpan.Zero);

    private static ActivityLine Line(string source, string text, DateTimeOffset? until = null) => new() { Source = source, Text = text, Until = until };

    // MARK: NINA status

    [Test]
    public void Connecting_is_dropped_for_a_device_that_is_connected() {
        var bar = new StatusBar();
        var lines = bar.Fresh([Line("Weather", "Connecting"), Line("Camera", "Connecting")], Now, false, false, "Sequence",
            s => s == "Weather" ? true : s == "Camera" ? false : null);
        Assert.That(lines.Select(l => l.Source), Is.EqualTo(new[] { "Camera" }));
        Assert.That(StatusBar.Compose(bar.Fresh([Line("Weather", "Connecting")], Now, false, false, "Sequence", _ => true), "Sequence", new SequenceState(), null).State,
            Is.EqualTo(ActivityStates.Idle));
    }

    [Test]
    public void A_line_left_behind_goes_after_ten_quiet_minutes_and_nina_is_idle() {
        var bar = new StatusBar();
        var stuck = Line("Autofocus", "Moving focuser");
        Assert.That(bar.Fresh([stuck], Now, false, false, "Sequence", _ => null), Has.Count.EqualTo(1));
        Assert.That(bar.Fresh([stuck], Now.AddMinutes(9), false, false, "Sequence", _ => null), Has.Count.EqualTo(1));
        var later = bar.Fresh([stuck], Now.AddMinutes(10), false, false, "Sequence", _ => null);
        Assert.That(later, Is.Empty);
        Assert.That(StatusBar.Compose(later, "Sequence", new SequenceState(), null).Headline, Is.EqualTo("Idle"));
    }

    [Test]
    public void A_changing_line_a_countdown_and_the_running_sequence_stay() {
        var bar = new StatusBar();
        bar.Fresh([Line("Autofocus", "Point 3"), Line("Sequence", "Waiting for safe"), Line("Dome", "Waiting", Now.AddHours(2))], Now, true, false, "Sequence", _ => null);
        var lines = bar.Fresh([Line("Autofocus", "Point 4"), Line("Sequence", "Waiting for safe"), Line("Dome", "Waiting", Now.AddHours(2))], Now.AddMinutes(90), true, false, "Sequence", _ => null);
        Assert.That(lines.Select(l => l.Source), Is.EqualTo(new[] { "Autofocus", "Sequence", "Dome" }));
    }

    [Test]
    public void While_busy_other_lines_get_an_hour() {
        var bar = new StatusBar();
        var line = Line("Guider", "Settling");
        bar.Fresh([line], Now, true, false, "Sequence", _ => null);
        Assert.That(bar.Fresh([line], Now.AddMinutes(30), true, false, "Sequence", _ => null), Has.Count.EqualTo(1));
        Assert.That(bar.Fresh([line], Now.AddMinutes(61), true, false, "Sequence", _ => null), Is.Empty);
    }

    [Test]
    public void An_autofocus_cut_off_is_given_up_even_if_the_sequence_still_seems_to_run_it() {
        var tracker = new AutofocusTracker();
        tracker.Start(Now, "NINA", "L", 5, 1000);
        Assert.That(tracker.Tick(Now.AddMinutes(30), stillRunningInSequence: true), Is.Null);
        var gaveUp = tracker.Tick(Now.AddMinutes(46), stillRunningInSequence: true);
        Assert.That(gaveUp?.Status, Is.EqualTo(AutofocusStatus.Failed));
        // And gone from the snapshot a quarter of an hour later.
        tracker.Tick(Now.AddMinutes(62), false);
        Assert.That(tracker.Current, Is.Null);
    }

    // MARK: Sequence messages

    [Test]
    public void Long_titles_and_messages_are_clipped_to_what_the_server_keeps() {
        var title = new string('t', 400);
        var message = new string('m', 2500);
        Assert.That(EventText.Clip(title, EventText.MaxTitle)!.Length, Is.EqualTo(EventText.MaxTitle));
        Assert.That(EventText.Clip(message, EventText.MaxMessage)!, Has.Length.EqualTo(EventText.MaxMessage).And.EndsWith("…"));
        Assert.That(EventText.Clip("short", 300), Is.EqualTo("short"));
        Assert.That(EventText.Clip(null, 300), Is.Null);
    }

    private static (SyncEngine Engine, SyncEngineTests.FakeTransport Transport, string Root) Engine() {
        var root = Path.Combine(Path.GetTempPath(), "nm-feedback-" + Guid.NewGuid().ToString("N"));
        ApiCredential.TryParse("nm2_key1_0123456789abcdef0123456789abcdefXYZ", out var credential);
        var transport = new SyncEngineTests.FakeTransport();
        var engine = new SyncEngine(new DurableOutbox(root), transport, () => credential,
            () => new ClientInfo { RigId = "rig-1", RigName = "Pier 1", SetupId = "rig-1", RigRole = "main", PluginVersion = "2.1.4.0" },
            new SyncOptions(), new FakeTimeProvider(Now));
        return (engine, transport, root);
    }

    [Test]
    public async Task A_watched_message_is_reported_delivered_once_the_server_takes_it() {
        var (engine, transport, root) = Engine();
        try {
            var watch = engine.Watch("msg-1");
            engine.Enqueue(OutboxTests.Event("msg-1"));
            Assert.That(watch.IsCompleted, Is.False);
            transport.NextResponses.Enqueue(new ApiResult(200, NmJson.Serialize(new IngestResponse { ObservatoryName = "Home" })));
            await engine.FlushOnceAsync(CancellationToken.None);
            Assert.That(await watch, Is.EqualTo(new ItemDelivery(true, null)));
        } finally {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task A_watched_message_says_why_when_the_rig_is_over_the_plan_or_refused() {
        var (engine, transport, root) = Engine();
        try {
            var locked = engine.Watch("msg-1");
            engine.Enqueue(OutboxTests.Event("msg-1"));
            transport.NextResponses.Enqueue(new ApiResult(200, "{\"rigLocked\":true}"));
            await engine.FlushOnceAsync(CancellationToken.None);
            Assert.That((await locked).Problem, Is.EqualTo(SyncEngine.RigLockedMessage));

            var refused = engine.Watch("msg-2");
            engine.Enqueue(OutboxTests.Event("msg-2"));
            transport.NextResponses.Enqueue(new ApiResult(400, "{\"error\":\"bad\"}"));
            await engine.FlushOnceAsync(CancellationToken.None);
            Assert.That((await refused).Delivered, Is.False);
            Assert.That((await refused).Problem, Does.Contain("400"));
        } finally {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task Offline_the_watch_stays_open_and_the_item_queued() {
        var (engine, transport, root) = Engine();
        try {
            var watch = engine.Watch("msg-1");
            engine.Enqueue(OutboxTests.Event("msg-1"));
            transport.NextResponses.Enqueue(new ApiResult(0, null, Error: "No route to host"));
            await engine.FlushOnceAsync(CancellationToken.None);
            Assert.That(watch.IsCompleted, Is.False);
            engine.Unwatch("msg-1");
        } finally {
            Directory.Delete(root, true);
        }
    }

    // MARK: Start sequence

    [Test]
    public void Listing_sequences_is_a_harmless_move_action() {
        Assert.That(EquipmentActions.ByName["sequence.list"].Type, Is.EqualTo(CommandTypes.Move));
        Assert.That(EquipmentActions.ByName["sequence.list"].WhileSequenceRuns, Is.True);
        var start = new RemoteCommand { Id = "c1", Type = CommandTypes.Move, IssuedAt = Now, ExpiresAt = Now.AddMinutes(5), Args = new Dictionary<string, string> { ["action"] = "sequence.start", ["file"] = "Galaxy.json" } };
        Assert.That(EquipmentActions.Refusal(start, sequenceRunning: true, controlsMount: true), Does.Contain("sequence is running"));
        Assert.That(EquipmentActions.Refusal(start, sequenceRunning: false, controlsMount: false), Is.Null);
    }

    [Test]
    public void Sequence_files_newest_first_without_templates_targets_or_backups() {
        var root = Path.Combine(Path.GetTempPath(), "nm-seqfiles-" + Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(Path.Combine(root, "Targets"));
            Directory.CreateDirectory(Path.Combine(root, "NightManager backups"));
            Directory.CreateDirectory(Path.Combine(root, "Winter"));
            void Write(string path, int minutesAgo) {
                File.WriteAllText(Path.Combine(root, path), "{}");
                File.SetLastWriteTimeUtc(Path.Combine(root, path), Now.UtcDateTime.AddMinutes(-minutesAgo));
            }
            Write("Galaxy night.json", 60);
            Write("Flats.json", 5);
            Write("Narrowband.template.json", 1);
            Write("Targets/M31.json", 1);
            Write("NightManager backups/Before phone sequence.json", 1);
            Write("Winter/Orion mosaic.json", 30);
            Write("notes.txt", 1);

            var files = SequenceFiles.Scan(root, [Path.Combine(root, "Targets")]);
            Assert.That(files.Select(f => f.Path), Is.EqualTo(new[] { "Flats.json", "Winter/Orion mosaic.json", "Galaxy night.json" }));
            Assert.That(files[1].Name, Is.EqualTo("Orion mosaic"));
            Assert.That(files[0].ModifiedAt, Is.EqualTo(Now.AddMinutes(-5)));
            Assert.That(SequenceFiles.Scan(Path.Combine(root, "missing")), Is.Empty);
        } finally {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void A_picked_file_must_be_a_sequence_inside_the_folder() {
        var root = Path.Combine(Path.GetTempPath(), "nm-seqpick-" + Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(Path.Combine(root, "Winter"));
            File.WriteAllText(Path.Combine(root, "Winter", "Orion.json"), "{}");
            File.WriteAllText(Path.Combine(root, "A.template.json"), "{}");
            Assert.That(SequenceFiles.Resolve(root, "Winter/Orion.json"), Is.EqualTo(Path.Combine(root, "Winter", "Orion.json")));
            Assert.Throws<InvalidOperationException>(() => SequenceFiles.Resolve(root, "../outside.json"));
            Assert.Throws<InvalidOperationException>(() => SequenceFiles.Resolve(root, "/etc/passwd.json"));
            Assert.Throws<InvalidOperationException>(() => SequenceFiles.Resolve(root, "A.template.json"));
            Assert.That(() => SequenceFiles.Resolve(root, "Gone.json"), Throws.InvalidOperationException.With.Message.Contains("isn't in NINA's sequence folder any more"));
            Assert.Throws<InvalidOperationException>(() => SequenceFiles.Resolve(null, "Winter/Orion.json"));
        } finally {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void Connect_progress_and_device_outcomes_reach_the_snapshot_json() {
        var json = NmJson.Serialize(new ObservatorySnapshot {
            Control = new ControlState {
                Action = "connect", Job = "Connecting 3 of 6 · Focuser", Step = 3, Steps = 6, StepName = "Focuser",
                LastDevices = [new DeviceOutcome { Device = "rotator", Name = "Rotator", Ok = false, Reason = "didn't answer within 30 s" }],
            },
            Sequence = new SequenceState { StartAllowed = true, Loaded = true, Files = [new SequenceFile { Name = "Galaxy", Path = "Galaxy.json", ModifiedAt = Now }] },
        });
        Assert.That(json, Does.Contain("\"step\":3").And.Contain("\"steps\":6").And.Contain("\"stepName\":\"Focuser\""));
        Assert.That(json, Does.Contain("\"lastDevices\":[{\"device\":\"rotator\",\"name\":\"Rotator\",\"ok\":false,\"reason\":\"didn\\u0027t answer within 30 s\"}]"));
        Assert.That(json, Does.Contain("\"startAllowed\":true").And.Contain("\"loaded\":true").And.Contain("\"files\":[{\"name\":\"Galaxy\",\"path\":\"Galaxy.json\""));
    }
}

using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.Scheduler;

namespace NightManager.Core.Tests;

/// <summary>Tonight's plan never contradicts what TS is imaging (tester report, 20 Nov 2026, demo names).</summary>
public class SchedulerPlanMergeTests {
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 4, 3, 0, TimeSpan.Zero);

    private static PlanEntry Stretch(string name, DateTimeOffset start, DateTimeOffset end, string filter = "L", int count = 10, double seconds = 300) => new() {
        TargetId = name.Replace(' ', '-'), TargetName = name, ProjectName = "Demo project", Start = start, End = end,
        Exposures = [new PlanExposure { Filter = filter, ExposureSeconds = seconds, Count = count }],
    };

    private static SchedulerState Imaging(string name, DateTimeOffset? plannedEnd) => new() {
        Status = SchedulerStatus.Imaging, ProjectName = "Mosaic", TargetName = name, Filter = "NBZ", ExposureSeconds = 600,
        PlannedEnd = plannedEnd, UpdatedAt = Now.AddMinutes(-40),
    };

    [Test]
    public void The_target_being_imaged_leads_the_plan_until_its_block_ends() {
        // TS's preview from scratch chose M 42 for now; TS is really on a mosaic panel until 04:40.
        var preview = new[] {
            Stretch("M 42", Now.AddMinutes(-62), Now.AddMinutes(13)),
            Stretch("NGC 2237", Now.AddMinutes(13), Now.AddMinutes(73), "NBZ", 6, 600),
        };
        var plan = SchedulerPlanMerge.Merge(Imaging("Sh2 240 Panel 2", Now.AddMinutes(37)), preview, Now);

        Assert.Multiple(() => {
            Assert.That(plan, Has.Count.EqualTo(2));
            Assert.That(plan[0].Live, Is.True);
            Assert.That(plan[0].TargetName, Is.EqualTo("Sh2 240 Panel 2"));
            Assert.That(plan[0].ProjectName, Is.EqualTo("Mosaic"));
            Assert.That(plan[0].Start, Is.EqualTo(Now.AddMinutes(-40)));
            Assert.That(plan[0].End, Is.EqualTo(Now.AddMinutes(37)));
            Assert.That(plan[0].Exposures.Single().Filter, Is.EqualTo("NBZ"));
            Assert.That(plan[0].Exposures.Single().Count, Is.EqualTo(7), "10-minute subs that fit in the 77-minute block");
            Assert.That(plan[0].Exposures.Single().ExposureSeconds, Is.EqualTo(600));
            // M 42 ended inside the live block, so it's gone; NGC 2237 starts when the panel's block ends.
            Assert.That(plan[1].TargetName, Is.EqualTo("NGC 2237"));
            Assert.That(plan[1].Live, Is.Null);
            Assert.That(plan[1].Start, Is.EqualTo(Now.AddMinutes(37)));
            Assert.That(plan[1].End, Is.EqualTo(Now.AddMinutes(73)));
        });
    }

    [Test]
    public void A_preview_that_agrees_lends_its_exposures_and_id() {
        var preview = new[] { Stretch("Sh2 240 Panel 2", Now.AddMinutes(-50), Now.AddMinutes(37), "NBZ", 8, 600) };
        var plan = SchedulerPlanMerge.Merge(Imaging("sh2 240 panel 2", Now.AddMinutes(37)), preview, Now);

        Assert.That(plan, Has.Count.EqualTo(1));
        Assert.That(plan[0].Live, Is.True);
        Assert.That(plan[0].TargetId, Is.EqualTo("Sh2-240-Panel-2"));
        Assert.That(plan[0].Start, Is.EqualTo(Now.AddMinutes(-50)));
        Assert.That(plan[0].Exposures.Single().Count, Is.EqualTo(8));
    }

    private static readonly SchedulerProject[] Projects = [
        new() {
            Id = "p1", Name = "Mosaic", State = "active", Priority = "normal",
            Targets = [
                new SchedulerTarget { Id = "guid-panel-2", Name = "Sh2 240 Panel 2", Exposures = [new SchedulerExposurePlan { Filter = "NBZ", ExposureSeconds = 300 }] },
                new SchedulerTarget { Id = "guid-panel-3", Name = "Sh2 240 Panel 3" },
            ],
        },
        new() { Id = "p2", Name = "Other", State = "active", Priority = "normal", Targets = [new SchedulerTarget { Id = "guid-other", Name = "Sh2 240 Panel 2" }] },
    ];

    [Test]
    public void The_live_target_takes_its_id_from_the_scheduler_database_when_the_preview_starts_after_it() {
        // The preview is asked from the live block's end, so it has no stretch for the live target.
        var preview = new[] { Stretch("NGC 2237", Now.AddMinutes(37), Now.AddMinutes(97), "NBZ", 6, 600) };
        var plan = SchedulerPlanMerge.Merge(Imaging("sh2 240 panel 2", Now.AddMinutes(37)), preview, Now, projects: Projects);

        Assert.That(plan[0].Live, Is.True);
        Assert.That(plan[0].TargetId, Is.EqualTo("guid-panel-2"), "the target in the announced project, not the namesake elsewhere");
        Assert.That(plan[0].Exposures.Single().Filter, Is.EqualTo("NBZ"));
        Assert.That(plan[0].Exposures.Single().Count, Is.GreaterThan(0));

        // No exposure time announced: the target's exposure plan for that filter gives it.
        var noSeconds = Imaging("Sh2 240 Panel 2", Now.AddMinutes(37)) with { ExposureSeconds = null };
        var fromDb = SchedulerPlanMerge.Merge(noSeconds, preview, Now, projects: Projects)[0];
        Assert.That(fromDb.Exposures.Single().ExposureSeconds, Is.EqualTo(300));
        Assert.That(fromDb.Exposures.Single().Count, Is.EqualTo(15));
    }

    [Test]
    public void A_live_block_never_says_zero_subs() {
        var preview = new[] { Stretch("NGC 2237", Now.AddMinutes(37), Now.AddMinutes(97)) };
        // Exposure time unknown everywhere: the line is left out, not sent as "0 × NBZ".
        var unknown = Imaging("Sh2 240 Panel 2", Now.AddMinutes(37)) with { ExposureSeconds = null };
        var plan = SchedulerPlanMerge.Merge(unknown, preview, Now);
        Assert.That(plan[0].Exposures, Is.Empty);
        Assert.That(plan[0].TargetId, Is.Null);
        // A block shorter than one sub: nothing to count either.
        var shortBlock = Imaging("Sh2 240 Panel 2", Now.AddMinutes(3)) with { UpdatedAt = Now.AddMinutes(-2) };
        Assert.That(SchedulerPlanMerge.Merge(shortBlock, preview, Now)[0].Exposures, Is.Empty);
        // Never a count of 0 from anywhere.
        Assert.That(SchedulerPlanMerge.Merge(Imaging("Sh2 240 Panel 2", Now.AddMinutes(37)), preview, Now, projects: Projects)
            .SelectMany(p => p.Exposures), Has.None.Matches<PlanExposure>(e => e.Count <= 0));
    }

    [Test]
    public void A_stopped_sequence_has_no_live_block() {
        // TS's last announcement (imaging until 04:40) outlives the sequence being stopped.
        var preview = new[] { Stretch("NGC 2237", Now.AddMinutes(10), Now.AddMinutes(70)) };
        var live = Imaging("Sh2 240 Panel 2", Now.AddMinutes(37));
        Assert.That(SchedulerPlanMerge.Merge(live, preview, Now, sequenceRunning: false), Is.SameAs(preview));
        Assert.That(SchedulerPlanMerge.PreviewStart(live, Now, sequenceRunning: false), Is.EqualTo(Now));
        Assert.That(SchedulerPlanMerge.Merge(live, preview, Now, sequenceRunning: true)[0].Live, Is.True);
    }

    [Test]
    public void The_preview_is_asked_from_the_end_of_the_live_block() {
        Assert.Multiple(() => {
            Assert.That(SchedulerPlanMerge.PreviewStart(Imaging("A", Now.AddMinutes(37)), Now), Is.EqualTo(Now.AddMinutes(37)));
            Assert.That(SchedulerPlanMerge.PreviewStart(Imaging("A", Now.AddMinutes(-5)), Now), Is.EqualTo(Now), "a block that's over");
            Assert.That(SchedulerPlanMerge.PreviewStart(Imaging("A", null), Now), Is.EqualTo(Now));
            Assert.That(SchedulerPlanMerge.PreviewStart(Imaging("A", Now.AddDays(2)), Now), Is.EqualTo(Now), "not trusted");
            Assert.That(SchedulerPlanMerge.PreviewStart(new SchedulerState { Status = SchedulerStatus.Stopped }, Now), Is.EqualTo(Now));
            Assert.That(SchedulerPlanMerge.PreviewStart(null, Now), Is.EqualTo(Now));
        });
    }

    [Test]
    public void Without_a_planned_end_the_live_target_takes_the_previews_current_stretch() {
        var preview = new[] {
            Stretch("M 42", Now.AddMinutes(-62), Now.AddMinutes(13)),
            Stretch("NGC 2237", Now.AddMinutes(13), Now.AddMinutes(73)),
        };
        var plan = SchedulerPlanMerge.Merge(Imaging("Sh2 240 Panel 2", null), preview, Now);

        Assert.That(plan.Select(p => p.TargetName), Is.EqualTo(new[] { "Sh2 240 Panel 2", "NGC 2237" }));
        Assert.That(plan[0].End, Is.EqualTo(Now.AddMinutes(13)));
    }

    [Test]
    public void Waiting_leads_with_the_wait_and_stopped_leaves_the_preview_alone() {
        var preview = new[] { Stretch("NGC 2237", Now.AddMinutes(10), Now.AddMinutes(70)) };
        var waiting = SchedulerPlanMerge.Merge(new SchedulerState { Status = SchedulerStatus.Waiting, WaitUntil = Now.AddMinutes(20), UpdatedAt = Now.AddMinutes(-1) }, preview, Now);
        Assert.That(waiting[0].Wait && waiting[0].Live == true, Is.True);
        Assert.That(waiting[1].Start, Is.EqualTo(Now.AddMinutes(20)));

        Assert.That(SchedulerPlanMerge.Merge(new SchedulerState { Status = SchedulerStatus.Stopped }, preview, Now), Is.SameAs(preview));
        Assert.That(SchedulerPlanMerge.Merge(null, preview, Now), Is.SameAs(preview));
    }

    [Test]
    public void Forecast_entries_leave_live_out_of_the_json() {
        Assert.That(NmJson.Serialize(Stretch("M 42", Now, Now.AddHours(1))), Does.Not.Contain("live"));
        Assert.That(NmJson.Serialize(Stretch("M 42", Now, Now.AddHours(1)) with { Live = true }), Does.Contain("\"live\":true"));
    }
}

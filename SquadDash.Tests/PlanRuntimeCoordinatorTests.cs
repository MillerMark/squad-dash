using System;
using System.IO;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRuntimeCoordinatorTests
{
    private TestWorkspace _workspace = null!;
    private PlanStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _workspace = new TestWorkspace();
        var squadFolder = _workspace.GetPath(".squad");
        Directory.CreateDirectory(squadFolder);
        _store = new PlanStore(squadFolder);
    }

    [TearDown]
    public void TearDown() => _workspace.Dispose();

    [Test]
    public async Task HandleAsync_LegacyPlan_PersistsRuntimeInCanonicalPlanRecord()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var command = new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, DateTimeOffset.UtcNow);

        var decision = await coordinator.HandleAsync(command);
        var reloaded = new PlanStore(_workspace.GetPath(".squad")).Load(plan.PlanId);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True);
            Assert.That(reloaded!.RuntimeState, Is.Not.Null);
            Assert.That(reloaded.RuntimeState!.Version, Is.EqualTo(1));
            Assert.That(reloaded.RuntimeState.CurrentOperation!.OperationId, Is.EqualTo("operation-1"));
            Assert.That(reloaded.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
        });
    }

    [Test]
    public async Task HandleAsync_DuplicateCommand_DoesNotAdvanceDurableVersion()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var command = new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, DateTimeOffset.UtcNow);

        await coordinator.HandleAsync(command);
        var duplicate = await coordinator.HandleAsync(command);

        Assert.Multiple(() =>
        {
            Assert.That(duplicate.IsDuplicate, Is.True);
            Assert.That(_store.Load(plan.PlanId)!.RuntimeState!.Version, Is.EqualTo(1));
        });
    }

    [Test]
    public void SaveRuntimeTransition_RejectsStaleSnapshotWithoutOverwritingNewerPlan()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var machine = new PlanStateMachine();
        var decision = machine.Decide(plan, new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, DateTimeOffset.UtcNow));
        var concurrent = plan with { LifecycleStatus = PlanLifecycleStatus.AwaitingApproval };
        _store.Save(concurrent);

        Assert.Throws<PlanRuntimeConcurrencyException>(() =>
            _store.SaveRuntimeTransition(plan, decision.Plan));
        Assert.That(_store.Load(plan.PlanId)!.LifecycleStatus,
            Is.EqualTo(PlanLifecycleStatus.AwaitingApproval));
    }

    private static Plan MakePlan() => new(
        "PLAN-001",
        "revision-1",
        PlanSource.DecomposeDecision,
        PlanLifecycleStatus.Interrupted,
        "Plan",
        "feature/plan",
        "Summary",
        [new PlanTask("PLAN-001-001", "Step", "Work", [], "high", PlanTaskStatus.Pending)],
        [],
        new PlanProgress(0, 1),
        new PlanTimestamps(DateTimeOffset.UtcNow),
        new PlanInterruptionData("Stopped", PlanRecoveryState.PendingRecovery, 1));
}

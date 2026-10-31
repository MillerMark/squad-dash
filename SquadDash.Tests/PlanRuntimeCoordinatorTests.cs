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
    public async Task EffectExecutor_FeedsHandlerEventBackThroughCoordinator()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var operationId = "operation-1";
        var completed = await coordinator.HandleAndExecuteAsync(
            new ResumePlanCommand(
                "command-1", operationId, plan.PlanId, plan.Revision, DateTimeOffset.UtcNow),
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    (current, _) => coordinator.HandleAsync(new WorkspacePreflightPassedEvent(
                        "preflight-1",
                        operationId,
                        current.PlanId,
                        current.Revision,
                        DateTimeOffset.UtcNow,
                        "abcdef1"))),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.BeginExecution,
                    (current, _) => Task.FromResult(new PlanRuntimeDecision(current, [], Applied: true))),
            ]);

        Assert.Multiple(() =>
        {
            Assert.That(completed.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(completed.Plan.RuntimeState!.ObservedWorkspaceHead, Is.EqualTo("abcdef1"));
            Assert.That(completed.Plan.RuntimeState.PendingEffects, Is.Empty);
            Assert.That(_store.Load(plan.PlanId)!.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
        });
    }

    [Test]
    public async Task ResumePendingEffectsAsync_ReplaysPersistedEffectAfterRestartExactlyOnce()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var operationId = "operation-1";
        var firstCoordinator = new PlanRuntimeCoordinator(_store);
        var begun = await firstCoordinator.HandleAsync(new ResumePlanCommand(
            "command-1", operationId, plan.PlanId, plan.Revision, DateTimeOffset.UtcNow));
        var persistedEffect = begun.Plan.RuntimeState!.PendingEffects!.Single();
        var executions = 0;
        var restartedCoordinator = new PlanRuntimeCoordinator(
            new PlanStore(_workspace.GetPath(".squad")));

        var resumed = await restartedCoordinator.ResumePendingEffectsAsync(
            plan.PlanId,
            [new DelegatingPlanRuntimeEffectHandler(
                PlanRuntimeEffectKind.RunWorkspacePreflight,
                (current, _) =>
                {
                    executions++;
                    return restartedCoordinator.HandleAsync(new WorkspacePreflightPassedEvent(
                        "preflight-after-restart",
                        operationId,
                        current.PlanId,
                        current.Revision,
                        DateTimeOffset.UtcNow,
                        "abcdef1"));
                }),
             new DelegatingPlanRuntimeEffectHandler(
                PlanRuntimeEffectKind.BeginExecution,
                (current, _) => Task.FromResult(
                    new PlanRuntimeDecision(current, [], Applied: true)))]);
        var noReplay = await restartedCoordinator.ResumePendingEffectsAsync(
            plan.PlanId,
            []);

        Assert.Multiple(() =>
        {
            Assert.That(persistedEffect.EffectId, Is.Not.Empty);
            Assert.That(executions, Is.EqualTo(1));
            Assert.That(resumed.Plan.RuntimeState!.PendingEffects, Is.Empty);
            Assert.That(noReplay.Applied, Is.False);
        });
    }

    [Test]
    public async Task HandleAndExecuteAsync_ReplaysPendingEffectBeforeDuplicateCommand()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var operationId = "operation-1";
        var command = new ResumePlanCommand(
            "command-1", operationId, plan.PlanId, plan.Revision, DateTimeOffset.UtcNow);
        var firstCoordinator = new PlanRuntimeCoordinator(_store);
        await firstCoordinator.HandleAsync(command);
        var executions = 0;
        var restartedCoordinator = new PlanRuntimeCoordinator(
            new PlanStore(_workspace.GetPath(".squad")));

        var duplicate = await restartedCoordinator.HandleAndExecuteAsync(
            command,
            [new DelegatingPlanRuntimeEffectHandler(
                PlanRuntimeEffectKind.RunWorkspacePreflight,
                (current, _) =>
                {
                    executions++;
                    return restartedCoordinator.HandleAsync(new WorkspacePreflightPassedEvent(
                        "preflight-after-restart",
                        operationId,
                        current.PlanId,
                        current.Revision,
                        DateTimeOffset.UtcNow));
                }),
             new DelegatingPlanRuntimeEffectHandler(
                PlanRuntimeEffectKind.BeginExecution,
                (current, _) => Task.FromResult(
                    new PlanRuntimeDecision(current, [], Applied: true)))]);

        Assert.Multiple(() =>
        {
            Assert.That(executions, Is.EqualTo(1));
            Assert.That(duplicate.IsDuplicate, Is.True);
            Assert.That(_store.Load(plan.PlanId)!.RuntimeState!.PendingEffects, Is.Empty);
        });
    }

    [Test]
    public void EffectExecutor_HandlerFailureBecomesDurableTerminalRuntimeFailure()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var begin = coordinator.HandleAsync(new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, DateTimeOffset.UtcNow)).Result;
        var executor = new PlanRuntimeEffectExecutor(
            coordinator,
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    (_, _) => throw new IOException("Worktree preflight failed.")),
            ]);

        var exception = Assert.ThrowsAsync<PlanRuntimeEffectExecutionException>(async () =>
            await executor.ExecuteAsync(begin));
        var reloaded = _store.Load(plan.PlanId)!;

        Assert.Multiple(() =>
        {
            Assert.That(exception!.FailedDecision.Plan.RuntimeState!.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Terminal));
            Assert.That(reloaded.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(reloaded.RuntimeState!.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Failed));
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

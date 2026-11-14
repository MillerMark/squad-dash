using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanAggregateInvariantValidatorTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public void Validate_InterruptedPlanWithSuccessfulSendAndPendingPreflight_ReportsContradiction()
    {
        var plan = MakeContradictoryPlan();

        var violations = PlanAggregateInvariantValidator.Validate(plan);

        Assert.That(violations.Select(item => item.Code), Is.EquivalentTo(new[]
        {
            "provider-send-before-preflight-completed",
            "active-operation-on-interrupted-plan",
            "interrupted-phase-mismatch",
        }));
    }

    [Test]
    public void ReconcileLoadedPlan_ContradictoryResume_StopsAtUserDecisionBoundary()
    {
        var plan = MakeContradictoryPlan();

        var reconciled = PlanAggregateInvariantValidator.ReconcileLoadedPlan(plan, Now);

        Assert.Multiple(() =>
        {
            Assert.That(reconciled.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(reconciled.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Interrupted));
            Assert.That(reconciled.RuntimeState.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Failed));
            Assert.That(reconciled.RuntimeState.CurrentOperation.CompletedAt, Is.EqualTo(Now));
            Assert.That(reconciled.RuntimeState.PendingEffects, Is.Empty);
            Assert.That(reconciled.RuntimeState.Version, Is.EqualTo(plan.RuntimeState!.Version + 1));
            Assert.That(PlanAggregateInvariantValidator.Validate(reconciled), Is.Empty);
        });
    }

    [Test]
    public void ReconcileLoadedPlan_LegitimateInterruptedPreflight_PreservesPendingResume()
    {
        var plan = MakePlan() with
        {
            RuntimeState = new PlanRuntimeState(
                4,
                PlanRuntimePhase.Preflighting,
                new PlanRuntimeOperation(
                    "resume-1",
                    PlanRuntimeOperationKind.Resume,
                    PlanRuntimeOperationStatus.Pending,
                    Now),
                PendingEffects:
                [
                    new PlanRuntimeEffect(
                        PlanRuntimeEffectKind.RunWorkspacePreflight,
                        "resume-1",
                        EffectId: "preflight-1"),
                ]),
        };

        var reconciled = PlanAggregateInvariantValidator.ReconcileLoadedPlan(plan, Now.AddMinutes(1));

        Assert.Multiple(() =>
        {
            Assert.That(reconciled, Is.EqualTo(plan));
            Assert.That(PlanAggregateInvariantValidator.Validate(reconciled), Is.Empty);
        });
    }

    [Test]
    public void Validate_PauseRetractionAlongsideCompletedExecution_PreservesBothCorrelations()
    {
        var source = MakeAwaitingApprovalPlanWithCompletedSend();
        var plan = source with
        {
            IsPaused = true,
            RuntimeState = source.RuntimeState! with
            {
                Phase = PlanRuntimePhase.Paused,
                Pause = new PlanRuntimePauseState(
                    "pause-operation",
                    PlanRuntimePauseStatus.Paused,
                    Now,
                    Now),
                PendingEffects =
                [
                    new PlanRuntimeEffect(
                        PlanRuntimeEffectKind.RetractQueuedPlanTurns,
                        "pause-operation",
                        EffectId: "pause-retract-1"),
                ],
            },
        };

        var reconciled = PlanAggregateInvariantValidator.ReconcileLoadedPlan(
            plan,
            Now.AddMinutes(1));

        Assert.Multiple(() =>
        {
            Assert.That(PlanAggregateInvariantValidator.Validate(plan), Is.Empty);
            Assert.That(reconciled, Is.EqualTo(plan));
            Assert.That(reconciled.RuntimeState!.CurrentOperation!.OperationId,
                Is.EqualTo("execute-operation"));
            Assert.That(reconciled.RuntimeState.CurrentSend!.OperationId,
                Is.EqualTo("execute-operation"));
            Assert.That(reconciled.RuntimeState.PendingEffects!.Single().OperationId,
                Is.EqualTo("pause-operation"));
        });
    }

    [Test]
    public void Validate_RetractionWithoutMatchingPause_RemainsInvalid()
    {
        var plan = MakeAwaitingApprovalPlanWithCompletedSend();
        plan = plan with
        {
            RuntimeState = plan.RuntimeState! with
            {
                PendingEffects =
                [
                    new PlanRuntimeEffect(
                        PlanRuntimeEffectKind.RetractQueuedPlanTurns,
                        "different-operation",
                        EffectId: "unrelated-effect-1"),
                ],
            },
        };

        Assert.That(
            PlanAggregateInvariantValidator.Validate(plan).Select(item => item.Code),
            Does.Contain("effect-operation-mismatch"));
    }

    [Test]
    public void PlanStore_Load_MigratesContradictoryAggregateAndPersistsRepair()
    {
        using var workspace = new TestWorkspace();
        var squad = workspace.GetPath(".squad");
        var plans = Path.Combine(squad, "plans");
        Directory.CreateDirectory(plans);
        var plan = MakeContradictoryPlan();
        var path = Path.Combine(plans, plan.PlanId + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(plan));

        var loaded = new PlanStore(squad).Load(plan.PlanId);
        var persisted = JsonSerializer.Deserialize<Plan>(File.ReadAllText(path));

        Assert.Multiple(() =>
        {
            Assert.That(loaded!.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Interrupted));
            Assert.That(loaded.RuntimeState.PendingEffects, Is.Empty);
            Assert.That(persisted!.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Interrupted));
            Assert.That(persisted.RuntimeState.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Failed));
        });
    }

    [Test]
    public void PlanStore_Save_ReconcilesContradictoryLegacyProjection()
    {
        using var workspace = new TestWorkspace();
        var squad = workspace.GetPath(".squad");
        Directory.CreateDirectory(squad);

        var saved = new PlanStore(squad).Save(MakeContradictoryPlan());

        Assert.Multiple(() =>
        {
            Assert.That(saved.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Interrupted));
            Assert.That(saved.RuntimeState.PendingEffects, Is.Empty);
            Assert.That(PlanAggregateInvariantValidator.Validate(saved), Is.Empty);
        });
    }

    private static Plan MakeContradictoryPlan()
    {
        var plan = MakePlan();
        return plan with
        {
            RuntimeState = new PlanRuntimeState(
                39,
                PlanRuntimePhase.Executing,
                new PlanRuntimeOperation(
                    "resume-1",
                    PlanRuntimeOperationKind.Resume,
                    PlanRuntimeOperationStatus.Active,
                    Now.AddHours(-1)),
                new PlanRuntimeSend(
                    "send-1",
                    "resume-1",
                    1,
                    PlanRuntimeSendStatus.Succeeded,
                    Now.AddMinutes(-30),
                    Now.AddMinutes(-29)),
                PendingEffects:
                [
                    new PlanRuntimeEffect(
                        PlanRuntimeEffectKind.RunWorkspacePreflight,
                        "resume-1",
                        EffectId: "preflight-1"),
                ]),
        };
    }

    private static Plan MakeAwaitingApprovalPlanWithCompletedSend()
    {
        var source = MakePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            InterruptionData = null,
        };
        return source with
        {
            RuntimeState = new PlanRuntimeState(
                7,
                PlanRuntimePhase.AwaitingApproval,
                new PlanRuntimeOperation(
                    "execute-operation",
                    PlanRuntimeOperationKind.ExecuteStep,
                    PlanRuntimeOperationStatus.Completed,
                    Now.AddMinutes(-2),
                    source.Tasks[0].TaskId,
                    Now.AddMinutes(-1)),
                new PlanRuntimeSend(
                    "send-1",
                    "execute-operation",
                    1,
                    PlanRuntimeSendStatus.Succeeded,
                    Now.AddMinutes(-2),
                    Now.AddMinutes(-1)),
                PendingEffects: []),
        };
    }

    private static Plan MakePlan() => new(
        "PLAN-INVARIANT",
        "revision-1",
        PlanSource.DecomposeDecision,
        PlanLifecycleStatus.Interrupted,
        "Invariant plan",
        "feature/invariant",
        "Summary",
        [new PlanTask("PLAN-INVARIANT-001", "Step", "Work", [], "high", PlanTaskStatus.Executing)],
        [],
        new PlanProgress(0, 1),
        new PlanTimestamps(Now.AddHours(-2)),
        new PlanInterruptionData(
            "Automatic work exhausted.",
            PlanRecoveryState.PendingRecovery,
            1,
            InterruptedTaskId: "PLAN-INVARIANT-001"));
}

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanPausedPreflightBypassRecoveryTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 11, 5, 17, 46, 59, TimeSpan.Zero);

    [Test]
    public void RepairInconsistentState_PreProviderPausedBypass_RestoresWaitingBoundary()
    {
        var source = MakeBypassFailure();

        var repaired = PlanStoreUpdater.RepairInconsistentState(source);

        Assert.Multiple(() =>
        {
            Assert.That(repaired.LifecycleStatus,
                Is.EqualTo(PlanLifecycleStatus.WaitingForCleanWorktree));
            Assert.That(repaired.IsPaused, Is.True,
                "The clean-worktree boundary remains paused until a new preflight succeeds.");
            Assert.That(repaired.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Pending));
            Assert.That(repaired.Progress.ExecutingTaskId, Is.Null);
            Assert.That(repaired.InterruptionData, Is.Null);
            Assert.That(repaired.Timestamps.InterruptedAt, Is.Null);
            Assert.That(repaired.RuntimeState!.Phase,
                Is.EqualTo(PlanRuntimePhase.WaitingForCleanWorktree));
            Assert.That(repaired.RuntimeState.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Blocked));
            Assert.That(repaired.RuntimeState.WorkspaceBlock!.Condition,
                Is.EqualTo("Uncommitted changes"));
            Assert.That(repaired.RuntimeState.Version,
                Is.EqualTo(source.RuntimeState!.Version + 1));
            Assert.That(PlanAggregateInvariantValidator.Validate(repaired), Is.Empty);
        });
    }

    [Test]
    public void RepairInconsistentState_WhenProviderSendExists_PreservesInterruptedEvidence()
    {
        var source = MakeBypassFailure();
        source = source with
        {
            RuntimeState = source.RuntimeState! with
            {
                CurrentSend = new PlanRuntimeSend(
                    "send-1",
                    source.RuntimeState.CurrentOperation!.OperationId,
                    1,
                    PlanRuntimeSendStatus.Succeeded,
                    Now.AddSeconds(-2),
                    Now.AddSeconds(-1)),
            },
        };

        var repaired = PlanStoreUpdater.RepairInconsistentState(source);

        Assert.That(repaired, Is.EqualTo(source),
            "Startup repair must not infer that work is absent once a provider send exists.");
    }

    [Test]
    public void LoopAdmission_PausedPlanRequiresDurableResume()
    {
        var paused = MakeBypassFailure();
        var unpaused = paused with { IsPaused = false };

        Assert.Multiple(() =>
        {
            Assert.That(PlanLoopStartAdmissionPolicy.GetRejectionReason(paused),
                Does.Contain("durable plan runtime"));
            Assert.That(PlanLoopStartAdmissionPolicy.GetRejectionReason(unpaused), Is.Null);
            Assert.That(PlanLoopStartAdmissionPolicy.GetRejectionReason(null), Is.Null);
        });
    }

    private static Plan MakeBypassFailure()
    {
        const string planId = "PLAN-PAUSED-BYPASS";
        const string taskId = "PLAN-PAUSED-BYPASS-AMD-001";
        const string operationId = "blocked-resume";
        var task = new PlanTask(
            taskId,
            "Amend the editor",
            "Add the requested interaction.",
            [],
            "high",
            PlanTaskStatus.Executing);
        return new Plan(
            planId,
            "revision-2",
            PlanSource.DecomposeDecision,
            PlanLifecycleStatus.Interrupted,
            "Plan",
            "feature/plan",
            "Summary",
            [task],
            [],
            new PlanProgress(0, 1),
            new PlanTimestamps(Now.AddHours(-1), InterruptedAt: Now),
            new PlanInterruptionData(
                "Loop stopped after an unexpected error: " +
                PlanRuntimeFailureMessage.PausedPlanProviderSend,
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: taskId),
            IsPaused: true,
            RuntimeState: new PlanRuntimeState(
                114,
                PlanRuntimePhase.Interrupted,
                new PlanRuntimeOperation(
                    operationId,
                    PlanRuntimeOperationKind.Resume,
                    PlanRuntimeOperationStatus.Blocked,
                    Now.AddMinutes(-1),
                    CompletedAt: Now.AddSeconds(-30)),
                Recovery: new PlanRuntimeRecoveryState(),
                WorkspaceBlock: new PlanRuntimeWorkspaceBlockState(
                    operationId,
                    "Uncommitted changes",
                    ["Feature.cs"],
                    Now.AddMinutes(-1)),
                ProcessedCommandIds: [],
                PendingEffects: []));
    }
}

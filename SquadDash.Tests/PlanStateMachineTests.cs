using System;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanStateMachineTests
{
    private readonly PlanStateMachine _machine = new();
    private static readonly DateTimeOffset Now =
        new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public void Resume_LegacyInterruptedPlan_EntersPreflightWithoutClearingPauseOrInterruption()
    {
        var plan = MakePlan(PlanLifecycleStatus.Interrupted) with
        {
            IsPaused = true,
            InterruptionData = new PlanInterruptionData(
                "Provider failed",
                PlanRecoveryState.PendingRecovery,
                4,
                InterruptedTaskId: "PLAN-001-001"),
        };
        var command = new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, Now);

        var decision = _machine.Decide(plan, command);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True);
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(decision.Plan.IsPaused, Is.True);
            Assert.That(decision.Plan.InterruptionData, Is.EqualTo(plan.InterruptionData));
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Preflighting));
            Assert.That(decision.Plan.RuntimeState.CurrentOperation!.OperationId, Is.EqualTo("operation-1"));
            Assert.That(decision.Effects.Select(effect => effect.Kind),
                Is.EqualTo(new[] { PlanRuntimeEffectKind.RunWorkspacePreflight }));
        });
    }

    [Test]
    public void WorkspacePreflightPassed_MatchingResume_AtomicallyBeginsExecution()
    {
        var plan = BeginResume(MakePlan(PlanLifecycleStatus.Interrupted) with
        {
            IsPaused = true,
            InterruptionData = new PlanInterruptionData(
                "Provider failed", PlanRecoveryState.PendingRecovery, 4),
        });
        var evt = new WorkspacePreflightPassedEvent(
            "command-2", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(1), "abc123");

        var decision = _machine.Decide(plan, evt);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.IsPaused, Is.False);
            Assert.That(decision.Plan.InterruptionData!.RecoveryState, Is.EqualTo(PlanRecoveryState.Recovered));
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Executing));
            Assert.That(decision.Plan.RuntimeState.ObservedWorkspaceHead, Is.EqualTo("abc123"));
        });
    }

    [Test]
    public void ProviderFailure_FirstCurrentFailure_IsRetryingAndDoesNotStopPlan()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));

        var decision = _machine.Decide(plan, Failure(plan, "failure-1", "send-1"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Recovering));
            Assert.That(decision.Plan.RuntimeState.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Retrying));
            Assert.That(decision.Effects.Select(effect => effect.Kind),
                Is.EqualTo(new[] { PlanRuntimeEffectKind.RetryProviderSend }));
        });
    }

    [Test]
    public void ProviderFailure_SecondCurrentFailure_StopsBeforePublishingTerminalDiagnostics()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        plan = _machine.Decide(plan, Failure(plan, "failure-1", "send-1")).Plan;
        plan = BeginSend(plan, "send-2", attempt: 2);

        var decision = _machine.Decide(plan, Failure(plan, "failure-2", "send-2"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(decision.Plan.RuntimeState!.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Terminal));
            Assert.That(decision.Effects.Select(effect => effect.Kind), Is.EqualTo(new[]
            {
                PlanRuntimeEffectKind.StopExecution,
                PlanRuntimeEffectKind.PublishTerminalDiagnostics,
            }));
        });
    }

    [Test]
    public void LateFailure_AfterReplacementSendSucceeds_IsSupersededWithoutStoppingPlan()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        plan = _machine.Decide(plan, Failure(plan, "failure-1", "send-1")).Plan;
        plan = BeginSend(plan, "send-2", attempt: 2);
        plan = _machine.Decide(plan, new ProviderSendSucceededEvent(
            "success-2", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(4), "send-2")).Plan;

        var decision = _machine.Decide(plan, new ProviderSendFailedEvent(
            "late-failure", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(5),
            "send-1", "late rejected session"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.RuntimeState!.CurrentSend!.Status,
                Is.EqualTo(PlanRuntimeSendStatus.Succeeded));
            Assert.That(decision.Plan.RuntimeState.LastSupersededFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Superseded));
            Assert.That(decision.Effects, Is.Empty);
        });
    }

    [Test]
    public void DuplicateCommand_IsIdempotent()
    {
        var original = MakePlan(PlanLifecycleStatus.Interrupted);
        var command = new ResumePlanCommand(
            "command-1", "operation-1", original.PlanId, original.Revision, Now);
        var first = _machine.Decide(original, command);

        var duplicate = _machine.Decide(first.Plan, command);

        Assert.Multiple(() =>
        {
            Assert.That(duplicate.Applied, Is.False);
            Assert.That(duplicate.IsDuplicate, Is.True);
            Assert.That(duplicate.Plan.RuntimeState!.Version,
                Is.EqualTo(first.Plan.RuntimeState!.Version));
            Assert.That(duplicate.Effects, Is.Empty);
        });
    }

    [Test]
    public void Pause_DuringPendingSend_RecordsPauseRequestWithoutStoppingQueueOrLifecycle()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        var command = new PausePlanCommand(
            "pause-1", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(2));

        var decision = _machine.Decide(plan, command);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.IsPaused, Is.True);
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.PauseRequested));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.RetractQueuedPlanTurns));
        });
    }

    private Plan BeginResume(Plan plan) => _machine.Decide(plan, new ResumePlanCommand(
        "command-1", "operation-1", plan.PlanId, plan.Revision, Now)).Plan;

    private Plan BeginSend(Plan plan, string sendId = "send-1", int attempt = 1)
    {
        var evt = new ProviderSendStartedEvent(
            $"start-{sendId}",
            "operation-1",
            plan.PlanId,
            plan.Revision,
            Now.AddSeconds(attempt),
            sendId,
            "PLAN-001-001",
            attempt);
        return _machine.Decide(plan, evt).Plan;
    }

    private static ProviderSendFailedEvent Failure(Plan plan, string commandId, string sendId) => new(
        commandId,
        "operation-1",
        plan.PlanId,
        plan.Revision,
        Now.AddSeconds(3),
        sendId,
        "The provider rejected the owned session context.");

    private static Plan MakePlan(string lifecycle) => new(
        "PLAN-001",
        "revision-1",
        PlanSource.DecomposeDecision,
        lifecycle,
        "Plan",
        "feature/plan",
        "Summary",
        [new PlanTask("PLAN-001-001", "Step", "Work", [], "high", PlanTaskStatus.Pending)],
        [],
        new PlanProgress(0, 1),
        new PlanTimestamps(Now));
}

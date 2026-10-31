namespace SquadDash;

/// <summary>Compatibility outcome for callers migrating to <see cref="PlanRuntimeCoordinator"/>.</summary>
internal enum ExecutionTransitionOutcome
{
    Started,
    AlreadyExecuting,
    TerminalPlan,
    InvalidStatus,
}
/// <summary>
/// Temporary compatibility facade for lifecycle integration callers. It contains no transition
/// or persistence authority: both start and resume execute through <see cref="PlanRuntimeCoordinator"/>
/// and <see cref="PlanStateMachine"/>.
/// </summary>
internal sealed class PlanExecutionTransitionService
{
    private readonly PlanRuntimeCoordinator _coordinator;

    internal PlanExecutionTransitionService(PlanStore store)
    {
        _coordinator = new PlanRuntimeCoordinator(store);
    }

    internal sealed record TransitionResult(
        Plan? Plan,
        ExecutionTransitionOutcome Outcome,
        string? Message = null);

    internal TransitionResult Start(Plan plan, DateTimeOffset timestamp)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return new TransitionResult(
                plan,
                ExecutionTransitionOutcome.TerminalPlan,
                $"Plan '{plan.PlanId}' is terminal and cannot be started.");
        if (plan.LifecycleStatus == PlanLifecycleStatus.Executing)
            return new TransitionResult(plan, ExecutionTransitionOutcome.AlreadyExecuting);
        if (plan.LifecycleStatus != PlanLifecycleStatus.Approved)
            return new TransitionResult(
                plan,
                ExecutionTransitionOutcome.InvalidStatus,
                $"Plan '{plan.PlanId}' must be Approved before it can start.");

        return BeginExecution(plan, timestamp, isResume: false);
    }

    internal TransitionResult Resume(Plan plan, DateTimeOffset timestamp)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return new TransitionResult(
                plan,
                ExecutionTransitionOutcome.TerminalPlan,
                $"Plan '{plan.PlanId}' is terminal and cannot be resumed.");
        if (plan.LifecycleStatus == PlanLifecycleStatus.Executing)
            return new TransitionResult(plan, ExecutionTransitionOutcome.AlreadyExecuting);
        if (plan.LifecycleStatus != PlanLifecycleStatus.Interrupted)
            return new TransitionResult(
                plan,
                ExecutionTransitionOutcome.InvalidStatus,
                $"Plan '{plan.PlanId}' must be Interrupted before it can resume.");

        return BeginExecution(plan, timestamp, isResume: true);
    }

    private TransitionResult BeginExecution(Plan plan, DateTimeOffset timestamp, bool isResume)
    {
        var operationId = Guid.NewGuid().ToString("N");
        var begin = isResume
            ? (PlanRuntimeInput)new ResumePlanCommand(
                Guid.NewGuid().ToString("N"), operationId, plan.PlanId, plan.Revision, timestamp)
            : new StartPlanCommand(
                Guid.NewGuid().ToString("N"), operationId, plan.PlanId, plan.Revision, timestamp);
        var preflight = _coordinator.HandleAsync(begin).GetAwaiter().GetResult();
        if (!preflight.Applied)
            return new TransitionResult(preflight.Plan, ExecutionTransitionOutcome.InvalidStatus, preflight.RejectionReason);

        var started = _coordinator.HandleAsync(new WorkspacePreflightPassedEvent(
            Guid.NewGuid().ToString("N"),
            operationId,
            plan.PlanId,
            plan.Revision,
            timestamp)).GetAwaiter().GetResult();
        return started.Applied
            ? new TransitionResult(started.Plan, ExecutionTransitionOutcome.Started)
            : new TransitionResult(started.Plan, ExecutionTransitionOutcome.InvalidStatus, started.RejectionReason);
    }
}

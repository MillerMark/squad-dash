namespace SquadDash;

public partial class MainWindow
{
    /// <summary>
    /// Durable effects can outlive the command that created them. Keep their replay ports in one
    /// coordinator fallback set instead of making each later button know every earlier phase.
    /// </summary>
    private IReadOnlyList<IPlanRuntimeEffectHandler> CreateCorePlanRuntimeRecoveryHandlers() =>
    [
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.RunWorkspacePreflight,
            RunWorkspacePreflightEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.BeginExecution,
            ResumePendingBeginExecutionEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.RestoreApprovalSurface,
            RestorePlanApprovalSurfaceEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.PresentWorkspaceBlock,
            PresentWorkspaceBlockEffectAsync),
    ];

    private Task<PlanRuntimeDecision> ResumePendingBeginExecutionEffectAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        // A task-scoped recovery resume only reacquires durable execution ownership; its caller
        // queues the bounded correction. Ordinary plan starts/resumes launch the loop here.
        return plan.RuntimeState?.CurrentOperation?.TaskId is not null
            ? Task.FromResult(new PlanRuntimeDecision(plan, [], Applied: true))
            : BeginPlanExecutionEffectAsync(plan, effect);
    }
}

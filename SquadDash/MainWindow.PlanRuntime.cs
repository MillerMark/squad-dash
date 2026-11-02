namespace SquadDash;

public partial class MainWindow
{
    /// <summary>
    /// Durable effects can outlive the command that created them. Register context-free host ports
    /// once with the execution authority instead of making each later button know earlier phases.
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
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.RetryProviderSend,
            RetryPlanProviderSendEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.StopExecution,
            StopPlanRuntimeExecutionEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.PublishTerminalDiagnostics,
            PublishPlanRuntimeTerminalDiagnosticsEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.RetractQueuedPlanTurns,
            RetractQueuedPlanTurnsEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate,
            PrepareAutomatedReviewCandidateEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.BeginAutomatedReview,
            BeginAutomatedReviewEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate,
            PrepareAcceptedReviewCandidateEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.CommitAcceptedReview,
            CommitAcceptedReviewEffectAsync),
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

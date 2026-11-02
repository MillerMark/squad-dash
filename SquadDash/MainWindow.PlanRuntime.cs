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
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.RequestResultRepair,
            RequestPlanResultRepairEffectAsync),
        new DelegatingPlanRuntimeEffectHandler(
            PlanRuntimeEffectKind.ContinueAfterAcceptedStep,
            ContinueAfterAcceptedStepEffectAsync),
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

    private Task<PlanRuntimeDecision> RequestPlanResultRepairEffectAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        var repairKind = ResolvePlanRuntimeRepairKind(plan, effect);
        if (!string.Equals(repairKind, PlanRuntimeRepairKind.VerificationEnvelope, StringComparison.Ordinal) &&
            !string.Equals(repairKind, PlanRuntimeRepairKind.VerificationNoResult, StringComparison.Ordinal))
            return Task.FromResult(new PlanRuntimeDecision(plan, [], Applied: true));

        var activeExecution = _conversationManager.ConversationState.ActiveLoopExecution;
        if (activeExecution?.IsExecutingPlan != true ||
            !string.Equals(activeExecution.DecomposeGroupId, plan.PlanId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The durable verification repair no longer has its plan execution envelope.");

        var retryKind = string.Equals(
            repairKind,
            PlanRuntimeRepairKind.VerificationEnvelope,
            StringComparison.Ordinal)
            ? PlanTaskVerificationRetryKind.EnvelopeRepair
            : PlanTaskVerificationRetryKind.MissingResultRecovery;
        return RequestVerificationResultRepairEffectAsync(plan, effect, activeExecution, retryKind);
    }

    private string? ResolvePlanRuntimeRepairKind(Plan plan, PlanRuntimeEffect effect)
    {
        if (!string.IsNullOrWhiteSpace(effect.Context?.RepairKind))
            return effect.Context.RepairKind;
        if (!string.Equals(
                plan.RuntimeState?.CurrentFailure?.Kind,
                PlanRuntimeFailureKind.ResultContract,
                StringComparison.Ordinal))
            return null;

        // Effects written before durable contexts were introduced are classified from the
        // persisted verification envelope and recovery counters rather than live callback state.
        var execution = _conversationManager.ConversationState.ActiveLoopExecution;
        if (!string.Equals(execution?.DecomposeGroupId, plan.PlanId, StringComparison.Ordinal) ||
            execution?.PendingTaskVerification is null)
            return PlanRuntimeRepairKind.StepResultEnvelope;
        var recovery = plan.RuntimeState?.Recovery;
        return (recovery?.VerificationResultRecoveryRequests ?? 0) >
               (recovery?.VerificationEnvelopeRepairRequests ?? 0)
            ? PlanRuntimeRepairKind.VerificationNoResult
            : PlanRuntimeRepairKind.VerificationEnvelope;
    }

    private Task<PlanRuntimeDecision> ContinueAfterAcceptedStepEffectAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        var context = effect.Context;
        var operation = plan.RuntimeState?.CurrentOperation;
        var continuationKind = context?.ContinuationKind ?? operation?.Kind switch
        {
            PlanRuntimeOperationKind.AcceptStepAndContinue => PlanRuntimeContinuationKind.HumanAcceptance,
            PlanRuntimeOperationKind.CompleteAcceptedReview => PlanRuntimeContinuationKind.AcceptedReview,
            _ => null,
        };
        if (string.Equals(
                continuationKind,
                PlanRuntimeContinuationKind.HumanAcceptance,
                StringComparison.Ordinal))
        {
            var taskId = context?.TaskId ?? operation?.TaskId
                ?? throw new InvalidOperationException("The accepted-step continuation lost its task identity.");
            var task = plan.Tasks.FirstOrDefault(candidate =>
                string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
            var stepLabel = context?.StepLabel ?? PlanRecoveryPresentationBuilder.FormatStepLabel(
                task?.DisplayStepLabel,
                task?.Title ?? task?.Description ?? taskId);
            var rangeLabel = context?.RangeLabel ??
                             (string.IsNullOrWhiteSpace(task?.Commit)
                                 ? "the saved reviewed work"
                                 : task.Commit[..Math.Min(7, task.Commit.Length)]);
            return ContinueAfterHumanAcceptedStepEffectAsync(
                plan,
                effect,
                taskId,
                stepLabel,
                rangeLabel,
                context?.ApprovedAmendment == true,
                context?.ApprovedHumanReview == true);
        }

        if (!string.Equals(
                continuationKind,
                PlanRuntimeContinuationKind.AcceptedReview,
                StringComparison.Ordinal))
            throw new InvalidOperationException("The accepted-step continuation has no durable continuation type.");

        var activeExecution = _conversationManager.ConversationState.ActiveLoopExecution;
        if (!string.Equals(activeExecution?.DecomposeGroupId, plan.PlanId, StringComparison.Ordinal))
            activeExecution = null;
        return ContinueAfterAutomatedReviewAcceptedStepEffectAsync(plan, effect, activeExecution);
    }
}

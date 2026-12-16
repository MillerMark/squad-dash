namespace SquadDash;

/// <summary>
/// Converts the semantic action already selected by recovery policy into one host operation.
/// UI surfaces must not infer execution behavior from button labels or from the broad surface
/// category alone: a verification-only task retry and a preserved-candidate review resume can
/// both be displayed as verification actions, but they are different runtime operations.
/// </summary>
internal enum PlanRecoveryExecutionRoute
{
    Unknown,
    OpenEvidence,
    ResumePlan,
    ResumeAutomatedReview,
    RetryPlanTask,
    RequestCorrections,
    RepairPlan,
    ResolveDecision,
    AssessInterruptedWork,
}

internal static class PlanRecoveryExecutionRoutingPolicy
{
    internal static PlanRecoveryExecutionRoute ResolveDirectTaskContinuation(
        Plan? plan,
        string? taskId) =>
        PlanRecoverySurfaceArbitrationPolicy.HasGuidedCorrectionForTask(plan, taskId)
            ? PlanRecoveryExecutionRoute.RequestCorrections
            : PlanRecoveryExecutionRoute.RetryPlanTask;

    internal static PlanRecoveryExecutionRoute Resolve(
        PlanRecoverySurfaceActionPresentation? action)
    {
        if (action is null)
            return PlanRecoveryExecutionRoute.Unknown;

        return action.Kind switch
        {
            PlanRecoverySurfaceActionKind.AcceptStep =>
                PlanRecoveryExecutionRoute.OpenEvidence,
            PlanRecoverySurfaceActionKind.ResumePlan =>
                PlanRecoveryExecutionRoute.ResumePlan,
            PlanRecoverySurfaceActionKind.ResumeVerification =>
                ResolveVerificationAction(action.PrimaryKind, action.ProtocolAction),
            PlanRecoverySurfaceActionKind.ContinueWorking
                when string.Equals(
                    action.ProtocolAction,
                    "request-corrections",
                    StringComparison.Ordinal) =>
                PlanRecoveryExecutionRoute.RequestCorrections,
            PlanRecoverySurfaceActionKind.ContinueWorking =>
                PlanRecoveryExecutionRoute.RetryPlanTask,
            PlanRecoverySurfaceActionKind.RepairReviewInstructions =>
                PlanRecoveryExecutionRoute.RepairPlan,
            PlanRecoverySurfaceActionKind.ResolveDecision =>
                PlanRecoveryExecutionRoute.ResolveDecision,
            _ => PlanRecoveryExecutionRoute.Unknown,
        };
    }

    internal static PlanRecoveryExecutionRoute Resolve(
        PlanRecoveryPrimaryActionPresentation? action) =>
        action?.Kind switch
        {
            PlanRecoveryPrimaryActionKind.AcceptStep or
                PlanRecoveryPrimaryActionKind.AcceptUnattributedStep or
                PlanRecoveryPrimaryActionKind.AcceptRejectedNoOp or
                PlanRecoveryPrimaryActionKind.ApproveAmendment =>
                PlanRecoveryExecutionRoute.OpenEvidence,
            PlanRecoveryPrimaryActionKind.ResumeVerification =>
                PlanRecoveryExecutionRoute.ResumeAutomatedReview,
            PlanRecoveryPrimaryActionKind.RetryVerification or
                PlanRecoveryPrimaryActionKind.ContinueWorking =>
                PlanRecoveryExecutionRoute.RetryPlanTask,
            _ => PlanRecoveryExecutionRoute.Unknown,
        };

    internal static PlanRecoveryExecutionRoute ResolveProtocolAction(string? action) =>
        action?.Trim().ToLowerInvariant() switch
        {
            "resume-verification" => PlanRecoveryExecutionRoute.ResumeAutomatedReview,
            // Retained only for old persisted recovery responses. New cards no longer emit it.
            "assess-and-continue" => PlanRecoveryExecutionRoute.AssessInterruptedWork,
            "continue-working" or "retry-as-written" =>
                PlanRecoveryExecutionRoute.RetryPlanTask,
            "request-corrections" => PlanRecoveryExecutionRoute.RequestCorrections,
            "replan-failed-task" => PlanRecoveryExecutionRoute.RepairPlan,
            "accept-step-complete" or "accept-step-follow-up" or
                "review-completed-work" => PlanRecoveryExecutionRoute.OpenEvidence,
            _ => PlanRecoveryExecutionRoute.Unknown,
        };

    private static PlanRecoveryExecutionRoute ResolveVerificationAction(
        PlanRecoveryPrimaryActionKind? primaryKind,
        string? protocolAction)
    {
        if (primaryKind == PlanRecoveryPrimaryActionKind.ResumeVerification)
            return PlanRecoveryExecutionRoute.ResumeAutomatedReview;
        if (primaryKind == PlanRecoveryPrimaryActionKind.RetryVerification)
            return PlanRecoveryExecutionRoute.RetryPlanTask;

        return ResolveProtocolAction(protocolAction) switch
        {
            PlanRecoveryExecutionRoute.ResumeAutomatedReview =>
                PlanRecoveryExecutionRoute.ResumeAutomatedReview,
            PlanRecoveryExecutionRoute.RetryPlanTask =>
                PlanRecoveryExecutionRoute.RetryPlanTask,
            _ => PlanRecoveryExecutionRoute.Unknown,
        };
    }
}

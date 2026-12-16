namespace SquadDash;

internal enum PlanRecoverySurfaceOwner
{
    None,
    PendingRevision,
    WaitingForCleanWorktree,
    RejectedRevision,
    InterruptedPlan,
}

/// <summary>
/// Chooses the single durable state that owns the plan's current recovery action. Historical
/// recovery records may remain useful, but they must not compete with the current lifecycle.
/// </summary>
internal static class PlanRecoverySurfaceArbitrationPolicy
{
    internal static bool HasGuidedCorrectionForTask(Plan? plan, string? taskId) =>
        plan is not null &&
        plan.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked &&
        plan.InterruptionData?.RecoveryCorrection is not null &&
        string.Equals(
            plan.InterruptionData.InterruptedTaskId,
            taskId,
            StringComparison.Ordinal);

    internal static bool IsSupersededByGuidedCorrection(Plan? plan, string? action) =>
        plan?.InterruptionData?.RecoveryCorrection is not null &&
        string.Equals(action, "continue-working", StringComparison.Ordinal);

    internal static bool HasExplicitDirectWorkIntent(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return false;

        var text = prompt.Trim().ToLowerInvariant();
        var rejectsRevision = text.Contains("don't want", StringComparison.Ordinal) ||
                              text.Contains("do not want", StringComparison.Ordinal) ||
                              text.Contains("not as a plan revision", StringComparison.Ordinal) ||
                              text.Contains("without revising the plan", StringComparison.Ordinal);
        var namesRevision = text.Contains("plan revision", StringComparison.Ordinal) ||
                            text.Contains("revise the plan", StringComparison.Ordinal);
        var requestsDirectWork = text.Contains("implement it right now", StringComparison.Ordinal) ||
                                 text.Contains("implement this right now", StringComparison.Ordinal) ||
                                 text.Contains("implement directly", StringComparison.Ordinal) ||
                                 text.Contains("direct implementation", StringComparison.Ordinal) ||
                                 text.Contains("do the work", StringComparison.Ordinal) ||
                                 text.Contains("make the change", StringComparison.Ordinal);
        return rejectsRevision && namesRevision && requestsDirectWork;
    }

    internal static bool ShouldClearRejectedRevision(
        RejectedPlanRevisionRecoveryState? rejected,
        PendingPlanContinuationState? continuation) =>
        rejected is not null &&
        continuation is not null &&
        string.Equals(rejected.Payload.PlanId, continuation.PlanId, StringComparison.Ordinal) &&
        string.Equals(rejected.Payload.BaseRevision, continuation.Revision, StringComparison.Ordinal) &&
        continuation.RecordedAt >= rejected.RejectedAt;

    internal static bool ShouldClearContinuation(
        Plan? plan,
        PendingPlanContinuationState? continuation)
    {
        if (continuation is null)
            return false;
        if (plan is null ||
            PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus) ||
            !string.Equals(plan.Revision, continuation.Revision, StringComparison.Ordinal) ||
            plan.IsPaused && !continuation.ExplicitPausedResumeAuthorized)
            return true;

        if (IsSupersededByGuidedCorrection(plan, continuation.Action))
            return true;

        var operation = plan.RuntimeState?.CurrentOperation;
        var operationConsumedClaim = operation is not null &&
            string.Equals(operation.Kind, PlanRuntimeOperationKind.Resume, StringComparison.Ordinal) &&
            operation.Status is (PlanRuntimeOperationStatus.Blocked or
                PlanRuntimeOperationStatus.Completed or PlanRuntimeOperationStatus.Failed) &&
            operation.StartedAt >= continuation.RecordedAt;
        var workspaceBlockConsumedClaim =
            plan.LifecycleStatus == PlanLifecycleStatus.WaitingForCleanWorktree &&
            plan.RuntimeState?.WorkspaceBlock is { } workspaceBlock &&
            workspaceBlock.RecordedAt >= continuation.RecordedAt;
        return operationConsumedClaim || workspaceBlockConsumedClaim;
    }

    internal static PlanRecoverySurfaceOwner ResolveOwner(
        Plan plan,
        bool hasPendingRevision,
        RejectedPlanRevisionRecoveryState? rejected,
        PendingPlanContinuationState? continuation,
        bool worktreeRecoveryRequested = false)
    {
        if (hasPendingRevision)
            return PlanRecoverySurfaceOwner.PendingRevision;
        if (worktreeRecoveryRequested ||
            plan.LifecycleStatus == PlanLifecycleStatus.WaitingForCleanWorktree)
            return PlanRecoverySurfaceOwner.WaitingForCleanWorktree;

        var rejectedMatches = rejected is not null &&
            string.Equals(rejected.Payload.PlanId, plan.PlanId, StringComparison.Ordinal) &&
            string.Equals(rejected.Payload.BaseRevision, plan.Revision, StringComparison.Ordinal) &&
            !ShouldClearRejectedRevision(rejected, continuation);
        if (rejectedMatches)
            return PlanRecoverySurfaceOwner.RejectedRevision;
        if (PlanRecoveryControlPolicy.HasActionableInterruption(plan))
            return PlanRecoverySurfaceOwner.InterruptedPlan;
        return PlanRecoverySurfaceOwner.None;
    }
}

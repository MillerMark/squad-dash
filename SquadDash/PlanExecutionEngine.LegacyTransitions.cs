namespace SquadDash;

/// <summary>
/// Compatibility command surface for plan projections that have not yet been expressed as
/// <see cref="PlanRuntimeInput"/> events. MainWindow may submit these named intents through the
/// execution authority, but it must not reach into <see cref="PlanStoreUpdater"/> directly.
/// Keeping this boundary explicit lets each intent move into PlanStateMachine independently.
/// </summary>
internal sealed partial class PlanExecutionEngine
{
    internal Plan ApplyCompleted(Plan plan) => PlanStoreUpdater.ApplyCompleted(plan);

    internal Plan ApplyApprovalBoundaryRecovery(Plan plan) =>
        PlanStoreUpdater.ApplyApprovalBoundaryRecovery(plan);

    internal Plan ApplyRestoredForRevision(Plan plan) =>
        PlanStoreUpdater.ApplyRestoredForRevision(plan);

    internal Plan ApplyArchived(Plan plan) => PlanStoreUpdater.ApplyArchived(plan);

    internal Plan ApplyRecoveryWithProvenance(
        Plan plan,
        string taskId,
        string? previousAttemptCommit,
        string recoveryKind) =>
        PlanStoreUpdater.ApplyRecoveryWithProvenance(
            plan,
            taskId,
            previousAttemptCommit,
            recoveryKind);

    internal Plan ApplyTaskVerificationStarted(Plan plan, string taskId) =>
        PlanStoreUpdater.ApplyTaskVerificationStarted(plan, taskId);

    internal Plan ApplyTaskStarted(Plan plan, string taskId) =>
        PlanStoreUpdater.ApplyTaskStarted(plan, taskId);

    internal Plan ApplyTaskVerificationPending(
        Plan plan,
        string taskId,
        DecomposeStepResult candidate,
        IReadOnlyList<string> changedFiles,
        string? baselineCommit = null) =>
        PlanStoreUpdater.ApplyTaskVerificationPending(
            plan,
            taskId,
            candidate,
            changedFiles,
            baselineCommit);

    internal Plan ApplyStepAccepted(
        Plan plan,
        string? nextExecutingTaskId,
        DecomposeStepResult acceptedResult) =>
        PlanStoreUpdater.ApplyStepAccepted(plan, nextExecutingTaskId, acceptedResult);

    internal Plan ApplyAutomaticTaskRetry(
        Plan plan,
        DecomposeStepResult result,
        string instructions) =>
        PlanStoreUpdater.ApplyAutomaticTaskRetry(plan, result, instructions);

    internal Plan ApplyAutomaticPrerequisiteTasks(
        Plan plan,
        DecomposeStepResult result,
        DecomposeStepContinuation continuation,
        DateTimeOffset addedAt) =>
        PlanStoreUpdater.ApplyAutomaticPrerequisiteTasks(plan, result, continuation, addedAt);

    internal Plan ApplyGateReady(Plan plan, string gateId) =>
        PlanStoreUpdater.ApplyGateReady(plan, gateId);

    internal Plan ApplyValidationReady(Plan plan, string validationId) =>
        PlanStoreUpdater.ApplyValidationReady(plan, validationId);

    internal Plan ApplyValidationStarted(Plan plan, string validationId) =>
        PlanStoreUpdater.ApplyValidationStarted(plan, validationId);

    internal Plan ApplyValidationRetry(Plan plan, string validationId) =>
        PlanStoreUpdater.ApplyValidationRetry(plan, validationId);

    internal Plan ApplyValidationRepairRequested(Plan plan, string validationId) =>
        PlanStoreUpdater.ApplyValidationRepairRequested(plan, validationId);

    internal Plan ApplyValidationResult(
        Plan plan,
        string validationId,
        bool passed,
        string summary,
        IReadOnlyList<string> evidence,
        string? validatedCommit) =>
        PlanStoreUpdater.ApplyValidationResult(
            plan,
            validationId,
            passed,
            summary,
            evidence,
            validatedCommit);

    internal Plan ApplyValidationHumanReviewRequired(
        Plan plan,
        string validationId,
        string summary,
        IReadOnlyList<string> evidence,
        string? validatedCommit,
        IReadOnlyList<PlanTaskProofRequirement> proofRequirements) =>
        PlanStoreUpdater.ApplyValidationHumanReviewRequired(
            plan,
            validationId,
            summary,
            evidence,
            validatedCommit,
            proofRequirements);

    internal Plan ApplyHumanReviewClarification(
        Plan plan,
        PlanHumanReviewClarificationResponse response,
        PlanHumanReviewChecklistItem item,
        string recordedBy,
        DateTimeOffset? recordedAt = null) =>
        PlanStoreUpdater.ApplyHumanReviewClarification(
            plan,
            response,
            item,
            recordedBy,
            recordedAt);

    internal Plan ApplyManualReviewActivity(
        Plan plan,
        IReadOnlyCollection<string> taskIds,
        string summary,
        DateTimeOffset? recordedAt = null) =>
        PlanStoreUpdater.ApplyManualReviewActivity(plan, taskIds, summary, recordedAt);

    internal Plan ApplyWaitingForCleanWorktree(Plan plan) =>
        PlanStoreUpdater.ApplyWaitingForCleanWorktree(plan);

    internal Plan ApplyGateHumanReviewResponse(
        Plan plan,
        string gateId,
        string itemId,
        bool? isApproved,
        string? note,
        string candidateCommit,
        string? reviewTarget = null,
        DateTimeOffset? updatedAt = null) =>
        PlanStoreUpdater.ApplyGateHumanReviewResponse(
            plan,
            gateId,
            itemId,
            isApproved,
            note,
            candidateCommit,
            reviewTarget,
            updatedAt);

    internal Plan ApplyInterrupted(
        Plan plan,
        string reason,
        int loopIteration,
        string? interruptedTaskId = null,
        string? lastCompletedTaskId = null,
        string? lastCommit = null,
        IReadOnlyList<string>? affectedPaths = null,
        string? partialWorkEvidence = null,
        PlanTaskCommitEvidence? taskCommitEvidence = null,
        PlanWorkCompletePendingAcceptance? workCompletePendingAcceptance = null,
        string? attentionCategory = null,
        string? attentionSummary = null) =>
        PlanStoreUpdater.ApplyInterrupted(
            plan,
            reason,
            loopIteration,
            interruptedTaskId,
            lastCompletedTaskId,
            lastCommit,
            affectedPaths,
            partialWorkEvidence,
            taskCommitEvidence,
            workCompletePendingAcceptance,
            attentionCategory,
            attentionSummary);

    internal Plan RepairInconsistentState(
        Plan plan,
        IReadOnlyList<TaskItem>? currentItems = null) =>
        PlanStoreUpdater.RepairInconsistentState(plan, currentItems);

    internal Plan ApplyExecutionStarted(
        Plan? existing,
        DecomposedTaskGroup group,
        string revision,
        IReadOnlyList<TaskItem> items,
        string? executingTaskId,
        string? executionBaselineCommit = null) =>
        PlanStoreUpdater.ApplyExecutionStarted(
            existing,
            group,
            revision,
            items,
            executingTaskId,
            executionBaselineCommit);

    internal Plan ApplyExecutionStarted(
        Plan existing,
        string? executingTaskId,
        string? executionBaselineCommit = null) =>
        PlanStoreUpdater.ApplyExecutionStarted(
            existing,
            executingTaskId,
            executionBaselineCommit);

    internal Plan RepairValidationHumanProofGateSchema(Plan plan) =>
        PlanStoreUpdater.RepairValidationHumanProofGateSchema(plan);

    internal Plan ApplyBlocked(Plan plan, string? blockedTaskId) =>
        PlanStoreUpdater.ApplyBlocked(plan, blockedTaskId);

    internal Plan ApplyStopped(Plan plan) => PlanStoreUpdater.ApplyStopped(plan);
}

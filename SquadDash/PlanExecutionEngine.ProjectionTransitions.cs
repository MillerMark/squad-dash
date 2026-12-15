namespace SquadDash;

/// <summary>
/// Application-facing projection command surface. Every runtime mutation becomes a typed
/// <see cref="ApplyPlanProjectionEvent"/> and is decided by <see cref="PlanStateMachine"/>.
/// The direct updater calls retained below are limited to new-plan construction and schema/load
/// reconciliation, which do not represent a live runtime transition.
/// </summary>
internal sealed partial class PlanExecutionEngine
{
    private Plan ApplyProjection(Plan plan, PlanProjectionTransition transition)
    {
        var operationId = plan.RuntimeState?.CurrentOperation?.OperationId ?? Guid.NewGuid().ToString("N");
        var decision = _stateMachine.Decide(plan, new ApplyPlanProjectionEvent(
            CommandId: $"projection:{transition.GetType().Name}:{Guid.NewGuid():N}",
            OperationId: operationId,
            PlanId: plan.PlanId,
            ExpectedRevision: plan.Revision,
            OccurredAt: DateTimeOffset.UtcNow,
            Transition: transition));
        return decision.Applied ? decision.Plan : plan;
    }

    internal Plan ApplyCompleted(Plan plan) =>
        ApplyProjection(plan, new CompletePlanProjection());

    internal Plan ApplyApprovalBoundaryRecovery(Plan plan) =>
        ApplyProjection(plan, new RecoverApprovalBoundaryProjection());

    internal Plan ApplyRestoredForRevision(Plan plan) =>
        ApplyProjection(plan, new RestorePlanForRevisionProjection());

    internal Plan ApplyArchived(Plan plan) =>
        ApplyProjection(plan, new ArchivePlanProjection());

    internal Plan ApplyRecoveryWithProvenance(
        Plan plan,
        string taskId,
        string? previousAttemptCommit,
        string recoveryKind) =>
        ApplyProjection(plan, new RecoverTaskWithProvenanceProjection(
            taskId, previousAttemptCommit, recoveryKind));

    internal Plan ApplyTaskVerificationStarted(Plan plan, string taskId) =>
        ApplyProjection(plan, new StartTaskVerificationProjection(taskId));

    internal Plan ApplyTaskStarted(Plan plan, string taskId) =>
        ApplyProjection(plan, new StartTaskProjection(taskId));

    internal Plan ApplyTaskVerificationPending(
        Plan plan,
        string taskId,
        DecomposeStepResult candidate,
        IReadOnlyList<string> changedFiles,
        string? baselineCommit = null) =>
        ApplyProjection(plan, new MarkTaskVerificationPendingProjection(
            taskId, candidate, changedFiles, baselineCommit));

    internal Plan ApplyStepAccepted(
        Plan plan,
        string? nextExecutingTaskId,
        DecomposeStepResult acceptedResult) =>
        ApplyProjection(plan, new AcceptStepProjection(nextExecutingTaskId, acceptedResult));

    internal Plan ApplyAutomaticTaskRetry(
        Plan plan,
        DecomposeStepResult result,
        string instructions) =>
        ApplyProjection(plan, new RetryTaskProjection(result, instructions));

    internal Plan ApplyAutomaticPrerequisiteTasks(
        Plan plan,
        DecomposeStepResult result,
        DecomposeStepContinuation continuation,
        DateTimeOffset addedAt) =>
        ApplyProjection(plan, new InsertAutomaticPrerequisitesProjection(
            result, continuation, addedAt));

    internal Plan ApplyGateReady(Plan plan, string gateId) =>
        ApplyProjection(plan, new MarkGateReadyProjection(gateId));

    internal Plan ApplyValidationReady(Plan plan, string validationId) =>
        ApplyProjection(plan, new MarkValidationReadyProjection(validationId));

    internal Plan ApplyValidationStarted(Plan plan, string validationId) =>
        ApplyProjection(plan, new StartValidationProjection(validationId));

    internal Plan ApplyValidationRetry(Plan plan, string validationId) =>
        ApplyProjection(plan, new RetryValidationProjection(validationId));

    internal Plan ApplyValidationRepairRequested(Plan plan, string validationId) =>
        ApplyProjection(plan, new RequestValidationRepairProjection(validationId));

    internal Plan ApplyValidationResult(
        Plan plan,
        string validationId,
        bool passed,
        string summary,
        IReadOnlyList<string> evidence,
        string? validatedCommit) =>
        ApplyProjection(plan, new RecordValidationResultProjection(
            validationId, passed, summary, evidence, validatedCommit));

    internal Plan ApplyValidationHumanReviewRequired(
        Plan plan,
        string validationId,
        string summary,
        IReadOnlyList<string> evidence,
        string? validatedCommit,
        IReadOnlyList<PlanTaskProofRequirement> proofRequirements) =>
        ApplyProjection(plan, new RequireValidationHumanReviewProjection(
            validationId, summary, evidence, validatedCommit, proofRequirements));

    internal Plan ApplyHumanReviewClarification(
        Plan plan,
        PlanHumanReviewClarificationResponse response,
        PlanHumanReviewChecklistItem item,
        string recordedBy,
        DateTimeOffset? recordedAt = null) =>
        ApplyProjection(plan, new RecordHumanReviewClarificationProjection(
            response, item, recordedBy, recordedAt));

    internal Plan ApplyManualReviewActivity(
        Plan plan,
        IReadOnlyCollection<string> taskIds,
        string summary,
        DateTimeOffset? recordedAt = null) =>
        ApplyProjection(plan, new RecordManualReviewActivityProjection(
            taskIds, summary, recordedAt));

    internal Plan ApplyRecoveryCorrectionStarted(
        Plan plan,
        string taskId,
        string baselineCommit,
        PlanRecoveryRepositorySnapshot repositorySnapshot,
        DateTimeOffset requestedAt) =>
        ApplyProjection(plan, new StartRecoveryCorrectionProjection(
            taskId, baselineCommit, repositorySnapshot, requestedAt));

    internal Plan ApplyRecoveryCorrectionEvidence(
        Plan plan,
        string taskId,
        string summary,
        string headCommit,
        IReadOnlyList<string> correctionCommits) =>
        ApplyProjection(plan, new RecordRecoveryCorrectionEvidenceProjection(
            taskId, summary, headCommit, correctionCommits));

    internal Plan ApplyRecoveryCorrectionFailure(
        Plan plan,
        string taskId,
        string error) =>
        ApplyProjection(plan, new RecordRecoveryCorrectionFailureProjection(taskId, error));

    internal Plan ApplyWaitingForCleanWorktree(Plan plan) =>
        ApplyProjection(plan, new WaitForCleanWorktreeProjection());

    internal Plan ApplyGateHumanReviewResponse(
        Plan plan,
        string gateId,
        string itemId,
        bool? isApproved,
        string? note,
        string candidateCommit,
        string? reviewTarget = null,
        DateTimeOffset? updatedAt = null) =>
        ApplyProjection(plan, new RecordGateHumanReviewResponseProjection(
            gateId, itemId, isApproved, note, candidateCommit, reviewTarget, updatedAt));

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
        ApplyProjection(plan, new InterruptPlanProjection(
            reason, loopIteration, interruptedTaskId, lastCompletedTaskId, lastCommit,
            affectedPaths, partialWorkEvidence, taskCommitEvidence,
            workCompletePendingAcceptance, attentionCategory, attentionSummary));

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
        ApplyProjection(existing, new StartPlanExecutionProjection(
            executingTaskId, executionBaselineCommit));

    internal Plan ApplyDecisionRequested(Plan plan, PlanDecisionRequest request) =>
        ApplyProjection(plan, new RequestPlanDecisionProjection(request));

    internal Plan ApplyDecisionResolved(Plan plan, string decisionId, string choiceId) =>
        ApplyProjection(plan, new ResolvePlanDecisionProjection(decisionId, choiceId));

    internal Plan RepairValidationHumanProofGateSchema(Plan plan) =>
        PlanStoreUpdater.RepairValidationHumanProofGateSchema(plan);

    internal Plan ApplyBlocked(Plan plan, string? blockedTaskId) =>
        ApplyProjection(plan, new BlockPlanProjection(blockedTaskId));

    internal Plan ApplyStopped(Plan plan) =>
        ApplyProjection(plan, new StopPlanProjection());
}

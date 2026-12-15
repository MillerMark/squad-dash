namespace SquadDash;

/// <summary>
/// Typed compatibility intents for projection mutations that are being migrated into the durable
/// runtime. They enter PlanStateMachine like every other command; PlanStoreUpdater is private to
/// that authority and is no longer callable from the application-facing execution engine.
/// </summary>
internal abstract record PlanProjectionTransition;

internal sealed record CompletePlanProjection : PlanProjectionTransition;
internal sealed record RecoverApprovalBoundaryProjection : PlanProjectionTransition;
internal sealed record RestorePlanForRevisionProjection : PlanProjectionTransition;
internal sealed record ArchivePlanProjection : PlanProjectionTransition;
internal sealed record StopPlanProjection : PlanProjectionTransition;
internal sealed record WaitForCleanWorktreeProjection : PlanProjectionTransition;
internal sealed record BlockPlanProjection(string? TaskId) : PlanProjectionTransition;
internal sealed record StartTaskProjection(string TaskId) : PlanProjectionTransition;
internal sealed record StartTaskVerificationProjection(string TaskId) : PlanProjectionTransition;
internal sealed record MarkTaskVerificationPendingProjection(
    string TaskId,
    DecomposeStepResult Candidate,
    IReadOnlyList<string> ChangedFiles,
    string? BaselineCommit) : PlanProjectionTransition;
internal sealed record AcceptStepProjection(
    string? NextTaskId,
    DecomposeStepResult Result) : PlanProjectionTransition;
internal sealed record RetryTaskProjection(
    DecomposeStepResult Result,
    string Instructions) : PlanProjectionTransition;
internal sealed record InsertAutomaticPrerequisitesProjection(
    DecomposeStepResult Result,
    DecomposeStepContinuation Continuation,
    DateTimeOffset AddedAt) : PlanProjectionTransition;
internal sealed record RecoverTaskWithProvenanceProjection(
    string TaskId,
    string? PreviousAttemptCommit,
    string RecoveryKind) : PlanProjectionTransition;
internal sealed record MarkGateReadyProjection(string GateId) : PlanProjectionTransition;
internal sealed record MarkValidationReadyProjection(string ValidationId) : PlanProjectionTransition;
internal sealed record StartValidationProjection(string ValidationId) : PlanProjectionTransition;
internal sealed record RetryValidationProjection(string ValidationId) : PlanProjectionTransition;
internal sealed record RequestValidationRepairProjection(string ValidationId) : PlanProjectionTransition;
internal sealed record RecordValidationResultProjection(
    string ValidationId,
    bool Passed,
    string Summary,
    IReadOnlyList<string> Evidence,
    string? ValidatedCommit) : PlanProjectionTransition;
internal sealed record RequireValidationHumanReviewProjection(
    string ValidationId,
    string Summary,
    IReadOnlyList<string> Evidence,
    string? ValidatedCommit,
    IReadOnlyList<PlanTaskProofRequirement> ProofRequirements) : PlanProjectionTransition;
internal sealed record RecordHumanReviewClarificationProjection(
    PlanHumanReviewClarificationResponse Response,
    PlanHumanReviewChecklistItem Item,
    string RecordedBy,
    DateTimeOffset? RecordedAt) : PlanProjectionTransition;
internal sealed record RecordManualReviewActivityProjection(
    IReadOnlyCollection<string> TaskIds,
    string Summary,
    DateTimeOffset? RecordedAt) : PlanProjectionTransition;
internal sealed record StartRecoveryCorrectionProjection(
    string TaskId,
    string BaselineCommit,
    PlanRecoveryRepositorySnapshot RepositorySnapshot,
    DateTimeOffset RequestedAt) : PlanProjectionTransition;
internal sealed record RecordRecoveryCorrectionEvidenceProjection(
    string TaskId,
    string Summary,
    string HeadCommit,
    IReadOnlyList<string> CorrectionCommits) : PlanProjectionTransition;
internal sealed record RecordRecoveryCorrectionFailureProjection(
    string TaskId,
    string Error) : PlanProjectionTransition;
internal sealed record RecordGateHumanReviewResponseProjection(
    string GateId,
    string ItemId,
    bool? IsApproved,
    string? Note,
    string CandidateCommit,
    string? ReviewTarget,
    DateTimeOffset? UpdatedAt) : PlanProjectionTransition;
internal sealed record InterruptPlanProjection(
    string Reason,
    int LoopIteration,
    string? InterruptedTaskId,
    string? LastCompletedTaskId,
    string? LastCommit,
    IReadOnlyList<string>? AffectedPaths,
    string? PartialWorkEvidence,
    PlanTaskCommitEvidence? TaskCommitEvidence,
    PlanWorkCompletePendingAcceptance? WorkCompletePendingAcceptance,
    string? AttentionCategory,
    string? AttentionSummary) : PlanProjectionTransition;
internal sealed record StartPlanExecutionProjection(
    string? ExecutingTaskId,
    string? ExecutionBaselineCommit) : PlanProjectionTransition;
internal sealed record RequestPlanDecisionProjection(
    PlanDecisionRequest Request) : PlanProjectionTransition;
internal sealed record ResolvePlanDecisionProjection(
    string DecisionId,
    string ChoiceId) : PlanProjectionTransition;

internal sealed record ApplyPlanProjectionEvent(
    string CommandId,
    string OperationId,
    string PlanId,
    string ExpectedRevision,
    DateTimeOffset OccurredAt,
    PlanProjectionTransition Transition)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

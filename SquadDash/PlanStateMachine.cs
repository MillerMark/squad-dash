using System.Text.Json;

namespace SquadDash;

internal abstract record PlanRuntimeInput(
    string CommandId,
    string OperationId,
    string PlanId,
    string ExpectedRevision,
    DateTimeOffset OccurredAt);

internal sealed record StartPlanCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string? TargetBranch = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record PausePlanCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record PlanPauseAppliedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ResumePlanCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string? TaskId = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record AcceptStepAndContinueCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId,
    string? CandidateResultJson = null,
    IReadOnlyList<PlanRuntimeGateApproval>? GateApprovals = null,
    IReadOnlyList<string>? ChangedPaths = null,
    string? RangeLabel = null,
    PlanRuntimeHumanAcceptanceContext? ContinuationContext = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record PlanRuntimeGateApproval(
    string GateId,
    string Note,
    string ResolvedBy);

internal sealed record RetryAutomatedReviewCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record RecoverAutomatedReviewResultCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId, string ResultText,
    string? ReviewerAgentHandle = null,
    string? ReviewerDisplayName = null,
    bool? ReviewerIdentityVerified = null,
    int AutomaticCorrectionLimit = PlanTaskVerificationRecoveryPolicy.DefaultAutomaticCorrectionLimit)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record CompleteAcceptedReviewCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record WorkspacePreflightPassedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string? ObservedWorkspaceHead = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record WorkspaceChangedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string Condition, IReadOnlyList<string> ChangedPaths, string? TargetBranch = null,
    string? ObservedWorkspaceHead = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record WorkspacePreflightCancelledEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record AutomatedReviewCandidatePreparedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId, string CandidateCommit, string BaselineCommit, string CandidateResultJson,
    IReadOnlyList<string> ChangedFiles, DateTimeOffset SubmittedAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record AcceptedReviewCandidatePreparedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId, string CandidateCommit, string BaselineCommit, string CandidateResultJson,
    IReadOnlyList<string> ChangedFiles, DateTimeOffset SubmittedAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record AcceptedReviewStepPreparedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId, string CandidateResultJson, DecomposeGroupExecutionState NextState, string? NextTaskId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record PlanRuntimeHumanAcceptanceContext(
    string StepLabel,
    bool ApprovedAmendment,
    bool ApprovedHumanReview);

internal sealed record PlanRuntimeEffectFailedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string EffectKind, string Message, string? EffectId = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record PlanRuntimeEffectStartedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string EffectId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record PlanRuntimeEffectCompletedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string EffectId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ProviderSendStartedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string? TaskId, int Attempt, string? SessionId = null, string? ProviderRequestId = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ProviderSendFailedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string Message)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ProviderSendSucceededEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record StepResultReceivedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string TaskId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record VerificationResultReceivedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string TaskId, string ResultText,
    string? ReviewerAgentHandle = null,
    string? ReviewerDisplayName = null,
    bool? ReviewerIdentityVerified = null,
    int AutomaticCorrectionLimit = PlanTaskVerificationRecoveryPolicy.DefaultAutomaticCorrectionLimit)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record RepairFailedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string Message)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal static class PlanRuntimeRepairKind
{
    internal const string StepResultEnvelope = "step-result-envelope";
    internal const string VerificationEnvelope = "verification-envelope";
    internal const string VerificationNoResult = "verification-no-result";
}

internal sealed record StepResultRejectedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string TaskId, string RepairKind, string Message)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record CompletedAutomatedReviewRecoveryUnavailableEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId, string RepairKind, string Message)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ApproveGateCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string GateId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record AbortPlanCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal static class PlanRuntimeEffectKind
{
    internal const string RunWorkspacePreflight = "run-workspace-preflight";
    internal const string PrepareAutomatedReviewCandidate = "prepare-automated-review-candidate";
    internal const string BeginAutomatedReview = "begin-automated-review";
    internal const string PrepareAcceptedReviewCandidate = "prepare-accepted-review-candidate";
    internal const string CommitAcceptedReview = "commit-accepted-review";
    internal const string ContinueAfterAcceptedStep = "continue-after-accepted-step";
    internal const string BeginExecution = "begin-execution";
    internal const string RestoreApprovalSurface = "restore-approval-surface";
    internal const string PresentWorkspaceBlock = "present-workspace-block";
    internal const string RetractQueuedPlanTurns = "retract-queued-plan-turns";
    internal const string RetryProviderSend = "retry-provider-send";
    internal const string RequestResultRepair = "request-result-repair";
    internal const string RecoverCompletedAutomatedReview = "recover-completed-automated-review";
    internal const string RetractRecoveredVerificationRelay = "retract-recovered-verification-relay";
    internal const string BeginRecoveredVerificationRework = "begin-recovered-verification-rework";
    internal const string StopExecution = "stop-execution";
    internal const string PublishTerminalDiagnostics = "publish-terminal-diagnostics";
}

internal static class PlanRuntimeContinuationKind
{
    internal const string AcceptedReview = "accepted-review";
    internal const string HumanAcceptance = "human-acceptance";
}

internal sealed record PlanRuntimeEffectContext(
    string? TaskId = null,
    string? RepairKind = null,
    string? Message = null,
    string? ContinuationKind = null,
    string? StepLabel = null,
    string? RangeLabel = null,
    bool ApprovedAmendment = false,
    bool ApprovedHumanReview = false);

internal sealed record PlanRuntimeEffect(
    string Kind,
    string OperationId,
    string? SendId = null,
    string? EffectId = null,
    string Status = PlanRuntimeEffectStatus.Pending,
    PlanRuntimeEffectContext? Context = null);

internal sealed record PlanRuntimeDecision(
    Plan Plan,
    IReadOnlyList<PlanRuntimeEffect> Effects,
    bool Applied,
    bool IsDuplicate = false,
    string? RejectionReason = null);

/// <summary>Pure legal transition authority for durable plan-runtime commands and events.</summary>
internal sealed class PlanStateMachine
{
    private const int ProcessedCommandLimit = 64;

    internal static bool CanSupersedePendingEffects(Plan plan, PlanRuntimeInput input)
    {
        var state = plan.RuntimeState;
        var pending = state?.PendingEffects ?? [];
        return input is CompleteAcceptedReviewCommand command &&
               state?.CurrentOperation?.Status == PlanRuntimeOperationStatus.Failed &&
               state.Verification?.Status == PlanRuntimeVerificationStatus.Failed &&
               string.Equals(state.Verification.TaskId, command.TaskId, StringComparison.Ordinal) &&
               pending.Count > 0 &&
               pending.All(effect =>
                   string.Equals(
                       effect.Kind,
                       PlanRuntimeEffectKind.PublishTerminalDiagnostics,
                       StringComparison.Ordinal) &&
                   string.Equals(
                       effect.OperationId,
                       state.CurrentOperation.OperationId,
                       StringComparison.Ordinal)) &&
               PlanRuntimeVerificationPolicy.TryGetAcceptedCandidate(
                   plan, command.TaskId, out _, out _, out _);
    }

    internal PlanRuntimeDecision Decide(Plan plan, PlanRuntimeInput input)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(input);

        if (!string.Equals(plan.PlanId, input.PlanId, StringComparison.Ordinal))
            return Reject(plan, "The command targets a different plan.");
        if (!string.Equals(plan.Revision, input.ExpectedRevision, StringComparison.Ordinal))
            return Reject(plan, "The command targets a stale plan revision.");

        var state = plan.RuntimeState ?? PlanRuntimeState.FromLegacy(plan);
        if (state.ProcessedCommandIds?.Contains(input.CommandId, StringComparer.Ordinal) == true)
            return new PlanRuntimeDecision(plan, [], Applied: false, IsDuplicate: true);

        return input switch
        {
            StartPlanCommand command => BeginPreflight(plan, state, command, PlanRuntimeOperationKind.Start),
            ResumePlanCommand command => BeginPreflight(
                plan, state, command, PlanRuntimeOperationKind.Resume, command.TaskId),
            AcceptStepAndContinueCommand command => ApplyAcceptStepAndContinue(plan, state, command),
            RetryAutomatedReviewCommand command => BeginAutomatedReviewRetry(plan, state, command),
            RecoverAutomatedReviewResultCommand command => ApplyRecoveredAutomatedReviewResult(
                plan, state, command),
            CompleteAcceptedReviewCommand command => BeginAcceptedReviewCompletion(plan, state, command),
            WorkspacePreflightPassedEvent evt => ApplyPreflightPassed(plan, state, evt),
            WorkspaceChangedEvent evt => ApplyWorkspaceChanged(plan, state, evt),
            WorkspacePreflightCancelledEvent evt => ApplyWorkspacePreflightCancelled(plan, state, evt),
            AutomatedReviewCandidatePreparedEvent evt => ApplyAutomatedReviewCandidatePrepared(plan, state, evt),
            AcceptedReviewCandidatePreparedEvent evt => ApplyAcceptedReviewCandidatePrepared(plan, state, evt),
            AcceptedReviewStepPreparedEvent evt => ApplyAcceptedReviewStepPrepared(plan, state, evt),
            PlanRuntimeEffectStartedEvent evt => ApplyEffectStarted(plan, state, evt),
            PlanRuntimeEffectFailedEvent evt => ApplyEffectFailed(plan, state, evt),
            PlanRuntimeEffectCompletedEvent evt => ApplyEffectCompleted(plan, state, evt),
            PausePlanCommand command => ApplyPause(plan, state, command),
            PlanPauseAppliedEvent evt => ApplyPauseApplied(plan, state, evt),
            ProviderSendStartedEvent evt => ApplySendStarted(plan, state, evt),
            ProviderSendFailedEvent evt => ApplySendFailed(plan, state, evt),
            ProviderSendSucceededEvent evt => ApplySendSucceeded(plan, state, evt),
            StepResultReceivedEvent evt => ApplyStepResult(plan, state, evt),
            VerificationResultReceivedEvent evt => ApplyVerificationResult(plan, state, evt),
            StepResultRejectedEvent evt => ApplyStepResultRejected(plan, state, evt),
            CompletedAutomatedReviewRecoveryUnavailableEvent evt =>
                ApplyCompletedAutomatedReviewRecoveryUnavailable(plan, state, evt),
            RepairFailedEvent evt => ApplyRepairFailed(plan, state, evt),
            ApproveGateCommand command => ApplyGateApproved(plan, state, command),
            AbortPlanCommand command => ApplyAbort(plan, state, command),
            ApplyPlanProjectionEvent evt => ApplyProjectionTransition(plan, state, evt),
            _ => Reject(plan, $"Unsupported plan-runtime input '{input.GetType().Name}'."),
        };
    }

    private static PlanRuntimeDecision ApplyProjectionTransition(
        Plan plan,
        PlanRuntimeState state,
        ApplyPlanProjectionEvent input)
    {
        var updated = input.Transition switch
        {
            CompletePlanProjection => PlanStoreUpdater.ApplyCompleted(plan),
            RecoverApprovalBoundaryProjection => PlanStoreUpdater.ApplyApprovalBoundaryRecovery(plan),
            RestorePlanForRevisionProjection => PlanStoreUpdater.ApplyRestoredForRevision(plan),
            ArchivePlanProjection => PlanStoreUpdater.ApplyArchived(plan),
            StopPlanProjection => PlanStoreUpdater.ApplyStopped(plan),
            WaitForCleanWorktreeProjection => PlanStoreUpdater.ApplyWaitingForCleanWorktree(plan),
            BlockPlanProjection transition => PlanStoreUpdater.ApplyBlocked(plan, transition.TaskId),
            StartTaskProjection transition => PlanStoreUpdater.ApplyTaskStarted(plan, transition.TaskId),
            StartTaskVerificationProjection transition =>
                PlanStoreUpdater.ApplyTaskVerificationStarted(plan, transition.TaskId),
            MarkTaskVerificationPendingProjection transition =>
                PlanStoreUpdater.ApplyTaskVerificationPending(
                    plan, transition.TaskId, transition.Candidate, transition.ChangedFiles,
                    transition.BaselineCommit),
            AcceptStepProjection transition =>
                PlanStoreUpdater.ApplyStepAccepted(plan, transition.NextTaskId, transition.Result),
            RetryTaskProjection transition =>
                PlanStoreUpdater.ApplyAutomaticTaskRetry(plan, transition.Result, transition.Instructions),
            InsertAutomaticPrerequisitesProjection transition =>
                PlanStoreUpdater.ApplyAutomaticPrerequisiteTasks(
                    plan, transition.Result, transition.Continuation, transition.AddedAt),
            RecoverTaskWithProvenanceProjection transition =>
                PlanStoreUpdater.ApplyRecoveryWithProvenance(
                    plan, transition.TaskId, transition.PreviousAttemptCommit, transition.RecoveryKind),
            MarkGateReadyProjection transition =>
                PlanStoreUpdater.ApplyGateReady(plan, transition.GateId),
            MarkValidationReadyProjection transition =>
                PlanStoreUpdater.ApplyValidationReady(plan, transition.ValidationId),
            StartValidationProjection transition =>
                PlanStoreUpdater.ApplyValidationStarted(plan, transition.ValidationId),
            RetryValidationProjection transition =>
                PlanStoreUpdater.ApplyValidationRetry(plan, transition.ValidationId),
            RequestValidationRepairProjection transition =>
                PlanStoreUpdater.ApplyValidationRepairRequested(plan, transition.ValidationId),
            RecordValidationResultProjection transition =>
                PlanStoreUpdater.ApplyValidationResult(
                    plan, transition.ValidationId, transition.Passed, transition.Summary,
                    transition.Evidence, transition.ValidatedCommit),
            RequireValidationHumanReviewProjection transition =>
                PlanStoreUpdater.ApplyValidationHumanReviewRequired(
                    plan, transition.ValidationId, transition.Summary, transition.Evidence,
                    transition.ValidatedCommit, transition.ProofRequirements),
            RecordHumanReviewClarificationProjection transition =>
                PlanStoreUpdater.ApplyHumanReviewClarification(
                    plan, transition.Response, transition.Item, transition.RecordedBy,
                    transition.RecordedAt),
            RecordManualReviewActivityProjection transition =>
                PlanStoreUpdater.ApplyManualReviewActivity(
                    plan, transition.TaskIds, transition.Summary, transition.RecordedAt),
            StartRecoveryCorrectionProjection transition =>
                PlanStoreUpdater.ApplyRecoveryCorrectionStarted(
                    plan, transition.TaskId, transition.BaselineCommit,
                    transition.RepositorySnapshot, transition.RequestedAt),
            RecordRecoveryCorrectionEvidenceProjection transition =>
                PlanStoreUpdater.ApplyRecoveryCorrectionEvidence(
                    plan, transition.TaskId, transition.Summary, transition.HeadCommit,
                    transition.CorrectionCommits),
            RecordRecoveryCorrectionFailureProjection transition =>
                PlanStoreUpdater.ApplyRecoveryCorrectionFailure(
                    plan, transition.TaskId, transition.Error),
            RecordGateHumanReviewResponseProjection transition =>
                PlanStoreUpdater.ApplyGateHumanReviewResponse(
                    plan, transition.GateId, transition.ItemId, transition.IsApproved,
                    transition.Note, transition.CandidateCommit, transition.ReviewTarget,
                    transition.UpdatedAt),
            InterruptPlanProjection transition =>
                PlanStoreUpdater.ApplyInterrupted(
                    plan, transition.Reason, transition.LoopIteration,
                    transition.InterruptedTaskId, transition.LastCompletedTaskId,
                    transition.LastCommit, transition.AffectedPaths,
                    transition.PartialWorkEvidence, transition.TaskCommitEvidence,
                    transition.WorkCompletePendingAcceptance, transition.AttentionCategory,
                    transition.AttentionSummary),
            StartPlanExecutionProjection transition =>
                PlanStoreUpdater.ApplyExecutionStarted(
                    plan, transition.ExecutingTaskId, transition.ExecutionBaselineCommit),
            RequestPlanDecisionProjection transition =>
                PlanStoreUpdater.ApplyDecisionRequested(plan, transition.Request),
            ResolvePlanDecisionProjection transition =>
                PlanStoreUpdater.ApplyDecisionResolved(
                    plan, transition.DecisionId, transition.ChoiceId, input.OccurredAt),
            _ => throw new InvalidOperationException(
                $"Unsupported plan projection transition '{input.Transition.GetType().Name}'."),
        };

        if (ReferenceEquals(updated, plan))
            return Reject(
                plan,
                $"The projection transition '{input.Transition.GetType().Name}' is not applicable.");

        var phase = updated.IsPaused
            ? PlanRuntimePhase.Paused
            : updated.LifecycleStatus switch
            {
                PlanLifecycleStatus.Approved or PlanLifecycleStatus.Staged => PlanRuntimePhase.Ready,
                PlanLifecycleStatus.Executing => PlanRuntimePhase.Executing,
                PlanLifecycleStatus.WaitingForCleanWorktree => PlanRuntimePhase.WaitingForCleanWorktree,
                PlanLifecycleStatus.AwaitingApproval => PlanRuntimePhase.AwaitingApproval,
                PlanLifecycleStatus.Completed => PlanRuntimePhase.Completed,
                PlanLifecycleStatus.Stopped or PlanLifecycleStatus.Archived => PlanRuntimePhase.Stopped,
                PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked => PlanRuntimePhase.Interrupted,
                _ => state.Phase,
            };
        if (input.Transition is ArchivePlanProjection)
        {
            // A user-paused plan can retain a stale active operation from the boundary it paused at.
            // Archiving is terminal, so close it rather than leaving work that could be replayed.
            phase = PlanRuntimePhase.Stopped;
            if (state.CurrentOperation?.Status is PlanRuntimeOperationStatus.Pending or PlanRuntimeOperationStatus.Active)
            {
                state = state with
                {
                    CurrentOperation = state.CurrentOperation with
                    {
                        Status = PlanRuntimeOperationStatus.Failed,
                        CompletedAt = input.OccurredAt,
                    },
                    PendingEffects = [],
                };
            }
        }
        return Apply(updated, state with { Phase = phase }, input);
    }

    private static PlanRuntimeDecision BeginPreflight(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeInput input,
        string kind,
        string? taskId = null)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return Reject(plan, $"Plan '{plan.PlanId}' is terminal and cannot begin '{kind}'.");

        if (input is StartPlanCommand { TargetBranch: { } targetBranch } &&
            string.IsNullOrWhiteSpace(targetBranch))
            return Reject(plan, "The requested execution branch is empty.");

        var admittedPlan = input is StartPlanCommand { TargetBranch: { } requestedBranch }
            ? plan with { Branch = requestedBranch.Trim() }
            : plan;
        var operation = new PlanRuntimeOperation(
            input.OperationId,
            kind,
            PlanRuntimeOperationStatus.Pending,
            input.OccurredAt,
            taskId);
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Preflighting,
            CurrentOperation = operation,
            CurrentSend = null,
            CurrentFailure = null,
            Recovery = new PlanRuntimeRecoveryState(),
            Verification = null,
            WorkspaceBlock = null,
            PendingEffects = [],
        };
        return Apply(admittedPlan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.RunWorkspacePreflight, input.OperationId));
    }

    private static PlanRuntimeDecision BeginAutomatedReviewRetry(
        Plan plan,
        PlanRuntimeState state,
        RetryAutomatedReviewCommand input)
    {
        if (PlanRuntimeVerificationPolicy.IsReviewInProgress(plan, input.TaskId))
            return RecordSuperseded(
                plan,
                state,
                input,
                $"Independent verification for task {input.TaskId} is already in progress.");

        var recovery = state.Recovery ?? new PlanRuntimeRecoveryState();
        var reviewInvalidatedByRevision =
            PlanRevisionReviewPolicy.IsStaleHumanReviewTask(plan, input.TaskId);
        var firstReviewForAcceptedRevision = reviewInvalidatedByRevision &&
            !(string.Equals(
                  state.Verification?.TaskId,
                  input.TaskId,
                  StringComparison.Ordinal) &&
              string.Equals(
                  state.Verification?.Revision,
                  plan.Revision,
                  StringComparison.Ordinal));
        var retryingFailedPreparation =
            PlanRuntimeVerificationPolicy.CanRetryFailedPreparation(plan, input.TaskId);
        if (!firstReviewForAcceptedRevision &&
            !retryingFailedPreparation &&
            recovery.AutomatedReviewAttempts >= recovery.MaxAutomatedReviewAttempts)
            return Reject(
                plan,
                $"Automated review retry limit reached ({recovery.MaxAutomatedReviewAttempts}). " +
                "The preserved candidate requires an explicit alternative recovery decision.");

        if (!PlanRuntimeVerificationPolicy.TryGetRetryCandidate(
                plan, input.TaskId, out _, out var candidateCommit, out var error))
            return Reject(plan, error ?? "The automated review candidate cannot be retried.");

        var operation = new PlanRuntimeOperation(
            input.OperationId,
            PlanRuntimeOperationKind.RetryAutomatedReview,
            PlanRuntimeOperationStatus.Pending,
            input.OccurredAt,
            input.TaskId);
        var verification = new PlanRuntimeVerificationState(
            input.OperationId,
            input.TaskId,
            plan.Revision,
            PlanRuntimeVerificationStatus.Preparing,
            candidateCommit!,
            Math.Max(0, plan.InterruptionData?.LoopIteration ?? 0));
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Preflighting,
            CurrentOperation = operation,
            CurrentSend = null,
            CurrentFailure = null,
            Recovery = recovery with
            {
                AutomatedReviewAttempts =
                    firstReviewForAcceptedRevision
                        ? 1
                        : retryingFailedPreparation
                            ? recovery.AutomatedReviewAttempts
                            : recovery.AutomatedReviewAttempts + 1,
            },
            Verification = verification,
        };
        return Apply(plan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate, input.OperationId));
    }

    private static PlanRuntimeDecision BeginAcceptedReviewCompletion(
        Plan plan,
        PlanRuntimeState state,
        CompleteAcceptedReviewCommand input)
    {
        if (!PlanRuntimeVerificationPolicy.TryGetAcceptedCandidate(
                plan, input.TaskId, out _, out var candidateCommit, out var error))
            return Reject(plan, error ?? "The accepted automated review cannot be completed.");

        if (CanSupersedePendingEffects(plan, input))
        {
            var failedOperationId = state.CurrentOperation!.OperationId;
            state = state with
            {
                PendingEffects = (state.PendingEffects ?? [])
                    .Where(effect => !(
                        string.Equals(
                            effect.Kind,
                            PlanRuntimeEffectKind.PublishTerminalDiagnostics,
                            StringComparison.Ordinal) &&
                        string.Equals(effect.OperationId, failedOperationId, StringComparison.Ordinal)))
                    .ToArray(),
                LastSupersededFailure = state.CurrentFailure is null
                    ? state.LastSupersededFailure
                    : state.CurrentFailure with
                    {
                        Disposition = PlanRuntimeFailureDisposition.Superseded,
                        RecordedAt = input.OccurredAt,
                    },
                CurrentFailure = null,
            };
        }

        var operation = new PlanRuntimeOperation(
            input.OperationId,
            PlanRuntimeOperationKind.CompleteAcceptedReview,
            PlanRuntimeOperationStatus.Pending,
            input.OccurredAt,
            input.TaskId);
        var verification = new PlanRuntimeVerificationState(
            input.OperationId,
            input.TaskId,
            plan.Revision,
            PlanRuntimeVerificationStatus.PreparingCompletion,
            candidateCommit!,
            Math.Max(0, plan.InterruptionData?.LoopIteration ?? 0));
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Recovering,
            CurrentOperation = operation,
            CurrentSend = null,
            CurrentFailure = null,
            Verification = verification,
        };
        return Apply(plan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyRecoveredAutomatedReviewResult(
        Plan plan,
        PlanRuntimeState state,
        RecoverAutomatedReviewResultCommand input)
    {
        if (!PlanRuntimeVerificationPolicy.TryGetRecoverableResultCandidate(
                plan,
                input.TaskId,
                out var task,
                out var candidateCommit,
                out var candidateError))
            return Reject(plan, candidateError ?? "The saved verification result cannot be recovered.");
        if (!PlanTaskVerificationResultParser.TryParse(
                input.ResultText,
                out var result,
                out var resultError) ||
            result is null)
            return Reject(plan, resultError ?? "The saved verification result is invalid.");
        if (!string.Equals(result.PlanId, plan.PlanId, StringComparison.Ordinal) ||
            !string.Equals(result.TaskId, input.TaskId, StringComparison.Ordinal) ||
            !string.Equals(result.Revision, plan.Revision, StringComparison.Ordinal) ||
            !RecoveryCommitValidator.CommitIdentifiersMatch(
                result.EvaluatedCommit,
                candidateCommit))
            return Reject(
                plan,
                "The saved verification result does not exactly match the active plan, task, revision, and candidate commit.");

        var completedAutomaticCorrections =
            PlanTaskVerificationRecoveryPolicy.CountCompletedAutomaticReworks(task!);
        var automaticCorrectionLimit =
            ApplicationSettingsSnapshot.NormalizePlanAutomaticCorrectionRetries(
                input.AutomaticCorrectionLimit);
        var nextAction = PlanTaskVerificationRecoveryPolicy.Resolve(
            result.Verdict,
            completedAutomaticCorrections,
            automaticCorrectionLimit);
        var reviewed = PlanStoreUpdater.ApplyTaskVerificationResult(
            plan,
            input.TaskId,
            result,
            automaticReworkAvailable: nextAction == PlanTaskVerificationNextAction.AutomaticRework,
            input.ReviewerAgentHandle,
            input.ReviewerDisplayName,
            input.ReviewerIdentityVerified,
            completedAutomaticCorrections,
            automaticCorrectionLimit) with
        {
            InterruptionData = null,
        };
        var accepted = nextAction == PlanTaskVerificationNextAction.Accept;
        var operation = new PlanRuntimeOperation(
            input.OperationId,
            accepted
                ? PlanRuntimeOperationKind.CompleteAcceptedReview
                : PlanRuntimeOperationKind.RecoverAutomatedReviewResult,
            accepted
                ? PlanRuntimeOperationStatus.Pending
                : PlanRuntimeOperationStatus.Completed,
            input.OccurredAt,
            input.TaskId,
            accepted ? null : input.OccurredAt);
        var updatedState = state with
        {
            Phase = accepted
                ? PlanRuntimePhase.Recovering
                : reviewed.LifecycleStatus == PlanLifecycleStatus.AwaitingApproval
                ? PlanRuntimePhase.AwaitingApproval
                : PlanRuntimePhase.Executing,
            CurrentOperation = operation,
            CurrentSend = null,
            CurrentFailure = state.CurrentFailure is null
                ? null
                : state.CurrentFailure with
                {
                    Disposition = PlanRuntimeFailureDisposition.Recovered,
                    RecordedAt = input.OccurredAt,
                },
            Recovery = (state.Recovery ?? new PlanRuntimeRecoveryState()) with
            {
                VerificationEnvelopeRepairRequests = 0,
                VerificationResultRecoveryRequests = 0,
            },
            Verification = accepted
                ? new PlanRuntimeVerificationState(
                    input.OperationId,
                    input.TaskId,
                    plan.Revision,
                    PlanRuntimeVerificationStatus.PreparingCompletion,
                    candidateCommit!,
                    Math.Max(0, plan.InterruptionData?.LoopIteration ?? 0))
                : state.Verification,
        };
        var retractRelay = new PlanRuntimeEffect(
            PlanRuntimeEffectKind.RetractRecoveredVerificationRelay,
            input.OperationId,
            Context: new PlanRuntimeEffectContext(TaskId: input.TaskId));
        return accepted
            ? Apply(
                reviewed,
                updatedState,
                input,
                retractRelay,
                new PlanRuntimeEffect(
                    PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate,
                    input.OperationId))
            : nextAction == PlanTaskVerificationNextAction.AutomaticRework
            ? Apply(
                reviewed,
                updatedState,
                input,
                retractRelay,
                new PlanRuntimeEffect(
                    PlanRuntimeEffectKind.BeginRecoveredVerificationRework,
                    input.OperationId,
                    Context: new PlanRuntimeEffectContext(TaskId: input.TaskId)))
            : Apply(reviewed, updatedState, input, retractRelay);
    }

    private static PlanRuntimeDecision ApplyAcceptStepAndContinue(
        Plan plan,
        PlanRuntimeState state,
        AcceptStepAndContinueCommand input)
    {
        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, input.TaskId, StringComparison.Ordinal));
        if (task is null)
            return Reject(plan, $"Task '{input.TaskId}' is not part of this plan.");
        if (task.Status == PlanTaskStatus.Complete)
            return Reject(plan, $"Task '{input.TaskId}' has already been accepted.");
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return Reject(plan, "A terminal plan cannot accept another step.");
        if (string.IsNullOrWhiteSpace(input.CandidateResultJson))
            return Reject(plan, "The accepted-step result is required.");
        if (!TryReadStepAcceptanceCandidate(
                plan, input.TaskId, input.CandidateResultJson, out var candidate, out var candidateError))
            return Reject(plan, candidateError ?? "The accepted-step result is invalid.");
        var changedPaths = input.ChangedPaths ?? [];
        var rangeLabel = input.RangeLabel ?? candidate!.Commit!;

        var updated = PlanStoreUpdater.ApplyStepAccepted(plan, nextExecutingTaskId: null, candidate!);
        foreach (var approval in input.GateApprovals ?? [])
        {
            var gate = updated.ApprovalGates.FirstOrDefault(item =>
                string.Equals(item.GateId, approval.GateId, StringComparison.Ordinal));
            if (gate is null)
                return Reject(plan, $"Approval gate '{approval.GateId}' no longer exists.");
            if (gate.Status == PlanGateStatus.Pending)
                updated = PlanStoreUpdater.ApplyGateReady(updated, gate.GateId);
            updated = PlanStoreUpdater.ApplyGateApproved(
                updated, gate.GateId, approval.Note, approval.ResolvedBy);
        }

        if (PlanExecutionBoundaryPolicy.IsReadyToComplete(updated))
        {
            updated = PlanStoreUpdater.ApplyCompleted(updated with { InterruptionData = null });
        }
        else
        {
            var nextTaskId = updated.Tasks.FirstOrDefault(task =>
                task.Status is not PlanTaskStatus.Complete and not PlanTaskStatus.Superseded)?.TaskId;
            updated = updated with
            {
                LifecycleStatus = PlanLifecycleStatus.Interrupted,
                InterruptionData = PlanRecoveryAcceptancePolicy.CreateAcceptedWorkContinuation(
                    updated.InterruptionData,
                    input.TaskId,
                    nextTaskId,
                    candidate!.Commit!,
                    changedPaths,
                    rangeLabel),
                Progress = updated.Progress with { ExecutingTaskId = null },
            };
        }

        var completed = updated.LifecycleStatus == PlanLifecycleStatus.Completed;
        var operation = new PlanRuntimeOperation(
            input.OperationId,
            PlanRuntimeOperationKind.AcceptStepAndContinue,
            PlanRuntimeOperationStatus.Completed,
            input.OccurredAt,
            input.TaskId,
            input.OccurredAt);
        var updatedState = state with
        {
            Phase = completed
                ? PlanRuntimePhase.Completed
                : updated.IsPaused ? PlanRuntimePhase.Paused : PlanRuntimePhase.Interrupted,
            CurrentOperation = operation,
            CurrentSend = null,
            CurrentFailure = null,
        };
        var continuation = input.ContinuationContext;
        return Apply(updated, updatedState, input,
            new PlanRuntimeEffect(
                PlanRuntimeEffectKind.ContinueAfterAcceptedStep,
                input.OperationId,
                Context: new PlanRuntimeEffectContext(
                    TaskId: input.TaskId,
                    ContinuationKind: PlanRuntimeContinuationKind.HumanAcceptance,
                    StepLabel: continuation?.StepLabel,
                    RangeLabel: rangeLabel,
                    ApprovedAmendment: continuation?.ApprovedAmendment == true,
                    ApprovedHumanReview: continuation?.ApprovedHumanReview == true)));
    }

    private static bool TryReadStepAcceptanceCandidate(
        Plan plan,
        string taskId,
        string candidateResultJson,
        out DecomposeStepResult? candidate,
        out string? error)
    {
        candidate = null;
        error = null;
        try
        {
            candidate = JsonSerializer.Deserialize<DecomposeStepResult>(candidateResultJson);
        }
        catch (JsonException ex)
        {
            error = "The accepted-step result could not be read: " + ex.Message;
            return false;
        }

        if (candidate is null ||
            !string.Equals(candidate.GroupId, plan.PlanId, StringComparison.Ordinal) ||
            !string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal) ||
            !string.Equals(candidate.Revision, plan.Revision, StringComparison.Ordinal) ||
            !string.Equals(candidate.Status, "complete", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(candidate.Commit))
        {
            error = "The accepted-step result does not match the active plan, task, revision, and commit.";
            return false;
        }
        return true;
    }

    private static PlanRuntimeDecision ApplyAutomatedReviewCandidatePrepared(
        Plan plan,
        PlanRuntimeState state,
        AutomatedReviewCandidatePreparedEvent input)
    {
        var verification = state.Verification;
        if (!OperationMatches(state, input.OperationId) ||
            state.CurrentOperation?.Kind != PlanRuntimeOperationKind.RetryAutomatedReview ||
            verification?.Status != PlanRuntimeVerificationStatus.Preparing ||
            !string.Equals(verification.TaskId, input.TaskId, StringComparison.Ordinal))
            return RecordSuperseded(plan, state, input, "A stale automated-review candidate was ignored.");
        if (string.IsNullOrWhiteSpace(input.CandidateCommit) ||
            string.IsNullOrWhiteSpace(input.BaselineCommit) ||
            string.IsNullOrWhiteSpace(input.CandidateResultJson))
            return Reject(plan, "The prepared automated-review candidate is incomplete.");

        var interruption = plan.InterruptionData is null
            ? null
            : plan.InterruptionData with { RecoveryState = PlanRecoveryState.Recovered };
        var updatedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            IsPaused = false,
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with
            {
                StartedAt = plan.Timestamps.StartedAt ?? input.OccurredAt,
            },
        };
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Executing,
            CurrentOperation = state.CurrentOperation! with { Status = PlanRuntimeOperationStatus.Active },
            Verification = verification with
            {
                Status = PlanRuntimeVerificationStatus.Running,
                CandidateCommit = input.CandidateCommit,
                BaselineCommit = input.BaselineCommit,
                CandidateResultJson = input.CandidateResultJson,
                ChangedFiles = input.ChangedFiles,
                SubmittedAt = input.SubmittedAt,
            },
        };
        return Apply(updatedPlan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.BeginAutomatedReview, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyAcceptedReviewCandidatePrepared(
        Plan plan,
        PlanRuntimeState state,
        AcceptedReviewCandidatePreparedEvent input)
    {
        var verification = state.Verification;
        if (!OperationMatches(state, input.OperationId) ||
            state.CurrentOperation?.Kind != PlanRuntimeOperationKind.CompleteAcceptedReview ||
            verification?.Status != PlanRuntimeVerificationStatus.PreparingCompletion ||
            !string.Equals(verification.TaskId, input.TaskId, StringComparison.Ordinal))
            return RecordSuperseded(plan, state, input, "A stale accepted-review candidate was ignored.");
        if (!TryReadCandidate(plan, input.TaskId, input.CandidateCommit, input.CandidateResultJson,
                out var candidate, out var candidateError))
            return Reject(plan, candidateError ?? "The accepted-review candidate is incomplete.");

        var evidence = candidate!.ProofEvidence?.Select(item => new PlanTaskProofEvidence(
            item.RequirementId,
            item.ProofType,
            item.Summary,
            item.Artifacts)).ToArray();
        var updatedTasks = plan.Tasks.Select(task =>
            string.Equals(task.TaskId, input.TaskId, StringComparison.Ordinal) && task.Handoff is not null
                ? task with { Handoff = task.Handoff with { ProofEvidence = evidence } }
                : task).ToArray();
        var updatedPlan = plan with { Tasks = updatedTasks };
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Recovering,
            CurrentOperation = state.CurrentOperation! with { Status = PlanRuntimeOperationStatus.Active },
            Verification = verification with
            {
                Status = PlanRuntimeVerificationStatus.Completing,
                CandidateCommit = input.CandidateCommit,
                BaselineCommit = input.BaselineCommit,
                CandidateResultJson = input.CandidateResultJson,
                ChangedFiles = input.ChangedFiles,
                SubmittedAt = input.SubmittedAt,
            },
        };
        return Apply(updatedPlan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.CommitAcceptedReview, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyAcceptedReviewStepPrepared(
        Plan plan,
        PlanRuntimeState state,
        AcceptedReviewStepPreparedEvent input)
    {
        var verification = state.Verification;
        if (!OperationMatches(state, input.OperationId) ||
            state.CurrentOperation?.Kind != PlanRuntimeOperationKind.CompleteAcceptedReview ||
            verification?.Status != PlanRuntimeVerificationStatus.Completing ||
            !string.Equals(verification.TaskId, input.TaskId, StringComparison.Ordinal))
            return RecordSuperseded(plan, state, input, "A stale accepted-step completion was ignored.");
        if (!TryReadCandidate(plan, input.TaskId, verification.CandidateCommit,
                input.CandidateResultJson, out var candidate, out var candidateError))
            return Reject(plan, candidateError ?? "The accepted-step completion is invalid.");
        if (input.NextState is not (
                DecomposeGroupExecutionState.Eligible or
                DecomposeGroupExecutionState.AwaitingApproval or
                DecomposeGroupExecutionState.Complete))
            return Reject(plan, $"The accepted step has no valid next execution state ({input.NextState}).");
        if (input.NextState == DecomposeGroupExecutionState.Eligible &&
            (string.IsNullOrWhiteSpace(input.NextTaskId) ||
             !plan.Tasks.Any(task => string.Equals(task.TaskId, input.NextTaskId, StringComparison.Ordinal))))
            return Reject(plan, "The accepted step did not identify its next eligible task.");

        var accepted = PlanStoreUpdater.ApplyStepAccepted(plan, input.NextTaskId, candidate!);
        var completed = input.NextState == DecomposeGroupExecutionState.Complete &&
                        PlanValidationReadinessEvaluator.AllRequiredPassed(accepted) &&
                        ApprovalGateReadinessEvaluator.AllRequiredApproved(accepted);
        var updatedPlan = completed
            ? PlanStoreUpdater.ApplyCompleted(accepted)
            : accepted with
            {
                LifecycleStatus = PlanLifecycleStatus.Executing,
                IsPaused = false,
                InterruptionData = accepted.InterruptionData is null
                    ? null
                    : accepted.InterruptionData with { RecoveryState = PlanRecoveryState.Recovered },
            };
        var updatedState = state with
        {
            Phase = completed ? PlanRuntimePhase.Completed : PlanRuntimePhase.Executing,
            CurrentOperation = state.CurrentOperation! with
            {
                Status = PlanRuntimeOperationStatus.Completed,
                CompletedAt = input.OccurredAt,
            },
            Verification = verification with
            {
                Status = PlanRuntimeVerificationStatus.Completed,
                CandidateResultJson = input.CandidateResultJson,
            },
        };
        return Apply(updatedPlan, updatedState, input,
            new PlanRuntimeEffect(
                PlanRuntimeEffectKind.ContinueAfterAcceptedStep,
                input.OperationId,
                Context: new PlanRuntimeEffectContext(
                    TaskId: input.TaskId,
                    ContinuationKind: PlanRuntimeContinuationKind.AcceptedReview)));
    }

    private static bool TryReadCandidate(
        Plan plan,
        string taskId,
        string candidateCommit,
        string candidateResultJson,
        out DecomposeStepResult? candidate,
        out string? error)
    {
        candidate = null;
        error = null;
        try
        {
            candidate = JsonSerializer.Deserialize<DecomposeStepResult>(candidateResultJson);
        }
        catch (JsonException ex)
        {
            error = "The accepted candidate could not be read: " + ex.Message;
            return false;
        }
        if (candidate is null ||
            !string.Equals(candidate.GroupId, plan.PlanId, StringComparison.Ordinal) ||
            !string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal) ||
            !string.Equals(candidate.Revision, plan.Revision, StringComparison.Ordinal) ||
            !RecoveryCommitValidator.CommitIdentifiersMatch(
                candidate.VerificationTargetCommit,
                candidateCommit))
        {
            error = "The accepted candidate does not match the active plan, task, revision, and commit.";
            return false;
        }

        var proofTask = PendingDecomposePlanAdapter.FromPlan(plan).Group.Tasks.FirstOrDefault(task =>
            string.Equals(task.Id, taskId, StringComparison.Ordinal));
        error = PlanStepProofPolicy.Validate(proofTask, candidate);
        return error is null;
    }

    private static PlanRuntimeDecision ApplyEffectFailed(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeEffectFailedEvent input)
    {
        state = RemovePendingEffect(state, input.EffectId);
        if (!OperationMatches(state, input.OperationId))
        {
            if (string.Equals(state.Pause?.OperationId, input.OperationId, StringComparison.Ordinal))
            {
                var pauseFailure = new PlanRuntimeFailure(
                    input.OperationId,
                    string.Empty,
                    PlanRuntimeFailureDisposition.Recovered,
                    input.Message,
                    input.OccurredAt);
                return Apply(plan, state with
                {
                    CurrentFailure = pauseFailure,
                    Pause = state.Pause! with
                    {
                        Status = PlanRuntimePauseStatus.Failed,
                        CompletedAt = input.OccurredAt,
                    },
                }, input);
            }
            return RecordSuperseded(plan, state, input, input.Message);
        }

        // Completion is already authoritative. A projection/continuation effect may report its
        // own problem, but it cannot rewrite accepted plan progress as a terminal lifecycle fault.
        if (state.CurrentOperation?.Status == PlanRuntimeOperationStatus.Completed)
        {
            var postCommitFailure = new PlanRuntimeFailure(
                input.OperationId,
                string.Empty,
                PlanRuntimeFailureDisposition.Recovered,
                input.Message,
                input.OccurredAt);
            return Apply(plan, state with { CurrentFailure = postCommitFailure }, input);
        }

        if (string.Equals(
                input.EffectKind,
                PlanRuntimeEffectKind.PresentWorkspaceBlock,
                StringComparison.Ordinal))
        {
            var presentationFailure = new PlanRuntimeFailure(
                input.OperationId,
                string.Empty,
                PlanRuntimeFailureDisposition.Recovered,
                input.Message,
                input.OccurredAt);
            return Apply(plan, state with { CurrentFailure = presentationFailure }, input);
        }

        var failure = new PlanRuntimeFailure(
            input.OperationId,
            string.Empty,
            PlanRuntimeFailureDisposition.Terminal,
            input.Message,
            input.OccurredAt);
        var interruption = plan.InterruptionData is null
            ? new PlanInterruptionData(
                input.Message,
                PlanRecoveryState.PendingRecovery,
                LoopIteration: state.Verification?.ResumeFromIteration ?? 0,
                InterruptedTaskId: state.CurrentOperation?.TaskId)
            : plan.InterruptionData with
            {
                Reason = input.Message,
                RecoveryState = PlanRecoveryState.PendingRecovery,
                InterruptedTaskId = state.CurrentOperation?.TaskId ?? plan.InterruptionData.InterruptedTaskId,
            };
        var updatedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with { InterruptedAt = input.OccurredAt },
        };
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Interrupted,
            CurrentOperation = state.CurrentOperation! with
            {
                Status = PlanRuntimeOperationStatus.Failed,
                CompletedAt = input.OccurredAt,
            },
            CurrentFailure = failure,
            Verification = state.Verification is null
                ? null
                : state.Verification with { Status = PlanRuntimeVerificationStatus.Failed },
        };
        return Apply(updatedPlan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.PublishTerminalDiagnostics, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyEffectCompleted(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeEffectCompletedEvent input)
    {
        var pending = state.PendingEffects ?? [];
        if (!pending.Any(effect => string.Equals(
                effect.EffectId,
                input.EffectId,
                StringComparison.Ordinal)))
            return Apply(plan, state, input);

        return Apply(plan, RemovePendingEffect(state, input.EffectId), input);
    }

    private static PlanRuntimeDecision ApplyEffectStarted(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeEffectStartedEvent input)
    {
        var pending = state.PendingEffects ?? [];
        if (!pending.Any(effect => string.Equals(
                effect.EffectId,
                input.EffectId,
                StringComparison.Ordinal)))
            return Apply(plan, state, input);

        return Apply(plan, state with
        {
            PendingEffects = pending.Select(effect => string.Equals(
                    effect.EffectId,
                    input.EffectId,
                    StringComparison.Ordinal)
                ? effect with { Status = PlanRuntimeEffectStatus.Running }
                : effect).ToArray(),
        }, input);
    }

    private static PlanRuntimeDecision ApplyPreflightPassed(
        Plan plan,
        PlanRuntimeState state,
        WorkspacePreflightPassedEvent input)
    {
        if (!OperationMatches(state, input.OperationId))
            return RecordSuperseded(plan, state, input, "A stale workspace preflight completed.");

        var interruption = plan.InterruptionData is null
            ? null
            : plan.InterruptionData with { RecoveryState = PlanRecoveryState.Recovered };
        var restoreApprovalBoundary =
            plan.LifecycleStatus == PlanLifecycleStatus.AwaitingApproval &&
            !PlanExecutionBoundaryPolicy.HasRunnableApprovalBoundaryWork(plan);
        var updatedState = state with
        {
            Phase = restoreApprovalBoundary ? PlanRuntimePhase.AwaitingApproval : PlanRuntimePhase.Executing,
            CurrentOperation = state.CurrentOperation! with
            {
                Status = restoreApprovalBoundary
                    ? PlanRuntimeOperationStatus.Completed
                    : PlanRuntimeOperationStatus.Active,
                CompletedAt = restoreApprovalBoundary ? input.OccurredAt : null,
            },
            ObservedWorkspaceHead = input.ObservedWorkspaceHead ?? state.ObservedWorkspaceHead,
            WorkspaceBlock = null,
            Pause = null,
        };
        var updatedPlan = plan with
        {
            LifecycleStatus = restoreApprovalBoundary
                ? PlanLifecycleStatus.AwaitingApproval
                : PlanLifecycleStatus.Executing,
            IsPaused = false,
            InterruptionData = interruption,
            // Capture the initial branch boundary before StartedAt is populated. The later
            // BeginExecution host effect may fail or the process may restart, so this reliable
            // recovery anchor must be part of the same durable preflight transition.
            ExecutionBaselineCommit = !string.IsNullOrWhiteSpace(plan.ExecutionBaselineCommit)
                ? plan.ExecutionBaselineCommit
                : plan.Timestamps.StartedAt is null
                    ? input.ObservedWorkspaceHead
                    : null,
            Timestamps = plan.Timestamps with
            {
                StartedAt = plan.Timestamps.StartedAt ?? input.OccurredAt,
            },
        };
        return Apply(updatedPlan, updatedState, input,
            new PlanRuntimeEffect(
                restoreApprovalBoundary
                    ? PlanRuntimeEffectKind.RestoreApprovalSurface
                    : PlanRuntimeEffectKind.BeginExecution,
                input.OperationId));
    }

    private static PlanRuntimeDecision ApplyWorkspaceChanged(
        Plan plan,
        PlanRuntimeState state,
        WorkspaceChangedEvent input)
    {
        if (!OperationMatches(state, input.OperationId))
            return RecordSuperseded(plan, state, input, "A stale workspace-change event was ignored.");

        var updatedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.WaitingForCleanWorktree,
            IsPaused = true,
        };
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.WaitingForCleanWorktree,
            CurrentOperation = state.CurrentOperation! with
            {
                Status = PlanRuntimeOperationStatus.Blocked,
                CompletedAt = input.OccurredAt,
            },
            ObservedWorkspaceHead = input.ObservedWorkspaceHead ?? state.ObservedWorkspaceHead,
            WorkspaceBlock = new PlanRuntimeWorkspaceBlockState(
                input.OperationId,
                input.Condition,
                input.ChangedPaths,
                input.OccurredAt,
                input.TargetBranch),
        };
        return Apply(updatedPlan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.PresentWorkspaceBlock, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyWorkspacePreflightCancelled(
        Plan plan,
        PlanRuntimeState state,
        WorkspacePreflightCancelledEvent input)
    {
        if (!OperationMatches(state, input.OperationId))
            return RecordSuperseded(plan, state, input, "A stale workspace-preflight cancellation was ignored.");

        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Paused,
            CurrentOperation = state.CurrentOperation! with
            {
                Status = PlanRuntimeOperationStatus.Completed,
                CompletedAt = input.OccurredAt,
            },
        };
        return Apply(plan with { IsPaused = true }, updatedState, input);
    }

    private static PlanRuntimeDecision ApplyPause(
        Plan plan,
        PlanRuntimeState state,
        PausePlanCommand input)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return Reject(plan, "A terminal plan cannot be paused.");

        var sendPending = state.CurrentSend?.Status == PlanRuntimeSendStatus.Pending;
        var updatedState = state with
        {
            Phase = sendPending ? PlanRuntimePhase.PauseRequested : PlanRuntimePhase.Paused,
            Pause = new PlanRuntimePauseState(
                input.OperationId,
                sendPending ? PlanRuntimePauseStatus.Requested : PlanRuntimePauseStatus.Paused,
                input.OccurredAt,
                sendPending ? null : input.OccurredAt),
        };
        return Apply(
            plan with { IsPaused = true },
            updatedState,
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.RetractQueuedPlanTurns, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyPauseApplied(
        Plan plan,
        PlanRuntimeState state,
        PlanPauseAppliedEvent input)
    {
        if (!string.Equals(state.Pause?.OperationId, input.OperationId, StringComparison.Ordinal))
            return RecordSuperseded(plan, state, input, "A stale pause completion was ignored.");

        var sendPending = state.CurrentSend?.Status == PlanRuntimeSendStatus.Pending;
        var updatedState = state with
        {
            Phase = sendPending ? PlanRuntimePhase.PauseRequested : PlanRuntimePhase.Paused,
            Pause = state.Pause! with
            {
                Status = sendPending ? PlanRuntimePauseStatus.Requested : PlanRuntimePauseStatus.Paused,
                CompletedAt = input.OccurredAt,
            },
        };
        return Apply(plan, updatedState, input);
    }

    private static PlanRuntimeDecision ApplySendStarted(
        Plan plan,
        PlanRuntimeState state,
        ProviderSendStartedEvent input)
    {
        if (plan.IsPaused && state.Phase != PlanRuntimePhase.PauseRequested)
            return Reject(plan, PlanRuntimeFailureMessage.PausedPlanProviderSend);

        if ((state.PendingEffects ?? []).Any(effect =>
                string.Equals(
                    effect.Kind,
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    StringComparison.Ordinal)))
            return Reject(
                plan,
                "The workspace readiness check must finish before plan work can contact the provider.");

        var retryingOperationId = state.CurrentFailure?.Disposition ==
                                  PlanRuntimeFailureDisposition.Retrying
            ? state.CurrentFailure.OperationId
            : null;
        if (!string.IsNullOrWhiteSpace(retryingOperationId) &&
            state.CurrentOperation?.Status is
                PlanRuntimeOperationStatus.Pending or PlanRuntimeOperationStatus.Active &&
            string.Equals(
                retryingOperationId,
                state.CurrentOperation.OperationId,
                StringComparison.Ordinal) &&
            !string.Equals(
                input.OperationId,
                state.CurrentOperation.OperationId,
                StringComparison.Ordinal))
        {
            return Reject(
                plan,
                "A result-recovery send must continue the current runtime operation so its bounded retry budget is preserved.");
        }

        var sameOperation = OperationMatches(state, input.OperationId);
        var operation = sameOperation
            ? state.CurrentOperation! with { Status = PlanRuntimeOperationStatus.Active }
            : new PlanRuntimeOperation(
                input.OperationId,
                PlanRuntimeOperationKind.ExecuteStep,
                PlanRuntimeOperationStatus.Active,
                input.OccurredAt,
                input.TaskId);
        var recovery = sameOperation
            ? state.Recovery ?? new PlanRuntimeRecoveryState()
            : new PlanRuntimeRecoveryState();
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Executing,
            CurrentOperation = operation,
            CurrentSend = new PlanRuntimeSend(
                input.SendId,
                input.OperationId,
                Math.Max(1, input.Attempt),
                PlanRuntimeSendStatus.Pending,
                input.OccurredAt,
                SessionId: input.SessionId,
                ProviderRequestId: input.ProviderRequestId),
            Recovery = recovery,
        };
        return Apply(plan, updatedState, input);
    }

    private static PlanRuntimeDecision ApplySendFailed(
        Plan plan,
        PlanRuntimeState state,
        ProviderSendFailedEvent input)
    {
        if (!SendMatches(state, input.OperationId, input.SendId))
            return RecordSuperseded(plan, state, input, input.Message, input.SendId);

        var recovery = state.Recovery ?? new PlanRuntimeRecoveryState();
        var failureCount = recovery.ProviderSendFailures + 1;
        var retrying = failureCount <= recovery.MaxProviderSendRetries;
        var disposition = retrying
            ? PlanRuntimeFailureDisposition.Retrying
            : PlanRuntimeFailureDisposition.Terminal;
        var failure = new PlanRuntimeFailure(
            input.OperationId,
            input.SendId,
            disposition,
            input.Message,
            input.OccurredAt,
            PlanRuntimeFailureKind.Provider);
        var updatedState = state with
        {
            Phase = retrying ? PlanRuntimePhase.Recovering : PlanRuntimePhase.Interrupted,
            CurrentSend = state.CurrentSend! with
            {
                Status = PlanRuntimeSendStatus.Failed,
                CompletedAt = input.OccurredAt,
            },
            CurrentOperation = retrying
                ? state.CurrentOperation
                : state.CurrentOperation! with
                {
                    Status = PlanRuntimeOperationStatus.Failed,
                    CompletedAt = input.OccurredAt,
                },
            CurrentFailure = failure,
            Recovery = recovery with { ProviderSendFailures = failureCount },
        };

        if (retrying)
            return Apply(plan, updatedState, input,
                new PlanRuntimeEffect(PlanRuntimeEffectKind.RetryProviderSend, input.OperationId, input.SendId));

        var interruption = plan.InterruptionData is null
            ? new PlanInterruptionData(
                input.Message,
                PlanRecoveryState.PendingRecovery,
                LoopIteration: 0,
                InterruptedTaskId: state.CurrentOperation?.TaskId)
            : plan.InterruptionData with
            {
                Reason = input.Message,
                RecoveryState = PlanRecoveryState.PendingRecovery,
                InterruptedTaskId = state.CurrentOperation?.TaskId ?? plan.InterruptionData.InterruptedTaskId,
            };
        var stoppedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with { InterruptedAt = input.OccurredAt },
        };
        return Apply(
            stoppedPlan,
            updatedState,
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.StopExecution, input.OperationId, input.SendId),
            new PlanRuntimeEffect(PlanRuntimeEffectKind.PublishTerminalDiagnostics, input.OperationId, input.SendId));
    }

    private static PlanRuntimeDecision ApplySendSucceeded(
        Plan plan,
        PlanRuntimeState state,
        ProviderSendSucceededEvent input)
    {
        if (!SendMatches(state, input.OperationId, input.SendId))
            return Apply(plan, state, input);

        var recoveredFailure = state.CurrentFailure is null
            ? null
            : state.CurrentFailure with
            {
                Disposition = PlanRuntimeFailureDisposition.Recovered,
                RecordedAt = input.OccurredAt,
            };
        var updatedState = state with
        {
            // Response handlers can establish a durable decision, approval, or interruption
            // boundary before the enclosing provider dispatch reports success. Completing the
            // send must settle its bookkeeping without reopening execution across that boundary.
            Phase = plan.LifecycleStatus switch
            {
                PlanLifecycleStatus.WaitingForCleanWorktree => PlanRuntimePhase.WaitingForCleanWorktree,
                PlanLifecycleStatus.AwaitingApproval => PlanRuntimePhase.AwaitingApproval,
                PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked =>
                    PlanRuntimePhase.Interrupted,
                PlanLifecycleStatus.Completed => PlanRuntimePhase.Completed,
                PlanLifecycleStatus.Stopped or PlanLifecycleStatus.Archived =>
                    PlanRuntimePhase.Stopped,
                _ when plan.IsPaused => PlanRuntimePhase.Paused,
                _ => PlanRuntimePhase.Executing,
            },
            CurrentSend = state.CurrentSend! with
            {
                Status = PlanRuntimeSendStatus.Succeeded,
                CompletedAt = input.OccurredAt,
            },
            CurrentFailure = recoveredFailure,
            Recovery = (state.Recovery ?? new PlanRuntimeRecoveryState()) with { ProviderSendFailures = 0 },
            Pause = plan.IsPaused && state.Pause is not null
                ? state.Pause with
                {
                    Status = PlanRuntimePauseStatus.Paused,
                    CompletedAt = input.OccurredAt,
                }
                : state.Pause,
        };
        return Apply(plan, updatedState, input);
    }

    private static PlanRuntimeDecision ApplyStepResult(
        Plan plan,
        PlanRuntimeState state,
        StepResultReceivedEvent input)
    {
        if (!SendMatches(state, input.OperationId, input.SendId) ||
            !string.Equals(state.CurrentOperation?.TaskId, input.TaskId, StringComparison.Ordinal))
            return Apply(plan, state, input);

        var updatedState = state with
        {
            CurrentOperation = state.CurrentOperation! with
            {
                Status = PlanRuntimeOperationStatus.Completed,
                CompletedAt = input.OccurredAt,
            },
            CurrentFailure = state.CurrentFailure is null
                ? null
                : state.CurrentFailure with
                {
                    Disposition = PlanRuntimeFailureDisposition.Recovered,
                    RecordedAt = input.OccurredAt,
                },
            Recovery = (state.Recovery ?? new PlanRuntimeRecoveryState()) with
            {
                ResultEnvelopeRepairRequests = 0,
                VerificationEnvelopeRepairRequests = 0,
                VerificationResultRecoveryRequests = 0,
            },
        };
        return Apply(plan, updatedState, input);
    }

    private static PlanRuntimeDecision ApplyRepairFailed(
        Plan plan,
        PlanRuntimeState state,
        RepairFailedEvent input)
    {
        var taskId = state.CurrentOperation?.TaskId;
        if (string.IsNullOrWhiteSpace(taskId))
            return RecordSuperseded(plan, state, input, input.Message, input.SendId);
        return ApplyStepResultRejected(plan, state, new StepResultRejectedEvent(
            input.CommandId,
            input.OperationId,
            input.PlanId,
            input.ExpectedRevision,
            input.OccurredAt,
            input.SendId,
            taskId,
            PlanRuntimeRepairKind.StepResultEnvelope,
            input.Message));
    }

    private static PlanRuntimeDecision ApplyVerificationResult(
        Plan plan,
        PlanRuntimeState state,
        VerificationResultReceivedEvent input)
    {
        if (!SendMatches(state, input.OperationId, input.SendId) ||
            !string.Equals(state.CurrentOperation?.TaskId, input.TaskId, StringComparison.Ordinal))
            return RecordSuperseded(
                plan,
                state,
                input,
                "A stale verification result was ignored.",
                input.SendId);
        if (!PlanTaskVerificationResultParser.TryParse(
                input.ResultText,
                out var result,
                out var resultError) ||
            result is null)
            return Reject(plan, resultError ?? "The verification result is invalid.");

        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, input.TaskId, StringComparison.Ordinal));
        var handoffCommit = string.Equals(
            task?.Handoff?.CompletionKind,
            DecomposeStepCompletionKind.VerifiedNoOp,
            StringComparison.Ordinal)
            ? task?.Handoff?.EvaluatedCommit
            : task?.Handoff?.Commit;
        if (task is null ||
            !string.Equals(result.PlanId, plan.PlanId, StringComparison.Ordinal) ||
            !string.Equals(result.TaskId, input.TaskId, StringComparison.Ordinal) ||
            !string.Equals(result.Revision, plan.Revision, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(handoffCommit) ||
            !RecoveryCommitValidator.CommitIdentifiersMatch(
                result.EvaluatedCommit,
                handoffCommit))
            return Reject(
                plan,
                "The verification result does not match the active plan, task, revision, and candidate commit.");

        var completedAutomaticCorrections =
            PlanTaskVerificationRecoveryPolicy.CountCompletedAutomaticReworks(task);
        var automaticCorrectionLimit =
            ApplicationSettingsSnapshot.NormalizePlanAutomaticCorrectionRetries(
                input.AutomaticCorrectionLimit);
        var nextAction = PlanTaskVerificationRecoveryPolicy.Resolve(
            result.Verdict,
            completedAutomaticCorrections,
            automaticCorrectionLimit);
        var automaticReworkAvailable =
            nextAction == PlanTaskVerificationNextAction.AutomaticRework;
        var reviewed = PlanStoreUpdater.ApplyTaskVerificationResult(
            plan,
            input.TaskId,
            result,
            automaticReworkAvailable,
            input.ReviewerAgentHandle,
            input.ReviewerDisplayName,
            input.ReviewerIdentityVerified,
            completedAutomaticCorrections,
            automaticCorrectionLimit);
        var updatedState = state with
        {
            Phase = reviewed.LifecycleStatus == PlanLifecycleStatus.AwaitingApproval
                ? PlanRuntimePhase.AwaitingApproval
                : PlanRuntimePhase.Executing,
            CurrentOperation = state.CurrentOperation! with
            {
                Status = PlanRuntimeOperationStatus.Completed,
                CompletedAt = input.OccurredAt,
            },
            CurrentFailure = state.CurrentFailure is null
                ? null
                : state.CurrentFailure with
                {
                    Disposition = PlanRuntimeFailureDisposition.Recovered,
                    RecordedAt = input.OccurredAt,
                },
            Recovery = (state.Recovery ?? new PlanRuntimeRecoveryState()) with
            {
                ResultEnvelopeRepairRequests = 0,
                VerificationEnvelopeRepairRequests = 0,
                VerificationResultRecoveryRequests = 0,
            },
        };
        return Apply(reviewed, updatedState, input);
    }

    private static PlanRuntimeDecision ApplyStepResultRejected(
        Plan plan,
        PlanRuntimeState state,
        StepResultRejectedEvent input)
    {
        if (!OperationMatches(state, input.OperationId) ||
            !string.Equals(state.CurrentOperation?.TaskId, input.TaskId, StringComparison.Ordinal) ||
            state.CurrentSend is null ||
            !string.Equals(state.CurrentSend.SendId, input.SendId, StringComparison.Ordinal))
            return RecordSuperseded(plan, state, input, input.Message, input.SendId);

        var recovery = state.Recovery ?? new PlanRuntimeRecoveryState();
        var verificationRepair = string.Equals(
            input.RepairKind, PlanRuntimeRepairKind.VerificationEnvelope, StringComparison.Ordinal);
        var verificationNoResult = string.Equals(
            input.RepairKind, PlanRuntimeRepairKind.VerificationNoResult, StringComparison.Ordinal);
        if (!verificationRepair && !verificationNoResult && !string.Equals(
                input.RepairKind, PlanRuntimeRepairKind.StepResultEnvelope, StringComparison.Ordinal))
            return Reject(plan, $"Unknown plan repair kind '{input.RepairKind}'.");

        var repairRequests = verificationNoResult
            ? recovery.VerificationResultRecoveryRequests + 1
            : verificationRepair
                ? recovery.VerificationEnvelopeRepairRequests + 1
                : recovery.ResultEnvelopeRepairRequests + 1;
        var maximum = verificationNoResult
            ? recovery.MaxVerificationResultRecoveryRequests
            : verificationRepair
                ? recovery.MaxVerificationEnvelopeRepairRequests
                : recovery.MaxResultEnvelopeRepairRequests;
        var retrying = repairRequests <= maximum;
        var failure = new PlanRuntimeFailure(
            input.OperationId,
            input.SendId,
            retrying ? PlanRuntimeFailureDisposition.Retrying : PlanRuntimeFailureDisposition.Terminal,
            input.Message,
            input.OccurredAt,
            PlanRuntimeFailureKind.ResultContract);
        var updatedRecovery = verificationNoResult
            ? recovery with { VerificationResultRecoveryRequests = repairRequests }
            : verificationRepair
                ? recovery with { VerificationEnvelopeRepairRequests = repairRequests }
                : recovery with { ResultEnvelopeRepairRequests = repairRequests };
        var updatedState = state with
        {
            Phase = retrying ? PlanRuntimePhase.Recovering : PlanRuntimePhase.Interrupted,
            CurrentFailure = failure,
            Recovery = updatedRecovery,
            CurrentOperation = retrying
                ? state.CurrentOperation
                : state.CurrentOperation! with
                {
                    Status = PlanRuntimeOperationStatus.Failed,
                    CompletedAt = input.OccurredAt,
                },
        };
        if (retrying)
            return Apply(plan, updatedState, input,
                new PlanRuntimeEffect(
                    PlanRuntimeEffectKind.RequestResultRepair,
                    input.OperationId,
                    input.SendId,
                    Context: new PlanRuntimeEffectContext(
                        TaskId: input.TaskId,
                        RepairKind: input.RepairKind,
                        Message: input.Message)));

        var verificationContractFailure = verificationRepair || verificationNoResult;
        var candidateEvidence = verificationContractFailure
            ? PlanRuntimeVerificationPolicy.BuildCandidateCommitEvidence(plan, input.TaskId)
            : null;
        var attentionSummary = verificationNoResult
            ? PlanAutomatedReviewInterruptionPolicy.NoDecisionOnRetrySummary
            : verificationRepair
                ? PlanAutomatedReviewInterruptionPolicy.UnreadableDecisionOnRetrySummary
                : null;
        var interruption = plan.InterruptionData is null
            ? new PlanInterruptionData(
                input.Message,
                PlanRecoveryState.PendingRecovery,
                LoopIteration: 0,
                InterruptedTaskId: input.TaskId,
                AffectedPaths: candidateEvidence?.ChangedFiles,
                PartialWorkEvidence: candidateEvidence?.Summary,
                TaskCommitEvidence: candidateEvidence,
                AttentionCategory: verificationContractFailure
                    ? PlanAttentionCategory.AutomatedReviewIncomplete
                    : null,
                AttentionSummary: attentionSummary)
            : plan.InterruptionData with
            {
                Reason = input.Message,
                RecoveryState = PlanRecoveryState.PendingRecovery,
                InterruptedTaskId = input.TaskId,
                AffectedPaths = candidateEvidence?.ChangedFiles ?? plan.InterruptionData.AffectedPaths,
                PartialWorkEvidence = candidateEvidence?.Summary ?? plan.InterruptionData.PartialWorkEvidence,
                TaskCommitEvidence = candidateEvidence ?? plan.InterruptionData.TaskCommitEvidence,
                AttentionCategory = verificationContractFailure
                    ? PlanAttentionCategory.AutomatedReviewIncomplete
                    : plan.InterruptionData.AttentionCategory,
                AttentionSummary = verificationContractFailure
                    ? attentionSummary
                    : plan.InterruptionData.AttentionSummary,
            };
        var stopped = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with { InterruptedAt = input.OccurredAt },
        };
        if (verificationContractFailure)
        {
            var recoveringState = updatedState with
            {
                Phase = PlanRuntimePhase.Recovering,
                CurrentSend = null,
                CurrentOperation = updatedState.CurrentOperation! with
                {
                    Status = PlanRuntimeOperationStatus.Active,
                    CompletedAt = null,
                },
            };
            return Apply(
                stopped,
                recoveringState,
                input,
                new PlanRuntimeEffect(
                    PlanRuntimeEffectKind.RecoverCompletedAutomatedReview,
                    input.OperationId,
                    input.SendId,
                    Context: new PlanRuntimeEffectContext(
                        TaskId: input.TaskId,
                        RepairKind: input.RepairKind,
                        Message: input.Message)));
        }

        return Apply(
            stopped,
            updatedState,
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.StopExecution, input.OperationId, input.SendId),
            new PlanRuntimeEffect(
                PlanRuntimeEffectKind.PublishTerminalDiagnostics,
                input.OperationId,
                input.SendId,
                Context: new PlanRuntimeEffectContext(
                    TaskId: input.TaskId,
                    RepairKind: input.RepairKind,
                    Message: input.Message)));
    }

    private static PlanRuntimeDecision ApplyCompletedAutomatedReviewRecoveryUnavailable(
        Plan plan,
        PlanRuntimeState state,
        CompletedAutomatedReviewRecoveryUnavailableEvent input)
    {
        var ownsPendingRecovery = (state.PendingEffects ?? []).Any(effect =>
            string.Equals(effect.Kind, PlanRuntimeEffectKind.RecoverCompletedAutomatedReview, StringComparison.Ordinal) &&
            string.Equals(effect.OperationId, input.OperationId, StringComparison.Ordinal));
        if (!OperationMatches(state, input.OperationId) ||
            !string.Equals(state.CurrentOperation?.TaskId, input.TaskId, StringComparison.Ordinal) ||
            plan.LifecycleStatus != PlanLifecycleStatus.Interrupted ||
            state.Phase != PlanRuntimePhase.Recovering ||
            state.CurrentFailure?.Disposition != PlanRuntimeFailureDisposition.Terminal ||
            !ownsPendingRecovery)
            return RecordSuperseded(
                plan,
                state,
                input,
                "A stale completed-review recovery result was ignored.");

        var interruptedPlan = plan with
        {
            InterruptionData = plan.InterruptionData is null
                ? new PlanInterruptionData(
                    input.Message,
                    PlanRecoveryState.PendingRecovery,
                    LoopIteration: 0,
                    InterruptedTaskId: input.TaskId,
                    AttentionCategory: PlanAttentionCategory.AutomatedReviewIncomplete,
                    AttentionSummary: PlanAutomatedReviewInterruptionPolicy.BuildCompletedOutputSearchSummary(
                        input.RepairKind))
                : plan.InterruptionData with
                {
                    AttentionCategory = PlanAttentionCategory.AutomatedReviewIncomplete,
                    AttentionSummary = PlanAutomatedReviewInterruptionPolicy.BuildCompletedOutputSearchSummary(
                        input.RepairKind),
                },
        };
        var interruptedState = state with
        {
            Phase = PlanRuntimePhase.Interrupted,
            CurrentSend = null,
            CurrentOperation = state.CurrentOperation! with
            {
                Status = PlanRuntimeOperationStatus.Failed,
                CompletedAt = input.OccurredAt,
            },
        };
        return Apply(
            interruptedPlan,
            interruptedState,
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.StopExecution, input.OperationId),
            new PlanRuntimeEffect(
                PlanRuntimeEffectKind.PublishTerminalDiagnostics,
                input.OperationId,
                Context: new PlanRuntimeEffectContext(
                    TaskId: input.TaskId,
                    RepairKind: input.RepairKind,
                    Message: input.Message)));
    }

    private static PlanRuntimeDecision ApplyGateApproved(
        Plan plan,
        PlanRuntimeState state,
        ApproveGateCommand input)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return Reject(plan, "A gate cannot be approved for a terminal plan.");
        var operation = new PlanRuntimeOperation(
            input.OperationId,
            PlanRuntimeOperationKind.ApproveGate,
            PlanRuntimeOperationStatus.Active,
            input.OccurredAt);
        return Apply(
            plan,
            state with { Phase = PlanRuntimePhase.Executing, CurrentOperation = operation },
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.BeginExecution, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyAbort(
        Plan plan,
        PlanRuntimeState state,
        AbortPlanCommand input)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return Apply(plan, state, input);
        var operation = new PlanRuntimeOperation(
            input.OperationId,
            PlanRuntimeOperationKind.Abort,
            PlanRuntimeOperationStatus.Completed,
            input.OccurredAt,
            CompletedAt: input.OccurredAt);
        var updatedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Stopped,
            IsPaused = false,
            Timestamps = plan.Timestamps with { StoppedAt = input.OccurredAt },
        };
        return Apply(
            updatedPlan,
            state with { Phase = PlanRuntimePhase.Stopped, CurrentOperation = operation },
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.StopExecution, input.OperationId));
    }

    private static PlanRuntimeDecision RecordSuperseded(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeInput input,
        string message,
        string? sendId = null)
    {
        var failure = new PlanRuntimeFailure(
            input.OperationId,
            sendId ?? string.Empty,
            PlanRuntimeFailureDisposition.Superseded,
            message,
            input.OccurredAt);
        return Apply(plan, state with { LastSupersededFailure = failure }, input);
    }

    private static bool OperationMatches(PlanRuntimeState state, string operationId) =>
        string.Equals(state.CurrentOperation?.OperationId, operationId, StringComparison.Ordinal);

    private static bool SendMatches(PlanRuntimeState state, string operationId, string sendId) =>
        OperationMatches(state, operationId) &&
        string.Equals(state.CurrentSend?.SendId, sendId, StringComparison.Ordinal);

    private static PlanRuntimeDecision Apply(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeInput input,
        params PlanRuntimeEffect[] effects)
    {
        var processed = (state.ProcessedCommandIds ?? [])
            .Where(id => !string.Equals(id, input.CommandId, StringComparison.Ordinal))
            .Append(input.CommandId)
            .TakeLast(ProcessedCommandLimit)
            .ToArray();
        var durableEffects = effects
            .Select((effect, index) => string.IsNullOrWhiteSpace(effect.EffectId)
                ? effect with
                {
                    EffectId = $"{input.CommandId}:effect:{index}:{effect.Kind}",
                }
                : effect)
            .ToArray();
        var pendingEffects = (state.PendingEffects ?? [])
            .Concat(durableEffects)
            .GroupBy(effect => effect.EffectId, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToArray();
        var versioned = state with
        {
            Version = state.Version + 1,
            ProcessedCommandIds = processed,
            PendingEffects = pendingEffects,
        };
        return new PlanRuntimeDecision(
            plan with { RuntimeState = versioned },
            durableEffects,
            Applied: true);
    }

    private static PlanRuntimeState RemovePendingEffect(
        PlanRuntimeState state,
        string? effectId)
    {
        if (string.IsNullOrWhiteSpace(effectId))
            return state;
        return state with
        {
            PendingEffects = (state.PendingEffects ?? [])
                .Where(effect => !string.Equals(
                    effect.EffectId,
                    effectId,
                    StringComparison.Ordinal))
                .ToArray(),
        };
    }

    private static PlanRuntimeDecision Reject(Plan plan, string reason) =>
        new(plan, [], Applied: false, RejectionReason: reason);
}

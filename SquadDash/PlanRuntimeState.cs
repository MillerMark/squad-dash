using System.Text.Json.Serialization;

namespace SquadDash;

internal static class PlanRuntimePhase
{
    internal const string Ready = "ready";
    internal const string Preflighting = "preflighting";
    internal const string Executing = "executing";
    internal const string PauseRequested = "pause-requested";
    internal const string Paused = "paused";
    internal const string Recovering = "recovering";
    internal const string WaitingForCleanWorktree = "waiting-for-clean-worktree";
    internal const string AwaitingApproval = "awaiting-approval";
    internal const string Interrupted = "interrupted";
    internal const string Completed = "completed";
    internal const string Stopped = "stopped";
}
internal static class PlanRuntimeOperationKind
{
    internal const string Start = "start";
    internal const string Resume = "resume";
    internal const string AcceptStepAndContinue = "accept-step-and-continue";
    internal const string ExecuteStep = "execute-step";
    internal const string RetryAutomatedReview = "retry-automated-review";
    internal const string RecoverAutomatedReviewResult = "recover-automated-review-result";
    internal const string CompleteAcceptedReview = "complete-accepted-review";
    internal const string ApproveGate = "approve-gate";
    internal const string Abort = "abort";
}

internal static class PlanRuntimeVerificationStatus
{
    internal const string Preparing = "preparing";
    internal const string Running = "running";
    internal const string PreparingCompletion = "preparing-completion";
    internal const string Completing = "completing";
    internal const string Completed = "completed";
    internal const string Failed = "failed";
}

internal static class PlanRuntimeOperationStatus
{
    internal const string Pending = "pending";
    internal const string Active = "active";
    internal const string Blocked = "blocked";
    internal const string Completed = "completed";
    internal const string Failed = "failed";
}

internal static class PlanRuntimeSendStatus
{
    internal const string Pending = "pending";
    internal const string Succeeded = "succeeded";
    internal const string Failed = "failed";
    internal const string Superseded = "superseded";
}

internal static class PlanRuntimeFailureDisposition
{
    internal const string Retrying = "retrying";
    internal const string Recovered = "recovered";
    internal const string Superseded = "superseded";
    internal const string Terminal = "terminal";
}

internal static class PlanRuntimeFailureKind
{
    internal const string Host = "host";
    internal const string Provider = "provider";
    internal const string ResultContract = "result-contract";
}

internal static class PlanRuntimeFailureMessage
{
    internal const string PausedPlanProviderSend =
        "A paused plan cannot start a new provider send.";
}

internal static class PlanRuntimeEffectStatus
{
    internal const string Pending = "pending";
    internal const string Running = "running";
}

internal static class PlanRuntimePauseStatus
{
    internal const string Requested = "requested";
    internal const string Paused = "paused";
    internal const string Failed = "failed";
}

internal sealed record PlanRuntimePauseState(
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("requestedAt")] DateTimeOffset RequestedAt,
    [property: JsonPropertyName("completedAt")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CompletedAt = null);

internal sealed record PlanRuntimeOperation(
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("startedAt")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("taskId")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TaskId = null,
    [property: JsonPropertyName("completedAt")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CompletedAt = null);

internal sealed record PlanRuntimeSend(
    [property: JsonPropertyName("sendId")] string SendId,
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("attempt")] int Attempt,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("startedAt")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("completedAt")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CompletedAt = null,
    [property: JsonPropertyName("sessionId")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonPropertyName("providerRequestId")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProviderRequestId = null);

internal sealed record PlanRuntimeFailure(
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("sendId")] string SendId,
    [property: JsonPropertyName("disposition")] string Disposition,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("recordedAt")] DateTimeOffset RecordedAt,
    [property: JsonPropertyName("kind")] string Kind = PlanRuntimeFailureKind.Host);

internal sealed record PlanRuntimeRecoveryState(
    [property: JsonPropertyName("providerSendFailures")] int ProviderSendFailures = 0,
    [property: JsonPropertyName("maxProviderSendRetries")] int MaxProviderSendRetries = 1,
    [property: JsonPropertyName("resultEnvelopeRepairRequests")] int ResultEnvelopeRepairRequests = 0,
    [property: JsonPropertyName("maxResultEnvelopeRepairRequests")] int MaxResultEnvelopeRepairRequests = 3,
    [property: JsonPropertyName("verificationEnvelopeRepairRequests")] int VerificationEnvelopeRepairRequests = 0,
    [property: JsonPropertyName("maxVerificationEnvelopeRepairRequests")] int MaxVerificationEnvelopeRepairRequests = 1,
    [property: JsonPropertyName("verificationResultRecoveryRequests")] int VerificationResultRecoveryRequests = 0,
    [property: JsonPropertyName("maxVerificationResultRecoveryRequests")] int MaxVerificationResultRecoveryRequests = 2,
    [property: JsonPropertyName("automatedReviewAttempts")] int AutomatedReviewAttempts = 0,
    [property: JsonPropertyName("maxAutomatedReviewAttempts")] int MaxAutomatedReviewAttempts = 2);

internal sealed record PlanRuntimeWorkspaceBlockState(
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("condition")] string Condition,
    [property: JsonPropertyName("changedPaths")] IReadOnlyList<string> ChangedPaths,
    [property: JsonPropertyName("recordedAt")] DateTimeOffset RecordedAt,
    [property: JsonPropertyName("targetBranch")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetBranch = null);

/// <summary>
/// Durable verification candidate owned by one correlated runtime operation. This replaces
/// interruption text and live transcript controls as the authority for restoring a review.
/// </summary>
internal sealed record PlanRuntimeVerificationState(
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("taskId")] string TaskId,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("candidateCommit")] string CandidateCommit,
    [property: JsonPropertyName("resumeFromIteration")] int ResumeFromIteration,
    [property: JsonPropertyName("baselineCommit")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BaselineCommit = null,
    [property: JsonPropertyName("candidateResultJson")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CandidateResultJson = null,
    [property: JsonPropertyName("changedFiles")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ChangedFiles = null,
    [property: JsonPropertyName("submittedAt")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? SubmittedAt = null);

/// <summary>
/// Authoritative, durable execution state for one plan. The legacy lifecycle fields remain as
/// compatibility projections while behavior is migrated into <see cref="PlanStateMachine"/>.
/// </summary>
internal sealed record PlanRuntimeState(
    [property: JsonPropertyName("version")] long Version,
    [property: JsonPropertyName("phase")] string Phase,
    [property: JsonPropertyName("currentOperation")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanRuntimeOperation? CurrentOperation = null,
    [property: JsonPropertyName("currentSend")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanRuntimeSend? CurrentSend = null,
    [property: JsonPropertyName("currentFailure")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanRuntimeFailure? CurrentFailure = null,
    [property: JsonPropertyName("lastSupersededFailure")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanRuntimeFailure? LastSupersededFailure = null,
    [property: JsonPropertyName("recovery")] PlanRuntimeRecoveryState? Recovery = null,
    [property: JsonPropertyName("verification")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanRuntimeVerificationState? Verification = null,
    [property: JsonPropertyName("pause")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanRuntimePauseState? Pause = null,
    [property: JsonPropertyName("workspaceBlock")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanRuntimeWorkspaceBlockState? WorkspaceBlock = null,
    [property: JsonPropertyName("processedCommandIds")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ProcessedCommandIds = null,
    [property: JsonPropertyName("pendingEffects")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PlanRuntimeEffect>? PendingEffects = null,
    [property: JsonPropertyName("observedWorkspaceHead")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObservedWorkspaceHead = null)
{
    internal static PlanRuntimeState FromLegacy(Plan plan)
    {
        var phase = plan.IsPaused
            ? PlanRuntimePhase.Paused
            : plan.LifecycleStatus switch
            {
                PlanLifecycleStatus.Approved => PlanRuntimePhase.Ready,
                PlanLifecycleStatus.Executing => PlanRuntimePhase.Executing,
                PlanLifecycleStatus.WaitingForCleanWorktree => PlanRuntimePhase.WaitingForCleanWorktree,
                PlanLifecycleStatus.AwaitingApproval => PlanRuntimePhase.AwaitingApproval,
                PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked => PlanRuntimePhase.Interrupted,
                PlanLifecycleStatus.Completed => PlanRuntimePhase.Completed,
                PlanLifecycleStatus.Stopped or PlanLifecycleStatus.Archived => PlanRuntimePhase.Stopped,
                _ => PlanRuntimePhase.Ready,
            };

        return new PlanRuntimeState(
            Version: 0,
            Phase: phase,
            Recovery: new PlanRuntimeRecoveryState(),
            ProcessedCommandIds: [],
            PendingEffects: []);
    }
}

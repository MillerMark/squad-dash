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
    internal const string ApproveGate = "approve-gate";
    internal const string Abort = "abort";
}

internal static class PlanRuntimeOperationStatus
{
    internal const string Pending = "pending";
    internal const string Active = "active";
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
    [property: JsonPropertyName("recordedAt")] DateTimeOffset RecordedAt);

internal sealed record PlanRuntimeRecoveryState(
    [property: JsonPropertyName("providerSendFailures")] int ProviderSendFailures = 0,
    [property: JsonPropertyName("maxProviderSendRetries")] int MaxProviderSendRetries = 1);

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
    [property: JsonPropertyName("processedCommandIds")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ProcessedCommandIds = null,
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
            ProcessedCommandIds: []);
    }
}

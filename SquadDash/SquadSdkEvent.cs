using System.Text.Json;
using System.Text.Json.Serialization;

namespace SquadDash;

public sealed class SquadSdkEvent {
    [System.Text.Json.Serialization.JsonIgnore]
    public string? WorkstreamStableId { get; internal set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? WorkstreamContextBoundaryId { get; internal set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public long? WorkstreamContextRevision { get; internal set; }
    [JsonIgnore]
    public int BridgeProcessGeneration { get; set; }
    [JsonIgnore]
    internal SquadRuntimeBinding? RuntimeBinding { get; set; }
    [JsonIgnore]
    internal bool IsLoopIterationDone { get; set; }

    private bool IsRequestTerminal =>
        (Type == "done" && !IsLoopIterationDone) ||
        Type is "loop_stopped" or "aborted" or "error" or "loop_error" or
            "personal_agents_listed" or "personal_init_done" or "personal_error";

    internal SquadSdkEvent? ForCurrentRuntime() {
        if (RuntimeBinding is null || RuntimeBinding.IsCurrent())
            return this;

        if (!IsRequestTerminal) {
            SquadDashTrace.Write("Bridge",
                $"Discarding stale runtime event type={Type} requestId={RequestId} sessionId={SessionId}.");
            return null;
        }

        return new SquadSdkEvent {
            Type = Type is "loop_stopped" or "loop_error" ? "loop_error"
                : Type?.StartsWith("personal_", StringComparison.Ordinal) == true ? "personal_error" : "error",
            Message = SquadRuntimeBinding.StaleMessage,
            DiagnosticPhase = "runtime_changed",
            RequestId = RequestId,
            SessionId = SessionId,
            BridgeProcessGeneration = BridgeProcessGeneration,
            WorkstreamStableId = WorkstreamStableId,
            WorkstreamContextBoundaryId = WorkstreamContextBoundaryId,
            WorkstreamContextRevision = WorkstreamContextRevision
        };
    }

    public string? Type { get; set; }
    public string? RequestId { get; set; }
    public string? SessionId { get; set; }
    public string? ProviderSessionId { get; set; }
    public string? SteeringTurnId { get; set; }
    public string? TaskId { get; set; }
    public bool? SessionResumed { get; set; }
    public string? SessionReuseKind { get; set; }
    public int? SessionAcquireDurationMs { get; set; }
    public int? SessionResumeDurationMs { get; set; }
    public int? SessionCreateDurationMs { get; set; }
    public string? SessionResumeFailureMessage { get; set; }
    public int? SessionAgeMs { get; set; }
    public int? SessionPromptCountBeforeCurrent { get; set; }
    public int? SessionPromptCountIncludingCurrent { get; set; }
    public string? DiagnosticPhase { get; set; }
    public string? DiagnosticEventType { get; set; }
    public string? SendMethod { get; set; }
    public string? DiagnosticAt { get; set; }
    public string? SendStartedAt { get; set; }
    public string? FirstSdkEventAt { get; set; }
    public string? FirstSdkEventType { get; set; }
    public string? FirstThinkingAt { get; set; }
    public string? FirstResponseAt { get; set; }
    public string? SendCompletedAt { get; set; }
    public int? MillisecondsSinceSendStart { get; set; }
    public int? TimeToFirstSdkEventMs { get; set; }
    public int? TimeToFirstThinkingMs { get; set; }
    public int? TimeToFirstResponseMs { get; set; }
    public int? BackgroundAgentCount { get; set; }
    public int? BackgroundShellCount { get; set; }
    public int? KnownSubagentCount { get; set; }
    public int? ActiveToolCount { get; set; }
    public int? CachedAssistantChars { get; set; }
    public string? RestoredContextSummary { get; set; }
    public string? ParentToolCallId { get; set; }
    public string? Text { get; set; }
    public string? ReasoningText { get; set; }
    public string? ReasoningId { get; set; }
    public string? Speaker { get; set; }
    public string? MessageId { get; set; }
    public string? Phase { get; set; }
    public bool? IsFinal { get; set; }
    public string? Chunk { get; set; }
    public string? ToolCallId { get; set; }
    public string? ToolName { get; set; }
    public string? StartedAt { get; set; }
    public string? FinishedAt { get; set; }
    public string? Description { get; set; }
    public string? Command { get; set; }
    public string? OriginalCommand { get; set; }
    public string? Reason { get; set; }
    public string? Path { get; set; }
    public string? Intent { get; set; }
    public string? Skill { get; set; }
    public string? ProgressMessage { get; set; }
    public string? PartialOutput { get; set; }
    public string? OutputText { get; set; }
    public bool? Success { get; set; }
    public bool? Cancelled { get; set; }
    public bool? Accepted { get; set; }
    public JsonElement Args { get; set; }
    public string? Message { get; set; }
    public string? Summary { get; set; }
    public string? AgentId { get; set; }
    public string? AgentName { get; set; }
    public string? AgentDisplayName { get; set; }
    public string? AgentDescription { get; set; }
    public string? Status { get; set; }
    public string? Prompt { get; set; }
    public string? LatestResponse { get; set; }
    public bool? HostProtocolVerified { get; set; }
    public string? HostProtocol { get; set; }
    public string? HostProtocolGroupId { get; set; }
    public string? HostProtocolBaseRevision { get; set; }
    public string? HostProtocolCorrelationSource { get; set; }
    public string? LatestIntent { get; set; }
    public string[]? RecentActivity { get; set; }
    public string? Model { get; set; }
    public string? RequestedModel { get; set; }
    public string? SessionModel { get; set; }
    public string? ProfileId { get; set; }
    public string? ProfileAlias { get; set; }
    public string? ProviderBaseUrl { get; set; }
    public string? ProviderType { get; set; }
    public string? WireApi { get; set; }
    public int? TotalToolCalls { get; set; }
    public int? TotalInputTokens { get; set; }
    public int? TotalOutputTokens { get; set; }
    public string? WorkingDirectory { get; set; }
    public int? TotalTokens { get; set; }
    public int? RetainedTokens { get; set; }
    public int? MaxContextWindowTokens { get; set; }
    public string? ContextTelemetryAt { get; set; }
    public bool? ContextTelemetryAvailable { get; set; }
    public string? ContextTelemetryUnavailableReason { get; set; }
    public int? DurationMs { get; set; }
    public int? RetryCount { get; set; }
    public int? RetryDelayMs { get; set; }
    public int? TotalRetryDelayMs { get; set; }
    public string? RetryAt { get; set; }
    public SquadBackgroundAgentInfo[]? BackgroundAgents { get; set; }
    public SquadBackgroundShellInfo[]? BackgroundShells { get; set; }
    // Watch lifecycle event fields
    public string? WatchCycleId { get; set; }
    public string? WatchPhase { get; set; }
    public int? WatchFleetSize { get; set; }
    public int? WatchWaveIndex { get; set; }
    public int? WatchWaveCount { get; set; }
    public int? WatchAgentCount { get; set; }
    public string? WatchRetroSummary { get; set; }
    public string? WatchNotificationChannel { get; set; }
    public bool? WatchNotificationSent { get; set; }
    public string? WatchNotificationRecipient { get; set; }
    // Loop lifecycle event fields
    public int? LoopIteration { get; set; }
    public string? LoopStatus { get; set; }
    public string? LoopMdPath { get; set; }
    public string? OutputLine { get; set; }
    // Remote bridge event fields
    public int? RcPort { get; set; }
    public string? RcToken { get; set; }
    public string? RcUrl { get; set; }
    public string? RcLanUrl { get; set; }
    public string? RcTunnelUrl { get; set; }
    public bool? RcFirewallRuleAdded { get; set; }
    // Remote audio event fields
    public string? ConnectionId { get; set; }
    public string? AudioData { get; set; }
    // SubSquads event fields
    public bool? SubSquadsConfigured { get; set; }
    public int? SubSquadsCount { get; set; }
    public string? WorkstreamsJson { get; set; }
    public string? ActiveSubsquadName { get; set; }
    public string? ActiveSubsquadSource { get; set; }
    public string? SubSquadName { get; set; }
    // Personal squad event fields
    public bool? PersonalInitialized { get; set; }
    public int? PersonalAgentsCount { get; set; }
    public string? PersonalAgentsJson { get; set; }
    public string? PersonalDir { get; set; }
}

public sealed class SquadBackgroundAgentInfo {
    public string? AgentId { get; set; }
    public string? ToolCallId { get; set; }
    public string? AgentType { get; set; }
    public string? Status { get; set; }
    public string? Description { get; set; }
    public string? Prompt { get; set; }
    public string? Error { get; set; }
    public string? StartedAt { get; set; }
    public string? CompletedAt { get; set; }
    public string? LatestResponse { get; set; }
    public string? LatestIntent { get; set; }
    public string[]? RecentActivity { get; set; }
    public string? AgentName { get; set; }
    public string? AgentDisplayName { get; set; }
    public string? Model { get; set; }
    public int? TotalToolCalls { get; set; }
    public int? TotalInputTokens { get; set; }
    public int? TotalOutputTokens { get; set; }
    public string? WorkingDirectory { get; set; }
}

public sealed class SquadBackgroundShellInfo {
    public string? ShellId { get; set; }
    public string? Description { get; set; }
    public string? Status { get; set; }
    public string? Command { get; set; }
    public string? StartedAt { get; set; }
    public string? CompletedAt { get; set; }
    public string? RecentOutput { get; set; }
    public int? Pid { get; set; }
}

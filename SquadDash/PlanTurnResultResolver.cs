namespace SquadDash;

internal static class PlanTurnResultSource
{
    internal const string CoordinatorResponse = "coordinator-response";
    internal const string DelegatedAgentResult = "delegated-agent-result";
    internal const string None = "none";
}

internal sealed record PlanTurnResultCandidate(
    string ToolCallId,
    string ToolName,
    string? OutputText,
    bool IsCompleted,
    bool Success);

internal sealed record PlanTurnResultResolution(
    string? Text,
    string Source,
    string? ToolCallId = null);

/// <summary>
/// Selects the protocol artifact produced by the current coordinator turn. A named-agent
/// delegation returns its final answer as tool output; it is authoritative when the coordinator
/// emits no parseable top-level result. Candidates from earlier transcript turns are deliberately
/// excluded by the caller so a stale result can never be adopted.
/// </summary>
internal static class PlanTurnResultResolver
{
    internal static PlanTurnResultResolution Resolve(
        string? coordinatorResponse,
        IEnumerable<PlanTurnResultCandidate> currentTurnCandidates)
    {
        if (ContainsPlanProtocolResult(coordinatorResponse))
            return new PlanTurnResultResolution(
                coordinatorResponse,
                PlanTurnResultSource.CoordinatorResponse);

        var delegated = currentTurnCandidates
            .Where(candidate =>
                candidate.IsCompleted &&
                candidate.Success &&
                string.Equals(
                    candidate.ToolName,
                    "delegate_roster_agent",
                    StringComparison.OrdinalIgnoreCase) &&
                ContainsPlanProtocolResult(candidate.OutputText))
            .LastOrDefault();
        if (delegated is not null)
        {
            return new PlanTurnResultResolution(
                delegated.OutputText,
                PlanTurnResultSource.DelegatedAgentResult,
                delegated.ToolCallId);
        }

        return new PlanTurnResultResolution(
            coordinatorResponse,
            string.IsNullOrWhiteSpace(coordinatorResponse)
                ? PlanTurnResultSource.None
                : PlanTurnResultSource.CoordinatorResponse);
    }

    private static bool ContainsPlanProtocolResult(string? text) =>
        PlanTaskVerificationResultParser.TryParse(text, out _, out _) ||
        PlanValidationResultParser.TryParse(text, out _, out _) ||
        DecomposeStepResultParser.TryParse(text, out _, out _);
}

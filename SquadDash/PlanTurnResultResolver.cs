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

internal sealed record PlanDelegatedVerificationReportCandidate(
    string ThreadId,
    string? PlanId,
    string? WorkItemKind,
    string? WorkItemId,
    string? ReportText,
    string? ReviewerAgentHandle = null,
    string? ReviewerDisplayName = null,
    bool? ReviewerIdentityVerified = null);

internal sealed record PlanTurnResultResolution(
    string? Text,
    string Source,
    string? ToolCallId = null);

internal sealed record RecoveredPlanVerificationResult(
    PlanTaskVerificationResult Result,
    string RawText,
    string ToolCallId,
    string? ReviewerAgentHandle = null,
    string? ReviewerDisplayName = null,
    bool? ReviewerIdentityVerified = null);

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

    internal static bool TryRecoverVerification(
        IEnumerable<PlanTurnResultCandidate> candidates,
        string planId,
        string taskId,
        string revision,
        string evaluatedCommit,
        out RecoveredPlanVerificationResult? recovered)
    {
        recovered = null;
        foreach (var candidate in candidates.Reverse())
        {
            if (!candidate.IsCompleted ||
                !candidate.Success ||
                !string.Equals(
                    candidate.ToolName,
                    "delegate_roster_agent",
                    StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(candidate.OutputText) ||
                !PlanTaskVerificationResultParser.TryParse(
                    candidate.OutputText,
                    out var result,
                    out _) ||
                result is null ||
                !string.Equals(result.PlanId, planId, StringComparison.Ordinal) ||
                !string.Equals(result.TaskId, taskId, StringComparison.Ordinal) ||
                !string.Equals(result.Revision, revision, StringComparison.Ordinal) ||
                !CommitIdentifiersMatch(result.EvaluatedCommit, evaluatedCommit))
                continue;

            recovered = new RecoveredPlanVerificationResult(
                result,
                candidate.OutputText,
                candidate.ToolCallId);
            return true;
        }

        return false;
    }

    internal static bool TryRecoverVerificationFromAgentReports(
        IEnumerable<PlanDelegatedVerificationReportCandidate> candidates,
        string planId,
        string taskId,
        string revision,
        string evaluatedCommit,
        out RecoveredPlanVerificationResult? recovered)
    {
        recovered = null;
        foreach (var candidate in candidates.Reverse())
        {
            if (!string.Equals(candidate.PlanId, planId, StringComparison.Ordinal) ||
                !string.Equals(candidate.WorkItemKind, PlanWorkItemKinds.Verification, StringComparison.Ordinal) ||
                !string.Equals(candidate.WorkItemId, taskId, StringComparison.Ordinal) ||
                !TryMatchVerification(
                    candidate.ReportText,
                    planId,
                    taskId,
                    revision,
                    evaluatedCommit,
                    out var result))
                continue;

            recovered = new RecoveredPlanVerificationResult(
                result!,
                candidate.ReportText!,
                candidate.ThreadId,
                candidate.ReviewerAgentHandle,
                candidate.ReviewerDisplayName,
                candidate.ReviewerIdentityVerified);
            return true;
        }

        return false;
    }

    internal static bool TryMatchVerification(
        string? text,
        string planId,
        string taskId,
        string revision,
        string evaluatedCommit,
        out PlanTaskVerificationResult? result)
    {
        result = null;
        return !string.IsNullOrWhiteSpace(text) &&
               PlanTaskVerificationResultParser.TryParse(text, out result, out _) &&
               result is not null &&
               string.Equals(result.PlanId, planId, StringComparison.Ordinal) &&
               string.Equals(result.TaskId, taskId, StringComparison.Ordinal) &&
               string.Equals(result.Revision, revision, StringComparison.Ordinal) &&
               CommitIdentifiersMatch(result.EvaluatedCommit, evaluatedCommit);
    }

    private static bool ContainsPlanProtocolResult(string? text) =>
        PlanTaskVerificationResultParser.TryParse(text, out _, out _) ||
        PlanValidationResultParser.TryParse(text, out _, out _) ||
        DecomposeStepResultParser.TryParse(text, out _, out _);

    private static bool CommitIdentifiersMatch(string left, string right) =>
        left.StartsWith(right, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(left, StringComparison.OrdinalIgnoreCase);
}

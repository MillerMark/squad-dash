namespace SquadDash;

internal sealed record PlanVerificationRelayQueueItem(
    string Id,
    bool IsSystemInjected,
    string? Text);

/// <summary>
/// Identifies generic silent-completion relays that have become obsolete because the durable
/// plan engine has already recovered the same independently verified result. User-authored JSON
/// and unrelated system prompts are never selected.
/// </summary>
internal static class PlanVerificationRelayQueuePolicy
{
    private const string SilentCompletionPrefix =
        "The following subagents completed their work while your turn was active, but no response was generated.";
    private const string CapturedReportMarker = "Captured report:";

    internal static IReadOnlyList<string> FindObsoleteRelayIds(
        IEnumerable<PlanVerificationRelayQueueItem> items,
        string planId,
        string taskId,
        string revision,
        string evaluatedCommit) =>
        items
            .Where(item =>
                TryExtractSilentCompletionReport(item, out var report) &&
                PlanTurnResultResolver.TryMatchVerification(
                    report,
                    planId,
                    taskId,
                    revision,
                    evaluatedCommit,
                    out _))
            .Select(item => item.Id)
            .ToArray();

    /// <summary>
    /// Finds late generic subagent relays whose reports have already been incorporated into the
    /// durable independent-review history. These relays may contain several prose reports rather
    /// than one parseable verification envelope, so review-boundary cleanup uses the exact durable
    /// plan, task, and evaluated-commit identities instead of attempting to reinterpret the prose.
    /// </summary>
    internal static IReadOnlyList<string> FindSupersededReviewRelayIds(
        IEnumerable<PlanVerificationRelayQueueItem> items,
        string planId,
        string taskId,
        string evaluatedCommit)
    {
        if (string.IsNullOrWhiteSpace(planId) ||
            string.IsNullOrWhiteSpace(taskId) ||
            string.IsNullOrWhiteSpace(evaluatedCommit))
            return [];

        return items
            .Where(item =>
                item.IsSystemInjected &&
                item.Text?.StartsWith(SilentCompletionPrefix, StringComparison.Ordinal) == true &&
                item.Text.Contains(planId, StringComparison.Ordinal) &&
                item.Text.Contains(taskId, StringComparison.Ordinal) &&
                ContainsCommitIdentifier(item.Text, evaluatedCommit))
            .Select(item => item.Id)
            .ToArray();
    }

    internal static bool TryRecoverVerification(
        IEnumerable<PlanVerificationRelayQueueItem> items,
        string planId,
        string taskId,
        string revision,
        string evaluatedCommit,
        out RecoveredPlanVerificationResult? recovered)
    {
        recovered = null;
        foreach (var item in items.Reverse())
        {
            if (!TryExtractSilentCompletionReport(item, out var report) ||
                !PlanTurnResultResolver.TryMatchVerification(
                    report,
                    planId,
                    taskId,
                    revision,
                    evaluatedCommit,
                    out var result))
                continue;

            recovered = new RecoveredPlanVerificationResult(result!, report!, item.Id);
            return true;
        }

        return false;
    }

    private static bool TryExtractSilentCompletionReport(
        PlanVerificationRelayQueueItem item,
        out string? report)
    {
        report = null;
        if (!item.IsSystemInjected ||
            string.IsNullOrWhiteSpace(item.Text) ||
            !item.Text.StartsWith(SilentCompletionPrefix, StringComparison.Ordinal))
            return false;

        var markerIndex = item.Text.LastIndexOf(CapturedReportMarker, StringComparison.Ordinal);
        if (markerIndex < 0)
            return false;

        report = item.Text[(markerIndex + CapturedReportMarker.Length)..].Trim();
        return report.Length > 0;
    }

    private static bool ContainsCommitIdentifier(string text, string evaluatedCommit) =>
        System.Text.RegularExpressions.Regex.Matches(
                text,
                "(?<![0-9a-fA-F])[0-9a-fA-F]{7,64}(?![0-9a-fA-F])",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            .Select(match => match.Value)
            .Any(candidate => RecoveryCommitValidator.CommitIdentifiersMatch(candidate, evaluatedCommit));
}

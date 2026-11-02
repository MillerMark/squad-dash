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
}

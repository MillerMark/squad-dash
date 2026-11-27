namespace SquadDash;

internal sealed record PlanReviewSummaryPresentation(
    string Situation,
    string Impact,
    IReadOnlyList<PlanHumanReviewAnalysisItem> RemainingIssues,
    string Recommendation);

/// <summary>
/// Produces the compact, deterministic summary shown before the full automated-review details.
/// Counts come from structured claim dispositions and remaining-work entries, never from prose parsing.
/// </summary>
internal static class PlanReviewSummaryPresentationBuilder
{
    internal static PlanReviewSummaryPresentation Build(
        PlanTask task,
        PlanTaskVerificationReport report,
        string stepLabel)
    {
        var findings = (report.ClaimFindings ?? [])
            .Where(finding => !string.IsNullOrWhiteSpace(finding.Claim))
            .ToArray();
        var supportedCount = findings.Count(finding => string.Equals(
            finding.Disposition,
            "supported",
            StringComparison.OrdinalIgnoreCase));
        var unresolvedFindings = findings
            .Where(finding => !string.Equals(
                finding.Disposition,
                "supported",
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var remainingWork = (report.MissingOrOverstatedWork ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var remainingCount = Math.Max(1, Math.Max(remainingWork.Length, unresolvedFindings.Length));
        var issueText = remainingCount == 1 ? "1 remaining issue" : $"{remainingCount} remaining issues";
        var history = task.VerificationHistory?.ToArray() ?? [];
        var reviewIndex = Array.FindLastIndex(history, candidate =>
            ReferenceEquals(candidate, report) || candidate == report);
        if (reviewIndex < 0) reviewIndex = Math.Max(0, history.Length - 1);
        var reviewNumber = reviewIndex + 1;
        var previous = reviewIndex > 0 ? history[reviewIndex - 1] : null;
        var previousRemainingCount = previous is null ? 0 : CountRemainingIssues(previous);
        var previousClause = previous is null
            ? string.Empty
            : $" (previous review {reviewNumber - 1} found {previousRemainingCount})";
        var implementer = ResolveImplementationAgent(task);
        var hasRecordedCorrectionCounts =
            report.AutomaticCorrectionsUsed.HasValue &&
            report.AutomaticCorrectionLimit.HasValue;
        var correctionLimit = hasRecordedCorrectionCounts
            ? Math.Max(0, report.AutomaticCorrectionLimit!.Value)
            : 0;
        var correctionsUsed = hasRecordedCorrectionCounts
            ? Math.Max(0, report.AutomaticCorrectionsUsed!.Value)
            : 0;

        var issues = remainingWork.Length > 0
            ? remainingWork.Select(item => new PlanHumanReviewAnalysisItem(
                item,
                PlanHumanReviewAnalysisSeverity.Warning)).ToArray()
            : unresolvedFindings.Select(finding => new PlanHumanReviewAnalysisItem(
                finding.Claim.Trim(),
                PlanHumanReviewAnalysisSeverity.Warning)).ToArray();

        var impact = findings.Length > 0
            ? $"{supportedCount} of {findings.Length} reviewed claims passed; " +
              (remainingCount == 1
                  ? "1 still needs work."
                  : $"{remainingCount} still need work.")
            : $"Automated review recorded {issueText}.";

        return new PlanReviewSummaryPresentation(
            $"{implementer} reported {stepLabel} complete. Independent review {reviewNumber} found " +
            $"{issueText}{previousClause}. " +
            (!hasRecordedCorrectionCounts
                ? "SquadDash reached its automatic correction limit, so the plan paused before trying another correction."
                : correctionsUsed >= correctionLimit
                ? $"SquadDash used all available automatic corrections for this step attempt ({correctionLimit}), " +
                  "so the plan paused before trying another correction."
                : $"SquadDash paused before automatic correction {correctionsUsed + 1} could run."),
            impact,
            issues,
            $"Continue working on {stepLabel} to address the remaining " +
            (remainingCount == 1 ? "issue." : "issues.") +
            " Full findings and repair instructions are under Technical details.");
    }

    private static int CountRemainingIssues(PlanTaskVerificationReport report)
    {
        var findingCount = (report.ClaimFindings ?? []).Count(finding =>
            !string.Equals(finding.Disposition, "supported", StringComparison.OrdinalIgnoreCase));
        var workCount = (report.MissingOrOverstatedWork ?? []).Count(item =>
            !string.IsNullOrWhiteSpace(item));
        return Math.Max(findingCount, workCount);
    }

    private static string ResolveImplementationAgent(PlanTask task)
    {
        var handle = task.AgentAssignments?.FirstOrDefault()?.AgentHandle;
        if (string.IsNullOrWhiteSpace(handle)) return "The implementation agent";
        var name = AgentNameHumanizer.Humanize(handle);
        return string.IsNullOrWhiteSpace(name)
            ? "The implementation agent"
            : TextCaseHelper.ToTitleCase(name);
    }
}

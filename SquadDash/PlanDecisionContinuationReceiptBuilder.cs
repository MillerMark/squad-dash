namespace SquadDash;

/// <summary>
/// Builds the deterministic transcript receipt for a resolved durable decision. The receipt uses
/// only persisted plan data and the selected choice; it performs no prose inference.
/// </summary>
internal static class PlanDecisionContinuationReceiptBuilder
{
    internal static string Build(Plan plan, PlanDecisionChoice choice)
    {
        var request = plan.InterruptionData?.DecisionRequest;
        var task = request is null
            ? null
            : plan.Tasks.FirstOrDefault(candidate =>
                string.Equals(candidate.TaskId, request.TaskId, StringComparison.Ordinal));
        var stepLabel = PlanRecoveryPresentationBuilder.FormatStepLabel(
            task?.DisplayStepLabel,
            task?.Title ?? request?.TaskId);
        var commit = ResolvePreservedCommit(plan, task, request?.TaskId);
        var lines = new List<string>
        {
            $"Decision recorded: {choice.Label}.",
        };

        if (!string.IsNullOrWhiteSpace(commit))
        {
            lines.Add($"Continuing {stepLabel} from preserved commit {ShortSha(commit)}. " +
                      "Existing implementation is preserved.");
        }
        else
        {
            lines.Add($"Continuing {stepLabel} with the recorded choice.");
        }

        lines.Add($"Remaining work: {choice.Instructions}");
        return string.Join(Environment.NewLine, lines);
    }

    private static string? ResolvePreservedCommit(Plan plan, PlanTask? task, string? taskId)
    {
        var handoffCommit = task?.Handoff?.Commit ?? task?.Handoff?.EvaluatedCommit;
        if (!string.IsNullOrWhiteSpace(handoffCommit))
            return handoffCommit;

        var evidence = plan.InterruptionData?.TaskCommitEvidence;
        if (evidence is not null &&
            string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(evidence.Commit))
            return evidence.Commit;

        return task?.AttemptHistory?
            .LastOrDefault(attempt => !string.IsNullOrWhiteSpace(attempt.Commit))?
            .Commit;
    }

    private static string ShortSha(string value) => value.Length > 7 ? value[..7] : value;
}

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
        var savedReference = ResolveSavedReference(plan, task, request?.TaskId);
        var lines = new List<string>
        {
            $"Decision recorded: {choice.Label}.",
        };

        if (savedReference is not null)
        {
            lines.Add($"Continuing {stepLabel} with saved task context from {savedReference.Kind} " +
                      $"{ShortSha(savedReference.Value)}. SquadDash will confirm it against the current repository before continuing work.");
        }
        else
        {
            lines.Add($"Continuing {stepLabel} with the recorded choice.");
        }

        lines.Add($"Remaining work: {choice.Instructions}");
        return string.Join(Environment.NewLine, lines);
    }

    private static SavedReference? ResolveSavedReference(Plan plan, PlanTask? task, string? taskId)
    {
        var evidence = plan.InterruptionData?.TaskCommitEvidence;
        if (evidence is not null &&
            string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(evidence.Commit))
            return new SavedReference("recorded candidate commit", evidence.Commit);

        var handoff = task?.Handoff;
        if (!string.IsNullOrWhiteSpace(handoff?.Commit))
            return new SavedReference("candidate commit", handoff.Commit);
        if (!string.IsNullOrWhiteSpace(handoff?.EvaluatedCommit))
            return new SavedReference("evaluated snapshot", handoff.EvaluatedCommit);

        var priorCommit = task?.AttemptHistory?
            .LastOrDefault(attempt => !string.IsNullOrWhiteSpace(attempt.Commit))?
            .Commit;
        return string.IsNullOrWhiteSpace(priorCommit)
            ? null
            : new SavedReference("prior-attempt commit", priorCommit);
    }

    private static string ShortSha(string value) => value.Length > 7 ? value[..7] : value;

    private sealed record SavedReference(string Kind, string Value);
}

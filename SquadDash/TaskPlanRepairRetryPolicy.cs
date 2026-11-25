namespace SquadDash;

internal sealed record TaskPlanRepairRetryDecision(
    bool ShouldRetry,
    string Reason);

internal static class TaskPlanRepairRetryPolicy
{
    internal const int MaximumRepairAttempts = 2;

    internal static TaskPlanRepairRetryDecision Evaluate(
        int repairAttemptsAlreadyQueued,
        IReadOnlyList<string> previousDiagnostics,
        IReadOnlyList<string> currentDiagnostics,
        string? previousCandidateHash,
        string? currentCandidateHash)
    {
        if (repairAttemptsAlreadyQueued == 0)
            return new TaskPlanRepairRetryDecision(true, "the first automatic repair is allowed");

        if (repairAttemptsAlreadyQueued >= MaximumRepairAttempts)
            return new TaskPlanRepairRetryDecision(false, "the two automatic repair attempts were exhausted");

        if (string.IsNullOrWhiteSpace(currentCandidateHash) ||
            string.Equals(previousCandidateHash, currentCandidateHash, StringComparison.Ordinal))
        {
            return new TaskPlanRepairRetryDecision(false, "the repair did not produce a different plan candidate");
        }

        var previous = Normalize(previousDiagnostics);
        var current = Normalize(currentDiagnostics);
        return new TaskPlanRepairRetryDecision(
            true,
            $"the repair produced a different plan candidate; validation now reports {current.Count} issue(s) after {previous.Count}");
    }

    internal static TaskPlanRepairRetryDecision EvaluateMissingEnvelope(
        int repairAttemptsAlreadyQueued) =>
        repairAttemptsAlreadyQueued < MaximumRepairAttempts
            ? new TaskPlanRepairRetryDecision(
                true,
                "one bounded result-format repair remains")
            : new TaskPlanRepairRetryDecision(
                false,
                "the two automatic repair attempts were exhausted");

    internal static IReadOnlyList<string> NormalizeForTracking(IEnumerable<string>? diagnostics) =>
        Normalize(diagnostics).OrderBy(value => value, StringComparer.Ordinal).ToArray();

    private static HashSet<string> Normalize(IEnumerable<string>? diagnostics) =>
        (diagnostics ?? [])
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
        .ToHashSet(StringComparer.Ordinal);
}

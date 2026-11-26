namespace SquadDash;

/// <summary>
/// Converts structured result-finalization facts into durable recovery presentation. Repository
/// ownership is intentionally not inferred from file names, timing, or model claims.
/// </summary>
internal static class PlanResultInterruptionPolicy
{
    internal sealed record Decision(
        string Reason,
        string AttentionCategory,
        string AttentionSummary,
        IReadOnlyList<string>? AffectedPaths = null);

    internal static Decision Resolve(
        string? validationError,
        int envelopeRepairCount,
        int freshAttemptCount,
        IReadOnlyList<string>? dirtyNoOpPaths = null,
        bool repositoryTrustFailure = false)
    {
        var detail = string.IsNullOrWhiteSpace(validationError)
            ? "No valid step result was returned."
            : validationError.Trim();
        var paths = (dirtyNoOpPaths ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (repositoryTrustFailure)
        {
            return new Decision(
                detail,
                PlanAttentionCategory.RepositoryStateNeedsReview,
                "A branch lease or commit-history trust check failed. SquadDash did not accept the step result or make recovery changes.",
                paths);
        }

        if (paths.Length > 0)
        {
            return new Decision(
                $"SquadDash could not accept the reported verified no-op because the worktree contained " +
                $"{paths.Length} uncommitted file(s). {detail}",
                PlanAttentionCategory.UncommittedChangesNeedReview,
                "Uncommitted changes were present when SquadDash checked the reported no-op. " +
                "SquadDash cannot determine their ownership automatically, so it preserved the files and left the step incomplete.",
                paths);
        }

        if (envelopeRepairCount >= PlanExecutionRecoveryPolicy.MaxEnvelopeRepairRequestsPerAttempt)
        {
            return new Decision(
                $"SquadDash rejected the step result after {envelopeRepairCount} completion-record correction attempts: {detail}",
                PlanAttentionCategory.AutomaticWorkExhausted,
                $"The completion record was still invalid after {envelopeRepairCount} automatic correction attempts.");
        }

        if (freshAttemptCount >= PlanExecutionRecoveryPolicy.MaxFreshAttemptsPerTask)
        {
            var totalAttempts = freshAttemptCount + 1;
            return new Decision(
                $"SquadDash rejected the step result after {totalAttempts} execution attempts: {detail}",
                PlanAttentionCategory.AutomaticWorkExhausted,
                $"The step did not produce an acceptable result after {totalAttempts} bounded execution attempts.");
        }

        return new Decision(
            $"SquadDash could not safely accept the step result: {detail}",
            PlanAttentionCategory.UnexpectedState,
            "SquadDash stopped at a host validation boundary before spending an automatic correction attempt. " +
            "Existing repository state and plan progress were preserved.");
    }

    internal static Decision ResolvePersisted(
        Plan? plan,
        string? validationError,
        int legacyEnvelopeRepairCount,
        int freshAttemptCount,
        IReadOnlyList<string>? dirtyNoOpPaths = null,
        bool repositoryTrustFailure = false)
    {
        var envelopeRepairCount = plan?.RuntimeState?.Recovery?.ResultEnvelopeRepairRequests
                                  ?? legacyEnvelopeRepairCount;
        return Resolve(
            validationError,
            envelopeRepairCount,
            freshAttemptCount,
            dirtyNoOpPaths,
            repositoryTrustFailure);
    }
}

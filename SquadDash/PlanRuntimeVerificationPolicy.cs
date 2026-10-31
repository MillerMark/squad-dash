namespace SquadDash;

/// <summary>
/// Pure admission policy for retrying an automated review from durable plan evidence. It does not
/// mutate lifecycle state; <see cref="PlanStateMachine"/> remains the only transition authority.
/// </summary>
internal static class PlanRuntimeVerificationPolicy
{
    private const string MissingStructuredResultText =
        "Independent verification did not return the required structured result after two attempts";
    private const string UntrustworthyStructuredVerdictText =
        "could not produce a trustworthy structured verdict after one envelope repair";

    internal static bool TryGetRetryCandidate(
        Plan plan,
        string taskId,
        out PlanTask? task,
        out string? candidateCommit,
        out string? error)
    {
        task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        candidateCommit = null;
        error = null;
        if (plan.LifecycleStatus is not (
                PlanLifecycleStatus.Interrupted or
                PlanLifecycleStatus.Blocked or
                PlanLifecycleStatus.WaitingForCleanWorktree))
        {
            error = "Automated review can be retried only from a stopped recovery state.";
            return false;
        }
        if (task is null || task.Status != PlanTaskStatus.HumanReviewRequired)
        {
            error = $"Task {taskId} is not awaiting a decision after automated review.";
            return false;
        }

        var report = task.VerificationHistory?.LastOrDefault();
        var interruptionText = (plan.InterruptionData?.AttentionSummary ?? string.Empty) + " " +
                               (plan.InterruptionData?.Reason ?? string.Empty);
        var hasBoundedReviewFailure = report is not null &&
                                      string.Equals(
                                          report.Verdict,
                                          PlanTaskVerificationVerdict.HumanReviewRequired,
                                          StringComparison.Ordinal) &&
                                      ContainsKnownFailure(report.Summary);
        if (!hasBoundedReviewFailure && !ContainsKnownFailure(interruptionText) &&
            plan.InterruptionData?.AttentionCategory != PlanAttentionCategory.AutomatedReviewIncomplete)
        {
            error = $"Task {taskId} requires human review for a reason other than an incomplete automated review.";
            return false;
        }

        var handoff = task.Handoff;
        candidateCommit = string.Equals(
            handoff?.CompletionKind,
            DecomposeStepCompletionKind.VerifiedNoOp,
            StringComparison.Ordinal)
            ? handoff?.EvaluatedCommit
            : handoff?.Commit;
        if (!IsSafeGitCommitIdentifier(candidateCommit) ||
            !string.Equals(handoff?.Verification?.Status, "passed", StringComparison.OrdinalIgnoreCase))
        {
            error = "The saved task does not have a passed candidate handoff that can be independently reviewed.";
            return false;
        }

        return true;
    }

    internal static bool IsActiveCandidate(Plan plan, string taskId)
    {
        var state = plan.RuntimeState;
        var verification = state?.Verification;
        return verification is not null &&
               verification.Status == PlanRuntimeVerificationStatus.Running &&
               string.Equals(verification.TaskId, taskId, StringComparison.Ordinal) &&
               string.Equals(verification.Revision, plan.Revision, StringComparison.Ordinal) &&
               string.Equals(
                   verification.OperationId,
                   state?.CurrentOperation?.OperationId,
                   StringComparison.Ordinal) &&
               state?.CurrentOperation?.Kind == PlanRuntimeOperationKind.RetryAutomatedReview;
    }

    internal static bool TryGetAcceptedCandidate(
        Plan plan,
        string taskId,
        out PlanTask? task,
        out string? candidateCommit,
        out string? error)
    {
        task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        candidateCommit = null;
        error = null;
        if (plan.LifecycleStatus is not (
                PlanLifecycleStatus.Executing or
                PlanLifecycleStatus.Interrupted or
                PlanLifecycleStatus.Blocked or
                PlanLifecycleStatus.WaitingForCleanWorktree))
        {
            error = "An accepted automated review can be completed only from an active or recoverable plan state.";
            return false;
        }

        var report = task?.VerificationHistory?.LastOrDefault();
        var handoff = task?.Handoff;
        candidateCommit = string.Equals(
            handoff?.CompletionKind,
            DecomposeStepCompletionKind.VerifiedNoOp,
            StringComparison.Ordinal)
            ? handoff?.EvaluatedCommit
            : handoff?.Commit;
        if (task is null ||
            report is null ||
            !string.Equals(report.Verdict, PlanTaskVerificationVerdict.Accepted, StringComparison.Ordinal) ||
            !IsSafeGitCommitIdentifier(candidateCommit) ||
            !RecoveryCommitValidator.CommitIdentifiersMatch(report.EvaluatedCommit, candidateCommit) ||
            !string.Equals(handoff?.Verification?.Status, "passed", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Task {taskId} does not have a correlated accepted review and passed candidate handoff.";
            return false;
        }

        return true;
    }

    private static bool ContainsKnownFailure(string? text) =>
        text?.Contains(MissingStructuredResultText, StringComparison.OrdinalIgnoreCase) == true ||
        text?.Contains(UntrustworthyStructuredVerdictText, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsSafeGitCommitIdentifier(string? value) =>
        value is { Length: >= 7 and <= 64 } && value.All(Uri.IsHexDigit);
}

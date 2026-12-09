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
        var reviewInvalidatedByRevision =
            PlanRevisionReviewPolicy.IsStaleHumanReviewTask(plan, taskId);
        if (plan.LifecycleStatus is not (
                PlanLifecycleStatus.Interrupted or
                PlanLifecycleStatus.Blocked or
                PlanLifecycleStatus.WaitingForCleanWorktree) &&
            !(plan.LifecycleStatus == PlanLifecycleStatus.Executing && reviewInvalidatedByRevision))
        {
            error = "Automated review can be retried only from a stopped recovery state.";
            return false;
        }
        var interruptedDuringReview = task is not null &&
            (task.Status == PlanTaskStatus.VerificationPending ||
             PlanTaskStatus.IsVerifying(task.Status));
        if (task is null ||
            (task.Status != PlanTaskStatus.HumanReviewRequired && !interruptedDuringReview))
        {
            error = $"Task {taskId} is not at a resumable automated-review boundary.";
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
        if (!interruptedDuringReview &&
            !hasBoundedReviewFailure &&
            !reviewInvalidatedByRevision &&
            !ContainsKnownFailure(interruptionText) &&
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

    /// <summary>
    /// Projects the already host-accepted worker handoff into interruption evidence when the
    /// independent-review transport fails. This is attribution evidence, not acceptance: the
    /// task remains incomplete until a verifier or human explicitly accepts it.
    /// </summary>
    internal static PlanTaskCommitEvidence? BuildCandidateCommitEvidence(
        Plan plan,
        string taskId)
    {
        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var handoff = task?.Handoff;
        if (task is null || handoff is null ||
            string.Equals(
                handoff.CompletionKind,
                DecomposeStepCompletionKind.VerifiedNoOp,
                StringComparison.Ordinal) ||
            !IsSafeGitCommitIdentifier(handoff.Commit) ||
            !IsSafeGitCommitIdentifier(handoff.BaselineCommit))
        {
            return null;
        }

        return new PlanTaskCommitEvidence(
            taskId,
            ExecutionAttemptId: null,
            handoff.BaselineCommit!,
            handoff.Commit!,
            handoff.Summary,
            handoff.Verification,
            ChangedFiles: handoff.ChangedFiles);
    }

    /// <summary>
    /// Admits an exact saved verifier result after interruption. Unlike retry admission, this
    /// does not require a synthesized human-review failure: an interrupted running verification
    /// may already have completed in the delegated workstream before the host stopped.
    /// </summary>
    internal static bool TryGetRecoverableResultCandidate(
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
            error = "A saved automated-review result can be recovered only from a stopped recovery state.";
            return false;
        }

        if (task is null || task.Status is not (
                PlanTaskStatus.VerificationPending or
                PlanTaskStatus.Verifying or
                PlanTaskStatus.HumanReviewRequired))
        {
            error = $"Task {taskId} is not at a recoverable automated-review boundary.";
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
            error = "The saved task does not have a passed candidate handoff correlated to the review result.";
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

    internal static bool IsReviewInProgress(Plan plan, string taskId)
    {
        var state = plan.RuntimeState;
        var verification = state?.Verification;
        var operation = state?.CurrentOperation;
        return verification is not null &&
               operation is not null &&
               verification.Status is (
                   PlanRuntimeVerificationStatus.Preparing or
                   PlanRuntimeVerificationStatus.Running) &&
               operation.Status is (
                   PlanRuntimeOperationStatus.Pending or
                   PlanRuntimeOperationStatus.Active) &&
               string.Equals(operation.Kind, PlanRuntimeOperationKind.RetryAutomatedReview, StringComparison.Ordinal) &&
               string.Equals(operation.OperationId, verification.OperationId, StringComparison.Ordinal) &&
               string.Equals(verification.TaskId, taskId, StringComparison.Ordinal) &&
               string.Equals(verification.Revision, plan.Revision, StringComparison.Ordinal);
    }

    internal static bool OwnsCandidatePreparation(Plan plan, string taskId)
    {
        var state = plan.RuntimeState;
        var verification = state?.Verification;
        var operation = state?.CurrentOperation;
        var ownsReviewPreparation = IsReviewInProgress(plan, taskId) &&
                                    verification?.Status == PlanRuntimeVerificationStatus.Preparing;
        var ownsAcceptedReviewCompletion = verification is not null &&
                                           operation is not null &&
                                           verification.Status == PlanRuntimeVerificationStatus.PreparingCompletion &&
                                           operation.Status is (
                                               PlanRuntimeOperationStatus.Pending or
                                               PlanRuntimeOperationStatus.Active) &&
                                           string.Equals(
                                               operation.Kind,
                                               PlanRuntimeOperationKind.CompleteAcceptedReview,
                                               StringComparison.Ordinal) &&
                                           string.Equals(
                                               operation.OperationId,
                                               verification.OperationId,
                                               StringComparison.Ordinal) &&
                                           string.Equals(operation.TaskId, taskId, StringComparison.Ordinal) &&
                                           string.Equals(verification.TaskId, taskId, StringComparison.Ordinal) &&
                                           string.Equals(
                                               verification.Revision,
                                               plan.Revision,
                                               StringComparison.Ordinal) &&
                                           TryGetAcceptedCandidate(
                                               plan, taskId, out _, out _, out _);
        return ownsReviewPreparation || ownsAcceptedReviewCompletion;
    }

    /// <summary>
    /// A host-preparation failure occurred before any provider request was admitted. It must not
    /// consume the bounded independent-review budget because no independent review happened.
    /// </summary>
    internal static bool CanRetryFailedPreparation(Plan plan, string taskId)
    {
        var state = plan.RuntimeState;
        var operation = state?.CurrentOperation;
        var verification = state?.Verification;
        return operation is not null &&
               verification is not null &&
               operation.Status == PlanRuntimeOperationStatus.Failed &&
               verification.Status == PlanRuntimeVerificationStatus.Failed &&
               string.Equals(operation.Kind, PlanRuntimeOperationKind.RetryAutomatedReview, StringComparison.Ordinal) &&
               string.Equals(operation.OperationId, verification.OperationId, StringComparison.Ordinal) &&
               string.Equals(operation.TaskId, taskId, StringComparison.Ordinal) &&
               string.Equals(verification.TaskId, taskId, StringComparison.Ordinal) &&
               string.Equals(verification.Revision, plan.Revision, StringComparison.Ordinal) &&
               state?.CurrentSend is null &&
               state?.CurrentFailure?.Kind == PlanRuntimeFailureKind.Host;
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

    /// <summary>
    /// Reconstructs requirement-scoped automated-test proof only when an independent accepted
    /// review and the worker's passed verification are both durably correlated to the candidate.
    /// This is deliberately narrower than general proof repair: human, host, build, and
    /// AI-assessed evidence must still come from their authoritative producers.
    /// </summary>
    internal static bool TryRecoverAcceptedAutomatedTestProof(
        Plan plan,
        string taskId,
        string candidateCommit,
        out IReadOnlyList<DecomposeStepProofEvidence> evidence,
        out string? error)
    {
        evidence = [];
        if (!TryGetAcceptedCandidate(plan, taskId, out var task, out var acceptedCommit, out error) ||
            task is null ||
            !RecoveryCommitValidator.CommitIdentifiersMatch(candidateCommit, acceptedCommit))
        {
            error ??= $"Task {taskId} does not have an accepted review for candidate {candidateCommit}.";
            return false;
        }

        var requirements = (task.ProofRequirements ?? [])
            .Where(requirement =>
                PlanProofCapabilityPolicy.Classify(requirement.ProofType) != PlanProofExecutorKind.Host)
            .ToArray();
        if (requirements.Length == 0)
            return true;
        if (requirements.Any(requirement =>
                !string.Equals(requirement.ProofType, "automated-test", StringComparison.Ordinal)))
        {
            error = $"Task {taskId} has non-test proof that cannot be reconstructed from an automated review.";
            return false;
        }

        var report = task.VerificationHistory!.Last();
        var verification = task.Handoff!.Verification!;
        if (string.IsNullOrWhiteSpace(report.TestAssessment) ||
            (string.IsNullOrWhiteSpace(verification.Command) &&
             string.IsNullOrWhiteSpace(verification.Summary)))
        {
            error = $"Task {taskId} does not have durable test details for proof recovery.";
            return false;
        }

        var verificationDetail = !string.IsNullOrWhiteSpace(verification.Summary)
            ? verification.Summary.Trim()
            : verification.Command!.Trim();
        var summary =
            $"Independent automated review accepted candidate {acceptedCommit}. " +
            $"Candidate verification: {verificationDetail} " +
            $"Independent assessment: {report.TestAssessment.Trim()}";
        evidence = requirements
            .Select(requirement => new DecomposeStepProofEvidence(
                requirement.RequirementId,
                requirement.ProofType,
                summary))
            .ToArray();
        error = null;
        return true;
    }

    private static bool ContainsKnownFailure(string? text) =>
        text?.Contains(MissingStructuredResultText, StringComparison.OrdinalIgnoreCase) == true ||
        text?.Contains(UntrustworthyStructuredVerdictText, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsSafeGitCommitIdentifier(string? value) =>
        value is { Length: >= 7 and <= 64 } && value.All(Uri.IsHexDigit);
}

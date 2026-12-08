namespace SquadDash;

/// <summary>
/// Durable, deterministic description of a verification boundary that requires a recovery card.
/// The explanatory detail remains in the persisted verification report; this record supplies only
/// host-owned state, provenance, and routing metadata.
/// </summary>
internal sealed record PlanTaskVerificationBoundaryRecovery(
    string TaskId,
    string Reason,
    string AttentionCategory,
    string AttentionSummary,
    PlanTaskCommitEvidence? CommitEvidence,
    IReadOnlyList<string> AffectedPaths);

/// <summary>
/// Classifies verification review boundaries from the durable plan aggregate. This policy is used
/// both by the live loop and startup repair so neither path has to infer state from transient UI or
/// conversation counters.
/// </summary>
internal static class PlanTaskVerificationBoundaryRecoveryPolicy
{
    internal static PlanTaskVerificationBoundaryRecovery? Resolve(
        Plan plan,
        string? taskId = null)
    {
        taskId ??= plan.Progress.ExecutingTaskId;
        var task = string.IsNullOrWhiteSpace(taskId)
            ? null
            : plan.Tasks.FirstOrDefault(candidate =>
                string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        if (task?.Status != PlanTaskStatus.HumanReviewRequired)
            return null;

        var report = task.VerificationHistory?.LastOrDefault();
        if (report is null)
            return null;

        var workflow = PlanHumanReviewWorkflowResolver.Resolve(plan, task.TaskId);
        if (workflow is { HasActionableInstructions: true })
            return null;

        var exhaustedAutomaticRework = string.Equals(
            report.Verdict,
            PlanTaskVerificationVerdict.ReworkRequired,
            StringComparison.Ordinal);
        var reason = exhaustedAutomaticRework
            ? report.AutomaticCorrectionLimit is int recordedLimit
                ? $"Independent verification found remaining work after all " +
                  $"{Math.Max(0, recordedLimit)} automatic corrections were used. " +
                  "The plan paused before trying another correction."
                : "Independent verification found remaining work after the automatic correction limit was reached. " +
                  "The plan paused before trying another correction."
            : "Independent verification could not safely make the final step decision after the " +
              "permitted automatic attempts. The step needs a human decision before plan execution can continue.";
        var category = workflow is { HasActionableInstructions: false }
            ? PlanAttentionCategory.HumanVerificationRequired
            : PlanAttentionCategory.RecoveryDecisionRequired;
        var summary = exhaustedAutomaticRework
            ? "Automated review still found incomplete or overstated work after automatic corrections."
            : "Automated review could not safely accept the latest step candidate.";

        return new PlanTaskVerificationBoundaryRecovery(
            task.TaskId,
            reason,
            category,
            summary,
            BuildCommitEvidence(task),
            task.Handoff?.ChangedFiles ?? []);
    }

    /// <summary>
    /// Identifies an unsurfaced human-review boundary: the state machine requested human review,
    /// but no approval gate or interruption owns a user surface. This can occur either immediately
    /// after verification or when an older resume path temporarily restores executing lifecycle.
    /// </summary>
    internal static PlanTaskVerificationBoundaryRecovery? ResolveOrphaned(Plan plan)
    {
        if (plan.LifecycleStatus is not (
                PlanLifecycleStatus.AwaitingApproval or PlanLifecycleStatus.Executing) ||
            plan.InterruptionData is not null ||
            plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
            return null;

        var reviewTasks = plan.Tasks
            .Where(task => task.Status == PlanTaskStatus.HumanReviewRequired)
            .ToArray();
        return reviewTasks.Length == 1
            ? Resolve(plan, reviewTasks[0].TaskId)
            : null;
    }

    private static PlanTaskCommitEvidence? BuildCommitEvidence(PlanTask task)
    {
        var handoff = task.Handoff;
        if (handoff is null ||
            string.Equals(
                handoff.CompletionKind,
                DecomposeStepCompletionKind.VerifiedNoOp,
                StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(handoff.Commit) ||
            string.IsNullOrWhiteSpace(handoff.BaselineCommit))
            return null;

        return new PlanTaskCommitEvidence(
            task.TaskId,
            ExecutionAttemptId: null,
            handoff.BaselineCommit,
            handoff.Commit,
            handoff.Summary,
            handoff.Verification,
            ChangedFiles: handoff.ChangedFiles);
    }
}

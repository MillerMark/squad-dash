namespace SquadDash;

internal sealed record ValidatedPlanTranscriptSummary(
    string Heading,
    string Summary,
    string Counts,
    string Branch,
    string Identity);

internal sealed record PendingPlanPresentationReconciliation(
    bool RestoreTranscriptApproval,
    bool CreateInboxReminder,
    bool RefreshInboxReminder,
    bool ScheduleInboxCallout);

internal sealed record PlanStagingFailureSupersession(
    IReadOnlyList<TranscriptTurnRecord> Turns,
    bool RemovedFailure);

internal static class PlanProposalTranscriptPolicy
{
    internal const string StagingFailurePrefix = "Plan was not staged.";

    internal static string BuildStagingFailureNotice(string? groupId, string reason) =>
        string.IsNullOrWhiteSpace(groupId)
            ? $"{StagingFailurePrefix} {reason}"
            : $"Plan proposal {groupId.Trim()} was not validated. {reason}";

    internal static bool IsStagingFailureNotice(
        string? text,
        string groupId,
        bool includeLegacy = true) =>
        text?.StartsWith($"Plan proposal {groupId} was not validated.", StringComparison.Ordinal) == true ||
        includeLegacy && text?.StartsWith(StagingFailurePrefix, StringComparison.Ordinal) == true;

    internal static bool ShouldSuppressInternalTurn(string? sourceTag) =>
        string.Equals(sourceTag, "plan-visualizer-review", StringComparison.Ordinal) ||
        string.Equals(sourceTag, "plan-human-proof-coverage", StringComparison.Ordinal) ||
        string.Equals(sourceTag, "decompose-repair", StringComparison.Ordinal);

    internal static InternalPlanAgentCompletionDecision DecideAgentCompletion(
        bool coordinatorTurnSuppressesTranscript,
        string? sourceTag,
        bool protocolResultCapturedDirectly = false)
    {
        var handlesProtocolDirectly =
            string.Equals(sourceTag, "plan-human-proof-coverage", StringComparison.Ordinal) ||
            string.Equals(sourceTag, "decompose-repair", StringComparison.Ordinal);
        return protocolResultCapturedDirectly ||
               (coordinatorTurnSuppressesTranscript && handlesProtocolDirectly)
            ? new InternalPlanAgentCompletionDecision(
                SuppressCoordinatorPromotion: true,
                RegisterSilentCompletionFollowUp: false)
            : new InternalPlanAgentCompletionDecision(
                SuppressCoordinatorPromotion: false,
                RegisterSilentCompletionFollowUp: true);
    }

    internal static string BuildContractReviewStatus(bool correctionReceived) =>
        correctionReceived
            ? "Revised draft received. Rechecking structure, ownership, and human-review checkpoints. " +
              "No implementation has started…"
            : "Draft received. Checking structure and asking a validation specialist to verify ownership " +
              "and human-review checkpoints. No implementation has started…";

    internal static string BuildRepairStatus(int attempt, int maximumAttempts, int issueCount)
    {
        var issueLabel = issueCount == 1 ? "issue" : "issues";
        return $"Plan review found {issueCount} correctable {issueLabel}. A planning specialist is revising " +
               $"the draft (correction {attempt} of {maximumAttempts}). No implementation has started…";
    }

    internal static ValidatedPlanTranscriptSummary BuildValidatedSummary(PendingDecomposePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var group = plan.Group;
        var taskCount = group.Tasks.Count;
        var gateCount = group.ApprovalGates?.Count ?? 0;
        var validationCount = group.Validations?.Count ?? 0;

        return new ValidatedPlanTranscriptSummary(
            $"✓ Plan proposal “{group.GroupTitle}” is validated and ready for review.",
            group.Summary,
            $"{taskCount} task{PluralSuffix(taskCount)} · " +
            $"{gateCount} approval checkpoint{PluralSuffix(gateCount)} · " +
            $"{validationCount} validation{PluralSuffix(validationCount)}",
            group.Branch,
            $"Plan ID: {group.GroupId} · Revision: {plan.Revision}");
    }

    /// <summary>
    /// Reconciles the two presentation projections of a durable pending proposal. The transcript
    /// remains the primary decision surface for transcript-delivery plans; an Inbox message is a
    /// discoverability reminder and never substitutes for a missing transcript card.
    /// </summary>
    internal static PendingPlanPresentationReconciliation ReconcilePendingPresentation(
        bool explicitlyRequestedInboxDelivery,
        bool hasActiveMatchingReminder,
        bool reminderExistsIncludingArchive,
        bool activeReminderIsUnread,
        bool createAutomaticReminder)
    {
        if (explicitlyRequestedInboxDelivery)
            return new PendingPlanPresentationReconciliation(false, false, false, false);

        return new PendingPlanPresentationReconciliation(
            RestoreTranscriptApproval: true,
            CreateInboxReminder:
                createAutomaticReminder &&
                !hasActiveMatchingReminder &&
                !reminderExistsIncludingArchive,
            RefreshInboxReminder: hasActiveMatchingReminder,
            ScheduleInboxCallout: hasActiveMatchingReminder && activeReminderIsUnread);
    }

    /// <summary>
    /// A successful corrected proposal supersedes the newest durable staging failure. The trace
    /// retains diagnostic history; the human transcript presents the final outcome instead of two
    /// conflicting conclusions.
    /// </summary>
    internal static PlanStagingFailureSupersession SupersedeLatestStagingFailure(
        IReadOnlyList<TranscriptTurnRecord> turns,
        string groupId,
        bool includeLegacy = true)
    {
        var correlatedPrefix = $"Plan proposal {groupId} was not validated.";
        var correlated = RemoveLatestMatchingFailure(
            turns,
            notice => notice.Text.StartsWith(correlatedPrefix, StringComparison.Ordinal));
        if (correlated.RemovedFailure)
            return correlated;

        // Compatibility for notices written before failures carried plan identity. Only the
        // newest legacy failure can be reconciled because older records are not correlatable.
        return includeLegacy
            ? RemoveLatestMatchingFailure(
                turns,
                notice => notice.Text.StartsWith(StagingFailurePrefix, StringComparison.Ordinal))
            : new PlanStagingFailureSupersession(turns, RemovedFailure: false);
    }

    private static PlanStagingFailureSupersession RemoveLatestMatchingFailure(
        IReadOnlyList<TranscriptTurnRecord> turns,
        Predicate<TranscriptHostNoticeRecord> matches)
    {
        for (var turnIndex = turns.Count - 1; turnIndex >= 0; turnIndex--)
        {
            var notices = turns[turnIndex].GetHostNotices().ToList();
            var noticeIndex = notices.FindLastIndex(matches);
            if (noticeIndex < 0)
                continue;

            notices.RemoveAt(noticeIndex);
            var updated = turns.ToArray();
            updated[turnIndex] = turns[turnIndex] with { HostNotices = notices.ToArray() };
            return new PlanStagingFailureSupersession(updated, RemovedFailure: true);
        }

        return new PlanStagingFailureSupersession(turns, RemovedFailure: false);
    }

    private static string PluralSuffix(int count) => count == 1 ? string.Empty : "s";
}

internal sealed record InternalPlanAgentCompletionDecision(
    bool SuppressCoordinatorPromotion,
    bool RegisterSilentCompletionFollowUp);

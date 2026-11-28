using System.Text.Json;
using System.Text.Json.Serialization;

namespace SquadDash;

internal sealed record DecomposePlanActionDefinition(
    string Label,
    string Action,
    string? Branch,
    string Hint);

/// <summary>Builds and reads host-owned Inbox messages for pending decomposition plans.</summary>
internal static class DecomposePlanInbox
{
    internal const string AttachmentType = "decompose-plan";
    internal const string ActionRouteMode = "decompose";
    internal const string RecoveryRouteMode = "decompose-recovery";
    internal const string RecoveryEvidenceRouteMode = "decompose-recovery-evidence";
    internal const string DecisionRouteMode = "plan-decision";

    private static readonly JsonSerializerOptions SnapshotOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions DecisionOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static bool RequestsInboxDelivery(DecomposedTaskGroup group) =>
        string.Equals(group.Delivery, "inbox", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A transcript-only proposal that survives a workspace transition no longer has a reliable
    /// nearby action surface. Promote it to the workspace Inbox so it remains discoverable without
    /// requiring another Coordinator turn in that workspace.
    /// </summary>
    internal static bool ShouldCreateAutomaticReminderOnWorkspaceHydration(
        PendingDecomposePlan plan,
        bool reminderExistsIncludingArchive) =>
        !RequestsInboxDelivery(plan.Group) && !reminderExistsIncludingArchive;

    internal static bool IsUnreadAutomaticReminder(
        PendingDecomposePlan plan,
        InboxMessage? message)
    {
        if (message is null || message.Read || RequestsInboxDelivery(plan.Group) ||
            !string.Equals(message.Id, BuildMessageId(plan), StringComparison.Ordinal))
        {
            return false;
        }

        return TryGetPlanAttachment(message, plan, out _);
    }

    internal static bool TryGetPlanAttachment(
        InboxMessage message,
        PendingDecomposePlan plan,
        out InboxAttachment? attachment)
    {
        attachment = message.Attachments.FirstOrDefault(candidate =>
            string.Equals(candidate.Type, AttachmentType, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.PlanGroupId, plan.Group.GroupId, StringComparison.Ordinal) &&
            string.Equals(candidate.PlanRevision, plan.Revision, StringComparison.Ordinal));
        return attachment is not null;
    }

    internal static string BuildMessageId(PendingDecomposePlan plan) =>
        $"decompose-plan-{plan.Group.GroupId}-{plan.Revision}";

    internal static string BuildRecoveryMessageId(PendingDecomposePlan plan, string taskId) =>
        $"decompose-recovery-{plan.Group.GroupId}-{taskId}-{plan.Revision}";

    internal static bool ResponseAddressesPlan(PendingDecomposePlan plan, string? rawResponse)
    {
        if (DecomposeDecisionParser.TryParse(rawResponse, out var decision) && decision is not null &&
            string.Equals(decision.GroupId, plan.Group.GroupId, StringComparison.Ordinal) &&
            string.Equals(decision.Revision, plan.Revision, StringComparison.Ordinal))
            return true;
        if (StagedPlanRevisionProposalParser.TryParse(rawResponse, out var stagedRevision, out _) &&
            stagedRevision is not null &&
            string.Equals(stagedRevision.GroupId, plan.Group.GroupId, StringComparison.Ordinal) &&
            string.Equals(stagedRevision.BaseRevision, plan.Revision, StringComparison.Ordinal))
            return true;
        return TasksJsonParser.TryParse(rawResponse ?? string.Empty, out var replacement) &&
               replacement is not null &&
               string.Equals(replacement.GroupId, plan.Group.GroupId, StringComparison.Ordinal);
    }

    internal static InboxMessage BuildMessage(
        PendingDecomposePlan plan,
        DateTimeOffset timestamp,
        bool explicitlyRequested,
        string? activeBranch = null)
    {
        var group = plan.Group;
        var reason = explicitlyRequested
            ? "This validated plan was added to Plans and sent to your Inbox as requested."
            : "This validated plan was added to Plans. SquadDash added this Inbox reminder so it remains easy to find.";
        var actions = BuildActionDefinitions(plan, activeBranch)
            .Select(action => BuildInboxAction(plan, action))
            .ToList();

        return new InboxMessage
        {
            Id = BuildMessageId(plan),
            Subject = $"Plan ready to execute: {group.GroupTitle}",
            From = "SquadDash",
            Timestamp = timestamp,
            Read = false,
            Priority = "high",
            Body = $"{reason}\n\n" +
                   $"**{group.GroupTitle}**  \n" +
                   $"{group.Summary}\n\n" +
                   $"Proposed branch: `{group.Branch}`  \n" +
                   $"Tasks: {group.Tasks.Count}  \n" +
                   $"Plan revision: `{plan.Revision}`\n\n" +
                   "The plan is saved in the Plans panel. Open the attached dependency graph to inspect it, execute it above, or leave it in Plans for later.",
            Attachments =
            [
                new InboxAttachment
                {
                    Type = AttachmentType,
                    Label = "View plan and dependencies",
                    PlanGroupId = group.GroupId,
                    PlanRevision = plan.Revision,
                    // The IDs point at the live pending plan. The snapshot keeps the attachment
                    // viewable for audit if the pending file is later accepted and removed.
                    Content = JsonSerializer.Serialize(plan, SnapshotOptions),
                }
            ],
            Actions = actions,
        };
    }

    /// <summary>
    /// Rebuilds a host-owned automatic reminder from the durable proposal while retaining the
    /// user's message state. This also migrates reminders written by older builds whose wording
    /// incorrectly implied that a transcript decision surface was guaranteed to exist.
    /// </summary>
    internal static InboxMessage RefreshAutomaticReminder(
        PendingDecomposePlan plan,
        InboxMessage existing,
        string? activeBranch = null)
    {
        var refreshed = BuildMessage(
            plan,
            existing.Timestamp,
            explicitlyRequested: false,
            activeBranch);
        return refreshed with
        {
            Read = existing.Read,
            UsedActions = existing.UsedActions,
            GitSha = existing.GitSha,
            Priority = existing.Priority ?? refreshed.Priority,
        };
    }

    internal static bool HasSameHostOwnedContent(InboxMessage left, InboxMessage right) =>
        string.Equals(left.Id, right.Id, StringComparison.Ordinal) &&
        string.Equals(left.Subject, right.Subject, StringComparison.Ordinal) &&
        string.Equals(left.From, right.From, StringComparison.Ordinal) &&
        string.Equals(left.Body, right.Body, StringComparison.Ordinal) &&
        string.Equals(left.Priority, right.Priority, StringComparison.Ordinal) &&
        left.Attachments.SequenceEqual(right.Attachments) &&
        left.Actions.SequenceEqual(right.Actions);

    internal static InboxMessage BuildRecoveryMessage(
        PendingDecomposePlan plan,
        string taskId,
        string reason,
        DateTimeOffset timestamp,
        PlanTaskCommitEvidence? taskCommitEvidence = null,
        Plan? durablePlan = null,
        string? currentHead = null,
        Func<string, string, bool>? isAncestor = null,
        InboxAttachment? humanActionGuideReference = null)
    {
        InboxAction BuildAction(PlanRecoverySurfaceActionPresentation action)
        {
            if (action.Kind == PlanRecoverySurfaceActionKind.ResolveDecision)
            {
                return new InboxAction
                {
                    Label = action.Label,
                    RouteMode = DecisionRouteMode,
                    Prompt = PlanDecisionResponseParser.Marker + "\n" + JsonSerializer.Serialize(
                        new PlanDecisionResponse(
                            plan.Group.GroupId,
                            plan.Revision,
                            action.DecisionId ?? string.Empty,
                            action.DecisionChoiceId ?? string.Empty),
                        DecisionOptions),
                    Hint = action.Hint,
                };
            }

            return new InboxAction
            {
                Label = action.Label,
                RouteMode = RecoveryRouteMode,
                Prompt = DecomposeRecoveryDecisionParser.Marker + "\n" + JsonSerializer.Serialize(
                    new DecomposeRecoveryDecision(plan.Group.GroupId, plan.Revision, action.ProtocolAction),
                    DecisionOptions),
                Hint = action.Hint,
            };
        }

        var hasCommitEvidence = taskCommitEvidence is not null &&
            string.Equals(taskCommitEvidence.TaskId, taskId, StringComparison.Ordinal);
        var completedWorkReview = durablePlan is null
            ? null
            : CompletedWorkReviewPresentationBuilder.Build(durablePlan, taskId);
        var isAmendment = plan.Group.Tasks.Any(task =>
            string.Equals(task.Id, taskId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(task.AmendmentGateId));
        var taskIndex = plan.Group.Tasks.ToList().FindIndex(task =>
            string.Equals(task.Id, taskId, StringComparison.Ordinal));
        var taskTitle = plan.Group.Tasks.FirstOrDefault(task =>
            string.Equals(task.Id, taskId, StringComparison.Ordinal))?.Title ?? taskId;
        var durableTask = durablePlan?.Tasks.FirstOrDefault(task =>
            string.Equals(task.TaskId, taskId, StringComparison.Ordinal));
        var stepLabel = PlanRecoveryPresentationBuilder.FormatStepLabel(
            durableTask?.DisplayStepLabel ?? (taskIndex >= 0 ? (taskIndex + 1).ToString() : null),
            taskTitle);
        var reviewCard = durablePlan is null
            ? null
            : PlanRecoveryPresentationBuilder.BuildHumanReviewCard(durablePlan, taskId);
        var decisionPresentation = durablePlan is null
            ? null
            : PlanDecisionCardPresentationBuilder.Build(durablePlan, taskId);
        var reviewAttention = durablePlan is null
            ? null
            : PlanReviewAttentionPresentationResolver.Resolve(durablePlan, taskId);
        var attentionCard = durablePlan is null
            ? new PlanAttentionCardPresentation(
                PlanAttentionCategory.UnexpectedState,
                "Unexpected State Encountered",
                "SquadDash encountered an unexpected state and stopped the plan to preserve its current work.",
                reason,
                ShowDiagnosticsActions: true)
            : PlanAttentionCardPresentationBuilder.Build(
                durablePlan,
                taskId,
                reviewCard,
                (reviewAttention?.Checklist.Count ?? 0) > 0);
        var isReadyToResume = attentionCard.Category == PlanAttentionCategory.ReadyToResume;
        InboxAction BuildEvidenceLink() => new()
        {
            Label = decisionPresentation is not null
                ? "View supporting evidence"
                : completedWorkReview?.ComparisonLabel ??
                    (hasCommitEvidence
                        ? PlanRecoveryPresentationBuilder.BuildCommittedReviewLabel(
                            stepLabel,
                            taskCommitEvidence!.BaselineCommit,
                            taskCommitEvidence.Commit)
                        : PlanRecoveryPresentationBuilder.BuildUnattributedReviewLabel(
                            stepLabel,
                            durablePlan?.InterruptionData?.LastCommit)),
            RouteMode = RecoveryEvidenceRouteMode,
            Prompt = DecomposeRecoveryDecisionParser.Marker + "\n" + JsonSerializer.Serialize(
                new DecomposeRecoveryDecision(plan.Group.GroupId, plan.Revision, "review-completed-work"),
                DecisionOptions),
            Hint = completedWorkReview?.ComparisonHint ??
                   (hasCommitEvidence
                       ? PlanRecoveryPresentationBuilder.CommittedReviewHint(
                           stepLabel,
                           taskCommitEvidence!.BaselineCommit,
                           taskCommitEvidence.Commit)
                       : PlanRecoveryPresentationBuilder.UnattributedReviewHint(
                           stepLabel,
                           durablePlan?.InterruptionData?.LastCommit)),
        };
        var primary = durablePlan is not null
            ? PlanRecoveryActionPresentationBuilder.Build(
                durablePlan,
                taskId,
                currentHead,
                isAncestor)
            : hasCommitEvidence
                ? new PlanRecoveryPrimaryActionPresentation(
                    isAmendment
                        ? PlanRecoveryPrimaryActionKind.ApproveAmendment
                        : PlanRecoveryPrimaryActionKind.AcceptStep,
                    isAmendment
                        ? "Approve Amendment & Continue"
                        : PlanReviewActionPresentation.CompleteStepLabel(stepLabel),
                    isAmendment
                        ? "Accept the host-recorded amendment commit shown in this message, approve its checkpoint, and continue. No additional AI assessment runs."
                        : $"Accept the host-recorded commit shown in this message, mark only {stepLabel} complete, and continue. No additional AI assessment runs.",
                    "accept-step-complete")
                : new PlanRecoveryPrimaryActionPresentation(
                    PlanRecoveryPrimaryActionKind.AcceptUnattributedStep,
                    PlanReviewActionPresentation.CompleteStepLabel(stepLabel),
                    $"After reviewing repository changes, explicitly mark {stepLabel} complete and continue. Commit attribution remains marked as uncertain.",
                    "accept-step-complete");
        var canonicalActions = durablePlan is null
            ? PlanRecoveryActionSetBuilder.BuildConservativeFallback(stepLabel)
            : PlanRecoveryActionSetBuilder.Build(
                durablePlan,
                taskId,
                currentHead,
                isAncestor);

        var actions = new List<InboxAction>();
        if (!isReadyToResume &&
            (hasCommitEvidence || completedWorkReview is not null ||
             primary.Kind == PlanRecoveryPrimaryActionKind.AcceptUnattributedStep))
            actions.Add(BuildEvidenceLink());
        foreach (var action in canonicalActions.Actions)
            actions.Add(BuildAction(action));

        var evidenceGroups = durablePlan is null || decisionPresentation is not null
            ? null
            : PlanHumanReviewEvidenceGroupBuilder.Build(durablePlan, taskId, reviewCard);
        var reviewAnalysis = !isReadyToResume && evidenceGroups is not null
            ? BuildReviewAnalysis(evidenceGroups)
            : string.Empty;
        var operatorRecommendation = !isReadyToResume &&
                                     !string.IsNullOrWhiteSpace(reviewCard?.Recommendation)
            ? "\n\n**Recommended next step**\n" + reviewCard.Recommendation!.Trim() +
              (string.IsNullOrWhiteSpace(reviewCard.AlternativeGuidance)
                  ? string.Empty
                  : "\n\n**Another option**\n" + reviewCard.AlternativeGuidance!.Trim())
            : string.Empty;
        var previousReviewNotice = reviewCard?.PreviousReview is not null
            ? "\n\n**Previous review**\n" +
              CommitReferenceText.Shorten(
                  PlanRecoveryPresentationBuilder.BuildReviewProvenanceNotice(durablePlan!, taskId))
            : string.Empty;
        var decisionRequest = durablePlan?.InterruptionData?.DecisionRequest;
        string body;
        if (decisionPresentation is not null && decisionRequest is not null)
        {
            body = $"**{decisionPresentation.Title}**\n\n" +
                   $"Plan: **{plan.Group.GroupTitle}**  \n" +
                   $"{stepLabel}: **{taskTitle}**\n\n" +
                   decisionPresentation.Question + "\n\n" +
                   "**Why your decision is needed**\n" + decisionPresentation.Reason + "\n";
            if (!string.IsNullOrWhiteSpace(decisionPresentation.Details))
                body += "\n**Details**\n" + decisionPresentation.Details.Trim() + "\n";
            body += "\n**Choices**\n" + string.Join("\n", decisionRequest.Choices.Select(choice =>
                $"- **{choice.Label}** — {choice.Consequence}")) + "\n";
        }
        else
        {
            body = $"**{attentionCard.Title}**\n\n" +
                   $"Plan: **{plan.Group.GroupTitle}**  \n" +
                   $"{stepLabel}: **{taskTitle}**\n\n" +
                   attentionCard.Explanation + "\n\n" +
                   (attentionCard.Category is PlanAttentionCategory.HumanVerificationRequired or
                       PlanAttentionCategory.HumanInputRequired
                       ? "Human check: "
                       : "What happened: ") +
                   CommitReferenceText.Shorten(attentionCard.RecordedReason) +
                   operatorRecommendation + reviewAnalysis + previousReviewNotice + "\n";
        }

        if (isReadyToResume)
            body += "\nThe completed step remains accepted. Resuming starts only the next pending step.\n";
        else if (decisionRequest is not null)
            body += "\nChoose one of the recorded alternatives. SquadDash will continue this same step with the selected requirement.\n";
        else if (attentionCard.Category == PlanAttentionCategory.HumanInputRequired)
        {
            body += humanActionGuideReference is null
                ? "\nThe required instructions are not available on this recovery message. Revise the remaining plan instead of retrying without them.\n"
                : "\nOpen the required instructions attachment. After providing the requested input, choose **Continue After Human Input**.\n";
        }
        else if (hasCommitEvidence)
        {
            var shortCommit = taskCommitEvidence!.Commit.Length > 7
                ? taskCommitEvidence.Commit[..7]
                : taskCommitEvidence.Commit;
            body += $"Commits: `{shortCommit}`\n";
            var tests = completedWorkReview?.TestSummary ??
                        CompletedWorkReviewPresentationBuilder.BuildVerificationSummary(
                            taskCommitEvidence.Verification);
            if (tests is not null) body += tests + "\n";
            body += "\nUse the commit link above when you need to inspect the preserved changes.\n";
        }
        else if (primary.Kind == PlanRecoveryPrimaryActionKind.AcceptRejectedNoOp)
            body += $"\nSquadDash rejected a reported no-op. You can explicitly accept {stepLabel} after a current-snapshot safety check, retry verification, or revise the remaining plan.\n";
        else if (attentionCard.Category == PlanAttentionCategory.UncommittedChangesNeedReview)
            body += "\nSquadDash preserved the uncommitted files and did not commit, stash, or discard them. Review the listed changes before continuing the step.\n";
        else if (attentionCard.Category == PlanAttentionCategory.RepositoryStateNeedsReview)
            body += "\nSquadDash did not accept the step result or alter repository history. Resolve the recorded branch or commit-history mismatch before continuing.\n";
        else
            body += $"\nSquadDash does not have exact task-owned commit attribution. Review the repository changes, then explicitly mark {stepLabel} complete or continue working.\n";

        body += canonicalActions.Actions.Count switch
        {
            > 1 => "\nChoose an action.",
            1 => $"\nNext action: **{canonicalActions.Actions[0].Label}**.",
            _ => "\nSquadDash is already processing the preserved recovery state.",
        };

        var attachments = new List<InboxAttachment>
        {
            new()
            {
                Type = AttachmentType,
                Label = "View plan and dependencies",
                PlanGroupId = plan.Group.GroupId,
                PlanRevision = plan.Revision,
                Content = JsonSerializer.Serialize(plan, SnapshotOptions),
            }
        };
        if (attentionCard.Category == PlanAttentionCategory.HumanInputRequired &&
            humanActionGuideReference is not null)
        {
            attachments.Add(humanActionGuideReference);
        }

        return new InboxMessage
        {
            Id = BuildRecoveryMessageId(plan, taskId),
            Subject = $"{decisionPresentation?.Title ?? attentionCard.Title}: {plan.Group.GroupTitle}",
            From = "SquadDash",
            Timestamp = decisionPresentation?.RequestedAt ?? timestamp,
            Read = false,
            Priority = attentionCard.Category == PlanAttentionCategory.UncommittedChangesNeedReview
                ? "mid"
                : "critical",
            Body = body,
            Attachments = attachments,
            Actions = actions,
        };

        static string BuildReviewAnalysis(PlanHumanReviewEvidenceGroups groups)
        {
            var sections = new List<string>();
            if (groups.NeedsAttention.Count > 0)
                sections.Add("**Needs attention**\n" +
                             string.Join("\n", groups.NeedsAttention.Select(item => "- " + item)));
            if (groups.VerificationNotes.Count > 0)
                sections.Add("**Verification notes**\n" +
                             string.Join("\n", groups.VerificationNotes.Select(item => "- " + item)));
            if (groups.Confirmed.Count > 0)
                sections.Add($"**Confirmed**\n{groups.Confirmed.Count} review " +
                             (groups.Confirmed.Count == 1 ? "finding is" : "findings are") +
                             " available in supporting evidence.");
            return sections.Count == 0 ? string.Empty : "\n\n" + string.Join("\n\n", sections);
        }
    }

    /// <summary>
    /// Returns the one canonical, branch-aware action set used by the transcript, Inbox,
    /// and plan viewer. When the proposed branch is already active, the redundant proposed-
    /// branch action is omitted.
    /// </summary>
    internal static IReadOnlyList<DecomposePlanActionDefinition> BuildActionDefinitions(
        PendingDecomposePlan plan,
        string? activeBranch)
    {
        var group = plan.Group;
        var actions = new List<DecomposePlanActionDefinition>();
        if (!string.Equals(activeBranch, group.Branch, StringComparison.Ordinal))
        {
            actions.Add(new DecomposePlanActionDefinition(
                $"Execute in {group.Branch} Branch",
                "execute-new-branch",
                group.Branch,
                $"Let SquadDash prepare {group.Branch}, then start the dependency-aware loop. Workers cannot switch branches."));
        }
        actions.Add(new DecomposePlanActionDefinition(
            "Execute in Active Branch",
            "execute-active-branch",
            null,
            "Make the current branch the host-owned plan branch, then start the dependency-aware loop."));
        return actions;
    }

    internal static bool TryReadSnapshot(InboxAttachment attachment, out PendingDecomposePlan? plan)
    {
        plan = null;
        if (!string.Equals(attachment.Type, AttachmentType, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(attachment.Content))
            return false;

        try
        {
            var parsed = JsonSerializer.Deserialize<PendingDecomposePlan>(attachment.Content, SnapshotOptions);
            if (parsed is null ||
                !string.Equals(parsed.Group.GroupId, attachment.PlanGroupId, StringComparison.Ordinal) ||
                !string.Equals(parsed.Revision, attachment.PlanRevision, StringComparison.Ordinal))
                return false;
            plan = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            SquadDashTrace.Write(TraceCategory.Inbox,
                $"Decompose plan attachment snapshot could not be parsed: {ex.Message}");
            return false;
        }
    }

    private static InboxAction BuildInboxAction(
        PendingDecomposePlan plan,
        DecomposePlanActionDefinition action)
    {
        var decision = new DecomposeDecision(
            plan.Group.GroupId,
            plan.Revision,
            action.Action,
            action.Branch);
        return new InboxAction
        {
            Label = action.Label,
            RouteMode = ActionRouteMode,
            Prompt = "DECOMPOSE_DECISION_JSON:\n" + JsonSerializer.Serialize(decision, DecisionOptions),
            Hint = action.Hint,
        };
    }
}

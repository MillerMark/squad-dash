namespace SquadDash;

/// <summary>
/// Builds the protected planning context for a correction submitted from a human approval
/// boundary. The window supplies current state and only handles queue/presentation concerns.
/// </summary>
internal static class PlanReviewCorrectionPromptBuilder
{
    internal static string BuildContext(
        Plan plan,
        string taskId,
        IReadOnlyList<PlanHumanReviewChecklistItem> unapprovedItems,
        PlanApprovalGate? activityGate,
        ApprovalClickToken? approvalToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (unapprovedItems.Count == 0)
            throw new ArgumentException(
                "At least one unapproved review item is required.",
                nameof(unapprovedItems));

        var originatingGateIds = string.Join(", ", unapprovedItems
            .Select(item => item.GateId)
            .Distinct(StringComparer.Ordinal));
        var checklistText = string.Join("\n", unapprovedItems.Select(FormatUnapprovedReviewItem));
        return
            $"Plan ID: {plan.PlanId}\n" +
            $"Revision: {plan.Revision}\n" +
            $"Task ID: {taskId}\n\n" +
            "The user is responding at an existing human-review boundary. Address only the requested " +
            "unapproved verification items and keep the plan paused. The response may be discussion, a direct " +
            "correction, plan rework, or a bounded amendment; report the chosen outcome through the correlated " +
            "PLAN_REVIEW_RESPONSE_JSON contract supplied in the prompt. If the response instead proposes a " +
            "PLAN_REVISION_JSON because the user's correction changes the durable plan contract, that revision " +
            $"must reconcile every originating approval gate ({originatingGateIds}); it must not leave a submitted " +
            "rejected or unanswered item unchanged.\n\nUnapproved verification items:\n" + checklistText +
            (activityGate is not null && approvalToken is not null
                ? "\n\n" + PlanReviewResponseParser.BuildInstruction(
                    plan,
                    activityGate,
                    approvalToken,
                    taskId)
                : string.Empty);
    }

    private static string FormatUnapprovedReviewItem(PlanHumanReviewChecklistItem item)
    {
        var answer = item.IsExplicitNo ? "No" : "Unanswered";
        var note = PlanHumanReviewItemResponse.NormalizeNote(item.Note);
        var text =
            $"- Gate ID: {item.GateId}\n" +
            $"  Item ID: {item.ItemId}\n" +
            $"  Requirement ID: {item.RequirementId}\n" +
            $"  Candidate commit: {item.CandidateCommit}\n" +
            $"  Question: {item.Text}\n" +
            $"  Answer: {answer}";
        if (!string.IsNullOrWhiteSpace(note))
            text += "\n  User note: " + note;
        return text;
    }
}

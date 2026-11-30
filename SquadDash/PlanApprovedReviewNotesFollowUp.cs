using System;
using System.Linq;

namespace SquadDash;

internal static class PlanApprovedReviewNotesFollowUp
{
    internal const string SourceTag = "plan-approved-review-notes";

    internal static string BuildCompletionKey(Plan plan) =>
        $"{plan.PlanId}\u001f{plan.Revision}";

    internal static int CountNotedItems(Plan completedPlan) =>
        ResolveNotedItems(completedPlan).Length +
        PlanTaskReviewNotes.Resolve(completedPlan).Count +
        ResolveDeferredObservations(completedPlan).Length;

    internal static string BuildQueuedStatus(int noteCount, string? waitReason = null)
    {
        var countLabel = noteCount == 1 ? "1 approved note" : $"{noteCount} approved notes";
        var status = $"Post-completion review queued · Checking {countLabel} for follow-up tasks…";
        return string.IsNullOrWhiteSpace(waitReason)
            ? status
            : status + " " + waitReason.Trim();
    }

    internal static string? BuildPrompt(Plan completedPlan)
    {
        if (completedPlan.LifecycleStatus != PlanLifecycleStatus.Completed)
            return null;

        var notedItems = ResolveNotedItems(completedPlan);
        var taskNotes = PlanTaskReviewNotes.Resolve(completedPlan);
        var deferredObservations = ResolveDeferredObservations(completedPlan);
        if (notedItems.Length == 0 && taskNotes.Count == 0 && deferredObservations.Length == 0)
            return null;

        var notes = string.Join("\n", notedItems.Select(item =>
            "- Question: " + item.Text + "\n" +
            "  Answer: Yes\n" +
            "  User note: " + PlanHumanReviewItemResponse.NormalizeNote(item.Note)));
        var retained = string.Join("\n", taskNotes.Select(item =>
            "- Step: " + (item.Task.Title ?? item.Task.TaskId) + "\n" +
            "  Disposition: " + PlanTaskReviewNoteDisposition.DisplayName(item.Note.Disposition) + "\n" +
            "  User note: " + item.Note.Text));
        var observations = string.Join("\n", deferredObservations.Select(item =>
            "- Step: " + (item.Task.Title ?? item.Task.TaskId) + "\n" +
            "  Observation: " + item.Observation));

        return
            $"The plan \"{completedPlan.Title}\" ({completedPlan.PlanId}) is complete. " +
            "The user left durable notes while approving work or completing human review. Review them now and decide whether any immediate follow-up is warranted. " +
            "If no action is needed, say so briefly.\n\n" +
            "Approved review items with user notes:\n" +
            (notes.Length == 0 ? "- None" : notes) + "\n\n" +
            "Step-acceptance notes retained for follow-up:\n" +
            (retained.Length == 0 ? "- None" : retained) + "\n\n" +
            "Out-of-scope verification observations retained for follow-up:\n" +
            (observations.Length == 0 ? "- None" : observations);
    }

    private static PlanHumanReviewChecklistItem[] ResolveNotedItems(Plan completedPlan) =>
        PlanHumanReviewChecklist.Build(completedPlan, completedPlan.ApprovalGates)
            .Where(item => item.IsChecked && !string.IsNullOrWhiteSpace(item.Note))
            .ToArray();

    private static (PlanTask Task, string Observation)[] ResolveDeferredObservations(Plan plan) =>
        plan.Tasks
            .SelectMany(task => (task.VerificationHistory ?? [])
                .SelectMany(report => (report.OutOfScopeObservations ?? [])
                    .Where(observation => !string.IsNullOrWhiteSpace(observation))
                    .Select(observation => (Task: task, Observation: observation.Trim()))))
            .DistinctBy(item => (item.Task.TaskId, item.Observation))
            .ToArray();
}

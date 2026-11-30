namespace SquadDash;

internal static class PlanTaskReviewNoteDisposition
{
    internal const string AcceptedRisk = "accepted-risk";
    internal const string FollowUp = "follow-up";

    internal static string DisplayName(string value) => value switch
    {
        FollowUp => "Saved for follow-up",
        _ => "Accepted with note",
    };
}

internal static class PlanTaskReviewNotes
{
    internal static Plan Add(
        Plan plan,
        string taskId,
        string disposition,
        string? note,
        DateTimeOffset recordedAt)
    {
        var text = Normalize(note);
        if (text is null)
            return plan;

        var tasks = plan.Tasks.Select(task =>
        {
            if (!string.Equals(task.TaskId, taskId, StringComparison.Ordinal))
                return task;

            var existing = task.ReviewNotes ?? [];
            if (existing.Any(candidate =>
                    string.Equals(candidate.Disposition, disposition, StringComparison.Ordinal) &&
                    string.Equals(candidate.Text, text, StringComparison.Ordinal)))
                return task;
            return task with
            {
                ReviewNotes = existing.Append(new PlanTaskReviewNote(
                    Guid.NewGuid().ToString("N"),
                    disposition,
                    text,
                    recordedAt)).ToArray(),
            };
        }).ToArray();
        return plan with { Tasks = tasks };
    }

    internal static IReadOnlyList<(PlanTask Task, PlanTaskReviewNote Note)> Resolve(Plan plan) =>
        plan.Tasks
            .SelectMany(task => (task.ReviewNotes ?? []).Select(note => (Task: task, Note: note)))
            .OrderBy(item => item.Note.RecordedAt)
            .ToArray();

    internal static string? Normalize(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
            return null;
        var normalized = note.Trim();
        return normalized.Length <= 4000 ? normalized : normalized[..4000];
    }
}

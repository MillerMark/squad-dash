using System.Globalization;
using System.Text.Json;

namespace SquadDash;

internal sealed record PlanRevisionApprovalPresentation(
    bool OwnsInterruptedRecovery,
    string Title,
    string? Context,
    string? RecordedReason,
    string? Recommendation,
    string Status);

internal static class PlanRevisionApprovalPresentationBuilder
{
    internal static PlanRevisionApprovalPresentation Build(
        Plan current,
        PendingPlanRevisionProposal pending)
    {
        var ownsInterruptedRecovery =
            string.Equals(current.PlanId, pending.Payload.PlanId, StringComparison.Ordinal) &&
            string.Equals(current.Revision, pending.Payload.BaseRevision, StringComparison.Ordinal) &&
            PlanRecoveryControlPolicy.HasActionableInterruption(current);
        if (!ownsInterruptedRecovery)
        {
            return new PlanRevisionApprovalPresentation(
                false,
                "Plan Revision - Approval Required",
                null,
                null,
                null,
                "The current plan remains authoritative until you approve this revision.");
        }

        var interruptedTask = current.Tasks.FirstOrDefault(task => string.Equals(
            task.TaskId,
            current.InterruptionData?.InterruptedTaskId,
            StringComparison.Ordinal));
        var stepLabel = PlanRecoveryPresentationBuilder.FormatStepLabel(
            interruptedTask?.DisplayStepLabel,
            interruptedTask?.Title ?? "the interrupted step");
        var interruptedTitle = interruptedTask?.Title;
        var stepReference = string.IsNullOrWhiteSpace(interruptedTitle) ||
                            stepLabel.Contains(interruptedTitle, StringComparison.OrdinalIgnoreCase)
            ? stepLabel
            : $"{stepLabel} ({interruptedTitle})";
        var recordedReason = current.InterruptionData?.AttentionSummary ??
                             current.InterruptionData?.Reason ??
                             "Automatic work stopped before the step could be completed.";
        recordedReason = PlanRecoveryPresentationBuilder.HumanizePlanText(current, recordedReason);
        var savedDate = pending.CreatedAt.ToString("MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);

        return new PlanRevisionApprovalPresentation(
            true,
            "Plan stopped - saved revision ready",
            $"Automatic work stopped at {stepReference}. Existing work and the current plan are preserved.",
            recordedReason,
            $"This proposal was saved on {savedDate} for the current plan revision. Recommended: review the " +
            "proposed plan, then approve it to apply these changes and continue from the interruption. If the " +
            "proposal no longer matches your intent, revise it or keep the current plan instead.",
            "The saved proposal has not changed the plan. Approving it will apply the revision and continue from the preserved interruption.");
    }
}

internal static class PlanRevisionTranscriptPresentation
{
    private static readonly JsonSerializerOptions JsonOptions = new();

    internal static string BuildNoChanges(int preservedLockedTaskCount) =>
        preservedLockedTaskCount > 0
            ? $"No changes found in the plan revision. Preserved {preservedLockedTaskCount} completed or active " +
              (preservedLockedTaskCount == 1 ? "task." : "tasks.")
            : "No changes found in the plan revision.";

    /// <summary>
    /// Describes an accepted revision from the two authoritative plan definitions and the
    /// explicit reopen set. This is deliberately a structural diff: no model call or prose
    /// inference is involved.
    /// </summary>
    internal static string BuildApplied(
        Plan before,
        Plan after,
        IReadOnlySet<string> reopenedTaskIds)
    {
        var beforeGroup = PendingDecomposePlanAdapter.FromPlan(before).Group;
        var afterGroup = PendingDecomposePlanAdapter.FromPlan(after).Group;
        var beforeTasks = beforeGroup.Tasks.ToDictionary(task => task.Id, StringComparer.Ordinal);
        var afterTasks = afterGroup.Tasks.ToDictionary(task => task.Id, StringComparer.Ordinal);
        var commonTaskIds = beforeTasks.Keys.Intersect(afterTasks.Keys, StringComparer.Ordinal).ToArray();
        var changedTaskIds = commonTaskIds
            .Where(taskId => !Same(beforeTasks[taskId], afterTasks[taskId]))
            .ToHashSet(StringComparer.Ordinal);

        var sentences = new List<string>
        {
            $"✅ Plan revision {after.RevisionNumber} approved.",
        };
        var preservedCompleteIds = before.Tasks
            .Where(task =>
                task.Status == PlanTaskStatus.Complete &&
                !reopenedTaskIds.Contains(task.TaskId) &&
                after.Tasks.Any(candidate =>
                    string.Equals(candidate.TaskId, task.TaskId, StringComparison.Ordinal) &&
                    candidate.Status == PlanTaskStatus.Complete))
            .Select(task => task.TaskId)
            .ToArray();
        if (preservedCompleteIds.Length > 0)
        {
            sentences.Add(
                $"{FormatSteps(after, preservedCompleteIds)} " +
                (preservedCompleteIds.Length == 1 ? "remains" : "remain") +
                " complete.");
        }

        var clauses = new List<string>();
        var reopenedChangedIds = changedTaskIds
            .Where(reopenedTaskIds.Contains)
            .ToHashSet(StringComparer.Ordinal);
        AddTaskClause(
            clauses,
            after,
            reopenedChangedIds,
            "was reopened because its requirements changed",
            "were reopened because their requirements changed");

        var reopenedUnchangedIds = reopenedTaskIds
            .Where(taskId => afterTasks.ContainsKey(taskId) && !changedTaskIds.Contains(taskId))
            .ToHashSet(StringComparer.Ordinal);
        AddTaskClause(
            clauses,
            after,
            reopenedUnchangedIds,
            "was reopened",
            "were reopened");

        var updatedIds = changedTaskIds
            .Where(taskId => !reopenedTaskIds.Contains(taskId))
            .ToHashSet(StringComparer.Ordinal);
        AddTaskClause(clauses, after, updatedIds, "was updated", "were updated");

        var addedIds = afterTasks.Keys
            .Except(beforeTasks.Keys, StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        AddTaskClause(clauses, after, addedIds, "was added", "were added");

        var removedIds = beforeTasks.Keys
            .Except(afterTasks.Keys, StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        AddTaskClause(clauses, before, removedIds, "was removed", "were removed");

        if (!string.Equals(beforeGroup.GroupTitle, afterGroup.GroupTitle, StringComparison.Ordinal) ||
            !string.Equals(beforeGroup.Branch, afterGroup.Branch, StringComparison.Ordinal) ||
            !string.Equals(beforeGroup.Summary, afterGroup.Summary, StringComparison.Ordinal))
        {
            clauses.Add("The plan details were updated");
        }

        AddDefinitionClause(
            clauses,
            CountChangedDefinitions(
                beforeGroup.ApprovalGates ?? [],
                afterGroup.ApprovalGates ?? [],
                gate => gate.GateId),
            "approval checkpoint");
        AddDefinitionClause(
            clauses,
            CountChangedDefinitions(
                beforeGroup.Validations ?? [],
                afterGroup.Validations ?? [],
                validation => validation.ValidationId),
            "validation checkpoint");

        if (clauses.Count == 0)
            clauses.Add("The approved plan definition was updated");
        sentences.Add(string.Join("; ", clauses) + ".");
        return string.Join(" ", sentences);
    }

    internal static string BuildExecutionResumed(Plan plan, string? taskId)
    {
        var taskIndex = plan.Tasks.ToList().FindIndex(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        if (taskIndex < 0)
            return "↩ Revision approved. Execution resumed.";

        var task = plan.Tasks[taskIndex];
        var step = PlanRecoveryPresentationBuilder.FormatStepLabel(
            task.DisplayStepLabel ?? (taskIndex + 1).ToString(CultureInfo.InvariantCulture),
            task.Title ?? task.Description);
        return $"↩ Execution resumed at {step}.";
    }

    private static void AddTaskClause(
        ICollection<string> clauses,
        Plan plan,
        IReadOnlySet<string> taskIds,
        string singularPredicate,
        string pluralPredicate)
    {
        if (taskIds.Count == 0) return;
        clauses.Add($"{FormatSteps(plan, taskIds)} " +
                    (taskIds.Count == 1 ? singularPredicate : pluralPredicate));
    }

    private static void AddDefinitionClause(
        ICollection<string> clauses,
        int count,
        string singularNoun)
    {
        if (count == 1)
            clauses.Add($"One {singularNoun} was updated");
        else if (count > 1)
            clauses.Add($"{count} {singularNoun}s were updated");
    }

    private static int CountChangedDefinitions<T>(
        IReadOnlyList<T> before,
        IReadOnlyList<T> after,
        Func<T, string> getId)
    {
        var beforeById = before.ToDictionary(getId, StringComparer.Ordinal);
        var afterById = after.ToDictionary(getId, StringComparer.Ordinal);
        return beforeById.Keys.Union(afterById.Keys, StringComparer.Ordinal).Count(id =>
            !beforeById.TryGetValue(id, out var left) ||
            !afterById.TryGetValue(id, out var right) ||
            !Same(left, right));
    }

    private static string FormatSteps(Plan plan, IEnumerable<string> taskIds)
    {
        var selectedIds = taskIds.ToHashSet(StringComparer.Ordinal);
        var labels = plan.Tasks
            .Select((task, index) => new
            {
                task.TaskId,
                Label = string.IsNullOrWhiteSpace(task.DisplayStepLabel)
                    ? (index + 1).ToString(CultureInfo.InvariantCulture)
                    : task.DisplayStepLabel.Trim(),
            })
            .Where(step => selectedIds.Contains(step.TaskId))
            .Select(step => step.Label)
            .ToArray();
        if (labels.Length == 1)
            return $"Step {labels[0]}";

        var numericLabels = new int[labels.Length];
        var canUseRanges = labels.Select((label, index) =>
                int.TryParse(label, NumberStyles.None, CultureInfo.InvariantCulture, out numericLabels[index]) &&
                string.Equals(
                    numericLabels[index].ToString(CultureInfo.InvariantCulture),
                    label,
                    StringComparison.Ordinal))
            .All(parsed => parsed);
        if (!canUseRanges)
            return "Steps " + FormatEnglishList(labels);

        var ranges = new List<string>();
        for (var startIndex = 0; startIndex < numericLabels.Length;)
        {
            var endIndex = startIndex;
            while (endIndex + 1 < numericLabels.Length &&
                   numericLabels[endIndex + 1] == numericLabels[endIndex] + 1)
            {
                endIndex++;
            }

            ranges.Add(endIndex == startIndex
                ? numericLabels[startIndex].ToString(CultureInfo.InvariantCulture)
                : $"{numericLabels[startIndex].ToString(CultureInfo.InvariantCulture)}–" +
                  numericLabels[endIndex].ToString(CultureInfo.InvariantCulture));
            startIndex = endIndex + 1;
        }

        return "Steps " + FormatEnglishList(ranges);
    }

    private static string FormatEnglishList(IReadOnlyList<string> items) => items.Count switch
    {
        0 => string.Empty,
        1 => items[0],
        2 => $"{items[0]} and {items[1]}",
        _ => string.Join(", ", items.Take(items.Count - 1)) + $", and {items[^1]}",
    };

    private static bool Same<T>(T left, T right) =>
        string.Equals(
            JsonSerializer.Serialize(left, JsonOptions),
            JsonSerializer.Serialize(right, JsonOptions),
            StringComparison.Ordinal);
}

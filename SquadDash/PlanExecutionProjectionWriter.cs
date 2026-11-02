using System.IO;
using System.Text;

namespace SquadDash;

/// <summary>
/// Writes an inspectable Markdown projection of one plan.  The durable Plan JSON remains the
/// authority; this file is regenerated atomically and is never merged back into plan state.
/// </summary>
internal static class PlanExecutionProjectionWriter
{
    internal static string Write(string workspaceStateDirectory, Plan plan)
    {
        // Execution projections are mutable host-owned context. Keep them outside the Git
        // worktree so regenerating one can never dirty or block the plan it describes.
        var directory = Path.Combine(workspaceStateDirectory, "plan-execution-context");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{plan.PlanId}.execution.md");
        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, Build(plan));
        File.Move(tempPath, path, overwrite: true);
        return path;
    }

    internal static string Build(Plan plan)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"# {plan.Title}");
        builder.AppendLine();
        builder.AppendLine($"> Generated execution projection for `{plan.PlanId}` revision `{plan.Revision}`. Do not edit.");
        builder.AppendLine();
        builder.AppendLine("## Guiding intent");
        builder.AppendLine();
        builder.AppendLine(plan.Summary);
        builder.AppendLine();
        builder.AppendLine("## Tasks and accepted handoffs");
        foreach (var task in plan.Tasks)
        {
            builder.AppendLine();
            builder.AppendLine($"### {task.Title ?? task.TaskId}");
            builder.AppendLine();
            builder.AppendLine($"- ID: `{task.TaskId}`");
            builder.AppendLine($"- Status: `{task.Status}`");
            if (task.DependsOn.Count > 0)
                builder.AppendLine($"- Depends on: {string.Join(", ", task.DependsOn.Select(id => $"`{id}`"))}");
            builder.AppendLine($"- Contract: {task.Description}");
            if (task.ContractExamples is { Count: > 0 })
            {
                builder.AppendLine("- Normative examples:");
                foreach (var example in task.ContractExamples)
                {
                    builder.AppendLine($"  - {example.Title} (`{example.ExampleId}`)");
                    AppendExampleValue(builder, "Input", example.Input, example.Language);
                    AppendExampleValue(builder, "Expected behavior", example.ExpectedBehavior, example.Language);
                }
            }
            if (task.Handoff is { } handoff)
            {
                if (string.Equals(handoff.CompletionKind, DecomposeStepCompletionKind.VerifiedNoOp, StringComparison.Ordinal))
                    builder.AppendLine($"- Handoff: already satisfied at `{handoff.EvaluatedCommit}`");
                else if (!string.IsNullOrWhiteSpace(handoff.Commit))
                    builder.AppendLine($"- Handoff commit: `{handoff.Commit}`");
                builder.AppendLine($"- Handoff: {handoff.Summary}");
                if (handoff.ChangedFiles.Count > 0)
                    builder.AppendLine($"- Changed files: {string.Join(", ", handoff.ChangedFiles.Select(file => $"`{file}`"))}");
                if (handoff.DeferredWork is { Count: > 0 })
                {
                    foreach (var deferred in handoff.DeferredWork)
                        builder.AppendLine(
                            $"- Deferred ownership: {deferred.Requirement} → {string.Join(", ", deferred.OwnerTaskIds.Select(id => $"`{id}`"))} ({deferred.Reason})");
                }
            }
            if (task.VerificationHistory is { Count: > 0 })
            {
                var latest = task.VerificationHistory[^1];
                builder.AppendLine($"- Latest verification: `{latest.Verdict}` — {latest.Summary}");
            }
            if (task.AttemptHistory is { Count: > 0 })
            {
                builder.AppendLine("- Preserved current-task attempts:");
                foreach (var attempt in task.AttemptHistory)
                {
                    var commit = string.IsNullOrWhiteSpace(attempt.Commit)
                        ? string.Empty
                        : $" at `{attempt.Commit}`";
                    var summary = !string.IsNullOrWhiteSpace(attempt.Summary)
                        ? attempt.Summary
                        : !string.IsNullOrWhiteSpace(attempt.Note)
                            ? attempt.Note
                            : attempt.Status;
                    builder.AppendLine($"  - `{attempt.Disposition}`{commit}: {summary}");
                    foreach (var item in attempt.CompletedWork ?? [])
                        builder.AppendLine($"    - Completed: {item}");
                }
            }
            if (!string.IsNullOrWhiteSpace(task.ResumeInstructions))
                builder.AppendLine($"- Remaining-work focus: {task.ResumeInstructions}");
        }
        return builder.ToString();
    }

    private static void AppendExampleValue(
        StringBuilder builder,
        string label,
        string value,
        string? language)
    {
        builder.AppendLine($"    - {label}:");
        var longestRun = 0;
        var currentRun = 0;
        foreach (var character in value)
        {
            currentRun = character == '`' ? currentRun + 1 : 0;
            longestRun = Math.Max(longestRun, currentRun);
        }
        var fence = new string('`', Math.Max(3, longestRun + 1));
        var safeLanguage = string.IsNullOrWhiteSpace(language) ||
                           language.Any(character => !char.IsLetterOrDigit(character) &&
                                                     character is not ('#' or '+' or '-' or '.'))
            ? string.Empty
            : language.Trim();
        builder.AppendLine("      " + fence + safeLanguage);
        foreach (var line in value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
            builder.AppendLine("      " + line);
        builder.AppendLine("      " + fence);
    }
}

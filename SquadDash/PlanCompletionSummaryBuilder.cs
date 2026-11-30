using System.Text;

namespace SquadDash;

internal static class PlanCompletionSummaryBuilder
{
    internal static InboxMessage Build(Plan plan)
    {
        var completedAt = plan.Timestamps.CompletedAt ?? DateTimeOffset.UtcNow;
        var anomalyCount = plan.Tasks.Sum(task => task.ExecutionAnomalies?.Count ?? 0);
        return new InboxMessage
        {
            Id = $"plan-completion-{plan.PlanId}-{plan.Revision}",
            Subject = $"Plan completed: {plan.Title}",
            From = "SquadDash Plans",
            Timestamp = completedAt,
            Priority = anomalyCount > 0 ? "normal" : "low",
            Body = BuildBody(plan),
            Attachments =
            [
                new InboxAttachment
                {
                    Type = "decompose-plan",
                    Label = "View completed plan",
                    PlanGroupId = plan.PlanId,
                    PlanRevision = plan.Revision,
                },
            ],
        };
    }

    internal static string BuildBody(Plan plan)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"# {plan.Title}");
        builder.AppendLine();
        builder.AppendLine("The plan completed successfully. This summary is assembled from durable task handoffs, " +
                           "independent verification reports, validation evidence, rework history, and human approvals.");
        var reviewNotes = PlanTaskReviewNotes.Resolve(plan);
        var deferredObservations = plan.Tasks
            .SelectMany(task => (task.VerificationHistory ?? [])
                .SelectMany(report => (report.OutOfScopeObservations ?? [])
                    .Select(observation => (Task: task, Observation: observation))))
            .Where(item => !string.IsNullOrWhiteSpace(item.Observation))
            .DistinctBy(item => (item.Task.TaskId, item.Observation), EqualityComparer<(string, string)>.Default)
            .ToArray();
        var verificationRounds = plan.Tasks.Sum(task => task.VerificationHistory?.Count ?? 0);
        builder.AppendLine();
        builder.AppendLine("## Executive summary");
        builder.AppendLine($"- Completed tasks: **{plan.Tasks.Count(task => task.Status == PlanTaskStatus.Complete)} of {plan.Tasks.Count}**");
        builder.AppendLine($"- Independent verification rounds: **{verificationRounds}**");
        builder.AppendLine($"- Execution warnings: **{plan.Tasks.Sum(task => task.ExecutionAnomalies?.Count ?? 0)}**");
        builder.AppendLine($"- Notes and deferred observations retained for follow-up: **{reviewNotes.Count + deferredObservations.Length}**");

        if (reviewNotes.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## Follow-up notes");
            foreach (var (task, note) in reviewNotes)
            {
                builder.AppendLine($"- **{task.Title ?? task.TaskId}** — {PlanTaskReviewNoteDisposition.DisplayName(note.Disposition)}");
                builder.AppendLine($"  - {note.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\n  - ", StringComparison.Ordinal)}");
            }
        }
        if (deferredObservations.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## Deferred verification observations");
            foreach (var (task, observation) in deferredObservations)
                builder.AppendLine($"- **{task.Title ?? task.TaskId}** — {observation}");
        }

        builder.AppendLine();
        builder.AppendLine(":::detail Technical details");
        builder.AppendLine();
        builder.AppendLine("## Timeline");
        AddTime(builder, "Created", plan.Timestamps.CreatedAt);
        AddTime(builder, "Started", plan.Timestamps.StartedAt);
        AddTime(builder, "Completed", plan.Timestamps.CompletedAt);

        builder.AppendLine();
        builder.AppendLine("## Tasks");
        foreach (var task in plan.Tasks)
        {
            builder.AppendLine();
            builder.AppendLine($"### {task.Title ?? task.TaskId}");
            builder.AppendLine($"- Status: **{task.Status}**");
            if (!string.IsNullOrWhiteSpace(task.Commit)) builder.AppendLine($"- Commit: `{task.Commit}`");
            if (string.Equals(task.CompletionKind, DecomposeStepCompletionKind.VerifiedNoOp, StringComparison.Ordinal))
                builder.AppendLine($"- Completion: **Already satisfied** at `{task.EvaluatedCommit}` (independently verified)");
            if (task.CompletedAt is { } completedAt) AddTime(builder, "Completed", completedAt);
            if (task.Handoff is { } handoff)
            {
                builder.AppendLine("- Completed work:");
                foreach (var item in handoff.CompletedWork is { Count: > 0 }
                             ? handoff.CompletedWork
                             : [handoff.Summary])
                    builder.AppendLine($"  - {item}");
                if (handoff.ChangedFiles.Count > 0)
                {
                    builder.AppendLine("- Files changed:");
                    foreach (var file in handoff.ChangedFiles) builder.AppendLine($"  - `{file}`");
                }
                if (!string.IsNullOrWhiteSpace(handoff.Verification?.Summary))
                    builder.AppendLine($"- Verification: {handoff.Verification.Summary}");
                if (handoff.DeferredWork is { Count: > 0 })
                {
                    builder.AppendLine("- Declared downstream ownership:");
                    foreach (var deferred in handoff.DeferredWork)
                        builder.AppendLine(
                            $"  - {deferred.Requirement} → {string.Join(", ", deferred.OwnerTaskIds.Select(id => $"`{id}`"))} ({deferred.Reason})");
                }
            }
            else if (!string.IsNullOrWhiteSpace(task.CompletionSummary))
            {
                builder.AppendLine("- Completed work:");
                foreach (var item in task.CompletionSummaryItems is { Count: > 0 }
                             ? task.CompletionSummaryItems
                             : [task.CompletionSummary])
                    builder.AppendLine($"  - {item}");
            }

            if (task.ExecutionAnomalies is { Count: > 0 })
            {
                builder.AppendLine("- Execution warnings:");
                foreach (var anomaly in task.ExecutionAnomalies)
                {
                    builder.AppendLine($"  - **{anomaly.Kind}** — {anomaly.Summary}");
                    foreach (var commit in anomaly.Commits ?? [])
                        builder.AppendLine($"    - Commit: `{commit.Commit}` — {commit.Reason}");
                }
            }

            if (task.VerificationHistory is { Count: > 0 })
            {
                builder.AppendLine("- Independent verification:");
                foreach (var report in task.VerificationHistory)
                {
                    builder.AppendLine($"  - **{report.Verdict}** — {report.Summary}");
                    foreach (var discrepancy in report.MissingOrOverstatedWork)
                        builder.AppendLine($"    - Missing or overstated: {discrepancy}");
                    foreach (var observation in report.OutOfScopeObservations ?? [])
                        builder.AppendLine($"    - Deferred observation: {observation}");
                }
            }
            var requestedReworks = task.AttemptHistory?.Count(attempt =>
                string.Equals(attempt.Disposition, "changes-requested", StringComparison.OrdinalIgnoreCase)) ?? 0;
            if (requestedReworks > 0)
                builder.AppendLine($"- Human-requested rework attempts: {requestedReworks}");
        }

        if (plan.Validations is { Count: > 0 })
        {
            builder.AppendLine();
            builder.AppendLine("## Contract validations");
            foreach (var validation in plan.Validations)
            {
                builder.AppendLine($"- **{validation.Title}** — {validation.Status}: {validation.Summary ?? validation.Description}");
                if (validation.CompletedAt is { } completedAt) AddTime(builder, "Validated", completedAt);
                if (!string.IsNullOrWhiteSpace(validation.ValidatedCommit))
                    builder.AppendLine($"  - Evaluated commit: `{validation.ValidatedCommit}`");
            }
        }

        if (plan.ApprovalGates.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## Human approvals");
            foreach (var gate in plan.ApprovalGates)
            {
                builder.AppendLine($"- **{gate.Status}** — {gate.Message}");
                if (!string.IsNullOrWhiteSpace(gate.ResolvedBy)) builder.AppendLine($"  - Approved by: {gate.ResolvedBy}");
                if (gate.ResolvedAt is { } resolvedAt) AddTime(builder, "Resolved", resolvedAt);
                if (!string.IsNullOrWhiteSpace(gate.ResolutionNote)) builder.AppendLine($"  - Note: {gate.ResolutionNote}");
                foreach (var evidence in gate.ProofEvidence ?? [])
                {
                    builder.AppendLine($"  - Human proof `{evidence.RequirementId}` ({evidence.ProofType}): {evidence.Summary}");
                    foreach (var artifact in evidence.Artifacts ?? [])
                        builder.AppendLine($"    - Artifact: `{artifact}`");
                }
            }
        }

        builder.AppendLine(":::");

        return builder.ToString().TrimEnd();
    }

    private static void AddTime(StringBuilder builder, string label, DateTimeOffset? timestamp)
    {
        if (timestamp is null) return;
        builder.AppendLine($"- {label}: {InboxRelativeTimePresenter.Encode(timestamp.Value)}");
    }
}

using System.Text;
using System.Text.Json;
using System.IO;

namespace SquadDash;

/// <summary>
/// Appends the exact host-generated task context, candidate handoff, verification assignment, verdict,
/// and bounded rework instructions to an inspectable plan-only journal outside the Git worktree.
/// The durable Plan remains authoritative; this is diagnostic presentation data.
/// </summary>
internal static class PlanExecutionJournal
{
    private static readonly object WriteGate = new();

    internal static string Append(
        string workspaceStateDirectory,
        string planId,
        string taskId,
        string phase,
        string content,
        DateTimeOffset? timestamp = null)
    {
        var directory = Path.Combine(workspaceStateDirectory, "plan-execution-context");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{planId}.journal.md");
        lock (WriteGate)
        {
            var builder = new StringBuilder();
            if (!File.Exists(path))
            {
                builder.AppendLine($"# Plan execution journal — {planId}");
                builder.AppendLine();
                builder.AppendLine("> Host-generated diagnostic record. Durable plan JSON remains authoritative.");
                builder.AppendLine();
            }
            builder.AppendLine($"## {(timestamp ?? DateTimeOffset.UtcNow):O} · {taskId} · {phase}");
            builder.AppendLine();
            builder.AppendLine("```text");
            builder.AppendLine(content.Replace("```", "` ` `", StringComparison.Ordinal));
            builder.AppendLine("```");
            builder.AppendLine();
            File.AppendAllText(path, builder.ToString(), Encoding.UTF8);
        }
        return path;
    }

    internal static string Serialize(object value) =>
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>
    /// Imports the exact host-recorded candidate from a legacy execution journal when an older
    /// PlanTaskHandoff predates durable proof evidence. Callers must validate the recovered
    /// candidate against the current plan contract before promoting it into authoritative state.
    /// </summary>
    internal static bool TryReadLatestCandidate(
        string workspaceStateDirectory,
        string planId,
        string taskId,
        string revision,
        string candidateCommit,
        out DecomposeStepResult? candidate)
    {
        candidate = null;
        var path = Path.Combine(workspaceStateDirectory, "plan-execution-context", $"{planId}.journal.md");
        if (!File.Exists(path)) return false;

        var lines = File.ReadAllLines(path);
        for (var index = lines.Length - 1; index >= 0; index--)
        {
            var heading = lines[index];
            if (!heading.StartsWith("## ", StringComparison.Ordinal) ||
                !heading.EndsWith($" · {taskId} · candidate-handoff-returned", StringComparison.Ordinal))
                continue;

            var fence = Array.FindIndex(lines, index + 1, line =>
                string.Equals(line, "```text", StringComparison.Ordinal));
            if (fence < 0) continue;
            var end = Array.FindIndex(lines, fence + 1, line =>
                string.Equals(line, "```", StringComparison.Ordinal));
            if (end < 0) continue;

            try
            {
                var content = string.Join(Environment.NewLine, lines[(fence + 1)..end]);
                using var document = JsonDocument.Parse(content);
                if (!document.RootElement.TryGetProperty("Candidate", out var element))
                    continue;
                var recovered = element.Deserialize<DecomposeStepResult>();
                if (recovered is null ||
                    !string.Equals(recovered.GroupId, planId, StringComparison.Ordinal) ||
                    !string.Equals(recovered.TaskId, taskId, StringComparison.Ordinal) ||
                    !string.Equals(recovered.Revision, revision, StringComparison.Ordinal) ||
                    !RecoveryCommitValidator.CommitIdentifiersMatch(
                        recovered.VerificationTargetCommit,
                        candidateCommit))
                    continue;

                candidate = recovered;
                return true;
            }
            catch (JsonException)
            {
                // A malformed diagnostic entry is ignored; an older exact entry may still exist.
            }
        }

        return false;
    }
}

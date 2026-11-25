namespace SquadDash;

internal sealed record PlanRecoveryBaselineCandidate(string Commit, string Source);

/// <summary>
/// Resolves the trustworthy Git boundary for plan recovery and accepted-review completion.
/// Durable plan evidence is preferred; repository history is used only to resolve an already
/// recorded commit, never to guess that the current HEAD belongs to a task.
/// </summary>
internal sealed class PlanRecoveryBaselineResolver(
    Func<string, string, Task<string>> runGitAsync)
{
    internal async Task<string> ResolveAsync(
        string workspace,
        Plan durable,
        string? taskId = null)
    {
        var recorded = SelectRecordedCandidate(durable, taskId);
        var baselineCandidate = recorded?.Commit;
        if (recorded is not null)
        {
            SquadDashTrace.Write(
                "PlanRecovery",
                $"Using recorded recovery baseline plan={durable.PlanId} task={taskId ?? "none"} " +
                $"source={recorded.Source} baseline={recorded.Commit}.");
        }

        if (string.IsNullOrWhiteSpace(baselineCandidate) &&
            !string.IsNullOrWhiteSpace(taskId) &&
            PlanVerificationRecoveryPolicy.TryGetAtomicCandidateCommit(
                durable,
                taskId,
                out var atomicCandidateCommit))
        {
            var resolvedCandidate = (await runGitAsync(
                workspace,
                $"rev-parse --verify \"{atomicCandidateCommit}^{{commit}}\"")).Trim();
            var head = (await runGitAsync(workspace, "rev-parse HEAD")).Trim();
            await runGitAsync(
                workspace,
                $"merge-base --is-ancestor \"{resolvedCandidate}\" \"{head}\"");
            baselineCandidate = (await runGitAsync(
                workspace,
                $"rev-parse --verify \"{resolvedCandidate}^\"")).Trim();
            SquadDashTrace.Write(
                "PlanRecovery",
                $"Recovered task baseline from host-validated atomic candidate plan={durable.PlanId} " +
                $"task={taskId} candidate={resolvedCandidate} baseline={baselineCandidate}.");
        }

        if (string.IsNullOrWhiteSpace(baselineCandidate))
        {
            var history = (await runGitAsync(workspace, "rev-list HEAD"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            baselineCandidate = RecoveryCommitValidator.FindNewestRecordedCommit(
                history,
                durable.Tasks
                    .Where(task => task.Status == PlanTaskStatus.Complete)
                    .Select(task => task.Commit));
        }

        if (string.IsNullOrWhiteSpace(baselineCandidate))
            throw new InvalidOperationException(
                "SquadDash does not have a reliable commit from before this task began. Replan the remaining work instead of guessing.");

        return (await runGitAsync(
            workspace,
            $"rev-parse --verify \"{baselineCandidate}^{{commit}}\"")).Trim();
    }

    internal static PlanRecoveryBaselineCandidate? SelectRecordedCandidate(
        Plan durable,
        string? taskId)
    {
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var handoffBaseline = durable.Tasks.FirstOrDefault(task => string.Equals(
                    task.TaskId,
                    taskId,
                    StringComparison.Ordinal))?
                .Handoff?
                .BaselineCommit;
            if (IsSafeCommitIdentifier(handoffBaseline))
                return new PlanRecoveryBaselineCandidate(
                    handoffBaseline!.Trim(),
                    "task-handoff");
        }

        var taskEvidence = durable.InterruptionData?.TaskCommitEvidence;
        var taskEvidenceBaseline = taskEvidence?.BaselineCommit;
        if (IsSafeCommitIdentifier(taskEvidenceBaseline) &&
            (string.IsNullOrWhiteSpace(taskId) ||
             string.Equals(taskEvidence?.TaskId, taskId, StringComparison.Ordinal)))
            return new PlanRecoveryBaselineCandidate(
                taskEvidenceBaseline!.Trim(),
                "interruption-task-evidence");

        var lastCommit = durable.InterruptionData?.LastCommit;
        if (IsSafeCommitIdentifier(lastCommit))
            return new PlanRecoveryBaselineCandidate(lastCommit!.Trim(), "interruption-last-commit");

        if (IsSafeCommitIdentifier(durable.ExecutionBaselineCommit))
            return new PlanRecoveryBaselineCandidate(
                durable.ExecutionBaselineCommit!.Trim(),
                "plan-execution-baseline");

        return null;
    }

    private static bool IsSafeCommitIdentifier(string? value)
    {
        var candidate = value?.Trim();
        return candidate is { Length: >= 7 and <= 64 } && candidate.All(Uri.IsHexDigit);
    }
}

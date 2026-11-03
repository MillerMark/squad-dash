using System.IO;

namespace SquadDash;

/// <summary>
/// Concrete desktop-host effects for plan execution. Durable transition decisions remain in
/// <see cref="PlanStateMachine"/>; this adapter translates an admitted effect into conversation,
/// transcript, and loop-host operations without placing that orchestration in MainWindow.
/// </summary>
internal sealed class PlanExecutionWpfHost
{
    private readonly PlanExecutionWpfHostPorts _ports;

    internal PlanExecutionWpfHost(PlanExecutionWpfHostPorts ports) => _ports = ports;

    internal async Task<PlanRuntimeDecision> BeginRecoveredVerificationReworkAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        var squadFolderPath = _ports.GetSquadFolderPath();
        if (string.IsNullOrWhiteSpace(squadFolderPath))
            throw new InvalidOperationException("No workspace is active.");

        var taskId = effect.Context?.TaskId
            ?? throw new InvalidOperationException(
                "The recovered verification rework lost its task identity.");
        var task = plan.Tasks.Single(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var report = task.VerificationHistory?.LastOrDefault()
            ?? throw new InvalidOperationException(
                "The recovered verification rework lost its saved verdict.");
        if (task.Status != PlanTaskStatus.Reworking ||
            !string.Equals(
                report.Verdict,
                PlanTaskVerificationVerdict.ReworkRequired,
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The recovered verification effect no longer owns a rework task.");

        var instructions = report.ReworkInstructions.Count > 0
            ? string.Join("\n", report.ReworkInstructions.Select(item => "- " + item))
            : string.Join("\n", report.MissingOrOverstatedWork.Select(item => "- " + item));
        var previousExecution = _ports.GetActiveExecution();
        var execution = new ActiveLoopExecutionState(
            Path.Combine(squadFolderPath, "loop-executing-plan.md"),
            plan.PlanId,
            plan.PlanId,
            plan.Revision,
            PreviousPlanExecutionAttempts: previousExecution?.PreviousPlanExecutionAttempts,
            LastCompletedIteration: plan.InterruptionData?.LoopIteration ?? 0,
            TaskBaselineCommit: task.Handoff?.BaselineCommit,
            VerificationReworkCount:
                PlanTaskVerificationRecoveryPolicy.CountCompletedAutomaticReworks(task),
            VerificationReworkInstructions: instructions);

        _ports.SetActiveExecution(execution);
        _ports.PublishSystemEntry(
            $"Verification found one bounded correction in \"{task.Title ?? taskId}\". " +
            "SquadDash recovered the existing verdict and is continuing only that rework.\n\n" +
            instructions);
        if (!await _ports.StartLoopAsync(
                plan.PlanId,
                execution.LastCompletedIteration,
                plan.Revision))
        {
            _ports.SetActiveExecution(previousExecution);
            throw new InvalidOperationException(
                $"SquadDash could not start the recovered rework for {taskId}.");
        }

        return new PlanRuntimeDecision(
            _ports.LoadPlan(plan.PlanId) ?? plan,
            [],
            Applied: true);
    }

    internal Task<PlanRuntimeDecision> RetractRecoveredVerificationRelayAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        var taskId = effect.Context?.TaskId
            ?? throw new InvalidOperationException(
                "The recovered verification relay cleanup lost its task identity.");
        var task = plan.Tasks.Single(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var report = task.VerificationHistory?.LastOrDefault()
            ?? throw new InvalidOperationException(
                "The recovered verification relay cleanup lost its saved verdict.");

        _ports.RemoveRecoveredVerificationRelays(
            plan.PlanId,
            taskId,
            plan.Revision,
            report.EvaluatedCommit);
        return Task.FromResult(new PlanRuntimeDecision(plan, [], Applied: true));
    }

    /// <summary>
    /// Reconciles host-owned queue presentation when the durable engine reaches an approval
    /// boundary. Result-envelope repairs no longer have an execution owner, and late generic
    /// subagent relays are obsolete once the matching review report is durable.
    /// </summary>
    internal int ReconcileApprovalQueue(Plan plan)
    {
        var removed = _ports.RemoveQueueByTagAndPlanScope(
            PlanRepairReplayPolicy.TaskResultRepairSourceTag,
            plan.PlanId);
        var reviewTaskIds = plan.ApprovalGates
            .Where(gate => gate.Status == PlanGateStatus.AwaitingApproval)
            .SelectMany(gate => gate.AfterTaskIds)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var relayIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var taskId in reviewTaskIds)
        {
            var task = plan.Tasks.FirstOrDefault(candidate =>
                string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
            var evaluatedCommit = task?.VerificationHistory?.LastOrDefault()?.EvaluatedCommit;
            if (string.IsNullOrWhiteSpace(evaluatedCommit))
                continue;

            foreach (var id in PlanVerificationRelayQueuePolicy.FindSupersededReviewRelayIds(
                         _ports.GetQueueItems(),
                         plan.PlanId,
                         taskId,
                         evaluatedCommit))
                relayIds.Add(id);
        }

        foreach (var id in relayIds)
        {
            _ports.RemoveQueueItem(id);
            removed++;
        }

        if (removed > 0)
            _ports.RefreshQueuePresentation();
        return removed;
    }

    /// <summary>
    /// Reconciles approval-owned queue work after persisted queue hydration. Startup restores
    /// approval surfaces before queue entries, so this second boundary is what can retract
    /// obsolete records loaded from the conversation store before queue draining begins.
    /// </summary>
    internal int ReconcileRestoredApprovalQueues(IEnumerable<Plan> plans) =>
        plans
            .Where(plan =>
                plan.LifecycleStatus == PlanLifecycleStatus.AwaitingApproval &&
                plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
            .Sum(ReconcileApprovalQueue);
}

internal sealed record PlanExecutionWpfHostPorts(
    Func<string?> GetSquadFolderPath,
    Func<ActiveLoopExecutionState?> GetActiveExecution,
    Action<ActiveLoopExecutionState?> SetActiveExecution,
    Action<string> PublishSystemEntry,
    Action<string, string, string, string> RemoveRecoveredVerificationRelays,
    Func<string, int, string, Task<bool>> StartLoopAsync,
    Func<string, Plan?> LoadPlan,
    Func<IReadOnlyList<PlanVerificationRelayQueueItem>> GetQueueItems,
    Func<string, string, int> RemoveQueueByTagAndPlanScope,
    Action<string> RemoveQueueItem,
    Action RefreshQueuePresentation);

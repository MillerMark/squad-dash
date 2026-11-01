namespace SquadDash;

internal enum DecomposeGroupExecutionState
{
    Eligible,
    AwaitingApproval,
    Complete,
    Blocked,
    Missing,
    Unreadable,
}

internal sealed record PlanExecutionSchedule(
    DecomposeGroupExecutionState State,
    string? NextTaskId);

/// <summary>
/// Selects the next executable plan task exclusively from canonical durable plan state. This
/// policy has no loop, UI, tasks.md, or process-lifetime dependencies, so restart recovery and
/// live execution use the same scheduling decision.
/// </summary>
internal static class PlanExecutionSchedulePolicy
{
    internal static PlanExecutionSchedule SelectNext(
        Plan plan,
        IReadOnlySet<string>? approvalBlockedTaskIds = null)
    {
        var completedIds = plan.Tasks
            .Where(task => task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded)
            .Select(task => task.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        var eligible = plan.Tasks
            .Where(task => task.Status is
                PlanTaskStatus.Pending or PlanTaskStatus.Executing or PlanTaskStatus.Reworking)
            .Where(task => task.DependsOn.All(dependencyId =>
                ApprovalGateReadinessEvaluator.IsDependencySatisfiedForExecution(
                    plan, task, dependencyId, completedIds)))
            .ToArray();
        var nextTaskId = eligible
            .FirstOrDefault(task => approvalBlockedTaskIds?.Contains(task.TaskId) != true)
            ?.TaskId;
        if (nextTaskId is not null)
            return new PlanExecutionSchedule(DecomposeGroupExecutionState.Eligible, nextTaskId);
        if (plan.Tasks.All(task =>
                task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded))
            return new PlanExecutionSchedule(DecomposeGroupExecutionState.Complete, null);
        if (eligible.Any(task => approvalBlockedTaskIds?.Contains(task.TaskId) == true))
            return new PlanExecutionSchedule(DecomposeGroupExecutionState.AwaitingApproval, null);
        return new PlanExecutionSchedule(DecomposeGroupExecutionState.Blocked, null);
    }
}

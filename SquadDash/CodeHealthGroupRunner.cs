using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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

/// <summary>
/// Orchestrates a decompose group lifecycle: validates the dependency DAG via Kahn's algorithm,
/// writes the group to tasks.md, tracks the in-flight step, and marks failed steps on stop.
/// </summary>
internal sealed class CodeHealthGroupRunner
{
    private readonly DecomposedTasksWriter                   _writer;
    private readonly string                                  _tasksFilePath;
    private string?                                          _currentStepId;
    private string?                                          _currentRevision;
    private readonly Dictionary<string, DecomposedSubTask>   _taskById = new(StringComparer.Ordinal);

    internal string? CurrentStepId   => _currentStepId;
    internal string? CurrentRevision => _currentRevision;

    internal CodeHealthGroupRunner(DecomposedTasksWriter writer, string tasksFilePath)
    {
        _writer        = writer;
        _tasksFilePath = tasksFilePath;
    }

    /// <summary>
    /// Runs Kahn's cycle detection on the group's dependency DAG.
    /// <para>
    /// On success: writes the group (with <c>[ ]</c> markers) to tasks.md and returns <c>true</c>.
    /// </para>
    /// <para>
    /// On cycle: writes all tasks with <c>[!]</c> markers, populates <paramref name="inboxErrorJson"/>
    /// with a pre-formatted INBOX_MESSAGE_JSON string (ready for <c>TrySaveInboxMessageFromResponse</c>),
    /// and returns <c>false</c>.
    /// </para>
    /// </summary>
    internal bool TryStartGroup(
        DecomposedTaskGroup group,
        out string? inboxErrorJson,
        string? revision = null)
    {
        inboxErrorJson = null;

        if (!HasNoDependencyCycle(group, out var cycleIds))
        {
            _writer.WriteGroupFailed(_tasksFilePath, group);
            var cycleList  = string.Join(", ", cycleIds!);
            inboxErrorJson = BuildCycleInboxText(group.GroupId, cycleList);
            return false;
        }

        _taskById.Clear();
        foreach (var task in group.Tasks)
            _taskById[task.Id] = task;

        _writer.WriteGroup(_tasksFilePath, group, revision);
        return true;
    }

    /// <summary>Records which subtask is currently executing.</summary>
    internal void SetCurrentStep(string taskId) => _currentStepId = taskId;

    /// <summary>Returns the title of the currently tracked step, or null if unknown.</summary>
    internal string? GetCurrentStepTitle()
        => _currentStepId is not null && _taskById.TryGetValue(_currentStepId, out var t) ? t.Title : null;

    /// <summary>Returns the description of the currently tracked step, or null if unknown.</summary>
    internal string? GetCurrentStepDescription()
        => _currentStepId is not null && _taskById.TryGetValue(_currentStepId, out var t) ? t.Description : null;

    /// <summary>
    /// Refreshes future task contracts after a safe plan revision. The in-flight revision token
    /// deliberately remains unchanged so the currently running worker can finish its original task.
    /// </summary>
    internal void RefreshTaskDefinitions(DecomposedTaskGroup group)
    {
        _taskById.Clear();
        foreach (var task in group.Tasks) _taskById[task.Id] = task;
    }

    /// <summary>
    /// Reads the persisted group state and tracks the first dependency-eligible task.
    /// The loop prompt uses the same selection rule, so an interrupted iteration can
    /// reliably mark the task it was expected to execute as failed.
    /// </summary>
    internal DecomposeGroupExecutionState TrackFirstEligibleStep(
        string groupId,
        IReadOnlySet<string>? approvalBlockedTaskIds = null)
    {
        _currentStepId = null;
        _currentRevision = null;
        try
        {
            if (!File.Exists(_tasksFilePath))
                return DecomposeGroupExecutionState.Missing;
            var parsed = TasksPanelParser.Parse(File.ReadAllLines(_tasksFilePath));
            var items = parsed.OpenGroups
                .SelectMany(group => group.Items)
                .Concat(parsed.CompletedItems)
                .Where(item => string.Equals(item.DecomposeGroupId, groupId, StringComparison.Ordinal))
                .ToList();
            if (items.Count == 0)
                return DecomposeGroupExecutionState.Missing;

            if (parsed.DecomposeGroups.TryGetValue(groupId, out var persistedGroup))
                _currentRevision = persistedGroup.HostRevision ?? PendingDecomposePlanStore.ComputeRevision(persistedGroup);

            var completedIds = items
                .Where(item => (item.IsChecked || item.IsSuperseded) && item.TaskId is not null)
                .Select(item => item.TaskId!)
                .ToHashSet(StringComparer.Ordinal);
            var eligibleItems = items
                .Where(item => !item.IsChecked && !item.IsFailed && !item.IsPartial &&
                               !item.IsSuperseded && item.TaskId is not null)
                .Where(item => item.DependsOn is null || item.DependsOn.All(completedIds.Contains))
                .ToArray();
            _currentStepId = eligibleItems
                .FirstOrDefault(item => approvalBlockedTaskIds?.Contains(item.TaskId!) != true)
                ?.TaskId;
            if (_currentStepId is not null)
                return DecomposeGroupExecutionState.Eligible;
            if (items.All(item => item.IsChecked || item.IsSuperseded))
                return DecomposeGroupExecutionState.Complete;
            if (eligibleItems.Any(item => approvalBlockedTaskIds?.Contains(item.TaskId!) == true))
                return DecomposeGroupExecutionState.AwaitingApproval;
            return DecomposeGroupExecutionState.Blocked;
        }
        catch (Exception ex)
        {
            SquadDashTrace.Write(TraceCategory.General,
                $"CodeHealthGroupRunner: could not determine eligible step for '{groupId}': {ex.Message}");
            return DecomposeGroupExecutionState.Unreadable;
        }
    }

    /// <summary>
    /// Selects the next task exclusively from the canonical durable plan. tasks.md is a
    /// presentation projection and must not influence scheduling, completion, or blocking.
    /// </summary>
    internal DecomposeGroupExecutionState TrackFirstEligibleStep(
        Plan plan,
        IReadOnlySet<string>? approvalBlockedTaskIds = null)
    {
        _currentStepId = null;
        _currentRevision = plan.Revision;

        _taskById.Clear();
        var canonicalGroup = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        foreach (var task in canonicalGroup.Tasks)
            _taskById[task.Id] = task;

        var completedIds = plan.Tasks
            .Where(task => task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded)
            .Select(task => task.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        var eligible = plan.Tasks
            .Where(task => task.Status is PlanTaskStatus.Pending or PlanTaskStatus.Executing or PlanTaskStatus.Reworking)
            .Where(task => task.DependsOn.All(dependencyId =>
                ApprovalGateReadinessEvaluator.IsDependencySatisfiedForExecution(
                    plan, task, dependencyId, completedIds)))
            .ToArray();

        _currentStepId = eligible
            .FirstOrDefault(task => approvalBlockedTaskIds?.Contains(task.TaskId) != true)
            ?.TaskId;
        if (_currentStepId is not null)
            return DecomposeGroupExecutionState.Eligible;
        if (plan.Tasks.All(task => task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded))
            return DecomposeGroupExecutionState.Complete;
        if (eligible.Any(task => approvalBlockedTaskIds?.Contains(task.TaskId) == true))
            return DecomposeGroupExecutionState.AwaitingApproval;
        return DecomposeGroupExecutionState.Blocked;
    }

    /// <summary>
    /// Restores the exact task owned by a durable verification envelope. Verification-pending
    /// tasks are intentionally excluded from normal implementation scheduling, so restart must
    /// bind them directly instead of asking the next-task selector to rediscover them. A legacy
    /// automated-review interruption may have synthesized human-review-required after preserving
    /// the same candidate. Only an active candidate in the durable plan-runtime state may admit
    /// that status after interruption presentation state has been cleared.
    /// </summary>
    internal bool TryRestoreVerificationStep(Plan plan, string taskId, out string? error)
    {
        _currentStepId = null;
        _currentRevision = plan.Revision;
        error = null;

        _taskById.Clear();
        var canonicalGroup = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        foreach (var taskDefinition in canonicalGroup.Tasks)
            _taskById[taskDefinition.Id] = taskDefinition;

        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        if (task is null)
        {
            error = $"Verification task {taskId} is not present in durable plan {plan.PlanId}.";
            return false;
        }
        var isRecoverableAutomatedReviewInterruption =
            task.Status == PlanTaskStatus.HumanReviewRequired &&
            PlanRuntimeVerificationPolicy.IsActiveCandidate(plan, taskId);
        if (task.Status != PlanTaskStatus.VerificationPending &&
            !PlanTaskStatus.IsVerifying(task.Status) &&
            !isRecoverableAutomatedReviewInterruption)
        {
            error = $"Task {taskId} has durable status '{task.Status}', not a verification status.";
            return false;
        }

        _currentStepId = task.TaskId;
        return true;
    }

    /// <summary>
    /// Called when stop_loop is received while decompose mode is active.
    /// If the current step is still <c>[ ]</c> (i.e. the AI did not mark it <c>[x]</c>),
    /// marks it <c>[!]</c> in tasks.md.
    /// </summary>
    internal void MarkCurrentStepFailed()
    {
        if (_currentStepId is null) return;
        _writer.MarkTaskFailed(_tasksFilePath, _currentStepId);
    }

    internal bool ApplyStepResult(DecomposeStepResult result, out string? error)
    {
        error = null;
        if (_currentStepId is null || _currentRevision is null)
        {
            error = "SquadDash has no tracked plan step for this result.";
            return false;
        }
        if (!string.Equals(result.TaskId, _currentStepId, StringComparison.Ordinal))
        {
            error = $"The result was for {result.TaskId}, but SquadDash assigned {_currentStepId}.";
            return false;
        }
        if (!string.Equals(result.Revision, _currentRevision, StringComparison.Ordinal))
        {
            error = $"The result used stale revision {result.Revision}; expected {_currentRevision}.";
            return false;
        }

        var applied = result.Status switch
        {
            "complete" => _writer.MarkTaskComplete(
                _tasksFilePath, result.TaskId, result.Commit, result.Summary),
            "partial" => _writer.MarkTaskPartial(
                _tasksFilePath,
                result.TaskId,
                result.Commit,
                result.Summary,
                result.RemainingWork ?? []),
            "failed" => MarkFailed(result.TaskId),
            _ => false,
        };
        if (!applied)
            error = $"SquadDash could not update task {result.TaskId} in tasks.md.";
        return applied;

        bool MarkFailed(string taskId)
        {
            _writer.MarkTaskFailed(_tasksFilePath, taskId);
            return File.ReadAllText(_tasksFilePath)
                .Contains($"- [!] **[{taskId}]**", StringComparison.Ordinal);
        }
    }

    internal bool ResetCurrentStep() =>
        _currentStepId is not null && _writer.ResetTaskPending(_tasksFilePath, _currentStepId);

    /// <summary>Clears step tracking when the loop has fully exited.</summary>
    internal void ClearCurrentStep()
    {
        _currentStepId = null;
        _currentRevision = null;
    }

    // ── Cycle detection (Kahn's algorithm) ─────────────────────────────────────

    /// <summary>
    /// Returns <c>true</c> when no cycle is detected.
    /// When a cycle exists, <paramref name="cycleIds"/> contains the IDs with non-zero in-degree.
    /// </summary>
    internal static bool HasNoDependencyCycle(
        DecomposedTaskGroup     group,
        out List<string>?       cycleIds)
    {
        cycleIds = null;

        var inDegree  = new Dictionary<string, int>(StringComparer.Ordinal);
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var task in group.Tasks)
        {
            inDegree[task.Id]  = 0;
            adjacency[task.Id] = new List<string>();
        }

        foreach (var task in group.Tasks)
        {
            if (task.DependsOn is null) continue;
            foreach (var dep in task.DependsOn)
            {
                if (!adjacency.ContainsKey(dep)) continue;
                adjacency[dep].Add(task.Id);
                inDegree[task.Id]++;
            }
        }

        var queue = new Queue<string>();
        foreach (var kvp in inDegree)
            if (kvp.Value == 0)
                queue.Enqueue(kvp.Key);

        int processed = 0;
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            processed++;
            foreach (var neighbor in adjacency[node])
            {
                inDegree[neighbor]--;
                if (inDegree[neighbor] == 0)
                    queue.Enqueue(neighbor);
            }
        }

        if (processed == group.Tasks.Count)
            return true;

        cycleIds = new List<string>();
        foreach (var kvp in inDegree)
            if (kvp.Value > 0)
                cycleIds.Add(kvp.Key);

        return false;
    }

    private static string BuildCycleInboxText(string groupId, string cycleIds) =>
        "INBOX_MESSAGE_JSON:\n" +
        "{\n" +
        $"  \"subject\": \"Decompose group {groupId} — dependency cycle detected\",\n" +
        "  \"from\": \"argus-weld\",\n" +
        $"  \"body\": \"## Dependency Cycle Detected\\n\\nThe decompose group `{groupId}` contains a dependency cycle involving task IDs: {cycleIds}.\\n\\nAll tasks have been marked as failed in `.squad/tasks.md`. Please correct the `dependsOn` references and retry.\",\n" +
        "  \"attachments\": [],\n" +
        "  \"actions\": []\n" +
        "}\n";
}


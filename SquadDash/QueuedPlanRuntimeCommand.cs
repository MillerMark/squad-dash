using System.Text;
using System.Text.Json;

namespace SquadDash;

/// <summary>
/// Durable queue payload for a correlated plan-runtime command that must wait behind an active
/// prompt or automation turn. Queue pause controls dispatch; it never becomes plan lifecycle state.
/// </summary>
internal sealed record QueuedPlanRuntimeCommand(
    string PlanId,
    string Revision,
    string OperationId,
    string Kind,
    string DisplayName)
{
    internal const string Resume = "resume";
    internal const string SourceTag = "queued-plan-runtime-command";
    private const string Prefix = "SQUADDASH_QUEUED_PLAN_RUNTIME_V1:";

    internal string Encode() => Prefix + Convert.ToBase64String(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this)));

    internal static bool TryDecode(string? value, out QueuedPlanRuntimeCommand? command)
    {
        command = null;
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(value[Prefix.Length..]));
            var parsed = JsonSerializer.Deserialize<QueuedPlanRuntimeCommand>(json);
            if (parsed is null ||
                string.IsNullOrWhiteSpace(parsed.PlanId) ||
                string.IsNullOrWhiteSpace(parsed.Revision) ||
                string.IsNullOrWhiteSpace(parsed.OperationId) ||
                !string.Equals(parsed.Kind, Resume, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(parsed.DisplayName))
                return false;
            command = parsed with
            {
                PlanId = parsed.PlanId.Trim(),
                Revision = parsed.Revision.Trim(),
                OperationId = parsed.OperationId.Trim(),
                DisplayName = parsed.DisplayName.Trim(),
            };
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// A queued resume is reusable only while it still represents the current revision and has
    /// not already failed. Claimed items are retained because they already own an in-flight host
    /// operation; replacing one would create duplicate execution authority.
    /// </summary>
    internal static bool CanReuse(
        PromptQueueItem item,
        string planId,
        string revision)
    {
        if (!TryDecode(item.Text, out var command) || command is null ||
            !string.Equals(command.PlanId, planId, StringComparison.Ordinal))
            return false;
        if (item.IsClaimed)
            return true;
        return item.DispatchError is null &&
               string.Equals(command.Revision, revision, StringComparison.Ordinal);
    }

    internal static PromptQueueItem CreateQueueItem(
        Plan plan,
        string operationId,
        int sequenceNumber,
        int queueNumber,
        string? targetWorkstreamStableId)
    {
        var command = new QueuedPlanRuntimeCommand(
            plan.PlanId,
            plan.Revision,
            operationId,
            Resume,
            plan.DisplayName);
        return new PromptQueueItem
        {
            Text = command.Encode(),
            SequenceNumber = sequenceNumber,
            QueueNumber = queueNumber,
            IsSystemInjected = true,
            SourceTag = SourceTag,
            PlanScopeId = plan.PlanId,
            TargetWorkstreamStableId = targetWorkstreamStableId,
            IsLocked = true,
            DisplayLabel = $"Resume plan: {plan.DisplayName}",
            ReadOnlyDisplayText =
                $"Resume plan “{plan.DisplayName}” after earlier queued work finishes. " +
                "Branch and worktree preflight will run before the paused state changes.\n\n" +
                "This correlated command is saved across restarts. Delete it to cancel the resume request.",
        };
    }

    internal static QueuedPlanRuntimeReconciliation ReconcileRestored(
        PromptQueue queue,
        IEnumerable<Plan> planCandidates,
        Func<int> nextSequenceNumber,
        Func<int> nextQueueNumber,
        string? targetWorkstreamStableId)
    {
        var plans = planCandidates
            .Where(plan => !PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            .ToDictionary(plan => plan.PlanId, StringComparer.Ordinal);
        var commandsByPlan = queue.Items
            .Where(item => string.Equals(item.SourceTag, SourceTag, StringComparison.Ordinal))
            .GroupBy(item => item.PlanScopeId ?? string.Empty, StringComparer.Ordinal)
            .ToArray();
        var replacedPlanIds = new List<string>();
        var recoveredPlanIds = new List<string>();
        var removedCount = 0;

        foreach (var group in commandsByPlan)
        {
            if (!plans.TryGetValue(group.Key, out var plan))
            {
                foreach (var orphaned in group.Where(item => !item.IsClaimed).ToArray())
                {
                    queue.Remove(orphaned.Id);
                    removedCount++;
                }
                continue;
            }

            if (!ShouldRestoreAutomaticResume(plan))
            {
                foreach (var ineligible in group.Where(item => !item.IsClaimed).ToArray())
                {
                    queue.Remove(ineligible.Id);
                    removedCount++;
                }
                continue;
            }

            var reusable = group.FirstOrDefault(item =>
                CanReuse(item, plan.PlanId, plan.Revision));
            if (reusable is not null)
            {
                foreach (var duplicate in group.Where(item =>
                             !ReferenceEquals(item, reusable) && !item.IsClaimed).ToArray())
                {
                    queue.Remove(duplicate.Id);
                    removedCount++;
                }
                continue;
            }

            foreach (var obsolete in group.Where(item => !item.IsClaimed).ToArray())
            {
                queue.Remove(obsolete.Id);
                removedCount++;
            }
            queue.EnqueueItem(CreateQueueItem(
                plan,
                Guid.NewGuid().ToString("N"),
                nextSequenceNumber(),
                nextQueueNumber(),
                targetWorkstreamStableId));
            replacedPlanIds.Add(plan.PlanId);
        }

        foreach (var plan in plans.Values.Where(ShouldRestoreAutomaticResume))
        {
            var hasCommand = queue.Items.Any(item =>
                string.Equals(item.SourceTag, SourceTag, StringComparison.Ordinal) &&
                string.Equals(item.PlanScopeId, plan.PlanId, StringComparison.Ordinal));
            if (hasCommand)
                continue;

            queue.EnqueueItem(CreateQueueItem(
                plan,
                Guid.NewGuid().ToString("N"),
                nextSequenceNumber(),
                nextQueueNumber(),
                targetWorkstreamStableId));
            recoveredPlanIds.Add(plan.PlanId);
        }

        return new QueuedPlanRuntimeReconciliation(
            replacedPlanIds,
            recoveredPlanIds,
            removedCount);
    }

    /// <summary>
    /// Restores only execution that was already authorized and active. Human pauses, approval
    /// gates, and unresolved decisions are durable barriers; branch and repository identity are
    /// rechecked by the normal resume preflight before any task is dispatched.
    /// </summary>
    internal static bool ShouldRestoreAutomaticResume(Plan plan) =>
        !plan.IsPaused &&
        plan.InterruptionData?.DecisionRequest is null &&
        ((plan.LifecycleStatus == PlanLifecycleStatus.Executing &&
          (plan.RuntimeState?.Phase ?? PlanRuntimeState.FromLegacy(plan).Phase) == PlanRuntimePhase.Executing &&
          plan.ApprovalGates.All(gate => gate.Status != PlanGateStatus.AwaitingApproval)) ||
         PlanExecutionBoundaryPolicy.HasRunnableApprovalBoundaryWork(plan));
}

internal sealed record QueuedPlanRuntimeReconciliation(
    IReadOnlyList<string> ReplacedPlanIds,
    IReadOnlyList<string> RecoveredPlanIds,
    int RemovedCount)
{
    internal bool Changed => RemovedCount > 0 || HasEnqueuedCommands;
    internal bool HasEnqueuedCommands => ReplacedPlanIds.Count > 0 || RecoveredPlanIds.Count > 0;
}

using System;
using System.Linq;
using System.Threading.Tasks;

namespace SquadDash;

/// <summary>Explicit, provider-free execution using the production queue claim and completion path.</summary>
internal sealed class WorkstreamReviewDispatcher(
    PromptQueueCoordinator coordinator,
    Func<string?> workspace,
    Func<string, Task> loadSession,
    Func<Task> persistQueue,
    Func<int> nextQueueNumber) {
    private bool _busy;
    public PromptQueueItem? ActiveItem { get; private set; }
    public bool CoordinatorActive { get; private set; }
    public bool AgentActive { get; private set; }
    public bool IsIdle => !CoordinatorActive && !AgentActive;

    public async Task<PromptQueueItem> DispatchFirstWaitingAsync() {
        RequireIdle();
        var item = coordinator.Queue.Items.FirstOrDefault()
            ?? throw new InvalidOperationException("There is no waiting queued item. Queue a draft first.");
        return await DispatchAsync(item, requireFirst: true);
    }

    public async Task<PromptQueueItem> EnqueueAndDispatchSyntheticAsync(string name) {
        RequireIdle();
        var target = coordinator.GetWorkstreams().SingleOrDefault(stream => stream.DisplayName == name)
            ?? throw new InvalidOperationException($"Restore the scenario to start workstream {name}.");
        var item = new PromptQueueItem {
            Text = $"Dedicated synthetic {name} review activity",
            TargetWorkstreamStableId = target.StableId,
            SequenceNumber = coordinator.NextSequenceNumber(),
            QueueNumber = nextQueueNumber(),
            IsSimEntry = true,
            SourceTag = "workstream-review",
            IsHeld = true,
            HoldReason = "review-only"
        };
        coordinator.Queue.EnqueueItem(item);
        return await DispatchAsync(item);
    }

    private async Task<PromptQueueItem> DispatchAsync(PromptQueueItem item, bool requireFirst = false) {
        ValidateWaiting(item);
        _busy = true;
        try {
            await persistQueue();
            if (requireFirst && !ReferenceEquals(coordinator.Queue.Items.FirstOrDefault(), item))
                throw new InvalidOperationException("The queue order changed while saving. Dispatch the first waiting item again.");
            var target = ValidateWaiting(item);
            await coordinator.BeginWorkstreamDispatchAsync(target, item, loadSession);
            ActiveItem = item;
            CoordinatorActive = true;
            AgentActive = true;
            return item;
        }
        finally { _busy = false; }
    }

    private string ValidateWaiting(PromptQueueItem item) {
        RequireReview();
        if (!coordinator.Queue.Items.Contains(item))
            throw new InvalidOperationException("The queued item was removed before dispatch.");
        // Only the review-only hold is overridden. Never skip a blocked head or substitute the viewed target.
        if (item.IsClaimed || item.IsEditing || item.IsLocked || item.IsSystemInjected ||
            item.DispatchError is not null || (item.IsHeld && item.HoldReason != "review-only") ||
            item.SourceTag is "guided-tour-dummy" or "guided-tour-type")
            throw new InvalidOperationException("The first queued item is blocked, editing or managed. Resolve it explicitly before dispatch.");
        var target = item.TargetWorkstreamStableId;
        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("The queued target is missing. Explicitly retarget the item before dispatch.");
        return target;
    }

    public void CompleteCoordinator(Action complete) {
        RequireActivity();
        if (!CoordinatorActive)
            throw new InvalidOperationException("The coordinator is already complete. Complete the agent and finalization next.");
        _busy = true;
        try {
            complete();
            CoordinatorActive = false;
        }
        finally { _busy = false; }
    }

    public async Task CompleteAgentAndFinalizationAsync(Func<Task> complete) {
        RequireActivity();
        if (CoordinatorActive)
            throw new InvalidOperationException("Complete the coordinator first to observe child-only activity.");
        _busy = true;
        try {
            await complete();
            await persistQueue();
            // The production coordinator requires full idle only after every finalization save has finished.
            AgentActive = false;
            try { coordinator.FinishWorkstreamDispatch(succeeded: true); }
            catch {
                AgentActive = true;
                throw;
            }
            ActiveItem = null;
        }
        finally { _busy = false; }
    }

    public void RequireActivity() {
        RequireReview();
        if (_busy)
            throw new InvalidOperationException("Wait for the current review action to finish.");
        if (ActiveItem is null || coordinator.RunningWorkstreamId is null)
            throw new InvalidOperationException("Dispatch a waiting queued item or enqueue synthetic A/B activity first.");
    }

    private void RequireIdle() {
        RequireReview();
        if (_busy || !IsIdle || ActiveItem is not null || coordinator.RunningWorkstreamId is not null ||
            coordinator.IsContinuousExecution)
            throw new InvalidOperationException("Complete the current coordinator, agent and finalization first.");
    }

    private void RequireReview() {
        if (WorkstreamReviewSession.Current is null)
            throw new InvalidOperationException("Review dispatch requires an isolated review profile.");
        WorkstreamReviewSession.ThrowIfWorkspaceForbidden(workspace());
        if (!coordinator.IsConfigured)
            throw new InvalidOperationException("Wait for the review workspace to finish loading.");
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SquadDash;

internal sealed record WorkstreamActivationRequest(string WorkstreamId,
    bool LoadCoordinator = true, bool FocusCoordinator = true, bool FlashCoordinator = true);

internal sealed partial class PromptQueueCoordinator {
    private WorkspaceConversationStore? _workstreamStore;
    private string? _workspaceFolder;
    private Func<bool> _isFullyIdle = () => true;
    private WorkspaceExecutionLease? _executionLease;
    private PromptQueueItem? _claimedItem;
    private bool _dispatchStarting;
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);

    public string? ViewedWorkstreamId { get; private set; }
    public string? DraftTargetWorkstreamId => ViewedWorkstreamId;
    public string? RunningWorkstreamId { get; private set; }
    public string? LastRunWorkstreamId { get; private set; }
    public string? ExecutionWorkstreamId => RunningWorkstreamId ?? LastRunWorkstreamId;
    public bool IsConfigured => _workstreamStore is not null;
    public System.Collections.Generic.IReadOnlyList<WorkstreamDescriptor> GetWorkstreams() {
        RequireConfigured();
        return _workstreamStore!.LoadWorkstreams(_workspaceFolder!).Workstreams;
    }

    public void NotifyWorkstreamNamesChanged() => QueuedIndicatorsChanged?.Invoke();

    public bool IsContinuousExecution { get; set; }
    public event Action<PromptQueueItem>? QueuedTargetChanged;
    public event Action? RunningWorkstreamChanged;
    public event Action? LastRunWorkstreamChanged;
    public event Action? QueueRestored;
    public event Action? ViewedWorkstreamChanged;
    public event Action? QueuedIndicatorsChanged;
    public event Action<WorkstreamActivationRequest>? CoordinatorActivationRequested;

    public void ConfigureWorkstreams(WorkspaceConversationStore store, string workspaceFolder, Func<bool> isFullyIdle) {
        if (_executionLease is not null || _dispatchStarting)
            throw new InvalidOperationException("Cannot replace a workspace while execution is owned.");
        var index = store.LoadWorkstreams(workspaceFolder);
        _workstreamStore = store;
        _workspaceFolder = workspaceFolder;
        _isFullyIdle = isFullyIdle;
        ViewedWorkstreamId = index.ActiveWorkstreamId ?? index.DefaultWorkstreamId;
        LastRunWorkstreamId = index.LastRunWorkstreamIdentity ?? index.DefaultWorkstreamId;
        // Persisted running state is a recovery hint, not a live provider operation.
        using var probe = WorkspaceExecutionLease.TryAcquire(workspaceFolder);
        if (probe is not null && isFullyIdle())
            store.SetRunIdentities(workspaceFolder, null, LastRunWorkstreamId);
        LastRunWorkstreamChanged?.Invoke();
    }

    public void SelectViewedWorkstream(string id) {
        RequireConfigured();
        _workstreamStore!.SetViewedWorkstream(_workspaceFolder!, id);
        ViewedWorkstreamId = id;
        ViewedWorkstreamChanged?.Invoke();
        QueuedIndicatorsChanged?.Invoke();
    }

    public void SelectDraftTarget(string id) => SelectViewedWorkstream(id);

    public void RetargetQueuedItem(string itemId, string targetId) {
        EnsureTargetExists(targetId);
        Queue.Retarget(itemId, targetId);
    }

    public void NotifyQueueRestored() {
        QueueRestored?.Invoke();
        QueuedIndicatorsChanged?.Invoke();
    }

    public async Task BeginWorkstreamDispatchAsync(
        string targetId, PromptQueueItem? item, Func<string, Task> activateSession) {
        RequireConfigured();
        if (IsContinuousExecution) {
            if (RunningWorkstreamId != targetId || !_isFullyIdle() ||
                (item is not null && _claimedItem is not null && !ReferenceEquals(item, _claimedItem)))
                throw new InvalidOperationException("The active loop owns another dispatch. The queued prompt remains waiting.");
            if (item is not null) {
                item.IsClaimed = true;
                item.DispatchError = null;
                _claimedItem = item;
            }
            CoordinatorActivationRequested?.Invoke(new(targetId));
            QueuedIndicatorsChanged?.Invoke();
            return;
        }
        if (!_dispatchGate.Wait(0))
            throw new InvalidOperationException("The workspace is still executing or finalizing. The prompt has not been consumed.");
        _dispatchStarting = true;
        var priorLastRun = LastRunWorkstreamId;
        try {
            if (!_isFullyIdle())
                throw new InvalidOperationException("The workspace is still executing or finalizing.");
            EnsureTargetExists(targetId);
            _executionLease = WorkspaceExecutionLease.TryAcquire(_workspaceFolder!)
                ?? throw new InvalidOperationException("Another window owns execution in this workspace.");
            if (!_isFullyIdle())
                throw new InvalidOperationException("The workspace is not fully idle.");
            if (item is not null) {
                if (item.IsClaimed)
                    throw new InvalidOperationException("The queued prompt is already claimed.");
                item.IsClaimed = true;
                item.DispatchError = null;
            }
            _claimedItem = item;
            _workstreamStore!.SetRunIdentities(_workspaceFolder!, targetId, priorLastRun);
            RunningWorkstreamId = targetId;
            RunningWorkstreamChanged?.Invoke();
            await activateSession(targetId);
            _workstreamStore.SetRunIdentities(_workspaceFolder!, targetId, targetId);
            LastRunWorkstreamId = targetId;
            LastRunWorkstreamChanged?.Invoke();
            CoordinatorActivationRequested?.Invoke(new(targetId));
            QueuedIndicatorsChanged?.Invoke();
        }
        catch (Exception ex) {
            if (item is not null) {
                item.IsClaimed = false;
                item.DispatchError = ex.Message;
            }
            if (_executionLease is not null) {
                try {
                    _workstreamStore!.SetRunIdentities(_workspaceFolder!, null, priorLastRun);
                }
                finally {
                    _executionLease.Dispose();
                    _executionLease = null;
                    RunningWorkstreamId = null;
                    LastRunWorkstreamId = priorLastRun;
                    _claimedItem = null;
                    _dispatchGate.Release();
                }
            }
            else
                _dispatchGate.Release();
            _claimedItem = null;
            if (item is not null)
                PersistQueueTargets();
            RunningWorkstreamChanged?.Invoke();
            QueuedIndicatorsChanged?.Invoke();
            throw;
        }
        finally {
            _dispatchStarting = false;
        }
    }

    public void FinishWorkstreamDispatch(bool succeeded, string? error = null) {
        RequireConfigured();
        if (_executionLease is null)
            throw new InvalidOperationException("No workstream dispatch is owned.");
        if (!_isFullyIdle())
            throw new InvalidOperationException("Cannot release execution while agents, tools or finalization remain active.");
        if (!IsContinuousExecution)
            _workstreamStore!.SetRunIdentities(_workspaceFolder!, null, LastRunWorkstreamId);
        if (_claimedItem is { } item) {
            item.IsClaimed = false;
            if (succeeded)
                Queue.RemoveItem(item);
            else
                item.DispatchError = error ?? "Dispatch failed. Retry this prompt or retarget it.";
            PersistQueueTargets();
        }
        _claimedItem = null;
        if (IsContinuousExecution) {
            QueuedIndicatorsChanged?.Invoke();
            return;
        }
        RunningWorkstreamId = null;
        _executionLease.Dispose();
        _executionLease = null;
        _dispatchGate.Release();
        RunningWorkstreamChanged?.Invoke();
        QueuedIndicatorsChanged?.Invoke();
    }

    public string? GetDeletionBlockReason(string id, string? activeDraft) {
        EnsureTargetExists(id);
        if (RunningWorkstreamId == id || _dispatchStarting)
            return "The workstream is running or finalizing.";
        if (Queue.Items.Any(item => item.TargetWorkstreamStableId == id))
            return "A queued prompt targets this workstream.";
        if (DraftTargetWorkstreamId == id && !string.IsNullOrWhiteSpace(activeDraft))
            return "The active draft targets this workstream.";
        if (_workstreamStore!.LoadWorkstreams(_workspaceFolder!).Workstreams.Count <= 1)
            return "At least one workstream must remain.";
        return null;
    }

    public void DeleteWorkstream(string id, string? activeDraft) {
        var blocked = GetDeletionBlockReason(id, activeDraft);
        if (blocked is not null)
            throw new InvalidOperationException(blocked);
        _workstreamStore!.DeleteWorkstream(_workspaceFolder!, id, requireIdle: true);
        var index = _workstreamStore.LoadWorkstreams(_workspaceFolder!);
        if (ViewedWorkstreamId == id)
            SelectViewedWorkstream(index.ActiveWorkstreamId ?? index.DefaultWorkstreamId);
        if (LastRunWorkstreamId == id) {
            LastRunWorkstreamId = index.LastRunWorkstreamIdentity;
            LastRunWorkstreamChanged?.Invoke();
        }
    }

    private void PersistQueueTargets() {
        if (!IsConfigured)
            return;
        var index = _workstreamStore!.LoadWorkstreams(_workspaceFolder!);
        var entries = Queue.Items.Select(item => {
            var stored = index.Queue.Entries.FirstOrDefault(entry => entry.SourceQueueItemId == item.Id);
            return new QueuedPromptEntry(
                item.Text, item.IsDictated, item.IsSystemInjected, stored?.Attachments,
                item.IsSimEntry, item.SimResponse, item.SimDelaySeconds, item.QueueNumber,
                item.SourceTag, item.IsLocked, item.DisplayLabel, item.ReadOnlyDisplayText,
                item.CaretIndex, item.SelectionStart, item.SelectionLength, item.IsEditing,
                TargetWorkstreamStableId: item.TargetWorkstreamStableId,
                SourceQueueItemId: item.Id, HoldReason: item.HoldReason,
                IsHeld: item.IsHeld, TargetPlanId: item.PlanScopeId, DispatchError: item.DispatchError);
        }).ToArray();
        _workstreamStore.SaveWorkspaceQueue(_workspaceFolder!, index.Queue with {
            Entries = entries, LastChangedAt = DateTimeOffset.UtcNow
        });
    }

    private void EnsureTargetExists(string id) {
        RequireConfigured();
        if (!_workstreamStore!.LoadWorkstreams(_workspaceFolder!).Workstreams.Any(stream => stream.StableId == id))
            throw new InvalidOperationException($"Workstream '{id}' is missing. Restore or explicitly retarget the prompt.");
    }

    private void RequireConfigured() {
        if (!IsConfigured)
            throw new InvalidOperationException("Workstream execution has not been initialized for this workspace.");
    }
}

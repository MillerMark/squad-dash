using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadDash;

/// <summary>UI commands over the durable catalog and the workspace-wide queue.</summary>
internal sealed class WorkstreamCatalogController : IDisposable {
    internal const string NewNamePlaceholder = "(new workstream name)";
    private readonly WorkspaceConversationStore _store;
    private readonly string _workspace;
    private readonly PromptQueueCoordinator _queue;
    private readonly Func<string?> _getActiveDraft;

    public WorkstreamCatalogController(WorkspaceConversationStore store, string workspace,
        PromptQueueCoordinator queue, Func<string?> getActiveDraft) {
        _store = store;
        _workspace = workspace;
        _queue = queue;
        _getActiveDraft = getActiveDraft;
        _queue.QueuedTargetChanged += OnTargetChanged;
        _queue.RunningWorkstreamChanged += OnChanged;
        _queue.LastRunWorkstreamChanged += OnChanged;
        _queue.QueueRestored += OnChanged;
        _queue.ViewedWorkstreamChanged += OnChanged;
    }

    public event Action? Changed;
    public string? ViewedId => _queue.ViewedWorkstreamId;
    public string? ExecutionId => _queue.ExecutionWorkstreamId;
    public IReadOnlyList<WorkstreamDescriptor> Workstreams => _store.LoadWorkstreams(_workspace).Workstreams
        .OrderBy(stream => stream.DisplayName, StringComparer.OrdinalIgnoreCase)
        .ThenBy(stream => stream.StableId, StringComparer.Ordinal).ToArray();

    public void Select(string id) => _queue.SelectViewedWorkstream(id);

    public WorkstreamDescriptor Create(string name) {
        var stream = _store.CreateWorkstream(_workspace, name);
        Changed?.Invoke();
        return stream;
    }

    public void Rename(string id, string name) {
        _store.RenameWorkstream(_workspace, id, name);
        _queue.NotifyWorkstreamNamesChanged();
        Changed?.Invoke();
    }

    public bool CanRetarget(string? itemId) => itemId is null ||
        _queue.Queue.Items.Any(item => item.Id == itemId && !item.IsClaimed && !item.IsLocked && !item.IsSystemInjected);

    public string? GetTargetWorkstreamId(string? itemId) => itemId is null
        ? _queue.DraftTargetWorkstreamId
        : _queue.Queue.Items.FirstOrDefault(item => item.Id == itemId)?.TargetWorkstreamStableId;

    public void Target(string? itemId, string targetId) {
        if (itemId is null)
            _queue.SelectDraftTarget(targetId);
        else
            _queue.RetargetQueuedItem(itemId, targetId);
    }

    public WorkstreamDescriptor CreateForTarget(string? itemId) {
        if (!CanRetarget(itemId))
            throw new InvalidOperationException("The queued prompt is no longer available for retargeting.");
        var names = Workstreams.Select(stream => stream.DisplayName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = "New workstream";
        for (var suffix = 2; names.Contains(name); suffix++)
            name = $"New workstream {suffix}";
        var stream = Create(name);
        Target(itemId, stream.StableId);
        if (itemId is not null)
            Select(stream.StableId);
        return stream;
    }

    public string? GetDeletionBlockReason(string id) => _queue.GetDeletionBlockReason(id, _getActiveDraft());

    public static string DeletionConfirmation(string name) =>
        $"Workstream '{name}' will be permanently deleted. There is no undo.";

    public bool Delete(string id, Func<string, bool> confirm) {
        var blocked = GetDeletionBlockReason(id);
        if (blocked is not null)
            throw new InvalidOperationException(blocked);
        var stream = Workstreams.Single(candidate => candidate.StableId == id);
        if (!confirm(DeletionConfirmation(stream.DisplayName)))
            return false;
        // Confirmation runs a nested WPF message loop; execution, queue and draft can change there.
        _queue.DeleteWorkstream(id, _getActiveDraft());
        Changed?.Invoke();
        return true;
    }

    private void OnTargetChanged(PromptQueueItem _) => OnChanged();
    private void OnChanged() => Changed?.Invoke();

    public void Dispose() {
        _queue.QueuedTargetChanged -= OnTargetChanged;
        _queue.RunningWorkstreamChanged -= OnChanged;
        _queue.LastRunWorkstreamChanged -= OnChanged;
        _queue.QueueRestored -= OnChanged;
        _queue.ViewedWorkstreamChanged -= OnChanged;
    }
}

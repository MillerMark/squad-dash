using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadDash;

internal sealed class PromptQueueItem {
    public string Id             { get; internal set; } = Guid.NewGuid().ToString("N");
    public string? TargetWorkstreamStableId { get; internal set; }
    public bool IsClaimed { get; internal set; }
    public string? DispatchError { get; internal set; }
    public string Text           { get; set; } = "";
    public bool   IsDictated     { get; set; }
    public bool   IsFromRemote   { get; set; }
    public bool   IsEditing      { get; set; }
    public bool   IsSystemInjected { get; set; }  // true for auto-injected follow-ups (not user-typed)
    public int    SequenceNumber { get; set; }
    /// <summary>Session-unique creation number. Assigned once at enqueue; never renumbered.</summary>
    public int    QueueNumber    { get; set; }
    public int    CaretIndex     { get; set; }
    public int    SelectionStart { get; set; }
    public int    SelectionLength { get; set; }
    // ── Sim fields (set by /test-queue; ignored by non-sim code paths) ────
    public bool    IsSimEntry       { get; set; }
    public string? SimResponse      { get; set; }
    public int     SimDelaySeconds  { get; set; }
    /// <summary>Optional tag identifying the feature that queued this item (e.g. "branch-indicator").</summary>
    public string? SourceTag        { get; set; }
    /// <summary>True when the item may be inspected and reordered but its contents cannot be edited or sent manually.</summary>
    public bool IsLocked            { get; set; }
    /// <summary>Optional concise tab label for host-managed queue items.</summary>
    public string? DisplayLabel     { get; set; }
    /// <summary>Optional explanatory text shown instead of the operational payload while a locked item is selected.</summary>
    public string? ReadOnlyDisplayText { get; set; }
    /// <summary>True when host policy has preserved this item but temporarily prevents dispatch.</summary>
    public bool IsHeld               { get; set; }
    /// <summary>Stable host-owned reason for <see cref="IsHeld"/>; persisted across restart.</summary>
    public string? HoldReason        { get; set; }
    /// <summary>Durable plan identity for host-managed plan queue items.</summary>
    public string? PlanScopeId       { get; set; }
    /// <summary>Text the item was created with; used to detect substantial user edits during a guided tour.</summary>
    public string? InitialText      { get; set; }
    /// <summary>
    /// True if push-to-talk was used on this item and appended more than 2 words.
    /// Set externally by MainWindow when a PTT result is applied to a TourDummy item.
    /// </summary>
    public bool HasSubstantialVoiceWork { get; set; }
}

internal sealed class PromptQueue {
    private readonly List<PromptQueueItem> _items = new();

    public IReadOnlyList<PromptQueueItem> Items => _items;
    /// <summary>
    /// Items that are still waiting for dispatch and may therefore be presented as queue entries.
    /// A claimed item remains owned internally until its dispatch finishes, but it is no longer
    /// waiting and must not remain available through queue UI actions.
    /// </summary>
    public IReadOnlyList<PromptQueueItem> WaitingItems => _items.Where(item => !item.IsClaimed).ToArray();

    /// <summary>
    /// Returns the first failed user prompt when the supplied draft is an exact retry of it.
    /// Failed items are ordering barriers, so a later failure must not be selected while an
    /// earlier one remains unresolved.
    /// </summary>
    public PromptQueueItem? FindFailedRetryCandidate(string draftText)
    {
        var failed = _items.FirstOrDefault(item => !item.IsClaimed);
        if (failed?.DispatchError is null || failed.IsSystemInjected || failed.IsLocked)
            return null;

        return string.Equals(failed.Text.Trim(), draftText.Trim(), StringComparison.Ordinal)
            ? failed
            : null;
    }

    /// <summary>Fired when an item is removed for any reason (user delete, dispatch, clear).</summary>
    public event Action<PromptQueueItem>? ItemRemoved;

    /// <summary>Fired whenever a new item is added to the queue by any enqueue path.</summary>
    public event EventHandler? ItemEnqueued;
    public event Action<PromptQueueItem>? TargetChanged;
    internal Func<PromptQueueItem, string?>? ResolveEnqueuedTarget { get; set; }
    internal Action<PromptQueueItem>? PersistTargetChange { get; set; }

    private void CaptureTarget(PromptQueueItem item) {
        if (item.DispatchError is null)
            item.TargetWorkstreamStableId ??= ResolveEnqueuedTarget?.Invoke(item);
    }

    public void Retarget(string id, string targetWorkstreamId) {
        if (!Guid.TryParseExact(targetWorkstreamId, "D", out var guid) || guid == Guid.Empty)
            throw new ArgumentException("A stable workstream GUID is required.", nameof(targetWorkstreamId));
        var item = _items.FirstOrDefault(i => i.Id == id)
            ?? throw new InvalidOperationException("The queued item no longer exists.");
        if (item.IsClaimed || item.IsLocked || item.IsSystemInjected)
            throw new InvalidOperationException("Claimed and system-managed prompts cannot be retargeted.");
        var previousTarget = item.TargetWorkstreamStableId;
        var previousError = item.DispatchError;
        try {
            item.TargetWorkstreamStableId = targetWorkstreamId;
            item.DispatchError = null;
            PersistTargetChange?.Invoke(item);
        }
        catch {
            item.TargetWorkstreamStableId = previousTarget;
            item.DispatchError = previousError;
            throw;
        }
        TargetChanged?.Invoke(item);
    }

    public void Enqueue(string text, int seqNum, bool isDictated = false, bool isFromRemote = false, bool isSystemInjected = false, string? sourceTag = null)
    {
        EnqueueItem(new PromptQueueItem { Text = text, SequenceNumber = seqNum, IsDictated = isDictated, IsFromRemote = isFromRemote, IsSystemInjected = isSystemInjected, SourceTag = sourceTag });
    }

    /// <summary>Adds a fully-constructed item (e.g. a sim item) to the back of the queue.</summary>
    public void EnqueueItem(PromptQueueItem item)
    {
        CaptureTarget(item);
        _items.Add(item);
        ItemEnqueued?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Adds a fully-constructed item to the front of the queue.</summary>
    public void EnqueueItemAtFront(PromptQueueItem item)
    {
        CaptureTarget(item);
        _items.Insert(0, item);
        ItemEnqueued?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes and returns the first dispatchable item, or null if none exists.</summary>
    public PromptQueueItem? DequeueFirstReady() {
        if (WorkstreamReviewSession.IsActive)
            return null;
        var item = _items.FirstOrDefault(i => !i.IsEditing && !i.IsHeld && i.SourceTag != "guided-tour-dummy" && i.SourceTag != "guided-tour-type");
        if (item is { IsClaimed: true } || item?.DispatchError is not null)
            return null;
        if (item is not null)
        {
            _items.Remove(item);
            ItemRemoved?.Invoke(item);
        }
        return item;
    }

    public void Remove(string id) {
        var item = _items.FirstOrDefault(i => i.Id == id);
        if (item is not null)
        {
            _items.Remove(item);
            ItemRemoved?.Invoke(item);
        }
    }

    /// <summary>Inserts a new item at index 0, making it the next item to dispatch.</summary>
    public PromptQueueItem EnqueueAtFront(
        string text,
        int seqNum,
        string? sourceTag = null,
        bool isSystemInjected = false) {
        var item = new PromptQueueItem
        {
            Text = text,
            SequenceNumber = seqNum,
            SourceTag = sourceTag,
            IsSystemInjected = isSystemInjected,
        };
        CaptureTarget(item);
        _items.Insert(0, item);
        ItemEnqueued?.Invoke(this, EventArgs.Empty);
        return item;
    }

    /// <summary>
    /// Moves the item with the given id to the front of the queue (index 0),
    /// making it the next item to be dispatched.
    /// </summary>
    public void MoveToFront(string id) {
        var index = _items.FindIndex(i => i.Id == id);
        if (index <= 0) return; // already first or not found
        var item = _items[index];
        if (item.IsClaimed) return;
        _items.RemoveAt(index);
        _items.Insert(0, item);
    }

    /// <summary>
    /// Moves the item with <paramref name="id"/> to <paramref name="newIndex"/> within the
    /// internal list.  The index is applied <em>after</em> the item has been removed, so
    /// valid values are 0 … Count-1.  Out-of-range values are clamped automatically.
    /// </summary>
    public void Reorder(string id, int newIndex)
    {
        var item = _items.FirstOrDefault(i => i.Id == id);
        if (item is null || item.IsClaimed) return;
        _items.Remove(item);
        newIndex = Math.Clamp(newIndex, 0, _items.Count);
        _items.Insert(newIndex, item);
    }

    /// <summary>
    /// Reassigns SequenceNumber values 1..N in current list order.
    /// Call after any reordering operation.
    /// </summary>
    public void RenumberSequentially(){
        for (int i = 0; i < _items.Count; i++)
            _items[i].SequenceNumber = i + 1;
    }

    /// <summary>
    /// Removes all items whose <see cref="PromptQueueItem.SourceTag"/> matches <paramref name="tag"/>.
    /// </summary>
    /// <returns>The number of removed items.</returns>
    public int RemoveByTag(string tag)
    {
        var toRemove = _items.Where(i => i.SourceTag == tag).ToList();
        foreach (var item in toRemove)
        {
            _items.Remove(item);
            ItemRemoved?.Invoke(item);
        }

        return toRemove.Count;
    }

    /// <summary>
    /// Removes only host-managed items owned by one plan. Queue pause remains independent: this
    /// retracts obsolete plan turns without disturbing user prompts or another plan's continuation.
    /// </summary>
    public int RemoveByTagAndPlanScope(string tag, string planId)
    {
        var toRemove = _items.Where(item =>
            string.Equals(item.SourceTag, tag, StringComparison.Ordinal) &&
            string.Equals(item.PlanScopeId, planId, StringComparison.Ordinal)).ToList();
        foreach (var item in toRemove)
        {
            _items.Remove(item);
            ItemRemoved?.Invoke(item);
        }

        return toRemove.Count;
    }

    /// <summary>
    /// Removes every item while preserving the same removal notifications used by
    /// dispatch and user deletion. Used when detaching a window from one workspace
    /// before hydrating another workspace's queue.
    /// </summary>
    public void Clear()
    {
        var removed = _items.ToArray();
        _items.Clear();
        foreach (var item in removed)
            ItemRemoved?.Invoke(item);
    }

    /// <summary>Removes a specific item instance from the queue.</summary>
    public void RemoveItem(PromptQueueItem item)
    {
        if (_items.Remove(item))
            ItemRemoved?.Invoke(item);
    }

    public bool HasReadyItems => !WorkstreamReviewSession.IsActive && _items.Any(i => !i.IsEditing && !i.IsHeld);

    /// <summary>
    /// Selects the next item that may dispatch automatically. Selecting an editable
    /// first item intentionally holds the queue, but selecting a locked host-managed
    /// item is only an inspection state and must not prevent its dispatch.
    /// </summary>
    public PromptQueueItem? GetAutoDispatchCandidate(
        string? activeTabId,
        bool manuallyPaused,
        params string[] excludedSourceTags)
    {
        if (WorkstreamReviewSession.IsActive || manuallyPaused)
            return null;

        if (_items.Count > 0 &&
            string.Equals(_items[0].Id, activeTabId, StringComparison.Ordinal) &&
            !_items[0].IsLocked)
            return null;

        foreach (var item in _items)
        {
            if (item.IsClaimed || item.DispatchError is not null)
                return null;
            if (item.IsHeld)
                continue;
            if (item.IsEditing && !item.IsLocked)
                continue;
            if (excludedSourceTags.Contains(item.SourceTag, StringComparer.Ordinal))
                continue;
            if (string.Equals(item.Id, activeTabId, StringComparison.Ordinal) && !item.IsLocked)
                continue;
            return item;
        }

        return null;
    }

    /// <summary>A loop may resume only after every queued item has actually left the queue.</summary>
    public bool IsDrained => _items.Count == 0;

    public int Count => _items.Count;
}

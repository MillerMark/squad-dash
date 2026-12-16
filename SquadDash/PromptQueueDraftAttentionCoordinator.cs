namespace SquadDash;

internal enum PromptQueueDraftAttentionCommandKind
{
    None,
    ShowCorrectionDraftCallout,
    CloseCorrectionDraftCallout,
}

internal sealed record PromptQueueDraftAttentionCommand(
    PromptQueueDraftAttentionCommandKind Kind,
    string? QueueItemId = null,
    long Version = 0)
{
    internal static readonly PromptQueueDraftAttentionCommand None = new(
        PromptQueueDraftAttentionCommandKind.None);
}

/// <summary>
/// Owns the attention lifecycle for a plan-correction draft. UI code only renders the
/// resulting command and never decides whether a tab transition requires attention.
/// </summary>
internal sealed class PromptQueueDraftAttentionCoordinator
{
    internal const string CorrectionDraftSourceTag = "plan-recovery-correction-draft";

    private string? _attentionItemId;
    private long _version;

    internal PromptQueueDraftAttentionCommand OnActiveTabChanged(
        string? previousTabId,
        string? activeTabId,
        IReadOnlyList<PromptQueueItem> waitingItems)
    {
        if (string.Equals(previousTabId, activeTabId, StringComparison.Ordinal))
            return PromptQueueDraftAttentionCommand.None;

        var activeItem = Find(waitingItems, activeTabId);
        if (IsCorrectionDraft(activeItem))
        {
            _version++;
            _attentionItemId = null;
            return new PromptQueueDraftAttentionCommand(
                PromptQueueDraftAttentionCommandKind.CloseCorrectionDraftCallout,
                Version: _version);
        }

        var previousItem = Find(waitingItems, previousTabId);
        if (!IsCorrectionDraft(previousItem))
            return PromptQueueDraftAttentionCommand.None;

        _version++;
        _attentionItemId = previousItem!.Id;
        return new PromptQueueDraftAttentionCommand(
            PromptQueueDraftAttentionCommandKind.ShowCorrectionDraftCallout,
            previousItem.Id,
            _version);
    }

    internal bool ShouldShow(
        string queueItemId,
        long version,
        string? activeTabId,
        IReadOnlyList<PromptQueueItem> waitingItems) =>
        _version == version &&
        string.Equals(_attentionItemId, queueItemId, StringComparison.Ordinal) &&
        !string.Equals(activeTabId, queueItemId, StringComparison.Ordinal) &&
        IsCorrectionDraft(Find(waitingItems, queueItemId));

    internal static bool IsCorrectionDraftActive(
        string? activeTabId,
        IReadOnlyList<PromptQueueItem> waitingItems) =>
        IsCorrectionDraft(Find(waitingItems, activeTabId));

    /// <summary>
    /// Clears attention when the correction is selected, submitted, deleted, or removed during
    /// workspace hydration. Returns true when the UI should close its current callout.
    /// </summary>
    internal bool Reconcile(
        string? activeTabId,
        IReadOnlyList<PromptQueueItem> waitingItems)
    {
        if (_attentionItemId is null)
            return false;

        if (!string.Equals(activeTabId, _attentionItemId, StringComparison.Ordinal) &&
            IsCorrectionDraft(Find(waitingItems, _attentionItemId)))
            return false;

        _version++;
        _attentionItemId = null;
        return true;
    }

    private static PromptQueueItem? Find(
        IReadOnlyList<PromptQueueItem> waitingItems,
        string? itemId) =>
        itemId is null
            ? null
            : waitingItems.FirstOrDefault(item =>
                string.Equals(item.Id, itemId, StringComparison.Ordinal));

    private static bool IsCorrectionDraft(PromptQueueItem? item) =>
        item is { IsEditing: true, IsLocked: false } &&
        string.Equals(
            item.SourceTag,
            CorrectionDraftSourceTag,
            StringComparison.Ordinal);
}

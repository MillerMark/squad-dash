namespace SquadDash;

/// <summary>
/// Presents editable queue items without changing their durable, semantic display labels.
/// </summary>
internal static class PromptQueueAttentionPresentation
{
    internal const string CorrectionDraftCalloutMarkdown =
        "**This correction is still a draft**\n\n" +
        "Select this prompt, confirm the guidance, then press **Enter** or click **Send**.\n\n" +
        "It will not be sent automatically.";

    internal static string BuildTabLabel(PromptQueueItem item, string label) =>
        item.IsEditing && !item.IsLocked
            ? $"✎ {label}"
            : label;

    internal static string? BuildWaitingForEditsStatus(
        IReadOnlyList<PromptQueueItem> waitingItems)
    {
        var head = waitingItems.FirstOrDefault();
        if (head is not { IsEditing: true, IsLocked: false })
            return null;

        var label = string.IsNullOrWhiteSpace(head.DisplayLabel)
            ? $"Queue #{head.QueueNumber}"
            : head.DisplayLabel.Trim();
        return $"Waiting for edits on \"{label}\"";
    }
}

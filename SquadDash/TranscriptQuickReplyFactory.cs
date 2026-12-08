using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace SquadDash;

internal enum QuickReplyTone
{
    Default,
    Warning,
    Destructive,
}

internal sealed record PendingDecomposeExecutionTag(string GroupId, string Revision);
internal sealed record PendingDecomposePlanLinkTag(string GroupId, string Revision);
internal sealed record PlanPauseRequestedTag(string PlanId, string Revision);
internal sealed record PendingDecomposeInboxBannerTag(string GroupId, string Revision);
internal sealed record PlanStagingFailureTag(string? GroupId);
internal sealed record DecomposeRecoveryTag(string GroupId, string Revision, string TaskId);
internal sealed class DecomposeRecoveryCardTag : ICopyable
{
    private readonly List<FrameworkElement> _actionSurfaces = [];

    internal DecomposeRecoveryCardTag(
        DecomposeRecoveryTag identity,
        FrameworkElement actionsPanel)
    {
        Identity = identity;
        ActionsPanel = actionsPanel;
        _actionSurfaces.Add(actionsPanel);
    }

    internal DecomposeRecoveryTag Identity { get; }
    internal FrameworkElement ActionsPanel { get; }
    internal void RegisterActionSurface(FrameworkElement actionSurface)
    {
        if (!_actionSurfaces.Contains(actionSurface))
            _actionSurfaces.Add(actionSurface);
    }

    internal void SetActionsEnabled(bool isEnabled)
    {
        foreach (var actionSurface in _actionSurfaces)
            actionSurface.IsEnabled = isEnabled;
    }

    internal void HideActions()
    {
        foreach (var actionSurface in _actionSurfaces)
            actionSurface.Visibility = Visibility.Collapsed;
    }

    internal string CopyText { get; set; } = string.Empty;
    internal Func<string>? CopyTextProvider { get; set; }
    public string GetCopyText() => TranscriptCopyService.AppendQuickReplyLabels(
        CopyTextProvider?.Invoke() ?? CopyText,
        _actionSurfaces.ToArray());
}
internal sealed record PlanGateApprovalTag(string PlanId, string GateId);
internal sealed record PlanRevisionApprovalTag(string PlanId, string ProposalId);
internal sealed record PlanPreflightRecoveryTag(string GroupId, string Revision, string? Action = null);
internal sealed record PlanPreflightRecoveryReceiptTag(string GroupId, string Revision, DateTimeOffset ResolvedAt);
internal sealed record TranscriptProtocolJsonIndicatorTag(string Marker);

/// <summary>
/// Shared sizing policy for UI cards embedded in a transcript FlowDocument. Stretching the card
/// lets WPF remeasure it whenever the transcript width changes; no per-card resize subscription is
/// required and historical cards remain responsive.
/// </summary>
internal static class TranscriptCardLayout
{
    private static readonly DependencyProperty HostContainerProperty = DependencyProperty.RegisterAttached(
        "HostContainer",
        typeof(BlockUIContainer),
        typeof(TranscriptCardLayout));
    private static readonly DependencyProperty CopyableProperty = DependencyProperty.RegisterAttached(
        "Copyable",
        typeof(ICopyable),
        typeof(TranscriptCardLayout));

    internal static T MakeResponsive<T>(T card) where T : FrameworkElement
    {
        card.Width = double.NaN;
        card.MaxWidth = double.PositiveInfinity;
        card.HorizontalAlignment = HorizontalAlignment.Stretch;
        return card;
    }

    internal static BlockUIContainer CreateContainer(
        UIElement child,
        object? tag = null,
        Thickness? margin = null)
    {
        if (child is FrameworkElement element)
            MakeResponsive(element);

        // Focusable content inside a BlockUIContainer (notably hyperlinks in the
        // selectable recovery-card viewer) can ask WPF to bring its entire host into
        // view on mouse-down.  When the top of a tall card is above the viewport, that
        // ancestor scroll consumes the user's apparent click and can move the link out
        // of reach.  Pointer clicks already identify exactly what the user wants to
        // interact with, so keep the viewport stable for that request.  Keyboard focus
        // and explicit, programmatic BringIntoView calls remain available.
        child.AddHandler(
            FrameworkElement.RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler((_, e) =>
            {
                if (ShouldSuppressPointerBringIntoView(Mouse.LeftButton))
                    e.Handled = true;
            }),
            handledEventsToo: true);

        var container = new BlockUIContainer(child)
        {
            Margin = margin ?? new Thickness(0, 2, 0, 10),
            Tag = tag,
        };
        child.SetValue(HostContainerProperty, container);
        if (tag is not ICopyable && child is Border)
            child.SetValue(CopyableProperty, new VisualTranscriptCardCopyData(child));
        return container;
    }

    internal static bool ShouldSuppressPointerBringIntoView(MouseButtonState leftButton) =>
        leftButton == MouseButtonState.Pressed;

    /// <summary>Finds the transcript container that owns a clicked card descendant.</summary>
    internal static BlockUIContainer? FindContainer(DependencyObject? origin)
    {
        for (var current = origin; current is not null;)
        {
            if (current is BlockUIContainer direct)
                return direct;
            if (current.GetValue(HostContainerProperty) is BlockUIContainer registered)
                return registered;

            DependencyObject? parent = null;
            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
                parent = VisualTreeHelper.GetParent(current);
            current = parent ?? LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    internal static bool IsCard(BlockUIContainer? container) =>
        container is not null && (container.Tag is ICopyable || container.Child is Border);

    internal static ICopyable? GetCopyable(BlockUIContainer container) =>
        container.Tag as ICopyable ?? container.Child.GetValue(CopyableProperty) as ICopyable;
}

internal sealed class VisualTranscriptCardCopyData(UIElement card) : ICopyable
{
    public string GetCopyText() => TranscriptCopyService.BuildVisualCardText(card) ?? string.Empty;
}

/// <summary>Creates consistently styled, transcript-scaled quick-reply controls.</summary>
internal static class TranscriptQuickReplyFactory
{
    private static readonly DependencyProperty IsQuickReplyButtonProperty = DependencyProperty.RegisterAttached(
        "IsQuickReplyButton",
        typeof(bool),
        typeof(TranscriptQuickReplyFactory),
        new PropertyMetadata(false));

    internal static int RemovePlanStagingFailureNotices(
        BlockCollection blocks,
        string groupId,
        bool includeLegacy = true)
    {
        var removed = 0;
        foreach (var block in blocks.ToArray())
        {
            var isMatchingLiveFailure = block.Tag is PlanStagingFailureTag failureTag &&
                                        (string.Equals(failureTag.GroupId, groupId, StringComparison.Ordinal) ||
                                         includeLegacy && string.IsNullOrWhiteSpace(failureTag.GroupId));
            var isMatchingRestoredFailure = block.Tag is TranscriptHostNoticeEntry notice &&
                                            PlanProposalTranscriptPolicy.IsStagingFailureNotice(
                                                notice.Text,
                                                groupId,
                                                includeLegacy);
            if (isMatchingLiveFailure || isMatchingRestoredFailure)
            {
                blocks.Remove(block);
                removed++;
                continue;
            }

            if (block is Section section)
                removed += RemovePlanStagingFailureNotices(
                    section.Blocks,
                    groupId,
                    includeLegacy);
        }

        return removed;
    }

    private sealed class ContainerMarker
    {
        internal static readonly ContainerMarker Instance = new();
    }

    internal static Button CreateButton(
        object content,
        double transcriptFontSize,
        object? tag = null,
        object? toolTip = null,
        QuickReplyTone tone = QuickReplyTone.Default)
    {
        var button = new Button
        {
            Content = content,
            Tag = tag,
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(10, 4, 10, 4),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            MinHeight = 28,
            ToolTip = toolTip,
        };
        button.SetValue(IsQuickReplyButtonProperty, true);
        var styleKey = tone switch
        {
            QuickReplyTone.Warning => "QuickReplyWarningButtonStyle",
            QuickReplyTone.Destructive => "QuickReplyDestructiveButtonStyle",
            _ => "QuickReplyButtonStyle",
        };
        if (Application.Current?.TryFindResource(styleKey) is Style style)
            button.Style = style;

        // QuickReplyButtonStyle follows the environment scale. Transcript buttons additionally
        // follow the independently zoomable transcript font, just like transcript prose.
        button.FontSize = transcriptFontSize;
        var resourcePrefix = tone switch
        {
            QuickReplyTone.Warning => "QuickReplyWarning",
            QuickReplyTone.Destructive => "QuickReplyDestructive",
            _ => "QuickReply",
        };
        button.SetResourceReference(Control.BackgroundProperty, resourcePrefix + "Surface");
        button.SetResourceReference(Control.ForegroundProperty, resourcePrefix + "Text");
        button.SetResourceReference(Control.BorderBrushProperty, resourcePrefix + "Border");
        return button;
    }

    internal static IReadOnlyList<string> FindVisibleQuickReplyLabels(UIElement root)
    {
        var labels = new List<string>();
        AppendVisibleQuickReplyLabels(root, labels, ancestorsVisible: true);
        return labels;
    }

    private static void AppendVisibleQuickReplyLabels(
        DependencyObject element,
        ICollection<string> labels,
        bool ancestorsVisible)
    {
        var visible = ancestorsVisible &&
                      (element is not UIElement uiElement || uiElement.Visibility == Visibility.Visible);
        if (!visible)
            return;

        if (element is Button button &&
            Equals(button.GetValue(IsQuickReplyButtonProperty), true) &&
            ResolveButtonLabel(button.Content) is { Length: > 0 } label)
        {
            labels.Add(label);
            return;
        }

        var childCount = VisualTreeHelper.GetChildrenCount(element);
        for (var index = 0; index < childCount; index++)
            AppendVisibleQuickReplyLabels(VisualTreeHelper.GetChild(element, index), labels, visible);
    }

    private static string? ResolveButtonLabel(object? content) => content switch
    {
        string text => text.Trim(),
        TextBlock textBlock => string.IsNullOrWhiteSpace(textBlock.Text)
            ? TranscriptCopyService.ExtractInlineText(textBlock.Inlines).Trim()
            : textBlock.Text.Trim(),
        _ => content?.ToString()?.Trim(),
    };

    internal static QuickReplyTone ParseTone(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "warning" => QuickReplyTone.Warning,
        "destructive" => QuickReplyTone.Destructive,
        _ => QuickReplyTone.Default,
    };

    internal static BlockUIContainer CreateContainer(UIElement child, object? tag = null) =>
        TranscriptCardLayout.CreateContainer(child, tag ?? ContainerMarker.Instance);

    internal static bool IsQuickReplyContainer(BlockUIContainer container) =>
        container.Tag is QuickReplyCopyData or PendingDecomposeExecutionTag or DecomposeRecoveryTag or DecomposeRecoveryCardTag or
            PlanGateApprovalTag or PlanRevisionApprovalTag or PlanPreflightRecoveryTag or TranscriptApprovalCardTag or ContainerMarker;

    /// <summary>
    /// Removes every approval-card container owned by one durable plan, including historical cards
    /// that are no longer present in the live-card registry and cards nested inside restored turns.
    /// Cards for other plans and ordinary transcript content are preserved.
    /// </summary>
    internal static int RemovePlanApprovalContainers(BlockCollection blocks, string planId)
    {
        var removed = 0;
        foreach (var block in blocks.ToArray())
        {
            var matchesPlan = block.Tag switch
            {
                TranscriptApprovalCardTag tag => string.Equals(tag.PlanId, planId, StringComparison.Ordinal),
                PlanGateApprovalTag tag => string.Equals(tag.PlanId, planId, StringComparison.Ordinal),
                PlanRevisionApprovalTag tag => string.Equals(tag.PlanId, planId, StringComparison.Ordinal),
                _ => false,
            };
            if (matchesPlan)
            {
                blocks.Remove(block);
                removed++;
                continue;
            }

            if (block is Section section)
                removed += RemovePlanApprovalContainers(section.Blocks, planId);
        }

        return removed;
    }

    internal static void RemovePendingDecomposeExecutionContainers(
        BlockCollection blocks,
        Func<PendingDecomposeExecutionTag, Block?>? createMissingPlanLink = null)
    {
        foreach (var block in blocks.ToArray())
        {
            if (block is BlockUIContainer { Tag: PendingDecomposeExecutionTag executionTag })
            {
                var hasMatchingLink = block.PreviousBlock?.Tag is PendingDecomposePlanLinkTag linkTag &&
                                      string.Equals(linkTag.GroupId, executionTag.GroupId, StringComparison.Ordinal) &&
                                      string.Equals(linkTag.Revision, executionTag.Revision, StringComparison.Ordinal);
                if (!hasMatchingLink && createMissingPlanLink?.Invoke(executionTag) is { } linkBlock)
                    blocks.InsertBefore(block, linkBlock);
                blocks.Remove(block);
                continue;
            }

            if (block is Section section)
                RemovePendingDecomposeExecutionContainers(section.Blocks, createMissingPlanLink);
        }
    }

    /// <summary>
    /// Removes every live pause-request action card for one plan, including cards nested in a
    /// materialized transcript turn. The explanatory transcript message remains as history.
    /// </summary>
    internal static int RemovePlanPauseRequestedContainers(BlockCollection blocks, string planId)
    {
        var removed = 0;
        foreach (var block in blocks.ToArray())
        {
            if (block is BlockUIContainer { Tag: PlanPauseRequestedTag tag } &&
                string.Equals(tag.PlanId, planId, StringComparison.Ordinal))
            {
                blocks.Remove(block);
                removed++;
                continue;
            }

            if (block is Section section)
                removed += RemovePlanPauseRequestedContainers(section.Blocks, planId);
        }

        return removed;
    }

    /// <summary>
    /// Replaces every historical link/action surface for one pending plan with a single
    /// authoritative surface at the end of the transcript. This is used after restart,
    /// when the durable pending-plan store—not the position of its original turn—owns
    /// whether actions are still available.
    /// </summary>
    internal static void ReplacePendingDecomposeExecutionSurface(
        BlockCollection blocks,
        string groupId,
        Block planLink,
        BlockUIContainer actions)
    {
        RemovePendingDecomposeExecutionSurface(blocks, groupId);
        blocks.Add(planLink);
        blocks.Add(actions);
    }

    /// <summary>
    /// Rebinds an existing pending-plan receipt and its actions to a newer revision while
    /// preserving the position of the first historical surface. Returns false when the
    /// transcript has no surface for that plan, so a background revision change cannot make
    /// an Inbox-owned or otherwise hidden decision look like a new transcript response.
    /// </summary>
    internal static bool RefreshPendingDecomposeExecutionSurface(
        BlockCollection blocks,
        string groupId,
        Block planLink,
        BlockUIContainer actions)
    {
        var inserted = false;
        RefreshPendingDecomposeExecutionSurfaceCore(
            blocks,
            groupId,
            planLink,
            actions,
            ref inserted);
        return inserted;
    }

    private static void RefreshPendingDecomposeExecutionSurfaceCore(
        BlockCollection blocks,
        string groupId,
        Block planLink,
        BlockUIContainer actions,
        ref bool inserted)
    {
        foreach (var block in blocks.ToArray())
        {
            var isMatchingLink = block.Tag is PendingDecomposePlanLinkTag linkTag &&
                                 string.Equals(linkTag.GroupId, groupId, StringComparison.Ordinal);
            var isMatchingActions = block.Tag is PendingDecomposeExecutionTag executionTag &&
                                    string.Equals(executionTag.GroupId, groupId, StringComparison.Ordinal);
            if (isMatchingLink || isMatchingActions)
            {
                if (!inserted)
                {
                    blocks.InsertBefore(block, planLink);
                    blocks.InsertAfter(planLink, actions);
                    inserted = true;
                }
                blocks.Remove(block);
                continue;
            }

            if (block is Section section)
                RefreshPendingDecomposeExecutionSurfaceCore(
                    section.Blocks,
                    groupId,
                    planLink,
                    actions,
                    ref inserted);
        }
    }

    /// <summary>
    /// Replaces a pending plan's historical receipt and action card with one compact Inbox
    /// receipt at the position of the first historical surface. Returns false when no surface
    /// survived transcript hydration; callers should not invent a new transcript position.
    /// </summary>
    internal static bool ReplacePendingDecomposeExecutionSurfaceWithInboxBanner(
        BlockCollection blocks,
        string groupId,
        Block banner)
    {
        var inserted = false;
        ReplacePendingDecomposeExecutionSurfaceWithInboxBannerCore(
            blocks,
            groupId,
            banner,
            ref inserted);
        return inserted;
    }

    private static void ReplacePendingDecomposeExecutionSurfaceWithInboxBannerCore(
        BlockCollection blocks,
        string groupId,
        Block banner,
        ref bool inserted)
    {
        foreach (var block in blocks.ToArray())
        {
            var isMatchingSurface =
                block.Tag is PendingDecomposePlanLinkTag linkTag &&
                string.Equals(linkTag.GroupId, groupId, StringComparison.Ordinal) ||
                block.Tag is PendingDecomposeExecutionTag executionTag &&
                string.Equals(executionTag.GroupId, groupId, StringComparison.Ordinal) ||
                block.Tag is PendingDecomposeInboxBannerTag bannerTag &&
                string.Equals(bannerTag.GroupId, groupId, StringComparison.Ordinal);

            if (isMatchingSurface)
            {
                if (!inserted)
                {
                    blocks.InsertBefore(block, banner);
                    inserted = true;
                }
                blocks.Remove(block);
                continue;
            }

            if (block is Section section)
                ReplacePendingDecomposeExecutionSurfaceWithInboxBannerCore(
                    section.Blocks,
                    groupId,
                    banner,
                    ref inserted);
        }
    }

    internal static bool ContainsPendingDecomposeExecutionSurface(
        BlockCollection blocks,
        string groupId,
        string revision)
    {
        foreach (var block in blocks)
        {
            if (block.Tag is PendingDecomposePlanLinkTag linkTag &&
                string.Equals(linkTag.GroupId, groupId, StringComparison.Ordinal) &&
                string.Equals(linkTag.Revision, revision, StringComparison.Ordinal))
            {
                return true;
            }
            if (block.Tag is PendingDecomposeExecutionTag executionTag &&
                string.Equals(executionTag.GroupId, groupId, StringComparison.Ordinal) &&
                string.Equals(executionTag.Revision, revision, StringComparison.Ordinal))
            {
                return true;
            }
            if (block is Section section &&
                ContainsPendingDecomposeExecutionSurface(section.Blocks, groupId, revision))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ContainsPlanPreflightRecovery(
        BlockCollection blocks,
        string groupId,
        string revision,
        Func<string?, bool>? actionPredicate = null)
    {
        foreach (var block in blocks)
        {
            if (block.Tag is PlanPreflightRecoveryTag tag &&
                string.Equals(tag.GroupId, groupId, StringComparison.Ordinal) &&
                string.Equals(tag.Revision, revision, StringComparison.Ordinal) &&
                (actionPredicate is null || actionPredicate(tag.Action)))
            {
                return true;
            }
            if (block is Section section &&
                ContainsPlanPreflightRecovery(section.Blocks, groupId, revision, actionPredicate))
            {
                return true;
            }
        }

        return false;
    }

    private static void RemovePendingDecomposeExecutionSurface(BlockCollection blocks, string groupId)
    {
        foreach (var block in blocks.ToArray())
        {
            var isMatchingLink = block.Tag is PendingDecomposePlanLinkTag linkTag &&
                                 string.Equals(linkTag.GroupId, groupId, StringComparison.Ordinal);
            var isMatchingActions = block.Tag is PendingDecomposeExecutionTag executionTag &&
                                    string.Equals(executionTag.GroupId, groupId, StringComparison.Ordinal);
            if (isMatchingLink || isMatchingActions)
            {
                blocks.Remove(block);
                continue;
            }

            if (block is Section section)
                RemovePendingDecomposeExecutionSurface(section.Blocks, groupId);
        }
    }

    internal static void RemoveDecomposeRecoveryContainers(BlockCollection blocks)
    {
        foreach (var block in blocks.ToArray())
        {
            if (block is BlockUIContainer { Tag: DecomposeRecoveryTag } or
                BlockUIContainer { Tag: DecomposeRecoveryCardTag } or
                Section { Tag: DecomposeRecoveryTag })
                blocks.Remove(block);
            else if (block is Section section)
                RemoveDecomposeRecoveryContainers(section.Blocks);
        }
    }

    internal static void RemoveDecomposeRecoveryContainers(BlockCollection blocks, string groupId)
    {
        foreach (var block in blocks.ToArray())
        {
            var matchesSurface = block is Section { Tag: DecomposeRecoveryTag sectionTag } &&
                                 string.Equals(sectionTag.GroupId, groupId, StringComparison.Ordinal);
            var matchesActions = block is BlockUIContainer { Tag: DecomposeRecoveryTag actionTag } &&
                                 string.Equals(actionTag.GroupId, groupId, StringComparison.Ordinal);
            var matchesCard = block is BlockUIContainer { Tag: DecomposeRecoveryCardTag cardTag } &&
                              string.Equals(cardTag.Identity.GroupId, groupId, StringComparison.Ordinal);
            if (matchesSurface || matchesActions || matchesCard)
            {
                blocks.Remove(block);
                continue;
            }

            if (block is Section section)
                RemoveDecomposeRecoveryContainers(section.Blocks, groupId);
        }
    }

    /// <summary>
    /// Removes only the actionable controls from an existing recovery surface for one plan.
    /// The explanatory narrative and plan link remain in the transcript while a newer,
    /// more specific recovery card becomes the single owner of the next action.
    /// </summary>
    internal static void RemoveDecomposeRecoveryActions(BlockCollection blocks, string groupId)
    {
        foreach (var block in blocks.ToArray())
        {
            if (block is BlockUIContainer { Tag: DecomposeRecoveryTag tag } &&
                string.Equals(tag.GroupId, groupId, StringComparison.Ordinal))
            {
                blocks.Remove(block);
                continue;
            }
            if (block is BlockUIContainer { Tag: DecomposeRecoveryCardTag cardTag } &&
                string.Equals(cardTag.Identity.GroupId, groupId, StringComparison.Ordinal))
            {
                cardTag.HideActions();
                continue;
            }

            if (block is Section section)
                RemoveDecomposeRecoveryActions(section.Blocks, groupId);
        }
    }

    internal static IEnumerable<Button> EnumerateButtons(DependencyObject root)
    {
        if (root is Button button)
            yield return button;

        var children = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < children; index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
            foreach (var descendant in EnumerateButtons(child))
                yield return descendant;
        }
    }

    internal static void RemoveProtocolJsonIndicators(BlockCollection blocks)
    {
        foreach (var block in blocks.ToArray())
        {
            if (block.Tag is TranscriptProtocolJsonIndicatorTag)
            {
                blocks.Remove(block);
                continue;
            }
            if (block is Section section)
                RemoveProtocolJsonIndicators(section.Blocks);
        }
    }

    /// <summary>
    /// Returns the actionable buttons from the newest transcript quick-reply container,
    /// including buttons hosted inside rich approval and recovery cards.
    /// </summary>
    internal static IReadOnlyList<Button> FindLatestActionButtons(BlockCollection blocks)
    {
        foreach (var block in blocks.Cast<Block>().Reverse())
        {
            if (block is Section section)
            {
                var nested = FindLatestActionButtons(section.Blocks);
                if (nested.Count > 0) return nested;
            }

            if (block is not BlockUIContainer container ||
                !IsQuickReplyContainer(container) ||
                container.Child is not DependencyObject child)
                continue;
            var buttons = EnumerateButtons(child)
                .Where(button => button.Visibility == Visibility.Visible &&
                                 button.IsEnabled &&
                                 button.Content is string)
                .ToArray();
            if (buttons.Length > 0) return buttons;
        }
        return [];
    }
}

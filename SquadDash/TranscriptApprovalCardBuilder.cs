using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace SquadDash;

/// <summary>Tag stored on the transcript card's <see cref="BlockUIContainer"/> for identity tracking.</summary>
internal sealed record TranscriptApprovalCardTag(string PlanId, string GateId, int Version);

/// <summary>
/// Builds a themed, font-aware WPF card for a plan approval gate that can be inserted
/// into the coordinator transcript as a <see cref="BlockUIContainer"/>.
/// </summary>
internal static class TranscriptApprovalCardBuilder
{
    internal const string ReviewItemNoteToolTipText =
        "Notes for unapproved or unanswered items inform the fix, while notes for approved items can be revisited on plan completion.";

    internal static FrameworkElement? FindContextMenuOwner(
        DependencyObject? element,
        string menuHeader)
    {
        var current = element;
        while (current is not null)
        {
            if (current is FrameworkElement { ContextMenu: { } menu } owner &&
                menu.Items.OfType<MenuItem>().Any(item =>
                    string.Equals(item.Header?.ToString(), menuHeader, StringComparison.Ordinal)))
                return owner;

            if (current is not Visual and not System.Windows.Media.Media3D.Visual3D)
                current = (current as FrameworkContentElement)?.Parent ??
                          (current as FrameworkElement)?.Parent;
            else
                current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    internal static bool ShouldDeferContextMenuToEditableTextBox(
        DependencyObject? clickSource,
        [NotNullWhen(true)] out TextBox? editableTextBox)
    {
        editableTextBox = FindVisualAncestorOrSelf<TextBox>(clickSource);
        return editableTextBox is not null &&
            !"codeblock".Equals(editableTextBox.Tag as string) &&
            editableTextBox.IsEnabled &&
            !editableTextBox.IsReadOnly;
    }

    private static T? FindVisualAncestorOrSelf<T>(DependencyObject? element)
        where T : DependencyObject
    {
        var current = element;
        while (current is not null)
        {
            if (current is T match)
                return match;

            if (current is not Visual and not System.Windows.Media.Media3D.Visual3D)
                current = (current as FrameworkContentElement)?.Parent ??
                          (current as FrameworkElement)?.Parent;
            else
                current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    /// <summary>Result of building the card, with handles for later update/disable.</summary>
    internal sealed class CardResult
    {
        /// <summary>The <see cref="BlockUIContainer"/> to insert into the transcript <see cref="FlowDocument"/>.</summary>
        internal BlockUIContainer Container { get; init; } = null!;

        /// <summary>The visible card chrome hosted by <see cref="Container"/>.</summary>
        internal FrameworkElement RootElement { get; init; } = null!;

        /// <summary>The primary approve button — disable when processing.</summary>
        internal Button ApproveButton { get; init; } = null!;

        /// <summary>Title describing whether approval is still required or has been acquired.</summary>
        internal TextBlock TitleBlock { get; init; } = null!;

        /// <summary>Optional action that starts a free-form follow-up-step conversation.</summary>
        internal Button? RequestChangesButton { get; init; }

        /// <summary>Optional action scoped to currently unapproved human-verification items.</summary>
        internal Button? AddressUncheckedItemsButton { get; init; }

        /// <summary>Optional note text box where the user can add a comment before approving.</summary>
        internal TextBox NoteTextBox { get; init; } = null!;

        /// <summary>Editable note section; hidden after the approval has been recorded.</summary>
        internal FrameworkElement NoteSection { get; init; } = null!;

        /// <summary>Read-only persisted note shown after approval, when one was supplied.</summary>
        internal TextBlock ResolutionNote { get; init; } = null!;

        /// <summary>Semi-transparent overlay shown during async approval processing.</summary>
        internal Border SpinnerOverlay { get; init; } = null!;

        /// <summary>Panel containing the approve button and any future action buttons.</summary>
        internal WrapPanel ActionsPanel { get; init; } = null!;

        /// <summary>Chrome-free check shown after the approval action has resolved.</summary>
        internal TextBlock ResolvedIndicator { get; init; } = null!;

        /// <summary>Live status shown while a change request is being described or reworked.</summary>
        internal TextBlock ReworkIndicator { get; init; } = null!;

        /// <summary>Root content stack containing all card sections.</summary>
        internal StackPanel ContentStack { get; init; } = null!;

        /// <summary>Link that opens the plan represented by this approval request.</summary>
        internal Hyperlink PlanLink { get; init; } = null!;

        /// <summary>Prominent human-facing question describing the observation required for approval.</summary>
        internal TextBlock? QuestionBlock { get; init; }

        /// <summary>Checklist surface whose interaction styling is removed once the checkpoint is resolved.</summary>
        internal Border? ReviewSection { get; init; }

        /// <summary>Legacy handle for the removed redundant inspection shortcut.</summary>
        internal Hyperlink? InspectPlanLink { get; init; }

        /// <summary>First link that opens step-specific review evidence.</summary>
        internal Hyperlink? InboxLink { get; init; }

        /// <summary>Link in the follow-up sentence that opens the durable approval Inbox message.</summary>
        internal Hyperlink? InboxMessageLink { get; init; }

        /// <summary>Commit-evidence links rendered in the card.</summary>
        internal IReadOnlyList<Hyperlink> CommitLinks { get; init; } = [];

        /// <summary>Returns whether every current human-verification item is checked.</summary>
        internal Func<bool> CanApprove { get; init; } = static () => true;

        /// <summary>Returns whether at least one current human-verification item is unapproved.</summary>
        internal Func<bool> CanAddressUncheckedItems { get; init; } = static () => false;

        /// <summary>Updates one checklist item from another live surface without writing it again.</summary>
        internal Action<PlanHumanReviewChecklistItem, bool> SetChecklistSelection { get; init; } = static (_, _) => { };

        /// <summary>Updates one checklist response from another live surface without writing it again.</summary>
        internal Action<PlanHumanReviewChecklistItem, PlanHumanReviewItemResponse> SetChecklistResponse { get; init; } = static (_, _) => { };

        /// <summary>True once a later coordinator turn has made this transcript card historical.</summary>
        internal bool IsRetired { get; set; }
    }

    /// <summary>
    /// Creates the full approval card visual and wraps it in a <see cref="BlockUIContainer"/>
    /// ready for insertion into a <see cref="FlowDocument"/>.
    /// </summary>
    internal static CardResult Build(
        ApprovalReviewSnapshot snapshot,
        Plan plan,
        PlanApprovalGate gate,
        double fontSize,
        Action<string?> onApprove,
        Action? onRequestChanges = null,
        int requestVersion = 1,
        Action? onOpenPlan = null,
        Action<string>? onOpenCommit = null,
        Action? onOpenInbox = null,
        Action<ReviewTaskEntry>? onOpenEvidence = null,
        Action<PlanHumanReviewChecklistItem, bool>? onChecklistChanged = null,
        Action<PlanHumanReviewChecklistItem, PlanHumanReviewItemResponse>? onChecklistResponseChanged = null,
        Action<IReadOnlyList<PlanHumanReviewChecklistItem>>? onAddressUncheckedItems = null,
        Action<PlanHumanReviewChecklistItem>? onClarifyItem = null,
        Action<PlanHumanReviewChecklistItem>? onRefreshWordingItem = null,
        bool includeDetailedEvidence = false)
    {
        var activeGateCount = plan.ApprovalGates
            .Count(g => g.Status == PlanGateStatus.AwaitingApproval);
        var activeGates = plan.ApprovalGates
            .Where(candidate => candidate.Status == PlanGateStatus.AwaitingApproval)
            .OrderBy(candidate => GetGateOrder(plan, candidate))
            .ToArray();
        var gatePosition = ApprovalGatePositionPresentation.Build(
            plan,
            activeGates.Length > 0
                ? activeGates.Select(candidate => candidate.GateId).ToArray()
                : [gate.GateId]);
        var commitLinks = new List<Hyperlink>();
        Hyperlink? inboxLink = null;
        Hyperlink? inboxMessageLink = null;
        Button? approveButton = null;
        Button? requestChangesButton = null;
        Button? addressUncheckedItemsButton = null;
        StackPanel? approvalNoteSection = null;
        TextBox? approvalNoteBox = null;

        var stack = new StackPanel { Margin = new Thickness(4) };

        // ── Header ───────────────────────────────────────────────────────
        var headerPanel = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };

        var icon = new TextBlock
        {
            Text = "🔒",
            FontSize = fontSize + 4,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        DockPanel.SetDock(icon, Dock.Left);
        headerPanel.Children.Add(icon);

        var titleBlock = new TextBlock
        {
            Text = gatePosition is null
                ? "Review Required"
                : $"{gatePosition} · Review Required",
            FontSize = fontSize + 2,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        headerPanel.Children.Add(titleBlock);
        stack.Children.Add(headerPanel);

        // ── Plan progress ────────────────────────────────────────────────
        var progressBlock = CreateStyledTextBlock(string.Empty, fontSize, "LabelText");
        var planTitleLink = new Hyperlink(new Run(snapshot.PlanTitle))
        {
            Cursor = onOpenPlan is null ? Cursors.Arrow : Cursors.Hand,
            IsEnabled = onOpenPlan is not null,
            FontWeight = FontWeights.SemiBold,
            ToolTip = onOpenPlan is null
                ? null
                : ToolTipHelper.MakeThemedToolTip("Open this plan in the Plan Viewer"),
        };
        planTitleLink.SetResourceReference(TextElement.ForegroundProperty, "DocumentLinkText");
        if (onOpenPlan is not null)
            planTitleLink.Click += (_, _) => onOpenPlan();
        progressBlock.Inlines.Add(planTitleLink);
        var progressSuffix = $" — {snapshot.CompletedTaskCount}/{snapshot.TotalTaskCount} steps complete";
        if (snapshot.CurrentStage is not null)
            progressSuffix += $" (stage: {snapshot.CurrentStage})";
        progressBlock.Inlines.Add(new Run(progressSuffix));
        progressBlock.Margin = new Thickness(0, 0, 0, 4);
        stack.Children.Add(progressBlock);

        // Keep the durable Inbox request discoverable even when the task itself is waiting for
        // human review and therefore is not represented in CompletedTasks. The Inbox message is
        // the authoritative operator surface for setup, observations, and cleanup instructions.
        if (onOpenInbox is not null)
        {
            var inboxPrompt = CreateStyledTextBlock("", fontSize - 1, "SubtleText");
            inboxMessageLink = new Hyperlink(new Run(snapshot.HasOperatorInstructions
                ? "Approval instructions"
                : "Approval details"))
            {
                Cursor = Cursors.Hand,
                ToolTip = ToolTipHelper.MakeThemedToolTip(
                    snapshot.HasOperatorInstructions
                        ? "Open the durable approval request and its operator instructions"
                        : "Open the durable approval request with additional details"),
            };
            inboxMessageLink.SetResourceReference(TextElement.ForegroundProperty, "DocumentLinkText");
            inboxMessageLink.Click += (_, _) => onOpenInbox();
            inboxPrompt.Inlines.Add(inboxMessageLink);
            inboxPrompt.Inlines.Add(new Run("."));
            inboxPrompt.Margin = new Thickness(0, 1, 0, 7);
            stack.Children.Add(inboxPrompt);
        }

        // ── Human verification question ──────────────────────────────────
        TextBlock? questionBlock = null;
        Border? reviewSection = null;
        Hyperlink? inspectPlanLink = null;
        var checklistItems = PlanHumanReviewChecklist.Build(plan, activeGates);
        var checklistResponses = checklistItems.ToDictionary(
            item => item.GateId + "\0" + item.ItemId,
            PlanHumanReviewItemResponse.FromItem,
            StringComparer.Ordinal);
        bool IsItemApproved(PlanHumanReviewChecklistItem item) =>
            checklistResponses[item.GateId + "\0" + item.ItemId].IsApproved == true;
        var checklistBoxes = new List<Action<bool>>();  // each action: setChecked(value)
        var checklistResponseSetters = new Dictionary<string, Action<PlanHumanReviewItemResponse>>(StringComparer.Ordinal);
        var externalChecklistSetters = new Dictionary<string, Action<bool>>(StringComparer.Ordinal);
        if (checklistItems.Count > 0)
        {
            var questionStack = new StackPanel();
            var questionLabel = TranscriptCardSectionHeadingStyle.Create(
                "Verify the Following:",
                fontSize,
                includeTopSpacing: false);
            questionStack.Children.Add(questionLabel);

            foreach (var item in checklistItems)
            {
                var itemBlock = CreateStyledTextBlock(string.Empty, fontSize + 1, "ImportantText");
                var questionRun = new Run(item.Text);
                questionRun.SetResourceReference(TextElement.ForegroundProperty, "ImportantText");
                itemBlock.Inlines.Add(questionRun);
                itemBlock.FontWeight = FontWeights.Normal;
                itemBlock.TextWrapping = TextWrapping.Wrap;
                itemBlock.Margin = new Thickness(0, 0, 0, 3);
                AutomationProperties.SetName(itemBlock, "Approval question");
                questionBlock ??= itemBlock;

                var responseKey = item.GateId + "\0" + item.ItemId;
                var response = checklistResponses[responseKey].Normalized();
                var persistedResponse = response;
                var suppressNoteUpdate = false;
                DispatcherTimer? noteUpdateTimer = null;

                var yesChoice = BuildChecklistChoice(
                    "Yes",
                    fontSize + 1,
                    Application.Current?.TryFindResource("PlanApprovalResolvedCheck") as Viewbox ?? new Viewbox(),
                    isEnabled: true);
                var noChoice = BuildChecklistChoice(
                    "No",
                    fontSize + 1,
                    Application.Current?.TryFindResource("TaskFailed") as Viewbox ?? new Viewbox(),
                    isEnabled: true);
                var choicePanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 1, 10, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                };
                choicePanel.Children.Add(yesChoice.CheckBox);
                choicePanel.Children.Add(noChoice.CheckBox);

                var itemNoteBox = new TextBox
                {
                    Text = response.Note ?? string.Empty,
                    MinWidth = 140,
                    AcceptsReturn = false,
                    Focusable = true,
                    IsReadOnly = false,
                    IsTabStop = true,
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    FontSize = fontSize - 1,
                    MinLines = 1,
                    MaxLines = 1,
                    Padding = new Thickness(6, 2, 6, 2),
                    BorderThickness = new Thickness(1),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    ToolTip = ToolTipHelper.MakeThemedToolTip(ReviewItemNoteToolTipText),
                };
                ConfigureReviewItemNoteBoxMetrics(itemNoteBox, itemNoteBox.FontSize, lockToSingleLine: true);
                ConfigureNoteEditor(itemNoteBox);
                AttachNoteEditorMouseFocusHandlers(itemNoteBox);
                itemNoteBox.SetResourceReference(TextBox.BackgroundProperty, "ApprovalFieldSurface");
                itemNoteBox.SetResourceReference(TextBox.ForegroundProperty, "ImportantText");
                itemNoteBox.SetResourceReference(TextBox.BorderBrushProperty, "InputBorder");
                AutomationProperties.SetName(itemNoteBox, $"Notes for {item.Text}");

                var itemNoteHost = new Grid
                {
                    MinWidth = 140,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                itemNoteHost.Children.Add(itemNoteBox);
                AddNotePlaceholder(
                    itemNoteHost,
                    itemNoteBox,
                    fontSize - 1,
                    new Thickness(8, 0, 0, 0),
                    VerticalAlignment.Center);

                var controlRow = new Grid { Margin = new Thickness(0, 2, 0, 4) };
                controlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                controlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 140 });
                Grid.SetColumn(choicePanel, 0);
                Grid.SetColumn(itemNoteHost, 1);
                controlRow.Children.Add(choicePanel);
                controlRow.Children.Add(itemNoteHost);

                var itemContainer = new StackPanel { Margin = new Thickness(0, 5, 0, 4) };
                itemContainer.Children.Add(itemBlock);
                itemContainer.Children.Add(controlRow);

                if (onClarifyItem is not null || onRefreshWordingItem is not null)
                {
                    void AttachReviewItemMenu(FrameworkElement target)
                    {
                        var itemMenu = new ContextMenu();
                        itemMenu.SetResourceReference(ContextMenu.StyleProperty, "ThemedContextMenuStyle");
                        if (onClarifyItem is not null)
                        {
                            var clarify = new MenuItem { Header = "Clarify This…" };
                            clarify.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                            clarify.Click += (_, _) => onClarifyItem(item);
                            itemMenu.Items.Add(clarify);
                        }
                        if (onRefreshWordingItem is not null)
                        {
                            var refresh = new MenuItem { Header = "Refresh Wording…" };
                            refresh.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                            refresh.Click += (_, _) => onRefreshWordingItem(item);
                            itemMenu.Items.Add(refresh);
                        }
                        target.ContextMenu = itemMenu;
                        target.PreviewMouseRightButtonUp += (_, e) =>
                        {
                            if (ShouldDeferContextMenuToEditableTextBox(e.OriginalSource as DependencyObject, out TextBox? _))
                                return;
                            itemMenu.PlacementTarget = target;
                            itemMenu.IsOpen = true;
                            e.Handled = true;
                        };
                    }

                    AttachReviewItemMenu(itemContainer);
                    AttachReviewItemMenu(choicePanel);
                    AttachReviewItemMenu(itemBlock);
                }

                var capturedItem = item;
                PlanHumanReviewItemResponse CurrentNormalizedResponse() =>
                    new(response.IsApproved, PlanHumanReviewItemResponse.NormalizeNote(itemNoteBox.Text));

                void RefreshResponseVisuals()
                {
                    var showPreviousYes = response.IsApproved is null && item.WasPreviouslyAnsweredYes;
                    var showPreviousNo = response.IsApproved is null && item.WasPreviouslyAnsweredNo;
                    yesChoice.CheckBox.IsChecked = response.IsApproved == true || showPreviousYes;
                    noChoice.CheckBox.IsChecked = response.IsApproved == false || showPreviousNo;
                    yesChoice.Icon.Visibility = response.IsApproved == true ? Visibility.Visible : Visibility.Hidden;
                    noChoice.Icon.Visibility = response.IsApproved == false ? Visibility.Visible : Visibility.Hidden;
                    yesChoice.PreviousAnswerMarker.Visibility = showPreviousYes ? Visibility.Visible : Visibility.Hidden;
                    noChoice.PreviousAnswerMarker.Visibility = showPreviousNo ? Visibility.Visible : Visibility.Hidden;
                    yesChoice.Border.Opacity = response.IsApproved == false || showPreviousNo ? 0.55 : 1;
                    noChoice.Border.Opacity = response.IsApproved == true || showPreviousYes ? 0.55 : 1;
                }

                void NotifyResponseChanged(PlanHumanReviewItemResponse normalized)
                {
                    persistedResponse = normalized;
                    if (onChecklistResponseChanged is not null)
                        onChecklistResponseChanged(capturedItem, normalized);
                    else
                        onChecklistChanged?.Invoke(capturedItem, normalized.IsApproved == true);
                }

                void ApplyResponse(PlanHumanReviewItemResponse next, bool notify, bool updateNoteBox)
                {
                    var normalized = next.Normalized();
                    response = normalized;
                    checklistResponses[responseKey] = normalized;
                    if (updateNoteBox)
                    {
                        var desiredText = normalized.Note ?? string.Empty;
                        var focusedTextMatches = itemNoteBox.IsKeyboardFocusWithin &&
                            string.Equals(
                                PlanHumanReviewItemResponse.NormalizeNote(itemNoteBox.Text) ?? string.Empty,
                                desiredText,
                                StringComparison.Ordinal);
                        if (!focusedTextMatches && !string.Equals(itemNoteBox.Text, desiredText, StringComparison.Ordinal))
                        {
                            suppressNoteUpdate = true;
                            itemNoteBox.Text = desiredText;
                            suppressNoteUpdate = false;
                        }
                    }
                    RefreshResponseVisuals();
                    UpdateApprovalAvailability();
                    if (!notify)
                    {
                        persistedResponse = normalized;
                        return;
                    }
                    if (!Equals(normalized, persistedResponse))
                        NotifyResponseChanged(normalized);
                }

                void FlushNoteChange(bool updateNoteBox)
                {
                    noteUpdateTimer?.Stop();
                    ApplyResponse(CurrentNormalizedResponse(), notify: true, updateNoteBox);
                }

                void ScheduleNoteChange()
                {
                    noteUpdateTimer ??= new DispatcherTimer(
                        TimeSpan.FromMilliseconds(450),
                        DispatcherPriority.Background,
                        (_, _) => FlushNoteChange(updateNoteBox: false),
                        itemNoteBox.Dispatcher);
                    noteUpdateTimer.Stop();
                    noteUpdateTimer.Start();
                }

                void SetAnswer(bool? value, bool notify)
                {
                    noteUpdateTimer?.Stop();
                    response = response with
                    {
                        IsApproved = response.IsApproved == value ? null : value,
                        Note = itemNoteBox.Text,
                    };
                    ApplyResponse(response, notify, updateNoteBox: false);
                }

                AttachImmediateChecklistChoice(yesChoice.CheckBox, () => SetAnswer(true, notify: true));
                AttachImmediateChecklistChoice(noChoice.CheckBox, () => SetAnswer(false, notify: true));
                itemNoteBox.TextChanged += (_, _) =>
                {
                    if (suppressNoteUpdate)
                        return;
                    response = response with { Note = itemNoteBox.Text };
                    checklistResponses[responseKey] = CurrentNormalizedResponse();
                    ScheduleNoteChange();
                };
                itemNoteBox.LostFocus += (_, _) =>
                {
                    FlushNoteChange(updateNoteBox: true);
                };

                RefreshResponseVisuals();
                checklistBoxes.Add(value =>
                {
                    noteUpdateTimer?.Stop();
                    ApplyResponse(new PlanHumanReviewItemResponse(value ? true : null, itemNoteBox.Text), notify: true, updateNoteBox: false);
                });
                externalChecklistSetters[responseKey] =
                    value =>
                    {
                        noteUpdateTimer?.Stop();
                        ApplyResponse(new PlanHumanReviewItemResponse(value ? true : null, response.Note), notify: false, updateNoteBox: true);
                    };
                checklistResponseSetters[responseKey] =
                    next =>
                    {
                        noteUpdateTimer?.Stop();
                        ApplyResponse(next, notify: false, updateNoteBox: true);
                    };
                questionStack.Children.Add(itemContainer);
            }

            var questionBorder = new Border
            {
                Child = questionStack,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 2, 0, 8),
            };
            reviewSection = questionBorder;
            questionBorder.SetResourceReference(Border.BackgroundProperty, "ApprovalFieldSurface");
            questionBorder.SetResourceReference(Border.BorderBrushProperty, "InputBorder");
            var checklistMenu = new ContextMenu();
            checklistMenu.SetResourceReference(ContextMenu.StyleProperty, "ThemedContextMenuStyle");
            var markAll = new MenuItem { Header = "Mark All as Verified" };
            markAll.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            markAll.Click += (_, _) =>
            {
                foreach (var setChecked in checklistBoxes)
                    setChecked(true);
            };
            checklistMenu.Items.Add(markAll);
            questionBorder.ContextMenu = checklistMenu;
            stack.Children.Add(questionBorder);
        }

        // ── Completed tasks with commit evidence ─────────────────────────
        if (!includeDetailedEvidence && snapshot.CompletedTasks.Count > 0)
        {
            var orderedTasks = snapshot.CompletedTasks
                .OrderBy(task => GetTaskOrder(plan, task.TaskId))
                .ToArray();
            foreach (var task in orderedTasks)
            {
                var durableTask = plan.Tasks.FirstOrDefault(candidate =>
                    string.Equals(candidate.TaskId, task.TaskId, StringComparison.Ordinal));
                var stepLabel = durableTask?.DisplayStepLabel;
                var summary = CreateStyledTextBlock(string.Empty, fontSize - 1, "SubtleText");
                summary.Inlines.Add(new Run(
                    string.IsNullOrWhiteSpace(stepLabel)
                        ? $"{task.Title} ready for review ("
                        : $"Step {stepLabel} ready for review ("));
                var canOpenEvidence = onOpenEvidence is not null || onOpenInbox is not null;
                var taskEvidenceLink = new Hyperlink(new Run("evidence"))
                {
                    Cursor = canOpenEvidence ? Cursors.Hand : Cursors.Arrow,
                    IsEnabled = canOpenEvidence,
                    ToolTip = !canOpenEvidence
                        ? null
                        : ToolTipHelper.MakeThemedToolTip($"Open the full evidence and commits for {task.Title}"),
                };
                taskEvidenceLink.SetResourceReference(TextElement.ForegroundProperty, "DocumentLinkText");
                if (canOpenEvidence)
                {
                    var capturedTask = task;
                    taskEvidenceLink.Click += (_, _) =>
                    {
                        SquadDashTrace.Write(
                            "Approval",
                            $"Transcript full-evidence link clicked plan={plan.PlanId} task={capturedTask.TaskId}.");
                        if (onOpenEvidence is not null)
                            onOpenEvidence(capturedTask);
                        else
                            onOpenInbox?.Invoke();
                    };
                }
                inboxLink ??= taskEvidenceLink;
                summary.Inlines.Add(taskEvidenceLink);
                summary.Inlines.Add(new Run(")."));
                summary.Margin = new Thickness(0, 0, 0, 3);
                stack.Children.Add(summary);
            }

            stack.Children.Add(new Border { Height = 3 });
        }

        // Full handoff, verification, file, and downstream evidence belongs in Inbox.
        if (includeDetailedEvidence && snapshot.CompletedTasks.Count > 0)
        {
            var taskHeader = CreateStyledTextBlock(
                $"✅ {snapshot.CompletedTasks.Count} completed step(s) under review:",
                fontSize, "LabelText");
            taskHeader.FontWeight = FontWeights.Medium;
            taskHeader.Margin = new Thickness(0, 0, 0, 4);
            stack.Children.Add(taskHeader);

            foreach (var task in snapshot.CompletedTasks)
            {
                var taskPanel = new StackPanel { Margin = new Thickness(12, 0, 0, 2) };

                var taskTitle = CreateStyledTextBlock($"• {task.Title}", fontSize - 1, "LabelText");
                taskPanel.Children.Add(taskTitle);

                if (!string.IsNullOrWhiteSpace(task.CompletionSummary))
                {
                    var handoff = CreateStyledTextBlock(
                        task.CompletionSummary,
                        fontSize - 2,
                        "BodyText");
                    handoff.Margin = new Thickness(12, 1, 0, 1);
                    handoff.TextWrapping = TextWrapping.Wrap;
                    taskPanel.Children.Add(handoff);
                }

                if (!string.IsNullOrWhiteSpace(task.VerificationSummary))
                {
                    var verification = CreateStyledTextBlock(
                        "Verification: " + task.VerificationSummary,
                        fontSize - 2,
                        "SubtleText");
                    verification.Margin = new Thickness(12, 1, 0, 2);
                    verification.TextWrapping = TextWrapping.Wrap;
                    taskPanel.Children.Add(verification);
                }

                foreach (var commit in task.Commits)
                {
                    var commitLine = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Margin = new Thickness(12, 0, 0, 0),
                    };

                    var shaBlock = CreateStyledTextBlock(string.Empty, fontSize - 2, "SubtleText");
                    var shaLink = new Hyperlink(new Run(commit.Link.ShortSha))
                    {
                        Cursor = onOpenCommit is null ? Cursors.Arrow : Cursors.Hand,
                        IsEnabled = onOpenCommit is not null,
                        FontFamily = new FontFamily("Consolas"),
                        ToolTip = onOpenCommit is null
                            ? null
                            : ToolTipHelper.MakeThemedToolTip("Open this commit on GitHub"),
                    };
                    shaLink.SetResourceReference(TextElement.ForegroundProperty, "DocumentLinkText");
                    if (onOpenCommit is not null)
                    {
                        var capturedSha = commit.Link.FullSha;
                        shaLink.Click += (_, _) => onOpenCommit(capturedSha);
                    }
                    commitLinks.Add(shaLink);
                    shaBlock.Inlines.Add(shaLink);
                    commitLine.Children.Add(shaBlock);

                    var subjectBlock = CreateStyledTextBlock(
                        $"  {commit.Link.Subject}", fontSize - 2, "BodyText");
                    subjectBlock.TextTrimming = TextTrimming.CharacterEllipsis;
                    subjectBlock.MaxWidth = fontSize * 36;
                    commitLine.Children.Add(subjectBlock);

                    if (commit.VerificationPassed is bool verified)
                    {
                        var verifyIcon = CreateStyledTextBlock(
                            verified ? " ✓" : " ✗",
                            fontSize - 2,
                            verified ? "ToolSuccessIcon" : "ToolFailureIcon");
                        commitLine.Children.Add(verifyIcon);
                    }

                    taskPanel.Children.Add(commitLine);
                }
                stack.Children.Add(taskPanel);
            }

            stack.Children.Add(new Border { Height = 6 });
        }

        // ── Expandable changed-files section ─────────────────────────────
        if (includeDetailedEvidence && snapshot.AllChangedFiles.Count > 0)
        {
            var filesExpander = BuildChangedFilesExpander(snapshot.AllChangedFiles, fontSize);
            stack.Children.Add(filesExpander);
        }

        // ── Downstream tasks ─────────────────────────────────────────────
        if (includeDetailedEvidence && snapshot.DownstreamTasks.Count > 0)
        {
            var downstreamHeader = CreateStyledTextBlock(
                $"⏭ {snapshot.DownstreamTasks.Count} step(s) unblocked by approval:",
                fontSize - 1, "SubtleText");
            downstreamHeader.Margin = new Thickness(0, 4, 0, 2);
            stack.Children.Add(downstreamHeader);

            foreach (var dt in snapshot.DownstreamTasks.Take(5))
            {
                var dtLine = CreateStyledTextBlock($"  → {dt.Title} ({dt.Status})", fontSize - 1, "SubtleText");
                stack.Children.Add(dtLine);
            }
            if (snapshot.DownstreamTasks.Count > 5)
            {
                var moreBlock = CreateStyledTextBlock(
                    $"  … and {snapshot.DownstreamTasks.Count - 5} more",
                    fontSize - 1, "SubtleText");
                stack.Children.Add(moreBlock);
            }
            stack.Children.Add(new Border { Height = 6 });
        }

        // ── Approval note input ──────────────────────────────────────────
        var noteSection = new StackPanel();
        approvalNoteSection = noteSection;
        var noteLabel = CreateStyledTextBlock("Approval note (optional):", fontSize - 1, "SubtleText");
        noteLabel.Margin = new Thickness(0, 8, 0, 2);
        noteSection.Children.Add(noteLabel);

        var noteBox = new TextBox
        {
            MinHeight = 24,
            MaxHeight = 72,
            AcceptsReturn = false,
            Focusable = true,
            IsReadOnly = false,
            IsTabStop = true,
            TextWrapping = TextWrapping.Wrap,
            FontSize = fontSize - 1,
            Margin = new Thickness(0, 0, 0, 12),
            Padding = new Thickness(6, 3, 6, 3),
            BorderThickness = new Thickness(1),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        approvalNoteBox = noteBox;
        ConfigureNoteEditor(noteBox);
        noteBox.SetResourceReference(TextBox.BackgroundProperty, "ApprovalFieldSurface");
        noteBox.SetResourceReference(TextBox.ForegroundProperty, "LabelText");
        noteBox.SetResourceReference(TextBox.BorderBrushProperty, "InputBorder");
        AutomationProperties.SetName(noteBox, "Approval note");

        // A read-only RichTextBox normally owns transcript selection. Handle the click at
        // the embedded editor so the parent cannot consume it before TextBox establishes a
        // caret. Voice input already focused this control; this restores the equivalent
        // mouse/keyboard path, including positioning the caret where the user clicked.
        var noteSelectionAnchor = 0;
        noteBox.PreviewMouseLeftButtonDown += (_, e) =>
        {
            FocusNoteEditorAtPoint(noteBox, e.GetPosition(noteBox));
            noteSelectionAnchor = noteBox.CaretIndex;
            noteBox.CaptureMouse();
            e.Handled = true;
        };
        noteBox.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || !noteBox.IsMouseCaptured) return;
            var index = noteBox.GetCharacterIndexFromPoint(e.GetPosition(noteBox), snapToText: true);
            if (index < 0) index = noteBox.Text.Length;
            noteBox.SelectionStart = Math.Min(noteSelectionAnchor, index);
            noteBox.SelectionLength = Math.Abs(index - noteSelectionAnchor);
            e.Handled = true;
        };
        noteBox.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!noteBox.IsMouseCaptured) return;
            noteBox.ReleaseMouseCapture();
            e.Handled = true;
        };

        // Watermark overlay for the note box
        var watermark = CreateStyledTextBlock("Add a note about why you're approving…", fontSize - 1, "SubtleText");
        watermark.IsHitTestVisible = false;
        watermark.Margin = new Thickness(7, 4, 0, 0);
        watermark.Opacity = 0.7;
        noteBox.TextChanged += (_, _) =>
            watermark.Visibility = string.IsNullOrEmpty(noteBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        noteBox.GotFocus += (_, _) =>
            watermark.Visibility = Visibility.Collapsed;
        noteBox.LostFocus += (_, _) =>
            watermark.Visibility = string.IsNullOrEmpty(noteBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        var noteContainer = new Grid();
        noteContainer.Children.Add(noteBox);
        noteContainer.Children.Add(watermark);
        noteSection.Children.Add(noteContainer);
        stack.Children.Add(noteSection);

        var resolutionNote = CreateStyledTextBlock(string.Empty, fontSize - 1, "BodyText");
        resolutionNote.Margin = new Thickness(0, 4, 0, 8);
        resolutionNote.Visibility = Visibility.Collapsed;
        stack.Children.Add(resolutionNote);

        // ── Approve button ───────────────────────────────────────────────
        var actionsPanel = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 2),
        };

        var primaryAction = PlanCheckpointPrimaryActionPresentationResolver.Resolve(
            plan,
            activeGates.Select(candidate => candidate.GateId).ToArray());
        var approveLabel = primaryAction.Label;

        approveButton = TranscriptQuickReplyFactory.CreateButton(
            approveLabel,
            fontSize,
            toolTip: $"Enabled after every verification item is checked. {primaryAction.Hint}");
        AutomationProperties.SetName(approveButton, approveLabel);

        // Shared approve action used by button click and keyboard shortcut
        void DoApprove()
        {
            if (!approveButton.IsEnabled) return;
            var note = string.IsNullOrWhiteSpace(noteBox.Text) ? null : noteBox.Text.Trim();
            approveButton.IsEnabled = false;
            onApprove(note);
        }

        approveButton.Click += (_, _) => DoApprove();

        // Enter in the note box triggers approval for one-click keyboard flow
        noteBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                DoApprove();
            }
        };

        actionsPanel.Children.Add(approveButton);
        if (onAddressUncheckedItems is not null)
        {
            addressUncheckedItemsButton = TranscriptQuickReplyFactory.CreateButton(
                PlanReviewActionPresentation.AddressUnapprovedItemsLabel,
                fontSize,
                toolTip: PlanReviewActionPresentation.AddressUnapprovedItemsToolTip);
            AutomationProperties.SetName(addressUncheckedItemsButton, "Address unapproved items");
            addressUncheckedItemsButton.Click += (_, _) =>
            {
                var uncheckedItems = checklistItems
                    .Where(item => !IsItemApproved(item))
                    .Select(item =>
                    {
                        var response = checklistResponses[item.GateId + "\0" + item.ItemId].Normalized();
                        return item with
                        {
                            IsChecked = response.IsApproved == true,
                            Answer = PlanHumanReviewAnswer.FromApproval(response.IsApproved),
                            Note = response.Note,
                        };
                    })
                    .ToArray();
                onAddressUncheckedItems(uncheckedItems);
            };
            actionsPanel.Children.Add(addressUncheckedItemsButton);
        }
        if (onRequestChanges is not null)
        {
            requestChangesButton = TranscriptQuickReplyFactory.CreateButton(
                "✎ Add Follow-up Step…",
                fontSize,
                toolTip: "Describe newly discovered work that should run before this approval checkpoint; completed steps remain accepted when AI classifies it as an amendment");
            AutomationProperties.SetName(requestChangesButton, "Add follow-up step");
            requestChangesButton.Click += (_, _) => onRequestChanges();
            actionsPanel.Children.Add(requestChangesButton);
        }
        UpdateApprovalAvailability();
        stack.Children.Add(actionsPanel);

        var resolvedIndicator = CreateStyledTextBlock("✓ Approved.", fontSize, "PlanApprovalResolved");
        resolvedIndicator.FontWeight = FontWeights.Bold;
        resolvedIndicator.Margin = new Thickness(0, 2, 0, 2);
        resolvedIndicator.Visibility = Visibility.Collapsed;
        resolvedIndicator.ToolTip = ToolTipHelper.MakeThemedToolTip("Approved");
        AutomationProperties.SetName(resolvedIndicator, "Approved");
        stack.Children.Add(resolvedIndicator);

        var reworkIndicator = CreateStyledTextBlock(string.Empty, fontSize, "ImportantText");
        reworkIndicator.FontWeight = FontWeights.SemiBold;
        reworkIndicator.Margin = new Thickness(0, 2, 0, 2);
        reworkIndicator.Visibility = Visibility.Collapsed;
        stack.Children.Add(reworkIndicator);

        // ── Spinner overlay (hidden until update) ────────────────────────
        var spinnerOverlay = BuildSpinnerOverlay(fontSize);

        // ── Card border ──────────────────────────────────────────────────
        var innerGrid = new Grid();
        innerGrid.Children.Add(stack);
        innerGrid.Children.Add(spinnerOverlay);

        var border = new Border
        {
            Child = innerGrid,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 4, 0, 4),
            Effect = new DropShadowEffect
            {
                BlurRadius = 6,
                ShadowDepth = 1,
                Opacity = 0.25,
                Color = Colors.Black,
            },
        };
        border.SetResourceReference(Border.BackgroundProperty, "CardSurface");
        border.SetResourceReference(Border.BorderBrushProperty, "SubtleBorder");
        AutomationProperties.SetName(border, $"Approval card for {snapshot.PlanTitle}");
        var questionSummary = string.Join(" ", checklistItems.Select(item => item.Text));
        AutomationProperties.SetHelpText(border,
            (gatePosition is null ? string.Empty : gatePosition + ". ") +
            $"{snapshot.CompletedTaskCount} of {snapshot.TotalTaskCount} steps complete. " +
            (string.IsNullOrWhiteSpace(questionSummary)
                ? $"Checkpoint: {snapshot.GateReason}"
                : $"Questions: {questionSummary}"));

        var tag = new TranscriptApprovalCardTag(
            snapshot.PlanId, gate.GateId, requestVersion);
        var container = TranscriptCardLayout.CreateContainer(
            border,
            tag,
            new Thickness(0, 4, 0, 8));

        return new CardResult
        {
            Container = container,
            RootElement = border,
            ApproveButton = approveButton,
            TitleBlock = titleBlock,
            RequestChangesButton = requestChangesButton,
            AddressUncheckedItemsButton = addressUncheckedItemsButton,
            NoteTextBox = noteBox,
            NoteSection = noteSection,
            ResolutionNote = resolutionNote,
            SpinnerOverlay = spinnerOverlay,
            ActionsPanel = actionsPanel,
            ResolvedIndicator = resolvedIndicator,
            ReworkIndicator = reworkIndicator,
            ContentStack = stack,
            PlanLink = planTitleLink,
            QuestionBlock = questionBlock,
            ReviewSection = reviewSection,
            InspectPlanLink = inspectPlanLink,
            InboxLink = inboxLink,
            InboxMessageLink = inboxMessageLink,
            CommitLinks = commitLinks,
            CanApprove = () => checklistResponses.Count == 0 ||
                               checklistResponses.Values.All(value => value.IsApproved == true),
            CanAddressUncheckedItems = () => checklistResponses.Values.Any(value => value.IsApproved != true),
            SetChecklistSelection = (item, value) =>
            {
                if (externalChecklistSetters.TryGetValue(item.GateId + "\0" + item.ItemId, out var setter))
                    setter(value);
            },
            SetChecklistResponse = (item, response) =>
            {
                if (checklistResponseSetters.TryGetValue(item.GateId + "\0" + item.ItemId, out var setter))
                    setter(response);
            },
        };

        void UpdateApprovalAvailability()
        {
            var allChecked = checklistResponses.Count == 0 ||
                             checklistResponses.Values.All(value => value.IsApproved == true);
            if (approveButton is not null)
                approveButton.IsEnabled = allChecked;
            if (approvalNoteSection is not null)
                approvalNoteSection.Visibility = allChecked ? Visibility.Visible : Visibility.Collapsed;
            if (approvalNoteBox is not null)
                approvalNoteBox.IsEnabled = allChecked;
            if (requestChangesButton is not null)
                requestChangesButton.IsEnabled = true;
            if (addressUncheckedItemsButton is not null)
                addressUncheckedItemsButton.IsEnabled =
                    checklistResponses.Values.Any(value => value.IsApproved != true);
        }
    }

    internal static void FocusNoteEditorAtPoint(TextBox noteBox, Point point)
    {
        ArgumentNullException.ThrowIfNull(noteBox);
        _ = noteBox.Focus();
        _ = Keyboard.Focus(noteBox);
        var index = noteBox.GetCharacterIndexFromPoint(point, snapToText: true);
        noteBox.CaretIndex = index < 0 ? noteBox.Text.Length : index;
        noteBox.SelectionLength = 0;

        _ = noteBox.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Input,
            () =>
            {
                if (!CanEditNoteBox(noteBox))
                    return;
                _ = noteBox.Focus();
                _ = Keyboard.Focus(noteBox);
            });
    }

    /// <summary>Shows the updating overlay and disables all actions.</summary>
    internal static void ShowUpdatingState(CardResult card)
    {
        if (card.IsRetired) return;
        card.RootElement.Visibility = Visibility.Visible;
        SetReviewInteractionState(card, isInteractive: false);
        card.ApproveButton.IsEnabled = false;
        if (card.RequestChangesButton is not null)
            card.RequestChangesButton.IsEnabled = false;
        if (card.AddressUncheckedItemsButton is not null)
            card.AddressUncheckedItemsButton.IsEnabled = false;
        card.NoteTextBox.IsEnabled = false;
        card.SpinnerOverlay.Visibility = Visibility.Visible;
    }

    /// <summary>Hides the updating overlay and re-enables actions.</summary>
    internal static void HideUpdatingState(CardResult card)
    {
        if (card.IsRetired)
        {
            ShowHistoricalState(card);
            return;
        }
        card.RootElement.Visibility = Visibility.Visible;
        SetReviewInteractionState(card, isInteractive: true);
        card.SpinnerOverlay.Visibility = Visibility.Collapsed;
        card.ActionsPanel.Visibility = Visibility.Visible;
        SyncApprovalNoteSection(card);
        card.ReworkIndicator.Visibility = Visibility.Collapsed;
        card.ApproveButton.IsEnabled = card.CanApprove();
        if (card.RequestChangesButton is not null)
            card.RequestChangesButton.IsEnabled = true;
        if (card.AddressUncheckedItemsButton is not null)
            card.AddressUncheckedItemsButton.IsEnabled = card.CanAddressUncheckedItems();
    }

    /// <summary>Leaves a historical card visible while making its resolved state unambiguous.</summary>
    internal static void ShowResolvedState(CardResult card)
    {
        card.IsRetired = true;
        SetReviewInteractionState(card, isInteractive: false);
        card.SpinnerOverlay.Visibility = Visibility.Collapsed;
        card.TitleBlock.Text = "Approval Acquired";
        var note = card.NoteTextBox.Text.Trim();
        card.NoteSection.Visibility = Visibility.Collapsed;
        if (note.Length > 0)
        {
            card.ResolutionNote.Text = $"Approval note: {note}";
            card.ResolutionNote.Visibility = Visibility.Visible;
        }
        else
        {
            card.ResolutionNote.Visibility = Visibility.Collapsed;
        }

        // Do not restyle a Button into an indicator: QuickReplyButtonStyle owns a control
        // template whose chrome can remain visible despite local border/background values.
        // Remove the action UI and replace it with an actual text glyph.
        card.ActionsPanel.Visibility = Visibility.Collapsed;
        card.ResolvedIndicator.Visibility = Visibility.Visible;
    }

    /// <summary>Keeps approval available while the normal transcript asks what should change.</summary>
    internal static void ShowChangeRequestDraftingState(CardResult card)
    {
        if (card.IsRetired) return;
        card.RootElement.Visibility = Visibility.Visible;
        SetReviewInteractionState(card, isInteractive: false);
        card.ApproveButton.IsEnabled = false;
        if (card.RequestChangesButton is not null)
            card.RequestChangesButton.IsEnabled = false;
        if (card.AddressUncheckedItemsButton is not null)
            card.AddressUncheckedItemsButton.IsEnabled = false;
        card.NoteTextBox.IsEnabled = false;
        card.NoteSection.Visibility = Visibility.Collapsed;
        card.ActionsPanel.Visibility = Visibility.Collapsed;
        card.SpinnerOverlay.Visibility = Visibility.Collapsed;
        card.ReworkIndicator.Text = "Change request prepared. Review or describe it. Submit it to begin work.";
        card.ReworkIndicator.Visibility = Visibility.Visible;
    }

    /// <summary>Keeps approval unavailable after the scoped correction request has been submitted.</summary>
    internal static void ShowChangeRequestSubmittedState(CardResult card)
    {
        if (card.IsRetired) return;
        card.RootElement.Visibility = Visibility.Visible;
        SetReviewInteractionState(card, isInteractive: false);
        card.ApproveButton.IsEnabled = false;
        if (card.RequestChangesButton is not null)
            card.RequestChangesButton.IsEnabled = false;
        if (card.AddressUncheckedItemsButton is not null)
            card.AddressUncheckedItemsButton.IsEnabled = false;
        card.NoteTextBox.IsEnabled = false;
        card.NoteSection.Visibility = Visibility.Collapsed;
        card.ActionsPanel.Visibility = Visibility.Collapsed;
        card.SpinnerOverlay.Visibility = Visibility.Collapsed;
        card.ReworkIndicator.Text = "Unapproved items submitted. Waiting for AI to start the correction.";
        card.ReworkIndicator.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Removes the duplicate approval surface while its submitted correction is running.
    /// The task-level activity indicator remains the single visible progress signal.
    /// </summary>
    internal static void HideWhileCorrectionRuns(CardResult card)
    {
        if (card.IsRetired) return;
        SetReviewInteractionState(card, isInteractive: false);
        card.SpinnerOverlay.Visibility = Visibility.Collapsed;
        card.RootElement.Visibility = Visibility.Collapsed;
    }

    /// <summary>Restores the approval actions when the next prompt was unrelated to this review.</summary>
    internal static void ClearChangeRequestDraftingState(CardResult card)
    {
        if (card.IsRetired)
        {
            ShowHistoricalState(card);
            return;
        }
        card.RootElement.Visibility = Visibility.Visible;
        SetReviewInteractionState(card, isInteractive: true);
        card.ActionsPanel.Visibility = Visibility.Visible;
        SyncApprovalNoteSection(card);
        card.ApproveButton.IsEnabled = card.CanApprove();
        if (card.RequestChangesButton is not null)
            card.RequestChangesButton.IsEnabled = true;
        if (card.AddressUncheckedItemsButton is not null)
            card.AddressUncheckedItemsButton.IsEnabled = card.CanAddressUncheckedItems();
        card.SpinnerOverlay.Visibility = Visibility.Collapsed;
        card.ReworkIndicator.Visibility = Visibility.Collapsed;
    }

    private static void SyncApprovalNoteSection(CardResult card)
    {
        var canApprove = card.CanApprove();
        card.NoteSection.Visibility = canApprove ? Visibility.Visible : Visibility.Collapsed;
        card.NoteTextBox.IsEnabled = canApprove;
    }

    /// <summary>
    /// Keeps an earlier approval card as transcript history without leaving stale actions live.
    /// The current durable action surfaces remain the Inbox and Plan Visualizer.
    /// </summary>
    internal static void ShowHistoricalState(CardResult card)
    {
        if (card.IsRetired) return;
        card.IsRetired = true;
        SetReviewInteractionState(card, isInteractive: false);
        card.SpinnerOverlay.Visibility = Visibility.Collapsed;
        card.NoteSection.Visibility = Visibility.Collapsed;
        card.ActionsPanel.Visibility = Visibility.Collapsed;
        card.ResolvedIndicator.Visibility = Visibility.Collapsed;
        card.ReworkIndicator.Text = "Review actions remain available in Inbox and the Plan Visualizer.";
        card.ReworkIndicator.Visibility = Visibility.Visible;
    }

    /// <summary>Turns the card into durable history after the host accepts a rework request.</summary>
    internal static void ShowReworkRequestedState(CardResult card)
    {
        card.IsRetired = true;
        card.RootElement.Visibility = Visibility.Visible;
        SetReviewInteractionState(card, isInteractive: false);
        card.SpinnerOverlay.Visibility = Visibility.Collapsed;
        card.NoteSection.Visibility = Visibility.Collapsed;
        card.ActionsPanel.Visibility = Visibility.Collapsed;
        card.ResolvedIndicator.Visibility = Visibility.Collapsed;
        card.ReworkIndicator.Text = "↩ Changes requested. Reworking…";
        card.ReworkIndicator.Visibility = Visibility.Visible;
    }

    /// <summary>Turns the card into durable history after bounded additional work is accepted.</summary>
    internal static void ShowAmendmentRequestedState(CardResult card)
    {
        card.IsRetired = true;
        card.RootElement.Visibility = Visibility.Visible;
        SetReviewInteractionState(card, isInteractive: false);
        card.SpinnerOverlay.Visibility = Visibility.Collapsed;
        card.NoteSection.Visibility = Visibility.Collapsed;
        card.ActionsPanel.Visibility = Visibility.Collapsed;
        card.ResolvedIndicator.Visibility = Visibility.Collapsed;
        card.ReworkIndicator.Text = "＋ Amendment added. Completed tasks remain accepted.";
        card.ReworkIndicator.Visibility = Visibility.Visible;
    }

    private static void SetReviewInteractionState(CardResult card, bool isInteractive)
    {
        if (card.ReviewSection is not { } section)
            return;

        section.IsEnabled = isInteractive;
        if (isInteractive)
            section.SetResourceReference(Border.BackgroundProperty, "ApprovalFieldSurface");
        else
            section.Background = Brushes.Transparent;
    }

    // ── Private helpers ──────────────────────────────────────────────────

    private static (CheckBox CheckBox, Border Border, Viewbox Icon, TextBlock PreviousAnswerMarker) BuildChecklistChoice(
        string label,
        double fontSize,
        Viewbox icon,
        bool isEnabled)
    {
        var boxSize = Math.Round(fontSize * 1.1);
        icon.Visibility = Visibility.Hidden;
        icon.Margin = GetReviewChoiceIconMargin(label, boxSize);
        var previousAnswerMarker = new TextBlock
        {
            Text = "?",
            Visibility = Visibility.Hidden,
            FontSize = boxSize * 0.82,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            IsHitTestVisible = false,
        };
        previousAnswerMarker.SetResourceReference(
            TextBlock.ForegroundProperty,
            label == "Yes" ? "PlanApprovalResolved" : "TaskFailedFill");

        var iconSlot = new Grid();
        iconSlot.Children.Add(icon);
        iconSlot.Children.Add(previousAnswerMarker);

        var iconHost = new Border
        {
            Width = boxSize,
            Height = boxSize,
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(2),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            Child = iconSlot,
        };
        iconHost.SetResourceReference(Border.BorderBrushProperty, "InputBorder");

        var text = new TextBlock
        {
            Text = label,
            FontSize = fontSize - 2,
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0),
        };
        content.Children.Add(iconHost);
        content.Children.Add(text);

        var checkBox = new CheckBox
        {
            Content = content,
            IsEnabled = isEnabled,
            Cursor = isEnabled ? Cursors.Hand : Cursors.Arrow,
            Template = BuildContentOnlyCheckBoxTemplate(),
            Margin = new Thickness(0, 0, label == "Yes" ? 12 : 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = ToolTipHelper.MakeThemedToolTip(label == "Yes"
                ? "Mark this item approved."
                : "Mark this item unapproved."),
        };
        AutomationProperties.SetName(checkBox, label);
        return (checkBox, iconHost, icon, previousAnswerMarker);
    }

    internal static Thickness GetReviewChoiceIconMargin(string label, double boxSize)
    {
        const double baseInset = 2;
        if (!string.Equals(label, "No", StringComparison.Ordinal))
            return new Thickness(baseInset);

        var baseIconSize = Math.Max(0, boxSize - (baseInset * 2));
        var targetIconSize = Math.Min(boxSize, baseIconSize * 1.2);
        var inset = Math.Max(0, (boxSize - targetIconSize) / 2);
        return new Thickness(inset);
    }

    internal static void ConfigureReviewItemNoteBoxMetrics(
        TextBox noteBox,
        double fontSize,
        bool lockToSingleLine)
    {
        ArgumentNullException.ThrowIfNull(noteBox);

        noteBox.SnapsToDevicePixels = true;
        noteBox.UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(noteBox, TextFormattingMode.Display);

        if (!lockToSingleLine)
            return;

        var stableHeight = Math.Ceiling(
            (fontSize * 1.35) +
            noteBox.Padding.Top +
            noteBox.Padding.Bottom +
            noteBox.BorderThickness.Top +
            noteBox.BorderThickness.Bottom +
            2);
        noteBox.MinHeight = stableHeight;
        noteBox.Height = stableHeight;
        noteBox.MaxHeight = stableHeight;
    }

    private static ControlTemplate BuildContentOnlyCheckBoxTemplate()
    {
#pragma warning disable CS0618 // FrameworkElementFactory is the supported code-only template API here.
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
#pragma warning restore CS0618
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        presenter.SetBinding(
            ContentPresenter.ContentProperty,
            new System.Windows.Data.Binding(nameof(ContentControl.Content))
            {
                RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent,
            });
        return new ControlTemplate(typeof(CheckBox)) { VisualTree = presenter };
    }

    internal static void AttachNoteEditorMouseFocusHandlers(TextBox noteBox)
    {
        var noteSelectionAnchor = 0;
        noteBox.PreviewMouseLeftButtonDown += (_, e) =>
        {
            FocusNoteEditorAtPoint(noteBox, e.GetPosition(noteBox));
            noteSelectionAnchor = noteBox.CaretIndex;
            noteBox.CaptureMouse();
            e.Handled = true;
        };
        noteBox.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || !noteBox.IsMouseCaptured) return;
            var index = noteBox.GetCharacterIndexFromPoint(e.GetPosition(noteBox), snapToText: true);
            if (index < 0) index = noteBox.Text.Length;
            noteBox.SelectionStart = Math.Min(noteSelectionAnchor, index);
            noteBox.SelectionLength = Math.Abs(index - noteSelectionAnchor);
            e.Handled = true;
        };
        noteBox.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!noteBox.IsMouseCaptured) return;
            noteBox.ReleaseMouseCapture();
            e.Handled = true;
        };
    }

    internal static TextBlock AddNotePlaceholder(
        Grid host,
        TextBox noteBox,
        double fontSize,
        Thickness margin,
        VerticalAlignment verticalAlignment)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(noteBox);

        var placeholder = CreateStyledTextBlock("(notes)", fontSize, "SubtleText");
        placeholder.TextWrapping = TextWrapping.NoWrap;
        placeholder.IsHitTestVisible = false;
        placeholder.Margin = margin;
        placeholder.VerticalAlignment = verticalAlignment;
        placeholder.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(placeholder, Grid.GetColumn(noteBox));
        Grid.SetColumnSpan(placeholder, Grid.GetColumnSpan(noteBox));
        Grid.SetRow(placeholder, Grid.GetRow(noteBox));
        Grid.SetRowSpan(placeholder, Grid.GetRowSpan(noteBox));

        void UpdatePlaceholderVisibility() =>
            placeholder.Visibility = string.IsNullOrEmpty(noteBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;

        noteBox.TextChanged += (_, _) => UpdatePlaceholderVisibility();
        UpdatePlaceholderVisibility();
        host.Children.Add(placeholder);
        return placeholder;
    }

    internal static void AttachImmediateChecklistChoice(CheckBox checkBox, Action toggle)
    {
        ArgumentNullException.ThrowIfNull(checkBox);
        ArgumentNullException.ThrowIfNull(toggle);

        void ToggleChoice()
        {
            if (!checkBox.IsEnabled)
                return;

            // Do not move keyboard focus for a pointer activation. WPF can defer the
            // resulting BringIntoView request until after the mouse button is released,
            // which scrolls a tall, partially visible transcript card to a new position.
            // Keyboard activation already starts with focus on this control.
            toggle();
        }

        checkBox.PreviewMouseLeftButtonDown += (_, e) =>
        {
            ToggleChoice();
            e.Handled = true;
        };
        checkBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Space or Key.Enter))
                return;

            ToggleChoice();
            e.Handled = true;
        };
        checkBox.Click += (_, _) => ToggleChoice();
    }

    internal static void ConfigureNoteEditor(TextBox noteBox)
    {
        // A caret change inside a partially visible transcript card can raise a bubbling
        // RequestBringIntoView that scrolls the card's top into view and hides the editor.
        // The TextBox's internal viewer has already handled its own caret scrolling by the
        // time the event reaches the TextBox, so stop it here before the transcript handles it.
        noteBox.AddHandler(
            FrameworkElement.RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler((_, e) =>
                SuppressNoteEditorAncestorBringIntoView(e)),
            handledEventsToo: true);

        noteBox.AddHandler(
            TextCompositionManager.PreviewTextInputEvent,
            new TextCompositionEventHandler((_, e) => HandleNoteEditorPreviewTextInput(noteBox, e)),
            handledEventsToo: true);

        noteBox.AddHandler(
            Keyboard.PreviewKeyDownEvent,
            new KeyEventHandler((_, e) => HandleNoteEditorPreviewKeyDown(noteBox, e)),
            handledEventsToo: true);

        noteBox.CommandBindings.Add(new CommandBinding(
            ApplicationCommands.Paste,
            (_, e) =>
            {
                if (!CanEditNoteBox(noteBox) || !Clipboard.ContainsText())
                    return;

                InsertTextIntoNoteEditor(noteBox, Clipboard.GetText());
                e.Handled = true;
            },
            (_, e) =>
            {
                e.CanExecute = CanEditNoteBox(noteBox) && Clipboard.ContainsText();
                e.Handled = true;
            }));
    }

    internal static void SuppressNoteEditorAncestorBringIntoView(RoutedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        e.Handled = true;
    }

    internal static void HandleNoteEditorPreviewTextInput(TextBox noteBox, TextCompositionEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(noteBox);
        ArgumentNullException.ThrowIfNull(e);
        if (!CanEditNoteBox(noteBox) || string.IsNullOrEmpty(e.Text))
            return;

        InsertTextIntoNoteEditor(noteBox, e.Text);
        e.Handled = true;
    }

    internal static void HandleNoteEditorPreviewKeyDown(TextBox noteBox, KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(noteBox);
        ArgumentNullException.ThrowIfNull(e);
        if (!IsPasteShortcut(e) || !CanEditNoteBox(noteBox) || !Clipboard.ContainsText())
            return;

        InsertTextIntoNoteEditor(noteBox, Clipboard.GetText());
        e.Handled = true;
    }

    internal static void InsertTextIntoNoteEditor(TextBox noteBox, string text)
    {
        ArgumentNullException.ThrowIfNull(noteBox);
        if (string.IsNullOrEmpty(text))
            return;

        var insertionStart = noteBox.SelectionStart;
        noteBox.SelectedText = text;
        noteBox.SelectionStart = insertionStart + text.Length;
        noteBox.SelectionLength = 0;
    }

    private static bool CanEditNoteBox(TextBox noteBox) =>
        noteBox.IsEnabled && !noteBox.IsReadOnly;

    private static bool IsPasteShortcut(KeyEventArgs e) =>
        (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) != 0) ||
        (e.Key == Key.Insert && (Keyboard.Modifiers & ModifierKeys.Shift) != 0);

    /// <summary>Creates a themed <see cref="TextBlock"/> with the given text, size, and foreground resource key.</summary>
    private static TextBlock CreateStyledTextBlock(string text, double fontSize, string foregroundKey)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, foregroundKey);
        return tb;
    }

    /// <summary>
    /// Builds a themed <see cref="Expander"/> listing changed files with status indicators and diff stats.
    /// Displays up to 50 files; remaining entries are summarised with a "… and N more" line.
    /// </summary>
    private static Expander BuildChangedFilesExpander(
        IReadOnlyList<ChangedFileEntry> files,
        double fontSize)
    {
        var contentPanel = new StackPanel { Margin = new Thickness(8, 4, 0, 4) };

        foreach (var file in files.Take(50))
        {
            var line = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 1, 0, 1),
            };

            var statusChar = file.Status switch
            {
                FileChangeStatus.Added => "A",
                FileChangeStatus.Modified => "M",
                FileChangeStatus.Deleted => "D",
                FileChangeStatus.Renamed => "R",
                FileChangeStatus.Copied => "C",
                _ => "?",
            };
            var statusColor = file.Status switch
            {
                FileChangeStatus.Added => "ToolSuccessIcon",
                FileChangeStatus.Deleted => "ToolFailureIcon",
                _ => "SubtleText",
            };

            var statusBlock = CreateStyledTextBlock(statusChar, fontSize - 2, statusColor);
            statusBlock.FontFamily = new FontFamily("Consolas");
            statusBlock.Width = fontSize;
            line.Children.Add(statusBlock);

            var pathBlock = CreateStyledTextBlock(file.FilePath, fontSize - 2, "BodyText");
            pathBlock.FontFamily = new FontFamily("Consolas");
            pathBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            pathBlock.MaxWidth = fontSize * 36;
            line.Children.Add(pathBlock);

            if (file.Insertions > 0 || file.Deletions > 0)
            {
                var stats = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(8, 0, 0, 0),
                };
                if (file.Insertions > 0)
                {
                    var insBlock = CreateStyledTextBlock($"+{file.Insertions}", fontSize - 2, "ToolSuccessIcon");
                    stats.Children.Add(insBlock);
                }
                if (file.Deletions > 0)
                {
                    var delBlock = CreateStyledTextBlock($" −{file.Deletions}", fontSize - 2, "ToolFailureIcon");
                    stats.Children.Add(delBlock);
                }
                line.Children.Add(stats);
            }

            contentPanel.Children.Add(line);
        }

        if (files.Count > 50)
        {
            var moreBlock = CreateStyledTextBlock(
                $"… and {files.Count - 50} more files",
                fontSize - 2, "SubtleText");
            moreBlock.Margin = new Thickness(0, 4, 0, 0);
            contentPanel.Children.Add(moreBlock);
        }

        var headerPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
        };
        var headerText = CreateStyledTextBlock($"📁 {files.Count} changed file(s)", fontSize - 1, "LabelText");
        headerPanel.Children.Add(headerText);

        var expander = new Expander
        {
            Header = headerPanel,
            Content = contentPanel,
            IsExpanded = false,
            Margin = new Thickness(0, 2, 0, 4),
        };
        expander.SetResourceReference(Expander.ForegroundProperty, "LabelText");
        AutomationProperties.SetName(expander, $"{files.Count} changed files");
        if (Application.Current?.TryFindResource("ThemedExpanderStyle") is Style expanderStyle)
            expander.Style = expanderStyle;

        return expander;
    }

    private static int GetTaskOrder(Plan plan, string taskId)
    {
        for (var index = 0; index < plan.Tasks.Count; index++)
        {
            if (string.Equals(plan.Tasks[index].TaskId, taskId, StringComparison.Ordinal))
                return index;
        }
        return int.MaxValue;
    }

    private static int GetGateOrder(Plan plan, PlanApprovalGate gate) =>
        gate.AfterTaskIds
            .Select(taskId => GetTaskOrder(plan, taskId))
            .DefaultIfEmpty(int.MaxValue)
            .Min();

    private static string? ResolveGateStepLabel(Plan plan, PlanApprovalGate gate) =>
        gate.AfterTaskIds
            .Select(taskId => plan.Tasks.FirstOrDefault(task =>
                string.Equals(task.TaskId, taskId, StringComparison.Ordinal))?.DisplayStepLabel)
            .FirstOrDefault(label => !string.IsNullOrWhiteSpace(label));

    /// <summary>
    /// Builds the semi-transparent spinner overlay displayed over the card during async approval processing.
    /// Initially <see cref="Visibility.Collapsed"/>; made visible by <see cref="ShowUpdatingState"/>.
    /// </summary>
    private static Border BuildSpinnerOverlay(double fontSize)
    {
        var spinnerPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var dots = new TextBlock
        {
            Text = "⟳",
            FontSize = fontSize + 2,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(),
        };
        dots.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        spinnerPanel.Children.Add(dots);

        var label = new TextBlock
        {
            Text = "Updating approval request…",
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        spinnerPanel.Children.Add(label);

        var overlay = new Border
        {
            Child = spinnerPanel,
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(8),
            MinHeight = fontSize * 5,
        };
        overlay.SetResourceReference(Border.BackgroundProperty, "CardSurface");
        AutomationProperties.SetName(overlay, "Updating approval request");
        if (dots.RenderTransform is RotateTransform rotation)
        {
            rotation.BeginAnimation(
                RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(
                    0, 360, TimeSpan.FromMilliseconds(850))
                {
                    RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
                });
        }
        return overlay;
    }
}

namespace SquadDash;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

/// <summary>Manages content in the inline Plans panel.</summary>
internal sealed class PlansPanelController
{
    private readonly StackPanel  _activePanel;
    private readonly StackPanel  _completedPanel;
    private readonly UIElement   _completedSection;
    private readonly StackPanel  _archivedPanel;
    private readonly UIElement   _archivedSection;
    private readonly Action<Plan>  _openPlan;
    private readonly Action<Plan>? _openReview;
    private readonly Action<Plan>? _startPlan;
    private readonly Action<Plan>? _resumePlan;
    private readonly Action<Plan>? _endPlan;
    private readonly Action<Plan>? _approveGate;
    private readonly Action<Plan>? _archivePlan;
    private readonly Action<Plan>? _restorePlan;
    private readonly Func<Plan, bool>? _pausePlan;
    private readonly Action<Plan>? _togglePlanPause;
    private readonly Action<Plan>? _abortPlan;
    private readonly Action<Plan>? _attachFollowUp;
    private readonly Action<Plan>? _addToNewChat;
    private readonly Action<Plan>? _revisePlan;
    private readonly Func<Plan, string, Plan>? _renamePlan;
    private readonly Func<string, bool>? _isSimulationOverlayPlanId;
    private readonly Action<bool>? _syncBorderVisibility;
    private readonly Action<bool>? _setMenuChecked;
    private readonly Action?       _persistVisibility;
    private readonly Func<bool>?   _isPromptRunning;
    private readonly Func<Plan, string>? _getPlanFilePath;

    private readonly PlansPanelViewModel _viewModel = new();
    internal PlansPanelViewModel ViewModel => _viewModel;

    private bool _panelVisible;
    internal bool PanelVisible => _panelVisible;

    // Cached plan list for targeted live updates — avoids a full store reload on each event.
    private List<Plan> _currentPlans = [];
    private readonly HashSet<string> _updatedPlanIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _planStatusByPlanId = new(StringComparer.Ordinal);
    private string? _activeRenamePlanId;

    // Braille-dot spinner indicator for the actively-executing plan.
    private TextBlock? _executingSpinnerBlock;

    // ── Construction ─────────────────────────────────────────────────────────

    internal PlansPanelController(
        StackPanel   activePanel,
        StackPanel   completedPanel,
        UIElement    completedSection,
        StackPanel   archivedPanel,
        UIElement    archivedSection,
        Action<Plan> openPlan,
        bool         initialShowCompleted  = false,
        bool         initialShowArchived   = false,
        Action<bool>? syncBorderVisibility = null,
        Action<bool>? setMenuChecked       = null,
        Action?       persistVisibility    = null,
        Action<Plan>? startPlan            = null,
        Action<Plan>? resumePlan           = null,
        Action<Plan>? endPlan              = null,
        Action<Plan>? approveGate          = null,
        Action<Plan>? archivePlan          = null,
        Func<Plan, bool>? pausePlan        = null,
        Action<Plan>? togglePlanPause      = null,
        Action<Plan>? abortPlan            = null,
        Action<Plan>? attachFollowUp       = null,
        Action<Plan>? addToNewChat         = null,
        Func<bool>?   isPromptRunning      = null,
        Func<Plan, string>? getPlanFilePath = null,
        Action<Plan>? revisePlan = null,
        Func<Plan, string, Plan>? renamePlan = null,
        Func<string, bool>? isSimulationOverlayPlanId = null,
        Action<Plan>? restorePlan = null,
        Action<Plan>? openReview = null)
    {
        _activePanel          = activePanel;
        _completedPanel       = completedPanel;
        _completedSection     = completedSection;
        _archivedPanel        = archivedPanel;
        _archivedSection      = archivedSection;
        _openPlan             = openPlan;
        _openReview           = openReview;
        _startPlan            = startPlan;
        _resumePlan           = resumePlan;
        _endPlan              = endPlan;
        _approveGate          = approveGate;
        _archivePlan          = archivePlan;
        _restorePlan          = restorePlan;
        _pausePlan            = pausePlan;
        _togglePlanPause      = togglePlanPause;
        _abortPlan            = abortPlan;
        _attachFollowUp       = attachFollowUp;
        _addToNewChat         = addToNewChat;
        _revisePlan           = revisePlan;
        _renamePlan           = renamePlan;
        _isSimulationOverlayPlanId = isSimulationOverlayPlanId;
        _syncBorderVisibility = syncBorderVisibility;
        _setMenuChecked       = setMenuChecked;
        _persistVisibility    = persistVisibility;
        _isPromptRunning      = isPromptRunning;
        _getPlanFilePath      = getPlanFilePath;

        _viewModel.ShowCompleted = initialShowCompleted;
        _viewModel.ShowArchived = initialShowArchived;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    internal void Refresh(IReadOnlyList<Plan> plans)
    {
        var overlays = _currentPlans
            .Where(plan => _isSimulationOverlayPlanId?.Invoke(plan.PlanId) == true)
            .ToArray();
        _currentPlans = [.. plans.Where(plan => !overlays.Any(overlay =>
            string.Equals(overlay.PlanId, plan.PlanId, StringComparison.Ordinal))), .. overlays];
        RemoveObsoleteTransientStatuses();
        if (_activeRenamePlanId is not null &&
            !_currentPlans.Any(plan => string.Equals(plan.PlanId, _activeRenamePlanId, StringComparison.Ordinal)))
            _activeRenamePlanId = null;
        if (_activeRenamePlanId is null)
            RebuildPanels();
    }

    /// <summary>
    /// Applies a live plan update without a full store reload.
    /// Replaces or inserts the updated plan in the cached list and rebuilds only the panels.
    /// Dispatcher-safe: must be called on the UI thread.
    /// </summary>
    internal void OnPlanChanged(Plan updatedPlan)
    {
        var idx = _currentPlans.FindIndex(p =>
            string.Equals(p.PlanId, updatedPlan.PlanId, StringComparison.Ordinal));
        if (idx >= 0)
        {
            if (updatedPlan.RevisionNumber < _currentPlans[idx].RevisionNumber)
                return;
            if (!string.Equals(_currentPlans[idx].Revision, updatedPlan.Revision, StringComparison.Ordinal))
                _updatedPlanIds.Add(updatedPlan.PlanId);
            _currentPlans[idx] = updatedPlan;
        }
        else
            _currentPlans.Add(updatedPlan);
        if (updatedPlan.LifecycleStatus != PlanLifecycleStatus.Executing)
            _planStatusByPlanId.Remove(updatedPlan.PlanId);
        if (_activeRenamePlanId is null)
            RebuildPanels();
    }

    /// <summary>
    /// Removes a plan by ID from the cached list and rebuilds the panels.
    /// Used by simulation cleanup to retract overlaid plans without a full store reload.
    /// </summary>
    internal void OnPlanRemoved(string planId)
    {
        var idx = _currentPlans.FindIndex(p =>
            string.Equals(p.PlanId, planId, StringComparison.Ordinal));
        if (idx >= 0)
        {
            _currentPlans.RemoveAt(idx);
            _planStatusByPlanId.Remove(planId);
            if (string.Equals(_activeRenamePlanId, planId, StringComparison.Ordinal))
                _activeRenamePlanId = null;
            RebuildPanels();
        }
    }

    internal void SetPlanStatus(string planId, string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            _planStatusByPlanId.Remove(planId);
        else
            _planStatusByPlanId[planId] = status.Trim();

        var row = FindRowByPlanId(_activePanel, planId)
               ?? FindRowByPlanId(_completedPanel, planId)
               ?? FindRowByPlanId(_archivedPanel, planId);
        if (row?.Child is not StackPanel rowStack)
            return;

        var existing = rowStack.Children.OfType<TextBlock>()
            .FirstOrDefault(block => Equals(block.Tag, "PlanTransientStatus"));
        if (string.IsNullOrWhiteSpace(status))
        {
            if (existing is not null) rowStack.Children.Remove(existing);
            return;
        }

        if (existing is not null)
        {
            existing.Text = status.Trim();
            return;
        }

        rowStack.Children.Insert(1, BuildTransientStatusBlock(status.Trim()));
    }

    internal void SetShowCompleted(bool show)
    {
        _viewModel.ShowCompleted = show;
        // Toggle completed section visibility without a full rebuild.
        var anyCompleted = _currentPlans.Any(p =>
            PlanLifecycleStatus.IsTerminal(p.LifecycleStatus) &&
            p.LifecycleStatus != PlanLifecycleStatus.Archived);
        _completedSection.Visibility =
            show && anyCompleted ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetShowArchived(bool show)
    {
        _viewModel.ShowArchived = show;
        var anyArchived = _currentPlans.Any(p => p.LifecycleStatus == PlanLifecycleStatus.Archived);
        _archivedSection.Visibility =
            show && anyArchived ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Show(bool flash = false)
    {
        _panelVisible = true;
        _syncBorderVisibility?.Invoke(true);
        _setMenuChecked?.Invoke(true);
        _persistVisibility?.Invoke();
    }

    internal void Hide()
    {
        _panelVisible = false;
        _syncBorderVisibility?.Invoke(false);
        _setMenuChecked?.Invoke(false);
        _persistVisibility?.Invoke();
    }

    /// <summary>
    /// Returns a content-width hint for the docking snap target.
    /// Matches the minimum usable width of the panel.
    /// </summary>
    internal double GetMaximumUsefulWidth()  => 300.0;
    internal double GetMaximumUsefulHeight() => 520.0;

    /// <summary>
    /// Reveals the Plans panel, ensures the plan row exists, scrolls it into view,
    /// and applies a brief attention animation. Idempotent — repeated calls for the
    /// same plan re-highlight the existing row without duplicating it.
    /// Does not steal keyboard focus or reopen windows.
    /// </summary>
    internal void RevealCollectedPlan(Plan plan)
    {
        OnPlanChanged(plan);
        Show();
        HighlightRow(plan.PlanId);
    }

    // ── Row attention animation ───────────────────────────────────────────────

    private void HighlightRow(string planId)
    {
        var row = FindRowByPlanId(_activePanel, planId)
               ?? FindRowByPlanId(_completedPanel, planId)
               ?? FindRowByPlanId(_archivedPanel, planId);
        if (row is null)
            return;

        row.BringIntoView();

        // Respect reduced-motion preference.
        if (!SystemParameters.ClientAreaAnimation)
            return;

        try
        {
            var highlightColor = Color.FromArgb(0x30, 0xFF, 0xCC, 0x00);
            var animation = new ColorAnimation
            {
                From     = highlightColor,
                To       = Colors.Transparent,
                Duration = UiTimingConstants.PlanRowAttentionDuration,
            };
            row.Background = new SolidColorBrush(highlightColor);
            row.Background.BeginAnimation(SolidColorBrush.ColorProperty, animation);
        }
        catch (Exception ex)
        {
            SquadDashTrace.Write(TraceCategory.UI,
                $"PlansPanelController: attention animation failed for '{planId}': {ex.Message}");
        }
    }

    private static Border? FindRowByPlanId(StackPanel panel, string planId)
    {
        foreach (UIElement child in panel.Children)
        {
            if (child is Border border &&
                border.Tag is string tag &&
                string.Equals(tag, planId, StringComparison.Ordinal))
                return border;
        }
        return null;
    }

    // ── Row building ──────────────────────────────────────────────────────────

    private void RebuildPanels()
    {
        _executingSpinnerBlock = null;
        _activePanel.Children.Clear();
        _completedPanel.Children.Clear();
        _archivedPanel.Children.Clear();

        var active = _currentPlans.Where(p => !PlanLifecycleStatus.IsTerminal(p.LifecycleStatus))
            .OrderByDescending(GetLastRunAt)
            .ThenBy(plan => plan.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var completed = _currentPlans.Where(p =>
            PlanLifecycleStatus.IsTerminal(p.LifecycleStatus) &&
            p.LifecycleStatus != PlanLifecycleStatus.Archived)
            .OrderByDescending(GetLastRunAt)
            .ThenBy(plan => plan.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var archived = _currentPlans.Where(p =>
            p.LifecycleStatus == PlanLifecycleStatus.Archived)
            .OrderByDescending(GetLastRunAt)
            .ThenBy(plan => plan.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (active.Count == 0 && completed.Count == 0)
        {
            ShowEmpty(_activePanel, "No plans");
        }
        else
        {
            foreach (var plan in active)
                _activePanel.Children.Add(BuildRow(plan));

            if (active.Count == 0)
                ShowEmpty(_activePanel, "No active plans");
        }

        foreach (var plan in completed)
            _completedPanel.Children.Add(BuildRow(plan));
        foreach (var plan in archived)
            _archivedPanel.Children.Add(BuildRow(plan));

        _completedSection.Visibility =
            _viewModel.ShowCompleted && completed.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        _archivedSection.Visibility =
            _viewModel.ShowArchived && archived.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    /// <summary>
    /// Returns the most recent execution touch. LastRunAt is authoritative for current plans;
    /// older plans fall back to their durable task, validation, gate, and lifecycle timestamps.
    /// Archiving is intentionally excluded because it is organization, not execution.
    /// </summary>
    internal static DateTimeOffset GetLastRunAt(Plan plan)
    {
        if (plan.Timestamps.LastRunAt is { } lastRunAt)
            return lastRunAt;

        var candidates = new List<DateTimeOffset>
        {
            plan.Timestamps.CreatedAt,
        };
        Add(plan.Timestamps.AcceptedAt);
        Add(plan.Timestamps.StartedAt);
        Add(plan.Timestamps.CompletedAt);
        Add(plan.Timestamps.InterruptedAt);
        Add(plan.Timestamps.StoppedAt);
        foreach (var task in plan.Tasks) Add(task.CompletedAt);
        foreach (var validation in plan.Validations ?? [])
        {
            Add(validation.StartedAt);
            Add(validation.CompletedAt);
        }
        foreach (var gate in plan.ApprovalGates)
        {
            Add(gate.RequestedAt);
            Add(gate.ResolvedAt);
        }
        return candidates.Max();

        void Add(DateTimeOffset? value)
        {
            if (value is { } timestamp) candidates.Add(timestamp);
        }
    }

    private Border BuildRow(Plan plan)
    {
        var isUpdated = _updatedPlanIds.Contains(plan.PlanId);
        var isSimulationOverlay = _isSimulationOverlayPlanId?.Invoke(plan.PlanId) == true;
        var row = new Border
        {
            Background = Brushes.Transparent,
            Padding    = new Thickness(4, 5, 4, 5),
            Cursor     = Cursors.Hand,
            Tag        = plan.PlanId,
            CornerRadius = new CornerRadius(5),
        };

        if (isUpdated)
        {
            row.SetResourceReference(Border.BackgroundProperty, "PlanPreflightWarningSurface");
            row.SetResourceReference(Border.BorderBrushProperty, "PriorityMid");
            row.BorderThickness = new Thickness(1);
            row.Effect = new DropShadowEffect
            {
                Color = Colors.DodgerBlue,
                BlurRadius = 14,
                ShadowDepth = 0,
                Opacity = 0.55,
            };
        }

        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "HoverSurface");
        row.MouseLeave += (_, _) =>
        {
            if (isUpdated)
                row.SetResourceReference(Border.BackgroundProperty, "PlanPreflightWarningSurface");
            else
                row.Background = Brushes.Transparent;
        };

        var rowStack = new StackPanel { Orientation = Orientation.Vertical };

        // ── Title row: title only ─────────────────────────────────────────
        var titleRow = new Grid();
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (isUpdated)
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleBlock = new TextBlock
        {
            Text             = plan.DisplayName,
            TextTrimming     = TextTrimming.CharacterEllipsis,
            TextWrapping     = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleBlock.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeBody");
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");

        Grid.SetColumn(titleBlock, 0);
        titleRow.Children.Add(titleBlock);
        if (isUpdated)
        {
            var updatedBadge = new TextBlock
            {
                Text = "Updated",
                Margin = new Thickness(7, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold,
            };
            updatedBadge.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeSmall");
            updatedBadge.SetResourceReference(TextBlock.ForegroundProperty, "PriorityMid");
            Grid.SetColumn(updatedBadge, 1);
            titleRow.Children.Add(updatedBadge);
        }
        rowStack.Children.Add(titleRow);

        if (_planStatusByPlanId.TryGetValue(plan.PlanId, out var transientStatus))
            rowStack.Children.Add(BuildTransientStatusBlock(transientStatus));

        // ── Progress row (only when plan has tasks) ───────────────────────
        if (plan.Progress.TotalCount > 0)
        {
            if (plan.LifecycleStatus is PlanLifecycleStatus.Staged or PlanLifecycleStatus.Approved)
            {
                var readyBlock = new TextBlock
                {
                    Text   = "Ready to start",
                    Margin = new Thickness(0, 2, 0, 0),
                };
                readyBlock.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeSmall");
                readyBlock.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
                rowStack.Children.Add(readyBlock);
            }
            else
            {
                var progressRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin      = new Thickness(0, 2, 0, 0),
                };

                if (PlanTaskActivityResolver.ResolvePlanLevel(plan) == PlanTaskActivityState.Executing &&
                    _isPromptRunning?.Invoke() == true)
                {
                    var spinnerBlock = new TextBlock
                    {
                        Text = UiTimingConstants.ToolSpinnerFrames[0],
                        Width = 14,
                        Margin = new Thickness(0, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        ToolTip = ToolTipHelper.MakeThemedToolTip("Plan is actively executing"),
                    };
                    spinnerBlock.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeSmall");
                    spinnerBlock.SetResourceReference(TextBlock.ForegroundProperty, "PriorityMid");
                    progressRow.Children.Add(spinnerBlock);
                    _executingSpinnerBlock = spinnerBlock;
                }

                var bar = new ProgressBar
                {
                    Height  = 3,
                    Width   = 100,
                    Minimum = 0,
                    Maximum = plan.Progress.TotalCount,
                    Value   = plan.Progress.CompletedCount,
                };
                bar.SetResourceReference(ProgressBar.ForegroundProperty, "PriorityMid");
                bar.SetResourceReference(ProgressBar.BackgroundProperty, "SubtleBorder");
                bar.SetResourceReference(ProgressBar.BorderBrushProperty, "Transparent");

                var countBlock = new TextBlock
                {
                    Text   = BuildProgressCountLabel(plan),
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                countBlock.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeSmall");
                countBlock.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");

                progressRow.Children.Add(bar);
                progressRow.Children.Add(countBlock);
                rowStack.Children.Add(progressRow);

                if (BuildActivityLabel(plan) is { Length: > 0 } activityLabel)
                {
                    var activityBlock = new TextBlock
                    {
                        Text = activityLabel,
                        Margin = new Thickness(0, 1, 0, 0),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    activityBlock.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeSmall");
                    activityBlock.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
                    if (activityLabel == "Awaiting your review" && _openReview is not null)
                    {
                        activityBlock.Inlines.Clear();
                        activityBlock.Inlines.Add(new Run("Awaiting "));
                        var reviewLink = new Hyperlink(new Run("your review"))
                        {
                            Cursor = Cursors.Hand,
                            TextDecorations = TextDecorations.Underline,
                            ToolTip = ToolTipHelper.MakeThemedToolTip(
                                "Open the review message, or find its card in the transcript"),
                        };
                        reviewLink.SetResourceReference(Hyperlink.ForegroundProperty, "DocumentLinkText");
                        reviewLink.Click += (_, e) =>
                        {
                            e.Handled = true;
                            _openReview(plan);
                        };
                        reviewLink.MouseLeftButtonUp += (_, e) => e.Handled = true;
                        activityBlock.Inlines.Add(reviewLink);
                    }
                    rowStack.Children.Add(activityBlock);
                }


            }
        }

        row.Child = rowStack;

        // ── Tooltip with branch and summary ──────────────────────────────
        var tipLines = new List<string> { plan.LifecycleStatus };
        if (!string.IsNullOrWhiteSpace(plan.Branch))
            tipLines.Add($"Branch: {plan.Branch}");
        if (!string.IsNullOrWhiteSpace(plan.Summary))
            tipLines.Add(plan.Summary.Length > 120 ? plan.Summary[..120] + "…" : plan.Summary);
        if (plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
        {
            var awaitingGate = plan.ApprovalGates
                .FirstOrDefault(g => g.Status == PlanGateStatus.AwaitingApproval);
            if (awaitingGate is not null)
                tipLines.Add($"Gate: {awaitingGate.Message}");
        }
        row.ToolTip = ToolTipHelper.MakeThemedToolTip(string.Join("\n", tipLines));

        // ── Click to open plan viewer ─────────────────────────────────────
        row.MouseLeftButtonUp += (_, _) =>
        {
            AcknowledgeUpdatedPlan(plan.PlanId);
            _openPlan(plan);
        };

        // ── Context menu ──────────────────────────────────────────────────
        var menu = new ContextMenu();
        menu.SetResourceReference(ContextMenu.StyleProperty, "ThemedContextMenuStyle");

        // ── Pause / Resume toggle (very top) ──────────────────────────────
        // Shown only for a plan that has started but is not yet terminal. Pausing is a pure
        // IsPaused toggle; resuming a recovery state must dispatch its canonical continuation.
        var routeResumeThroughRecovery =
            PlanPauseMenuPolicy.ShouldRouteResumeThroughRecovery(plan);
        var canTogglePause = routeResumeThroughRecovery
            ? _resumePlan is not null
            : _togglePlanPause is not null;
        if (!isSimulationOverlay &&
            canTogglePause &&
            PlanPauseMenuPolicy.IsPauseResumeAvailable(plan))
        {
            var pauseToggleItem = new MenuItem { Header = PlanPauseMenuPolicy.ToggleLabel(plan) };
            pauseToggleItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            pauseToggleItem.Click += (_, _) =>
            {
                if (routeResumeThroughRecovery)
                    _resumePlan!(plan);
                else
                    _togglePlanPause!(plan);
            };
            menu.Items.Add(pauseToggleItem);

            var pauseToggleSeparator = new Separator();
            pauseToggleSeparator.SetResourceReference(
                Separator.StyleProperty, "ThemedMenuSeparatorLowContrastStyle");
            menu.Items.Add(pauseToggleSeparator);
        }

        var openItem = new MenuItem { Header = "Open Plan" };
        openItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
        openItem.Click += (_, _) =>
        {
            AcknowledgeUpdatedPlan(plan.PlanId);
            _openPlan(plan);
        };
        menu.Items.Add(openItem);

        if (!isSimulationOverlay && _renamePlan is not null)
        {
            var renameItem = new MenuItem { Header = "Rename" };
            renameItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            renameItem.Click += (_, _) => BeginInlineRename(titleRow, titleBlock, plan);
            menu.Items.Add(renameItem);
        }

        if (!isSimulationOverlay && _revisePlan is not null)
        {
            var reviseItem = new MenuItem
            {
                Header = "Revise",
                ToolTip = ToolTipHelper.MakeThemedToolTip(
                    "Create a queued draft with this plan attached for an AI-authored revision."),
            };
            reviseItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            reviseItem.Click += (_, _) => _revisePlan(plan);
            menu.Items.Add(reviseItem);
        }

        if (!isSimulationOverlay && (_attachFollowUp is not null || _addToNewChat is not null))
        {
            var sep1 = new Separator();
            sep1.SetResourceReference(Separator.StyleProperty, "ThemedMenuSeparatorStyle");
            menu.Items.Add(sep1);
            if (_attachFollowUp is not null)
            {
                var attachItem = new MenuItem { Header = "Add to Chat" };
                attachItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                attachItem.Click += (_, _) => _attachFollowUp(plan);
                menu.Items.Add(attachItem);
            }
            if (_addToNewChat is not null)
            {
                var newChatItem = new MenuItem { Header = "Add to New Chat" };
                newChatItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                newChatItem.Click += (_, _) => _addToNewChat(plan);
                menu.Items.Add(newChatItem);
            }
        }

        if (!isSimulationOverlay &&
            plan.LifecycleStatus == PlanLifecycleStatus.Approved &&
            _startPlan is not null)
        {
            var startItem = new MenuItem { Header = "Start Plan" };
            startItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            startItem.Click += (_, _) => _startPlan(plan);
            menu.Items.Add(startItem);
        }

        if (!isSimulationOverlay &&
            !routeResumeThroughRecovery &&
            plan.LifecycleStatus is (PlanLifecycleStatus.Interrupted or
                                     PlanLifecycleStatus.WaitingForCleanWorktree))
        {
            if (PlanRecoveryResumePolicy.IsSafelyResumable(plan) && _startPlan is not null)
            {
                var resumeItem = new MenuItem
                {
                    Header = "Resume Plan",
                    ToolTip = ToolTipHelper.MakeThemedToolTip(
                        "Continue with the next runnable step. The accepted step will not be repeated."),
                };
                resumeItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                resumeItem.Click += (_, _) => _startPlan(plan);
                menu.Items.Add(resumeItem);
            }
            else if (_resumePlan is not null)
            {
                var resumeItem = new MenuItem
                {
                    Header = "Assess && Continue",
                    ToolTip = ToolTipHelper.MakeThemedToolTip(
                        "AI classifies the interrupted task, then SquadDash validates the evidence before continuing."),
                };
                resumeItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                resumeItem.Click += (_, _) => _resumePlan(plan);
                menu.Items.Add(resumeItem);
            }
        }

        if (!isSimulationOverlay &&
            plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval) &&
            _approveGate is not null)
        {
            var primaryAction = PlanCheckpointPrimaryActionPresentationResolver.Resolve(
                plan,
                plan.ApprovalGates
                    .Where(gate => gate.Status == PlanGateStatus.AwaitingApproval)
                    .Select(gate => gate.GateId)
                    .ToArray());
            var approveItem = new MenuItem
            {
                Header = primaryAction.Label,
                ToolTip = ToolTipHelper.MakeThemedToolTip(primaryAction.Hint),
            };
            approveItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            approveItem.Click += (_, _) => _approveGate(plan);
            menu.Items.Add(approveItem);
        }

        if (!isSimulationOverlay && plan.LifecycleStatus == PlanLifecycleStatus.Executing)
        {
            if (_pausePlan is not null)
            {
                var pauseItem = new MenuItem
                {
                    Header = "Pause After Current Step",
                    ToolTip = ToolTipHelper.MakeThemedToolTip(
                        "Finish and record the current step, then pause before starting more plan work."),
                };
                pauseItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                pauseItem.Click += (_, _) => _pausePlan(plan);
                menu.Items.Add(pauseItem);
            }
            if (_abortPlan is not null)
            {
                var abortItem = new MenuItem
                {
                    Header = "Abort Current Work…",
                    ToolTip = ToolTipHelper.MakeThemedToolTip(
                        "Immediately stop active agents and preserve the task for evidence-based recovery."),
                };
                abortItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                abortItem.Click += (_, _) => _abortPlan(plan);
                menu.Items.Add(abortItem);
            }
        }

        if (!isSimulationOverlay &&
            PlanArchivePolicy.IsAvailable(plan) &&
            _archivePlan is not null)
        {
            var archiveItem = new MenuItem
            {
                Header = PlanArchivePolicy.RequiresConfirmation(plan) ? "Archive…" : "Archive Plan",
                ToolTip = ToolTipHelper.MakeThemedToolTip(
                    "Hide this plan without deleting its task, approval, or validation history."),
            };
            archiveItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            archiveItem.Click += (_, _) => _archivePlan(plan);
            menu.Items.Add(archiveItem);
        }

        if (!isSimulationOverlay &&
            plan.LifecycleStatus == PlanLifecycleStatus.Archived &&
            _restorePlan is not null)
        {
            var reactivateItem = new MenuItem
            {
                Header = "Reactivate",
                ToolTip = ToolTipHelper.MakeThemedToolTip(
                    "Restore this plan's previous status and visibility without starting or resuming execution."),
            };
            reactivateItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            reactivateItem.Click += (_, _) => _restorePlan(plan);
            menu.Items.Add(reactivateItem);
        }

        if (!isSimulationOverlay && _getPlanFilePath is not null)
        {
            var sep2 = new Separator();
            sep2.SetResourceReference(Separator.StyleProperty, "ThemedMenuSeparatorStyle");
            menu.Items.Add(sep2);
            var copyPathItem = new MenuItem { Header = "Copy full path" };
            copyPathItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            copyPathItem.Click += (_, _) =>
            {
                var path = _getPlanFilePath(plan);
                Clipboard.SetText(path);
            };
            menu.Items.Add(copyPathItem);
        }

        row.ContextMenu = menu;

        return row;
    }

    private void AcknowledgeUpdatedPlan(string planId)
    {
        if (!_updatedPlanIds.Remove(planId)) return;
        RebuildPanels();
    }

    // ── In-place rename ───────────────────────────────────────────────────────

    private void BeginInlineRename(Grid titleRow, TextBlock titleBlock, Plan plan)
    {
        if (_isSimulationOverlayPlanId?.Invoke(plan.PlanId) == true)
            return;
        if (_activeRenamePlanId is not null)
            return;
        _activeRenamePlanId = plan.PlanId;
        titleBlock.Visibility = Visibility.Collapsed;

        var textBox = new TextBox
        {
            Text              = plan.DisplayName,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment   = VerticalAlignment.Center,
            BorderThickness     = new Thickness(1),
            Padding             = new Thickness(2, 1, 2, 1),
        };
        textBox.SetResourceReference(TextBox.FontSizeProperty,   "FontSizeBody");
        textBox.SetResourceReference(TextBox.ForegroundProperty, "LabelText");
        textBox.SetResourceReference(TextBox.BackgroundProperty, "InputSurface");
        textBox.SetResourceReference(TextBox.BorderBrushProperty, "SubtleBorder");
        Grid.SetColumn(textBox, 1);
        titleRow.Children.Add(textBox);

        // Prevent row click from opening the plan viewer while editing.
        textBox.MouseLeftButtonUp += (_, e) => e.Handled = true;

        textBox.Loaded += (_, _) => { textBox.Focus(); textBox.SelectAll(); };

        var finished = false;

        void Commit()
        {
            if (finished) return;
            var newTitle = textBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(newTitle) ||
                string.Equals(newTitle, plan.DisplayName, StringComparison.Ordinal))
            {
                Cancel();
                return;
            }
            try
            {
                var updatedPlan = _renamePlan!(plan, newTitle);
                finished = true;
                _activeRenamePlanId = null;
                OnPlanChanged(updatedPlan);
            }
            catch (Exception ex)
            {
                SquadDashTrace.Write(TraceCategory.UI,
                    $"PlansPanelController: rename of '{plan.PlanId}' failed: {ex.Message}");
                textBox.SetResourceReference(TextBox.BorderBrushProperty, "PriorityHigh");
                textBox.ToolTip = ToolTipHelper.MakeThemedToolTip(
                    "The plan could not be renamed. Your text is still here; try again.");
                textBox.Focus();
            }
        }

        void Cancel()
        {
            if (finished) return;
            finished = true;
            _activeRenamePlanId = null;
            RebuildPanels();
        }

        textBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Commit(); }
            else if (e.Key == Key.Escape) { e.Handled = true; Cancel(); }
        };
        textBox.LostFocus += (_, _) => Commit();
    }

    private static string BuildProgressCountLabel(Plan plan) =>
        $"{plan.Progress.CompletedCount}/{plan.Progress.TotalCount} complete";

    private static string? BuildActivityLabel(Plan plan)
    {
        if (plan.IsPaused)
        {
            if (plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval) ||
                plan.Tasks.Any(task => task.Status == PlanTaskStatus.HumanReviewRequired))
                return "Paused · review pending";
            return "Paused";
        }
        if (plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
            return "Awaiting your review";
        if (plan.LifecycleStatus == PlanLifecycleStatus.WaitingForCleanWorktree)
            return "Waiting for clean workspace";
        if (PlanRecoveryResumePolicy.IsReworkPreflightPause(plan))
            return "Rework ready · workspace blocked";
        if (PlanRecoveryResumePolicy.IsAmendmentPreflightPause(plan))
            return "Amendment ready · workspace blocked";
        if (PlanRecoveryResumePolicy.IsSafelyResumable(plan))
            return "Paused after accepted step";
        if (plan.Progress.ExecutingTaskId is not { Length: > 0 } executingTaskId)
            return null;

        var taskIndex = plan.Tasks.ToList().FindIndex(task =>
            string.Equals(task.TaskId, executingTaskId, StringComparison.Ordinal));
        return taskIndex >= 0
            ? $"Step {taskIndex + 1} running"
            : "Executing";
    }

    private static TextBlock BuildTransientStatusBlock(string status)
    {
        var block = new TextBlock
        {
            Text = status,
            Tag = "PlanTransientStatus",
            Margin = new Thickness(20, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        block.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeSmall");
        block.SetResourceReference(TextBlock.ForegroundProperty, "ImportantText");
        return block;
    }

    private void RemoveObsoleteTransientStatuses()
    {
        var executingIds = _currentPlans
            .Where(plan => plan.LifecycleStatus == PlanLifecycleStatus.Executing)
            .Select(plan => plan.PlanId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var planId in _planStatusByPlanId.Keys.Where(id => !executingIds.Contains(id)).ToArray())
            _planStatusByPlanId.Remove(planId);
    }

    /// <summary>
    /// Called by MainWindow on each tool-spinner timer tick to advance the braille-dot frame
    /// for any executing plan indicator. No-op if no plan is currently animating.
    /// </summary>
    internal void AdvancePlanActivityFrame(int frame)
    {
        if (_executingSpinnerBlock is { } block)
            block.Text = UiTimingConstants.ToolSpinnerFrames[frame];
    }

    private static void ShowEmpty(StackPanel panel, string message)
    {
        var label = new TextBlock
        {
            Text        = message,
            Margin      = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        label.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeBody");
        label.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        panel.Children.Add(label);
    }

}

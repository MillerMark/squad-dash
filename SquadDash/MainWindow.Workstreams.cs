using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SquadDash;

public partial class MainWindow
{
    private readonly WorkstreamViewOwnership _workstreamView = new();
    private WorkstreamCatalogController? _workstreamCatalog;
    private WorkstreamPaneLayoutStore? _workstreamPanes;
    private WorkstreamsPanel? _workstreamsPanel;
    private bool _workstreamsPanelVisible;
    private bool _changingWorkstreamPresentation;
    private string? _workstreamWorkspace;
    private string? _workstreamCatalogFingerprint;
    private bool _workstreamReadPending;
    private int _workstreamActivationVersion;
    private readonly Dictionary<TranscriptThreadState, List<Image>> _detachedWorkstreamToolIcons = new();
    private readonly Dictionary<TranscriptThreadState, double> _pendingWorkstreamPaneWidths = new();
    private readonly HashSet<TranscriptThreadState> _restoredWorkstreamPaneThreads = new();
    private TranscriptThreadState? _priorWorkstreamCoordinator;
    private string? _priorExecutionWorkstreamId;
    private TranscriptThreadState ViewedCoordinator => _workstreamView.Viewed?.Coordinator ?? CoordinatorThread;

    private void InitializeWorkstreamUi()
    {
        _promptQueueCoordinator.QueuedIndicatorsChanged += RefreshQueuedWorkstreamIndicators;
        _promptQueueCoordinator.RunningWorkstreamChanged += RefreshQueuedWorkstreamIndicators;
        _promptQueueCoordinator.LastRunWorkstreamChanged += RefreshQueuedWorkstreamIndicators;
        _promptQueueCoordinator.QueueRestored += RefreshQueuedWorkstreamIndicators;
        _promptQueueCoordinator.QueuedTargetChanged += _ => RefreshQueuedWorkstreamIndicators();
        _promptQueueCoordinator.ViewedWorkstreamChanged += OnViewedWorkstreamChanged;
        _promptQueueCoordinator.RunningWorkstreamChanged += OnWorkstreamRunningChanged;
        _promptQueueCoordinator.CoordinatorActivationRequested += OnWorkstreamCoordinatorActivation;
        InitializeWorkstreamReviewUi();
        Closed += (_, _) => ResetWorkstreamUi();
    }

    private void ConfigureWorkstreamUi()
    {
        _workstreamWorkspace = _currentWorkspace!.FolderPath;
        _workstreamCatalog = new(_conversationManager.ConversationStore, _workstreamWorkspace,
            _promptQueueCoordinator, () => _activeTabId is null ? PromptTextBox.GetPlainText() : _queuePreEditDraft);
        _workstreamPanes = new(_conversationManager.ConversationStore.GetWorkspaceStateDirectory(_workstreamWorkspace));
        _workstreamsPanel = new(_workstreamCatalog, ReportWorkstreamError,
            message => MessageBox.Show(this, message, "Delete workstream", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
            id => _workstreamPanes.Delete(id));
        WorkstreamsPanelContentHost.Child = _workstreamsPanel;
        WorkstreamNavigationButton.DataContext = _workstreamsPanel;
        SetWorkstreamsPanelVisible(_workstreamsPanelVisible, persistChange: false);
        _workstreamCatalog.Changed += RefreshWorkstreamPresentationLabels;
        RefreshWorkstreamPresentationLabels();
        OnViewedWorkstreamChanged();
    }

    private void ResetWorkstreamUi()
    {
        ++_workstreamActivationVersion;
        ReleaseDetachedWorkstreamUi(all: true);
        _workstreamView.Dispose();
        if (_workstreamCatalog is not null)
            _workstreamCatalog.Changed -= RefreshWorkstreamPresentationLabels;
        _workstreamsPanel?.Dispose();
        _workstreamCatalog?.Dispose();
        _workstreamCatalog = null;
        _workstreamsPanel = null;
        _workstreamPanes = null;
        _workstreamWorkspace = null;
        _workstreamCatalogFingerprint = null;
        _workstreamReadPending = false;
        _pendingWorkstreamPaneWidths.Clear();
        _restoredWorkstreamPaneThreads.Clear();
        _priorWorkstreamCoordinator = null;
        _priorExecutionWorkstreamId = null;
        WorkstreamsPanelContentHost.Child = null;
        WorkstreamNavigationButton.DataContext = null;
        WorkstreamNavigationButton.ContextMenu.IsOpen = false;
        WorkstreamNavigationButton.ContextMenu.Items.Clear();
        SetWorkstreamsPanelVisible(false, persistChange: false);
    }

    private void ReportWorkstreamError(Exception ex) =>
        MessageBox.Show(this, ex.Message, "Workstreams", MessageBoxButton.OK, MessageBoxImage.Warning);

    private void WorkstreamNavigationButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = WorkstreamNavigationButton.ContextMenu;
        menu.PlacementTarget = WorkstreamNavigationButton;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void WorkstreamNavigationMenu_Opened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        menu.Items.Clear();
        try
        {
            if (_workstreamCatalog is not null)
                foreach (var stream in _workstreamCatalog.Workstreams)
                {
                    var item = new MenuItem
                    {
                        Header = new TextBlock { Text = stream.DisplayName },
                        Tag = stream.StableId,
                        IsCheckable = true,
                        IsChecked = stream.StableId == _workstreamCatalog.ViewedId
                    };
                    item.Click += (_, args) =>
                    {
                        menu.IsOpen = false;
                        _workstreamsPanel?.SelectWorkstream(stream.StableId);
                        args.Handled = true;
                    };
                    menu.Items.Add(item);
                }
            var separator = new Separator();
            separator.SetResourceReference(FrameworkElement.StyleProperty, "ThemedMenuSeparatorStyle");
            menu.Items.Add(separator);
            var create = new MenuItem { Header = "New Workstream", IsEnabled = _workstreamsPanel is not null };
            create.Click += (_, args) =>
            {
                menu.IsOpen = false;
                ShowWorkstreamsPanel();
                _workstreamsPanel?.CreateWorkstream();
                args.Handled = true;
            };
            menu.Items.Add(create);
            var panel = new MenuItem { Header = "Workstreams panel" };
            panel.Click += (_, args) =>
            {
                menu.IsOpen = false;
                ShowWorkstreamsPanel();
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (_workstreamsPanelVisible)
                        _workstreamsPanel?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                });
                args.Handled = true;
            };
            menu.Items.Add(panel);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            menu.IsOpen = false;
            ReportWorkstreamError(ex);
        }
        e.Handled = true;
    }

    private void ViewWorkstreamsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ToggleWorkstreamsPanel();
        e.Handled = true;
    }

    internal void ShowWorkstreamsPanel() => SetWorkstreamsPanelVisible(true);

    internal void HideWorkstreamsPanel() => SetWorkstreamsPanelVisible(false);

    internal void ToggleWorkstreamsPanel() => SetWorkstreamsPanelVisible(!_workstreamsPanelVisible);

    private void SetWorkstreamsPanelVisible(bool visible, bool persistChange = true)
    {
        _workstreamsPanelVisible = visible;
        WorkstreamsPanelBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ViewWorkstreamsMenuItem.IsChecked = visible;
        _dockingService?.EnsurePanelSlot("workstreams");
        _dockingService?.OnPanelVisibilityChanged("workstreams", visible);
        NotifyToolPanelVisibilityChanged("workstreams", visible);
        UpdateMainGridSideMargins();
        if (persistChange && _currentWorkspace is not null)
            _dockingService?.SaveLayout(_currentWorkspace.FolderPath);
    }

    private void WorkstreamsPanelCloseButton_Click(object sender, RoutedEventArgs e)
    {
        HideWorkstreamsPanel();
        e.Handled = true;
    }

    private void BeginWorkstreamInlineRename(string id)
    {
        ShowWorkstreamsPanel();
        _workstreamsPanel?.BeginRename(id, isNew: true);
    }

    private void RefreshWorkstreamPresentationLabels()
    {
        if (_workstreamCatalog is null)
            return;
        var fingerprint = string.Join("\n", _workstreamCatalog.Workstreams.Select(stream => $"{stream.StableId}:{stream.DisplayName}"));
        var catalogChanged = _workstreamCatalogFingerprint != fingerprint;
        _workstreamCatalogFingerprint = fingerprint;
        if (catalogChanged && _workstreamReadPending)
            OnViewedWorkstreamChanged();
        _workstreamsPanel?.SetActivity(_promptQueueCoordinator.RunningWorkstreamId, WorkstreamActivitySource(CoordinatorThread));
        UpdateTranscriptThreadBadge();
        foreach (var entry in _secondaryTranscripts)
            ApplySecondaryTranscriptTitleFit(entry);
    }

    private bool IsRunningWorkstreamThread(TranscriptThreadState thread) =>
        !_workstreamView.IsDetached(thread) &&
        (ReferenceEquals(thread, CoordinatorThread)
            ? _promptQueueCoordinator.RunningWorkstreamId is not null
            : _agentThreadRegistry.ThreadOrder.Contains(thread) && _backgroundTaskPresenter.IsThreadActiveForDisplay(thread));

    private bool IsViewedWorkstreamThread(TranscriptThreadState thread) =>
        _workstreamView.Viewed is not { IsExecutionOwned: false }
            ? ReferenceEquals(thread, CoordinatorThread) || _agentThreadRegistry.ThreadOrder.Contains(thread)
            : _workstreamView.OwnsViewed(thread);

    private void SaveViewedWorkstreamPanes()
    {
        try { SaveViewedWorkstreamPanesCore(); }
        catch (Exception ex)
        {
            // Optional layout persistence must never skip execution shutdown or conversation saves.
            HandleUiCallbackException(nameof(SaveViewedWorkstreamPanes), ex, showDialog: false);
        }
    }

    private void SaveViewedWorkstreamPanesCore()
    {
        if (_changingWorkstreamPresentation || _workstreamView.Viewed is not { } view || _workstreamCatalog is null ||
            !_workstreamCatalog.Workstreams.Any(stream => stream.StableId == view.WorkstreamStableId))
            return;
        var panes = WorkstreamViewOwnership.CapturePanes(
            _secondaryTranscripts.Select(entry => entry.Thread), IsViewedWorkstreamThread);
        _workstreamPanes!.Save(view.WorkstreamStableId, panes.Select(pane =>
        {
            var entry = _secondaryTranscripts.First(candidate => candidate.Thread.ThreadId == pane.ThreadId &&
                IsViewedWorkstreamThread(candidate.Thread));
            var column = Grid.GetColumn(entry.PanelBorder);
            string? layout = null;
            if (column < TranscriptPanelsGrid.ColumnDefinitions.Count && GetWorkstreamPaneReferenceColumn() is { } mainColumn)
            {
                var paneColumn = TranscriptPanelsGrid.ColumnDefinitions[column];
                var ratio = paneColumn.Width.IsStar && mainColumn.Width.IsStar
                    ? paneColumn.Width.Value / mainColumn.Width.Value
                    : paneColumn.ActualWidth / mainColumn.ActualWidth;
                if (double.IsFinite(ratio) && ratio > 0)
                    layout = ratio.ToString(CultureInfo.InvariantCulture);
            }
            if (_pendingWorkstreamPaneWidths.TryGetValue(entry.Thread, out var pendingWidth))
                layout = pendingWidth.ToString(CultureInfo.InvariantCulture);
            return pane with { Layout = layout };
        }).ToArray());
    }

    private async void OnViewedWorkstreamChanged()
    {
        if (_workstreamView.IsExecutionTransition || _workstreamCatalog is null ||
            _promptQueueCoordinator.ViewedWorkstreamId is not { } id)
            return;
        ++_workstreamActivationVersion;
        if (_workstreamView.Viewed is { } viewed && viewed.WorkstreamStableId == id)
        {
            _workstreamView.CancelRead();
            _workstreamReadPending = false;
            ActivateWorkstreamCoordinator(viewed.Coordinator, new(id));
            RefreshWorkstreamPresentationLabels();
            RequestContextRefresh();
            SyncQueuePanel();
            return;
        }
        var token = _workstreamView.BeginRead();
        _workstreamReadPending = true;
        var workspace = _workstreamWorkspace;
        try
        {
            SaveViewedWorkstreamPanes();
            var presentation = await _conversationManager.ReadWorkstreamPresentationAsync(id, token);
            if (workspace != _workstreamWorkspace || id != _promptQueueCoordinator.ViewedWorkstreamId ||
                !_workstreamView.TryAdopt(presentation, token))
                return;
            ApplyWorkstreamPresentation(presentation);
            ActivateWorkstreamCoordinator(presentation.Coordinator, new(id));
            SyncQueuePanel();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            if (!token.IsCancellationRequested)
                ReportWorkstreamError(ex);
        }
        finally
        {
            if (_workstreamView.IsCurrent(token))
                _workstreamReadPending = false;
        }
    }

    private void RenderDetachedWorkstreamThread(TranscriptThreadState thread)
    {
        if (!_workstreamView.TryBeginRender(thread))
            return;
        thread.Document.Blocks.Clear();
        thread.TransientFooterParagraph = null;
        thread.CompletedTimeParagraph = null;
        foreach (var turn in thread.SavedTurns)
            RenderPersistedTurn(thread, turn, isLastTurn: false);
        thread.CurrentTurn = null;
    }

    private void ApplyWorkstreamPresentation(WorkstreamTranscriptPresentation presentation)
    {
        _changingWorkstreamPresentation = true;
        _search.ClearSearch();
        ++_deferredPrimaryTranscriptSelectionVersion;
        _pendingPrimaryTranscriptVisualThread = null;
        try
        {
            var panes = _workstreamPanes!.Load(presentation.WorkstreamStableId, presentation.InactiveSecondaryPanes);
            _restoredWorkstreamPaneThreads.Clear();
            _restoredWorkstreamPaneThreads.UnionWith(WorkstreamViewOwnership.ResolvePanes(presentation, panes));
            _pendingWorkstreamPaneWidths.Clear();
            var loadedCoordinator = _secondaryTranscripts.FirstOrDefault(entry =>
                ReferenceEquals(entry.Thread, presentation.Coordinator));
            foreach (var entry in _secondaryTranscripts.ToArray())
                if (!ReferenceEquals(entry, loadedCoordinator) && !IsRunningWorkstreamThread(entry.Thread))
                    CloseSecondaryPanel(entry);
            var retainedThreads = _secondaryTranscripts.Select(entry => entry.Thread).ToHashSet();
            RenderDetachedWorkstreamThread(presentation.Coordinator);
            if (loadedCoordinator is null)
            {
                ShowMainTranscript();
                SelectTranscriptThreadCore(presentation.Coordinator, false, false, null);
            }
            else if (_selectedTranscriptThread is null || !IsRunningWorkstreamThread(_selectedTranscriptThread))
            {
                // The coordinator already owns a secondary host. Remove the obsolete primary
                // presentation without moving its document or rebuilding that secondary border.
                HideMainTranscript();
                OutputTextBox.Document = CreateEmptyTranscriptDocument();
                HidePrimaryAgentTranscriptHost();
                _selectedTranscriptThread = presentation.Coordinator;
            }
            SyncAgentCardsWithThreads();
            RetainRunningWorkstreamPanels();
            foreach (var thread in WorkstreamViewOwnership.ResolvePanes(presentation, panes))
            {
                if (ReferenceEquals(thread, presentation.Coordinator))
                    continue;
                RenderDetachedWorkstreamThread(thread);
                if (FindAgentCardForThread(thread) is { } card)
                    OpenSecondaryPanel(card, thread, false);
            }
            // Restore viewed agents into their own slots, leaving foreign panes and live hosts intact.
            var paneOrder = WorkstreamViewOwnership.ResolvePanes(presentation, panes)
                .Select((thread, order) => (thread, order)).ToDictionary(item => item.thread, item => item.order);
            var orderedAgents = new Queue<SecondaryTranscriptEntry>(_secondaryTranscripts
                .Where(entry => IsViewedWorkstreamThread(entry.Thread) && entry.Thread.Kind != TranscriptThreadKind.Coordinator)
                .OrderBy(entry => paneOrder.GetValueOrDefault(entry.Thread, int.MaxValue)));
            for (var index = 0; index < _secondaryTranscripts.Count; index++)
                if (IsViewedWorkstreamThread(_secondaryTranscripts[index].Thread) &&
                    _secondaryTranscripts[index].Thread.Kind != TranscriptThreadKind.Coordinator)
                    _secondaryTranscripts[index] = orderedAgents.Dequeue();
            foreach (var pane in panes)
            {
                var entry = _secondaryTranscripts.FirstOrDefault(entry =>
                    IsViewedWorkstreamThread(entry.Thread) && entry.Thread.ThreadId == (pane.ThreadId ?? pane.PaneId));
                if (entry is not null && !retainedThreads.Contains(entry.Thread) &&
                    double.TryParse(pane.Layout, NumberStyles.Float, CultureInfo.InvariantCulture, out var width)
                    && double.IsFinite(width) && width > 0)
                    _pendingWorkstreamPaneWidths[entry.Thread] = width;
            }
            ScheduleGridRebuild();
            ReleaseDetachedWorkstreamUi();
            RefreshWorkstreamPresentationLabels();
        }
        finally {
            _changingWorkstreamPresentation = false;
            RequestContextRefresh();
        }
    }

    private void ReleaseDetachedWorkstreamUi(bool all = false)
    {
        foreach (var thread in _primaryAgentTranscriptHosts.Keys.Where(thread =>
            _workstreamView.IsDetached(thread) && (all || !IsViewedWorkstreamThread(thread))).ToArray())
        {
            var host = _primaryAgentTranscriptHosts[thread];
            host.ScrollController.DismissScrollButton();
            host.TranscriptBox.Document = CreateEmptyTranscriptDocument();
            AgentTranscriptHost.Children.Remove(host.TranscriptBox);
            _primaryAgentTranscriptHosts.Remove(thread);
            _primaryAgentHostMru.Remove(thread);
            _transcriptSnapshots.Remove(thread);
        }
        foreach (var thread in _agentIntentDebounceTimers.Keys.Where(thread =>
            _workstreamView.IsDetached(thread) && (all || !IsViewedWorkstreamThread(thread))).ToArray())
        {
            _agentIntentDebounceTimers[thread].Stop();
            _agentIntentDebounceTimers.Remove(thread);
        }
        foreach (var thread in _detachedWorkstreamToolIcons.Keys.Where(thread =>
            all || !IsViewedWorkstreamThread(thread)).ToArray())
        {
            foreach (var image in _detachedWorkstreamToolIcons[thread])
                _toolIconImages.Remove(image);
            _detachedWorkstreamToolIcons.Remove(thread);
        }
        foreach (var thread in _transcriptSnapshots.Keys.Where(thread =>
            _workstreamView.IsDetached(thread) && (all || !IsViewedWorkstreamThread(thread))).ToArray())
            _transcriptSnapshots.Remove(thread);
        foreach (var thread in _promptNavGeometryCaches.Keys.Where(thread =>
            _workstreamView.IsDetached(thread) && (all || !IsViewedWorkstreamThread(thread))).ToArray())
            _promptNavGeometryCaches.Remove(thread);
    }

    private void RetainRunningWorkstreamPanels()
    {
        if (_promptQueueCoordinator.RunningWorkstreamId is null)
            return;
        if (!ReferenceEquals(ViewedCoordinator, CoordinatorThread) && _leadAgent is not null)
            EnsureRunningPanel(_leadAgent, CoordinatorThread);
        foreach (var thread in _agentThreadRegistry.ThreadOrder.Where(IsRunningWorkstreamThread))
            if (!ReferenceEquals(_selectedTranscriptThread, thread) && FindAgentCardForThread(thread) is { } card)
                EnsureRunningPanel(card, thread);
    }

    private ColumnDefinition? GetWorkstreamPaneReferenceColumn()
    {
        var border = _mainTranscriptVisible ? MainTranscriptBorder
            : _secondaryTranscripts.FirstOrDefault(entry => ReferenceEquals(entry.Thread, ViewedCoordinator))?.PanelBorder
                ?? _secondaryTranscripts.FirstOrDefault()?.PanelBorder;
        return border is not null && TranscriptPanelsGrid.Children.Contains(border) &&
            Grid.GetColumn(border) < TranscriptPanelsGrid.ColumnDefinitions.Count
                ? TranscriptPanelsGrid.ColumnDefinitions[Grid.GetColumn(border)] : null;
    }

    private void ApplyPendingWorkstreamPaneWidths()
    {
        if (_pendingWorkstreamPaneWidths.Count == 0 || GetWorkstreamPaneReferenceColumn() is not { } mainColumn)
            return;
        var mainWidth = mainColumn.Width.Value > 0 ? mainColumn.Width.Value : 1;
        mainColumn.Width = new GridLength(mainWidth, GridUnitType.Star);
        foreach (var entry in _secondaryTranscripts)
            if (_pendingWorkstreamPaneWidths.TryGetValue(entry.Thread, out var width))
                TranscriptPanelsGrid.ColumnDefinitions[Grid.GetColumn(entry.PanelBorder)].Width =
                    new GridLength(width * mainWidth, GridUnitType.Star);
        _pendingWorkstreamPaneWidths.Clear();
    }

    private ISpinnerActivitySource WorkstreamActivitySource(TranscriptThreadState thread) =>
        ReferenceEquals(thread, CoordinatorThread) && _leadAgent is not null ? _leadAgent : thread.SpinnerActivity;

    private void EnsureRunningPanel(AgentStatusCard card, TranscriptThreadState thread)
    {
        if (!_secondaryTranscripts.Any(entry => ReferenceEquals(entry.Thread, thread)))
            OpenSecondaryPanel(card, thread, false);
        foreach (var entry in _secondaryTranscripts.Where(entry => ReferenceEquals(entry.Thread, thread)))
            CancelAutoCloseCountdown(entry);
    }

    private void OnWorkstreamRunningChanged()
    {
        // Dispatch will reuse the coordinator object. Freeze the old viewed owner BEFORE
        // execution hydration clears that object's document and replaces the live registry.
        var state = _conversationManager.ConversationState;
        if (_workstreamCatalog is not null && _promptQueueCoordinator.RunningWorkstreamId is { } next &&
            next != state.WorkstreamStableId)
        {
            _workstreamView.BeginExecutionTransition();
            _workstreamReadPending = false;
            _priorWorkstreamCoordinator = CoordinatorThread;
            _priorExecutionWorkstreamId = state.WorkstreamStableId;
        }
        if (_workstreamView.Viewed is { IsExecutionOwned: true } viewed &&
            _promptQueueCoordinator.RunningWorkstreamId is { } running &&
            running != viewed.WorkstreamStableId && state.WorkstreamStableId == viewed.WorkstreamStableId)
        {
            _workstreamView.CancelRead();
            _workstreamReadPending = false;
            SaveViewedWorkstreamPanes();
            var detached = WorkstreamTranscriptPresentation.FromSavedState(_workstreamWorkspace!, state);
            _workstreamView.Adopt(detached);
            ApplyWorkstreamPresentation(detached);
        }
        if (_workstreamCatalog is not null && _promptQueueCoordinator.RunningWorkstreamId is { } target &&
            target != state.WorkstreamStableId)
        {
            foreach (var entry in _secondaryTranscripts.Where(entry => !_workstreamView.IsDetached(entry.Thread)).ToArray())
                CloseSecondaryPanel(entry);
            // The execution loader renders into its coordinator getter; give the new
            // execution an empty document rather than appending C's history to A.
            _coordinatorThread = CreateCoordinatorTranscriptThread();
            CoordinatorThread.SpinnerActivity.AccentSource = _leadAgent;
        }
        if (_promptQueueCoordinator.RunningWorkstreamId is null && _workstreamView.IsExecutionTransition)
        {
            if (_priorWorkstreamCoordinator is not null && state.WorkstreamStableId == _priorExecutionWorkstreamId)
                _coordinatorThread = _priorWorkstreamCoordinator;
            EndWorkstreamExecutionTransition();
            OnViewedWorkstreamChanged();
        }
        RefreshWorkstreamPresentationLabels();
    }

    private void EndWorkstreamExecutionTransition()
    {
        _workstreamView.EndExecutionTransition();
        _priorWorkstreamCoordinator = null;
        _priorExecutionWorkstreamId = null;
    }

    private void OnWorkstreamCoordinatorActivation(WorkstreamActivationRequest request)
    {
        if (_workstreamCatalog is null || _conversationManager.ConversationState.WorkstreamStableId != request.WorkstreamId)
            return;
        var wasTransitioning = _workstreamView.IsExecutionTransition;
        EndWorkstreamExecutionTransition();
        if (request.LoadCoordinator && _promptQueueCoordinator.ViewedWorkstreamId == request.WorkstreamId)
        {
            _workstreamView.CancelRead();
            _workstreamReadPending = false;
            SaveViewedWorkstreamPanes();
            var presentation = WorkstreamTranscriptPresentation.FromExecution(_workstreamWorkspace!,
                _conversationManager.ConversationState, CoordinatorThread, _agentThreadRegistry.ThreadOrder);
            if (_workstreamView.Viewed is not { IsExecutionOwned: true } current ||
                !ReferenceEquals(current.Coordinator, presentation.Coordinator))
            {
                _workstreamView.Adopt(presentation);
                ApplyWorkstreamPresentation(presentation);
            }
        }
        else if (request.LoadCoordinator)
            RetainRunningWorkstreamPanels();
        if (wasTransitioning && _promptQueueCoordinator.ViewedWorkstreamId != request.WorkstreamId)
            OnViewedWorkstreamChanged();
        ActivateWorkstreamCoordinator(CoordinatorThread, request);
    }

    private void ActivateWorkstreamCoordinator(TranscriptThreadState coordinator, WorkstreamActivationRequest request)
    {
        var secondary = _secondaryTranscripts.FirstOrDefault(entry => ReferenceEquals(entry.Thread, coordinator));
        if (secondary is null && request.LoadCoordinator)
        {
            ShowMainTranscript();
            SelectTranscriptThreadCore(coordinator, false, false, null);
        }
        var border = secondary?.PanelBorder ?? MainTranscriptBorder;
        var transcript = secondary?.TranscriptBox ?? OutputTextBox;
        var version = ++_workstreamActivationVersion;
        void CompleteActivation()
        {
            if (version != _workstreamActivationVersion || !border.IsVisible ||
                !ReferenceEquals(transcript.Document, coordinator.Document))
                return;
            if (request.FlashCoordinator)
                FlashGlowHighlight(border, Colors.CornflowerBlue);
            if (request.FocusCoordinator && _workstreamsPanel?.IsRenaming != true)
            {
                border.BringIntoView();
                transcript.Focus();
            }
        }
        // Rebuilding the pane grid detaches its controls and discards keyboard focus.
        if (_gridRebuildPending)
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, CompleteActivation);
        else
            CompleteActivation();
    }

    private IEnumerable<TranscriptThreadState> ViewedAgentThreads =>
        _workstreamView.Viewed is { IsExecutionOwned: false } view ? view.Agents : _agentThreadRegistry.ThreadOrder;

    private IEnumerable<TranscriptThreadState> CardPresentationThreads =>
        ViewedAgentThreads.Concat(_agentThreadRegistry.ThreadOrder.Where(IsRunningWorkstreamThread)).Distinct();

    private TranscriptThreadState? ResolveWorkstreamToolThread(ToolTranscriptEntry entry) =>
        (_workstreamView.IsDetached(entry.Turn.OwnerThread)
            ? _workstreamView.Viewed?.Agents ?? Array.Empty<TranscriptThreadState>()
            : _agentThreadRegistry.ThreadOrder)
        .FirstOrDefault(thread => thread.ThreadId == entry.TranscriptThreadId ||
            (entry.TranscriptThreadId is null && thread.ToolCallId == entry.ToolCallId));

    private string? TranscriptWorkstreamTarget(TranscriptThreadState thread)
    {
        if (_workstreamCatalog is null)
            return null;
        var id = ReferenceEquals(thread, CoordinatorThread) || _agentThreadRegistry.ThreadOrder.Contains(thread)
            ? _conversationManager.ConversationState.WorkstreamStableId
            : _workstreamView.OwnsViewed(thread) ? _workstreamView.Viewed?.WorkstreamStableId : null;
        return id is null || id == _workstreamView.Viewed?.WorkstreamStableId ? null
            : _workstreamCatalog.Workstreams.FirstOrDefault(stream => stream.StableId == id)?.DisplayName;
    }

    private string AppendTranscriptWorkstreamTooltip(string text, TranscriptThreadState thread) =>
        TranscriptWorkstreamTarget(thread) is { } target ? $"{text}\nWorkstream: {target}" : text;

    private double MeasureTranscriptWorkstreamTarget(TextBlock title, TranscriptThreadState thread, double fontSize) =>
        TranscriptWorkstreamTarget(thread) is { } target
            ? TranscriptTitleSpinnerLayout.MeasureText(title, $" - {target}", fontSize) + fontSize + 5
            : 0;

    private void ApplyTranscriptTitleText(TextBlock title, string text, TranscriptThreadState thread)
    {
        title.Text = text;
        if (TranscriptWorkstreamTarget(thread) is not { } target)
            return;
        title.Inlines.Add(new System.Windows.Documents.Run(" - "));
        var glyph = new WorkstreamTargetPresentation(true, $"Workstream: {target}")
            .CreateGlyph(() => (FrameworkElement)FindResource("TargetIcon"), title);
        title.Inlines.Add(new System.Windows.Documents.InlineUIContainer(glyph)
        {
            BaselineAlignment = BaselineAlignment.Center
        });
        title.Inlines.Add(new System.Windows.Documents.Run(target));
    }
}

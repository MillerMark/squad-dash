using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace SquadDash;

public partial class MainWindow {
    private ContextSessionCommands? _contextCommands;
    private DispatcherTimer? _contextAgeTimer;
    private readonly ConditionalWeakTable<TranscriptThreadState, Dictionary<DateTimeOffset, Block>> _contextTurnEnds = new();
    private readonly ContextBoundaryPresentation _contextBoundary = new();
    private ContextBoundaryScrollAdorner? _contextScrollMarker;
    private AdornerLayer? _contextMarkerLayer;
    private ContextCommandTarget? _editContextTarget;
    private bool _contextRefreshPending;

    // Review injects provider inputs, clock, confirmation and a pre-write failure only;
    // production routing, state transitions, persistence and rendering are unchanged.
    internal ContextSessionCommands ContextCommands => _contextCommands
        ?? throw new InvalidOperationException("Context controls are not initialized.");
    internal WorkstreamPressureMonitor ContextPressureMonitor => _pec.PressureMonitor;
    internal Action? BeforeContextPersist {
        get => _conversationManager.BeforeContextPersist;
        set => _conversationManager.BeforeContextPersist = value;
    }
    internal WorkspaceConversationState? ViewedContextState =>
        _workstreamView.Viewed is { } view
            ? view.WorkstreamStableId == _conversationManager.ConversationState.WorkstreamStableId
                ? _conversationManager.ConversationState : view.State
            : null;

    private void InitializeContextUi() {
        _contextCommands = new(ReadContextTarget,
            target => _isClosing || !string.Equals(_currentWorkspace?.FolderPath, target.WorkspaceFolder, StringComparison.OrdinalIgnoreCase) ||
                _promptQueueCoordinator.RunningWorkstreamId == target.WorkstreamId ||
                (_conversationManager.ConversationState.WorkstreamStableId == target.WorkstreamId &&
                    (_isPromptRunning || _pec.IsLoopRunning)),
            target => _conversationManager.ConversationStore.GetSessionConfigDirectory(target.WorkspaceFolder, target.WorkstreamId),
            _conversationManager.CommitViewedContextMutation) {
            PrepareSessionAsync = (cwd, sessionId, config) => {
                WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
                return _bridge.PrepareSessionAsync(cwd, sessionId, config);
            },
            ConfirmClear = target => MessageBox.Show(this,
                $"Clear the transcript for '{target.DisplayName}'? This removes its saved transcript and starts a new AI session.",
                "Clear Transcript", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
            ReportError = message => MessageBox.Show(this, message, "Context", MessageBoxButton.OK, MessageBoxImage.Warning)
        };
        _contextCommands.Committed += OnContextCommitted;
        _conversationManager.ContextStateChanged += _pec.PressureMonitor.NotifyHistoryChanged;
        _pec.PressureMonitor.PressureChanged += OnContextPressureChanged;
        _promptQueueCoordinator.ViewedWorkstreamChanged += RequestContextRefresh;
        _promptQueueCoordinator.RunningWorkstreamChanged += RequestContextRefresh;
        _promptQueueCoordinator.QueueRestored += RequestContextRefresh;
        ContextIndicator.Click += (_, _) => {
            var menu = CreateContextMenu();
            menu.PlacementTarget = ContextIndicator;
            ContextIndicator.ContextMenu = menu;
            menu.IsOpen = true;
        };
        ContextIndicator.ContextMenuOpening += (_, e) => {
            e.Handled = true;
            var menu = CreateContextMenu();
            menu.PlacementTarget = ContextIndicator;
            ContextIndicator.ContextMenu = menu;
            menu.IsOpen = true;
        };
        ContextIndicator.ContextMenu = new ContextMenu();
        _contextAgeTimer = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background,
            (_, _) => RefreshContextPresentation(), Dispatcher);
        InitializeContextReview();
        Loaded += (_, _) => RequestContextRefresh();
        LayoutUpdated += OnContextLayoutUpdated;
        Closed += (_, _) => {
            LayoutUpdated -= OnContextLayoutUpdated;
            _contextAgeTimer.Stop();
            _conversationManager.ContextStateChanged -= _pec.PressureMonitor.NotifyHistoryChanged;
            _pec.PressureMonitor.PressureChanged -= OnContextPressureChanged;
            _promptQueueCoordinator.ViewedWorkstreamChanged -= RequestContextRefresh;
            _promptQueueCoordinator.RunningWorkstreamChanged -= RequestContextRefresh;
            _promptQueueCoordinator.QueueRestored -= RequestContextRefresh;
            RemoveContextScrollMarker();
        };
    }

    internal ContextCommandTarget? CaptureViewedContextTarget() =>
        _workstreamView.Viewed is { } view
            ? new(view.WorkspaceFolder, view.WorkstreamStableId, view.DisplayName) : null;

    private WorkspaceConversationState ReadContextTarget(ContextCommandTarget target) {
        if (!string.Equals(_currentWorkspace?.FolderPath, target.WorkspaceFolder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The workspace changed.");
        return _conversationManager.ConversationState.WorkstreamStableId == target.WorkstreamId
            ? _conversationManager.ConversationState
            : _conversationManager.ConversationStore.LoadWorkstream(target.WorkspaceFolder, target.WorkstreamId, markViewed: false);
    }

    internal ContextMenu CreateContextMenu() {
        var target = CaptureViewedContextTarget();
        var menu = new ContextMenu();
        var freshen = new MenuItem { Header = "Freshen Context", IsEnabled = CanChangeContext(target) };
        var clear = new MenuItem { Header = "Clear Transcript", IsEnabled = CanChangeContext(target) };
        freshen.Click += async (_, _) => await ExecuteContextCommandAsync(target, ContextMutation.Freshen);
        clear.Click += async (_, _) => await ExecuteContextCommandAsync(target, ContextMutation.Clear);
        menu.Items.Add(freshen);
        menu.Items.Add(clear);
        return menu;
    }

    private bool CanChangeContext(ContextCommandTarget? target) => target is not null &&
        _contextCommands is { IsBusy: false } &&
        _promptQueueCoordinator.RunningWorkstreamId != target.WorkstreamId &&
        !(_conversationManager.ConversationState.WorkstreamStableId == target.WorkstreamId &&
            (_isPromptRunning || _pec.IsLoopRunning));

    private void CaptureEditContextTarget() {
        _editContextTarget = CaptureViewedContextTarget();
        EditFreshenContextMenuItem.IsEnabled = EditClearContextMenuItem.IsEnabled = CanChangeContext(_editContextTarget);
        EditJumpContextBoundaryMenuItem.IsEnabled = ViewedContextState is { } state &&
            TranscriptConversationManager.FindContextBoundaryTurnIndex(state) >= 0;
    }

    internal async Task<bool> ExecuteContextCommandAsync(ContextCommandTarget? target, ContextMutation mutation,
        CancellationToken cancellationToken = default) {
        if (target is null) return false;
        var operation = ContextCommands.ExecuteAsync(target, mutation, cancellationToken);
        RequestContextRefresh();
        try { return await operation; }
        finally { RequestContextRefresh(); }
    }

    private async void FreshenContext_Click(object sender, RoutedEventArgs e) =>
        await ExecuteContextCommandAsync(_editContextTarget, ContextMutation.Freshen);
    private async void ClearContext_Click(object sender, RoutedEventArgs e) =>
        await ExecuteContextCommandAsync(_editContextTarget, ContextMutation.Clear);
    private async void JumpContextBoundary_Click(object sender, RoutedEventArgs e) =>
        await JumpToContextBoundaryAsync(_editContextTarget);

    internal static bool CancelCommittedContextRead(WorkstreamViewOwnership view, bool readPending,
        string? requestedWorkstreamId, string committedWorkstreamId) {
        // The requested view may still be loading while Viewed is the previous
        // presentation. Do not invalidate a different target's pending navigation.
        if (!readPending || requestedWorkstreamId != committedWorkstreamId)
            return false;
        view.CancelRead();
        return true;
    }

    private void OnContextCommitted(ContextCommandTarget target, WorkspaceConversationState saved, ContextMutation mutation) {
        var reloadRequestedView = CancelCommittedContextRead(_workstreamView, _workstreamReadPending,
            _promptQueueCoordinator.ViewedWorkstreamId, target.WorkstreamId);
        if (reloadRequestedView)
            _workstreamReadPending = false;
        if (mutation == ContextMutation.Clear && _conversationManager.ConversationState.WorkstreamStableId == target.WorkstreamId) {
            var clearedThreads = _agentThreadRegistry.ThreadOrder.Prepend(CoordinatorThread).ToArray();
            foreach (var thread in clearedThreads) {
                _contextTurnEnds.Remove(thread);
                _transcriptSnapshots.Remove(thread);
                HideTranscriptSnapshot(thread);
                thread.CompletedAt = null;
                thread.CompletedTimeParagraph = null;
                thread.TransientFooterParagraph = null;
                thread.CurrentTurn = null;
                thread.Document.Blocks.Clear();
            }
            foreach (var pane in _secondaryTranscripts.Where(entry => clearedThreads.Contains(entry.Thread)).ToArray())
                CloseSecondaryPanel(pane);
            RemovePrimaryAgentTranscriptHosts(clearedThreads);
            _agentThreadRegistry.ClearAll();
            CoordinatorThread.SavedTurns.Clear();
            CoordinatorThread.PromptParagraphs.Clear();
            _conversationManager.ResetVirtualWindow();
            if (_workstreamView.Viewed?.WorkstreamStableId == target.WorkstreamId)
                ClearActiveQuickReplyState();
            SyncAgentCardsWithThreads();
        }
        if (_workstreamView.Viewed is { } view && view.WorkstreamStableId == target.WorkstreamId) {
            view.State = saved;
            if (mutation == ContextMutation.Clear) {
                var presentation = view.IsExecutionOwned
                    ? WorkstreamTranscriptPresentation.FromExecution(target.WorkspaceFolder, saved, CoordinatorThread, _agentThreadRegistry.ThreadOrder)
                    : WorkstreamTranscriptPresentation.FromSavedState(target.WorkspaceFolder, saved);
                _workstreamView.Adopt(presentation);
                ApplyWorkstreamPresentation(presentation);
            }
        }
        if (mutation == ContextMutation.Clear)
            foreach (var item in _promptQueueCoordinator.Queue.Items.Where(item => item.TargetWorkstreamStableId == target.WorkstreamId).ToArray())
                _promptQueueCoordinator.Queue.RemoveItem(item);
        _pec.PressureMonitor.BeginTurn(target.WorkstreamId); // Invalidate samples from the former provider session.
        _pec.PressureMonitor.NotifyHistoryChanged(saved);
        if (reloadRequestedView)
            OnViewedWorkstreamChanged();
        RefreshContextPresentation();
    }

    private void OnContextPressureChanged(string id) => RequestContextRefresh();
    private void RequestContextRefresh() {
        if (!Dispatcher.CheckAccess()) {
            _ = Dispatcher.BeginInvoke(new Action(RequestContextRefresh));
            return;
        }
        if (_contextCommands is null || _contextRefreshPending || _isClosing) return;
        _contextRefreshPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => {
            _contextRefreshPending = false;
            RefreshContextPresentation();
        }));
    }

    internal void RefreshContextPresentation() {
        if (_contextCommands is null || ViewedContextState is not { WorkstreamStableId: not null, ContextBoundaryOriginAt: not null } state) {
            ContextIndicator.IsEnabled = false;
            ContextIndicator.ToolTip = "Select a workstream to view context pressure.";
            _contextBoundary.Remove();
            RemoveContextScrollMarker();
            return;
        }
        ContextIndicator.IsEnabled = true;
        var now = _contextCommands.Clock();
        ContextIndicator.Update(state, _pec.PressureMonitor.Evaluate(state, now), now);
        var thread = ViewedCoordinator;
        _contextBoundary.Update(thread.Document, state, index => FindContextTurnEnd(thread, state, index));
        EditJumpContextBoundaryMenuItem.IsEnabled = _contextBoundary.TurnIndex >= 0;
        RefreshContextScrollMarker(thread, state);
    }

    private Block? FindContextTurnEnd(TranscriptThreadState thread, WorkspaceConversationState state, int index) {
        var started = state.Turns[index].StartedAt;
        if (_contextTurnEnds.TryGetValue(thread, out var ends) &&
            ends.TryGetValue(started, out var end) && end.Parent == thread.Document)
            return end;
        var prompt = thread.PromptParagraphs.FirstOrDefault(entry => entry.Timestamp == started)?.Paragraph;
        if (prompt?.Parent != thread.Document)
            return null;
        var next = thread.PromptParagraphs.Where(entry => entry.Timestamp > started)
            .OrderBy(entry => entry.Timestamp).FirstOrDefault()?.Paragraph;
        end = next?.PreviousBlock ?? thread.Document.Blocks.LastBlock;
        if (end == _contextBoundary.Block)
            end = end.PreviousBlock;
        if (end is not null)
            _contextTurnEnds.GetOrCreateValue(thread)[started] = end;
        return end;
    }

    private void RenderPersistedTurn(TranscriptThreadState thread, TranscriptTurnRecord turn, bool isLastTurn = false) {
        RenderPersistedTurnCore(thread, turn, isLastTurn);
        if (thread.Kind == TranscriptThreadKind.Coordinator && thread.Document.Blocks.LastBlock is { } end) {
            _contextTurnEnds.GetOrCreateValue(thread)[turn.StartedAt] = end;
            RequestContextRefresh();
        }
    }

    internal async Task<bool> JumpToContextBoundaryAsync(ContextCommandTarget? target) {
        if (target is null || CaptureViewedContextTarget()?.WorkstreamId != target.WorkstreamId ||
            ViewedContextState is not { } state)
            return false;
        var index = TranscriptConversationManager.FindContextBoundaryTurnIndex(state);
        if (index < 0) return false;
        var thread = ViewedCoordinator;
        if (ReferenceEquals(thread, CoordinatorThread))
            await _conversationManager.EnsureTurnRenderedAsync(index);
        if (CaptureViewedContextTarget()?.WorkstreamId != target.WorkstreamId || ViewedCoordinator != thread)
            return false;
        SelectTranscriptThread(thread);
        RefreshContextPresentation();
        if (_contextBoundary.Visual is not { } visual) return false;
        _contextBoundary.Block!.BringIntoView();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (visual.IsVisible)
            FrmUltimateCallout.ShowCalloutBesideTarget(ContextBoundaryVisual.Explanation, visual,
                width: 360, placement: CalloutPlacement.North);
        return true;
    }

    private void RefreshContextScrollMarker(TranscriptThreadState thread, WorkspaceConversationState state) {
        var host = TryGetMainTranscriptBox(thread) ??
            _secondaryTranscripts.FirstOrDefault(entry => ReferenceEquals(entry.Thread, thread))?.TranscriptBox;
        if (_contextBoundary.TurnIndex < 0 || host is null || !host.IsVisible) {
            RemoveContextScrollMarker();
            return;
        }
        if (_contextScrollMarker?.AdornedElement != host) {
            RemoveContextScrollMarker();
            _contextMarkerLayer = AdornerLayer.GetAdornerLayer(host);
            if (_contextMarkerLayer is null) return;
            _contextScrollMarker = new(host) { IsHitTestVisible = false };
            _contextMarkerLayer.Add(_contextScrollMarker);
        }
        _contextScrollMarker.MarkerBrush = TryFindResource("BodyText") as Brush ?? Brushes.White;
        UpdateContextMarkerPosition(null, EventArgs.Empty);
    }

    private void OnContextLayoutUpdated(object? sender, EventArgs e) {
        if (_contextBoundary.TurnIndex >= 0 && ViewedContextState is { } state)
            RefreshContextScrollMarker(ViewedCoordinator, state);
    }

    private void UpdateContextMarkerPosition(object? sender, EventArgs e) {
        if (_contextScrollMarker?.AdornedElement is not RichTextBox host || ViewedContextState is not { } state)
            return;
        var fraction = (double)(_contextBoundary.TurnIndex + 1) / Math.Max(1, state.Turns.Count);
        if (_contextBoundary.Visual is { IsVisible: true } visual && visual.IsDescendantOf(host) && host.ExtentHeight > 0)
            fraction = (visual.TranslatePoint(new Point(0, visual.ActualHeight), host).Y + host.VerticalOffset) / host.ExtentHeight;
        _contextScrollMarker.UpdatePosition(fraction);
    }

    private void RemoveContextScrollMarker() {
        if (_contextScrollMarker is not null) {
            _contextMarkerLayer?.Remove(_contextScrollMarker);
        }
        _contextScrollMarker = null;
        _contextMarkerLayer = null;
    }
}

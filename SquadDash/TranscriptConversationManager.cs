using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Threading;

namespace SquadDash;

internal sealed record RestoredToolReconciliation(
    string? ToolCallId,
    ToolTranscriptDescriptor Descriptor,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    string ProgressText,
    string? OutputText,
    string DetailContent,
    bool Success);

internal sealed record AgentReportTarget(
    TranscriptTurnRecord Turn,
    TranscriptTurnView? LiveView,
    string ToolCallId) {
    internal Guid? MaterializationId => Turn.MaterializationId;
    internal DateTimeOffset StartedAt => Turn.StartedAt;
    internal string Prompt => Turn.Prompt;
}

/// <summary>
/// Owns workspace conversation state, prompt history, and all persistence operations
/// for transcript turns, agent threads, and conversation state.
/// Extracted from MainWindow to keep conversation lifecycle concerns cohesive.
/// </summary>
internal sealed class TranscriptConversationManager {
    private const int QuickReplyHandoffCoordinatorTurnCount = 4;
    private const int QuickReplyHandoffAgentContextCount = 4;

    // ── Owned state ────────────────────────────────────────────────────────────
    private WorkspaceConversationState _contextState = WorkspaceConversationState.Empty;
    private WorkspaceConversationState _conversationState {
        get => _contextState;
        set {
            var previous = _contextState;
            _contextState = value;
            if (previous.WorkstreamStableId != value.WorkstreamStableId ||
                previous.SessionId != value.SessionId || previous.ContextBoundaryId != value.ContextBoundaryId ||
                previous.ContextBoundaryOriginAt != value.ContextBoundaryOriginAt ||
                previous.CompletedCoordinatorTurnCount != value.CompletedCoordinatorTurnCount)
                ContextStateChanged?.Invoke(value);
        }
    }
    internal event Action<WorkspaceConversationState>? ContextStateChanged;
    private readonly WorkspaceConversationStore _conversationStore;
    private readonly PromptHistoryStore _promptHistoryStore = new();
    private string? _currentSessionId;
    private readonly List<PromptHistoryEntry> _promptHistory = [];
    private int? _historyIndex;
    private string? _historyDraft;
    private IReadOnlyList<FollowUpAttachment>? _historyDraftAttachments;
    private bool _isApplyingHistoryEntry;
    private (string FolderPath, WorkspaceConversationState State)? _pendingConversationSave;
    private readonly object _backgroundSaveGate = new();
    private readonly object _conversationStoreSaveGate = new();
    private (string FolderPath, WorkspaceConversationState State, long Version, string Reason)? _queuedConversationSave;
    private bool _backgroundSaveLoopRunning;
    private int _backgroundSaveWorkers;
    private Exception? _backgroundSaveFailure;
    private volatile CancellationTokenSource? _backgroundSaveCts;
    private long _nextConversationSaveVersion;
    private long _latestRequestedConversationSaveVersion;
    private readonly DispatcherTimer _agentThreadSnapshotPersistTimer;
    private bool _hasPendingAgentThreadSnapshotPersist;
    private readonly HashSet<string> _pendingAgentThreadSnapshotIds = new(StringComparer.Ordinal);
    // MainWindow closes this gate before startup/workspace hydration. Queue UI
    // callbacks may render in that period, but cannot replace the durable queue.
    private bool _queuedPromptsStateHydrated = true;

    // Lazy-render store: agent thread FlowDocuments are NOT populated at startup.
    // Turns are stored here and flushed into the document the first time the user
    // selects that thread. Identity is the document owner, not the persisted ID:
    // different workstreams can contain the same persisted thread ID.
    private readonly Dictionary<TranscriptThreadState, IReadOnlyList<TranscriptTurnRecord>> _pendingAgentRenders = [];
    // Keep the render task after it starts so search navigation can await the same
    // lazy render that a transcript selection already initiated.
    private readonly Dictionary<TranscriptThreadState, Task> _agentRenderTasks = [];

    // ── Virtual window — coordinator transcript ─────────────────────────────────
    // At startup only the newest turn is rendered. After a transcript-width change,
    // the turn at the top of the viewport becomes the anchor. Newer turns are appended
    // below it first, then older turns are prepended at ContextIdle so input/rendering
    // always win. Near-top scrolling and search accelerate the same pipeline.
    private readonly TranscriptMaterializationState _coordinatorMaterialization = new();
    private const int PrependBatchSize  = 8;
    private const int MaxTailViewportFillTurns = 32;
    private static readonly TimeSpan AgentThreadSnapshotPersistDebounce = TimeSpan.FromMilliseconds(1000);
    private readonly SemaphoreSlim _prependGate = new(1, 1);
    private int _idleBackfillGeneration;
    private int _viewportDemandGeneration;
    private int _virtualWindowGeneration;
    private int _conversationGeneration;
    private int _conversationLoadGeneration;
    private int _sessionPointerGeneration;
    private readonly HashSet<RestoredToolLocator> _restoredIncompleteTools = [];

    // Pending session-gap boundary to inject at the end of the loaded conversation turns.
    // Set by PrependSessionBoundary() before LoadWorkspaceConversationAsync() is called.
    private TranscriptTurnRecord? _pendingSessionBoundary;

    // ── Properties exposed to MainWindow ───────────────────────────────────────
    internal WorkspaceConversationState ConversationState {
        get => _conversationState;
        set => _conversationState = value;
    }

    internal WorkspaceConversationStore ConversationStore => _conversationStore;
    internal int ConversationGeneration => unchecked(_conversationLoadGeneration + _sessionPointerGeneration);

    internal string? CurrentSessionId {
        get => _currentSessionId;
        set => SetCurrentSessionId(value);
    }

    internal IReadOnlyList<string> PromptHistory => _promptHistory.Select(e => e.Text).ToArray();

    internal int? HistoryIndex {
        get => _historyIndex;
        set => _historyIndex = value;
    }

    internal string? HistoryDraft {
        get => _historyDraft;
        set => _historyDraft = value;
    }

    internal bool IsApplyingHistoryEntry {
        get => _isApplyingHistoryEntry;
        set => _isApplyingHistoryEntry = value;
    }

    internal (string FolderPath, WorkspaceConversationState State)? PendingConversationSave {
        get => _pendingConversationSave;
        set => _pendingConversationSave = value;
    }

    // ── Injected dependencies ──────────────────────────────────────────────────
    private readonly Func<SessionWorkspace?>                                          _getWorkspace;
    private readonly Func<string>                                                     _getPromptText;
    private readonly Action<string, int, int, int>                                    _setPromptText;
    private readonly Func<(int caretIndex, int selectionStart, int selectionLength)>  _getPromptCaretState;
    private readonly Func<bool>                                                       _isClosing;
    private readonly Action<TranscriptThreadState, TranscriptTurnRecord, bool>        _renderPersistedTurn;
    private readonly Func<TranscriptThreadState>                                      _coordinatorThread;
    private readonly Func<TranscriptThreadState?>                                     _selectedThread;
    private readonly Action<string>                                                   _maybePublishRoutingIssue;
    private readonly Action                                                           _syncAgentCardsWithThreads;
    private readonly Dispatcher                                                       _dispatcher;
    private readonly Action<TranscriptThreadState>                                    _scrollOutputToEnd;
    private readonly AgentThreadRegistry                                              _agentThreadRegistry;
    private readonly Func<IReadOnlyDictionary<string, ToolTranscriptEntry>>          _getToolEntries;
    private readonly Func<TranscriptTurnView?>                                        _getCurrentTurn;
    private readonly Action                                                           _setCurrentTurnNull;
    // Bracket the bulk history-load insertion in a BeginChange/EndChange pair on the
    // RichTextBox so WPF does not attempt to layout the FlowDocument after every
    // Blocks.Add call — instead it fires exactly one layout pass when EndChange() is called.
    private readonly Action<TranscriptThreadState>                                     _beginBulkDocumentLoad;
    private readonly Action<TranscriptThreadState>                                     _endBulkDocumentLoad;
    // Scroll measurements compensate the viewport when placeholders above it are replaced.
    private readonly Func<double>                                                     _getScrollableHeight;
    private readonly Func<double>                                                     _getViewportHeight;
    private readonly Func<double>                                                     _getViewportWidth;
    private readonly Func<double>                                                     _getVerticalOffset;
    private readonly Action<double>                                                   _scrollToAbsoluteOffset;
    private readonly Action                                                           _updateScrollLayout;
    private readonly Action<TranscriptThreadState>                                    _onVirtualWindowChanged;
    private readonly Action<TranscriptThreadState, bool, IReadOnlySet<Block>>          _prepareMaterializationReset;
    private readonly Func<bool>                                                       _isCoordinatorViewportOwned;
    private readonly Func<bool>                                                       _isCoordinatorScrolledAway;
    private readonly Func<TextPointer?>                                               _getCoordinatorViewportTopPointer;
    private readonly Func<long>                                                       _beginMaterializationViewportPreservation;
    private readonly Action<long, Action?>                                            _endMaterializationViewportPreservation;
    // Attachment callbacks for prompt history navigation.
    // _getDraftAttachments reads the current live-draft attachments (key "").
    // _applyDraftAttachments writes attachments back to the live-draft slot and refreshes the UI.
    private readonly Func<IReadOnlyList<FollowUpAttachment>>                          _getDraftAttachments;
    private readonly Action<IReadOnlyList<FollowUpAttachment>>                        _applyDraftAttachments;
    private readonly Action<bool>?                                                     _setPromptIsDictated;

    internal TranscriptConversationManager(
        Func<SessionWorkspace?> getWorkspace,
        Func<string> getPromptText,
        Action<string, int, int, int> setPromptText,
        Func<(int caretIndex, int selectionStart, int selectionLength)> getPromptCaretState,
        Func<bool> isClosing,
        Action<TranscriptThreadState, TranscriptTurnRecord, bool> renderPersistedTurn,
        Func<TranscriptThreadState> coordinatorThread,
        Func<TranscriptThreadState?> selectedThread,
        Action<string> maybePublishRoutingIssue,
        Action syncAgentCardsWithThreads,
        Dispatcher dispatcher,
        Action<TranscriptThreadState> scrollOutputToEnd,
        AgentThreadRegistry agentThreadRegistry,
        Func<IReadOnlyDictionary<string, ToolTranscriptEntry>> getToolEntries,
        Func<TranscriptTurnView?> getCurrentTurn,
        Action setCurrentTurnNull,
        Action<TranscriptThreadState> beginBulkDocumentLoad,
        Action<TranscriptThreadState> endBulkDocumentLoad,
        Func<double> getScrollableHeight,
        Func<double> getVerticalOffset,
        Action<double> scrollToAbsoluteOffset,
        Action updateScrollLayout,
        Func<IReadOnlyList<FollowUpAttachment>>? getDraftAttachments = null,
        Action<IReadOnlyList<FollowUpAttachment>>? applyDraftAttachments = null,
        Action<bool>? setPromptIsDictated = null,
        Func<double>? getViewportHeight = null,
        Func<double>? getViewportWidth = null,
        Action<TranscriptThreadState>? onVirtualWindowChanged = null,
        Action<TranscriptThreadState, bool, IReadOnlySet<Block>>? prepareMaterializationReset = null,
        Func<bool>? isCoordinatorViewportOwned = null,
        Func<bool>? isCoordinatorScrolledAway = null,
        Func<TextPointer?>? getCoordinatorViewportTopPointer = null,
        Func<long>? beginMaterializationViewportPreservation = null,
        Action<long, Action?>? endMaterializationViewportPreservation = null,
        WorkspaceConversationStore? conversationStore = null) {
        _conversationStore = conversationStore ?? new WorkspaceConversationStore();
        _getWorkspace              = getWorkspace;
        _getPromptText             = getPromptText;
        _setPromptText             = setPromptText;
        _getPromptCaretState       = getPromptCaretState;
        _isClosing                 = isClosing;
        _renderPersistedTurn       = renderPersistedTurn;
        _coordinatorThread         = coordinatorThread;
        _selectedThread            = selectedThread;
        _maybePublishRoutingIssue  = maybePublishRoutingIssue;
        _syncAgentCardsWithThreads = syncAgentCardsWithThreads;
        _dispatcher                = dispatcher;
        _scrollOutputToEnd         = scrollOutputToEnd;
        _agentThreadRegistry       = agentThreadRegistry;
        _getToolEntries            = getToolEntries;
        _getCurrentTurn            = getCurrentTurn;
        _setCurrentTurnNull        = setCurrentTurnNull;
        _beginBulkDocumentLoad     = beginBulkDocumentLoad;
        _endBulkDocumentLoad       = endBulkDocumentLoad;
        _getScrollableHeight       = getScrollableHeight;
        _getViewportHeight         = getViewportHeight ?? (() => 0);
        _getViewportWidth          = getViewportWidth ?? (() => 0);
        _getVerticalOffset         = getVerticalOffset;
        _scrollToAbsoluteOffset    = scrollToAbsoluteOffset;
        _updateScrollLayout        = updateScrollLayout;
        _onVirtualWindowChanged    = onVirtualWindowChanged ?? (_ => { });
        _prepareMaterializationReset = prepareMaterializationReset ?? ((_, _, _) => { });
        _isCoordinatorViewportOwned = isCoordinatorViewportOwned ?? (() => true);
        _isCoordinatorScrolledAway = isCoordinatorScrolledAway ?? (() => false);
        _getCoordinatorViewportTopPointer = getCoordinatorViewportTopPointer ?? (() => null);
        _beginMaterializationViewportPreservation = beginMaterializationViewportPreservation ?? (() => 0);
        _endMaterializationViewportPreservation = endMaterializationViewportPreservation ?? ((_, settle) => settle?.Invoke());
        _getDraftAttachments       = getDraftAttachments ?? (() => Array.Empty<FollowUpAttachment>());
        _applyDraftAttachments     = applyDraftAttachments ?? (_ => { });
        _setPromptIsDictated       = setPromptIsDictated;
        _agentThreadSnapshotPersistTimer = new DispatcherTimer(
            AgentThreadSnapshotPersistDebounce,
            DispatcherPriority.Background,
            OnAgentThreadSnapshotPersistTimerTick,
            _dispatcher) {
            IsEnabled = false
        };
    }

    // ── Workspace conversation load ─────────────────────────────────────────────

    /// <summary>
    /// Registers a session-gap boundary to be injected at the end of the next
    /// <see cref="LoadWorkspaceConversationAsync"/> call.  Must be called BEFORE
    /// <see cref="LoadWorkspaceConversationAsync"/> so the boundary is appended to
    /// the in-memory turn list before rendering starts, and is saved to disk as part
    /// of the normal conversation state — surviving future restarts.
    /// </summary>
    internal void PrependSessionBoundary(DateTimeOffset shutdownTime, TimeSpan offlineDuration) {
        _pendingSessionBoundary = new TranscriptTurnRecord(
            StartedAt:          shutdownTime.ToUniversalTime(),
            CompletedAt:        null,
            Prompt:             string.Empty,
            ThinkingText:       string.Empty,
            ResponseText:       string.Empty,
            ThinkingCollapsed:  false,
            Tools:              Array.Empty<TranscriptToolRecord>()) {
            IsSessionBoundary              = true,
            SessionBoundaryShutdownTime    = shutdownTime.ToUniversalTime(),
            SessionBoundaryOfflineDuration = offlineDuration,
            SessionBoundaryStartupTime     = DateTimeOffset.UtcNow,
            SessionBoundaryAppVersion      = AppVersion.Full,
        };
        SquadDashTrace.Write(TraceCategory.UI,
            $"SessionGap: PrependSessionBoundary registered shutdownTime={shutdownTime:O} offline={offlineDuration.TotalSeconds:F1}s");
    }

    /// <summary>
    /// Reads presentation objects without adopting a provider session, replacing the
    /// draft/history, reconciling tools, or registering agents in the execution registry.
    /// The caller owns selection, rendering and the lifetime of detached presentations.
    /// </summary>
    internal async Task<WorkstreamTranscriptPresentation> ReadWorkstreamPresentationAsync(
        string workstreamStableId, CancellationToken cancellationToken = default) {
        _dispatcher.VerifyAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(workstreamStableId);
        cancellationToken.ThrowIfCancellationRequested();
        var workspace = _getWorkspace()
            ?? throw new InvalidOperationException("A workspace is required to view a workstream.");
        var folderPath = workspace.FolderPath;
        var state = await Task.Run(() =>
            _conversationStore.LoadWorkstream(folderPath, workstreamStableId, markViewed: false),
            cancellationToken).ConfigureAwait(false);
        return await _dispatcher.InvokeAsync(() => {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isClosing() || !string.Equals(_getWorkspace()?.FolderPath, folderPath, StringComparison.OrdinalIgnoreCase))
                throw new OperationCanceledException("The workspace changed while loading its presentation.");

            // Execution may have adopted this stream while the disk read was pending.
            return _conversationState.WorkstreamStableId == workstreamStableId
                ? WorkstreamTranscriptPresentation.FromExecution(
                    folderPath, _conversationState with { WorkstreamDisplayName = state.WorkstreamDisplayName },
                    _coordinatorThread(), _agentThreadRegistry.ThreadOrder)
                : WorkstreamTranscriptPresentation.FromSavedState(folderPath, state);
        });
    }

    /// <summary>Called only after the queue has acquired fully-idle execution ownership.</summary>
    internal async Task LoadWorkstreamForExecutionAsync(string workstreamStableId) {
        _dispatcher.VerifyAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(workstreamStableId);
        if (_getWorkspace() is null)
            throw new InvalidOperationException("A workspace is required to activate a workstream.");
        OnAgentThreadSnapshotPersistTimerTick(null, EventArgs.Empty);
        await WaitForPendingSavesAsync();
        await LoadWorkspaceConversationAsync(workstreamStableId, restorePromptDraft: false);
    }

    internal async Task LoadWorkspaceConversationAsync(
        string? workstreamStableId = null, bool restorePromptDraft = true) {
        var workspace = _getWorkspace();
        if (workspace is null) {
            InvalidateConversationMaterialization();
            CancelScheduledAgentThreadSnapshotPersist();
            _pendingAgentRenders.Clear();
            _agentRenderTasks.Clear();
            _conversationState = WorkspaceConversationState.Empty;
            _currentSessionId = null;
            _promptHistory.Clear();
            if (restorePromptDraft)
                ApplyPromptText(string.Empty);
            return;
        }

        // Invalidate queued UI mutations before disk I/O begins. A rapid workstream
        // switch must not leave the old coordinator or an old agent render eligible
        // to run while the replacement state is being read.
        var loadGeneration = ++_conversationLoadGeneration;
        CancelScheduledAgentThreadSnapshotPersist();

        // T0 → T1: measure deserialization of the saved conversation JSON.
        // Run the file I/O + JSON parse off the UI thread to avoid blocking Loaded/OpenWorkspace.
        var dataSw = Stopwatch.StartNew();
        var folderPath = workspace.FolderPath;
        var loadedState = await Task.Run(() => {
            var id = workstreamStableId;
            if (id is null) {
                var index = _conversationStore.LoadWorkstreams(folderPath);
                id = index.ActiveWorkstreamId ?? index.DefaultWorkstreamId;
            }
            return _conversationStore.LoadWorkstream(folderPath, id, markViewed: workstreamStableId is null);
        }).ConfigureAwait(true);
        if (_isClosing() || loadGeneration != _conversationLoadGeneration ||
            !string.Equals(_getWorkspace()?.FolderPath, folderPath, StringComparison.OrdinalIgnoreCase))
            throw new OperationCanceledException("The workspace or workstream changed while its transcript was loading.");
        InvalidateConversationMaterialization();
        _pendingAgentRenders.Clear();
        _agentRenderTasks.Clear();
        _conversationState = loadedState;
        dataSw.Stop();
        var dataLoadMs = dataSw.ElapsedMilliseconds;

        SquadDashTrace.Write(
            TraceCategory.Performance,
            $"DESER: {dataLoadMs}ms turns={_conversationState.Turns.Count} {ConversationTraceFingerprint(_conversationState)}");

        // If a session-gap boundary was registered before this load, append it to the
        // turn list now — before rendering starts — so it is rendered in sequence and
        // persisted as part of the conversation history.
        if (_pendingSessionBoundary is { } boundary && ShouldApplyPendingSessionBoundary(_conversationState)) {
            _pendingSessionBoundary = null;
            var updatedTurns = ApplyPendingSessionBoundary(_conversationState.Turns, boundary, out var replacedTailBoundary);
            _conversationState = _conversationState with {
                Turns = updatedTurns
            };
            if (replacedTailBoundary) {
                SquadDashTrace.Write(TraceCategory.UI,
                    $"SessionGap: existing tail boundary replaced turns={_conversationState.Turns.Count}" +
                    $" shutdownTime={boundary.SessionBoundaryShutdownTime:O}" +
                    $" offline={boundary.SessionBoundaryOfflineDuration?.TotalSeconds:F1}s" +
                    $" startupTime={boundary.SessionBoundaryStartupTime:O}" +
                    $" appVersion={boundary.SessionBoundaryAppVersion}");
            } else {
                SquadDashTrace.Write(TraceCategory.UI,
                    $"SessionGap: new boundary appended turns={_conversationState.Turns.Count}" +
                    $" shutdownTime={boundary.SessionBoundaryShutdownTime:O}" +
                    $" offline={boundary.SessionBoundaryOfflineDuration?.TotalSeconds:F1}s" +
                    $" startupTime={boundary.SessionBoundaryStartupTime:O}" +
                    $" appVersion={boundary.SessionBoundaryAppVersion}");
            }
            PersistConversationStateInBackground(_conversationState);
        }
        else if (_pendingSessionBoundary is not null) {
            _pendingSessionBoundary = null;
            SquadDashTrace.Write(TraceCategory.UI, "SessionGap: skipped boundary because transcript was explicitly cleared.");
        }

        PrepareRestoredIncompleteToolReconciliation();

        // Reset virtual window so stale state from a previous workspace never leaks in.
        _coordinatorMaterialization.Clear();

        _currentSessionId = _conversationState.SessionId;
        _promptHistory.Clear();
        const string voiceAnnotation = "\n(some or all of this prompt was dictated by voice)";
        
        // Load prompt history from conversation state
        var historyFromState = _conversationState.PromptHistory
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => {
                bool isDictated = text.EndsWith(voiceAnnotation, StringComparison.Ordinal);
                string clean    = isDictated ? text[..^voiceAnnotation.Length] : text;
                return new PromptHistoryEntry(clean, Array.Empty<FollowUpAttachment>(), isDictated);
            })
            .ToList();
        
        // If conversation state has no prompt history, load from the persistent PromptHistoryStore
        // as a fallback. This ensures that aborted prompts (saved directly to history store)
        // are not lost if background conversation persistence hasn't completed.
        // Versioned workstreams are authoritative, including deliberately empty histories.
        if (historyFromState.Count == 0 && _conversationState.SchemaVersion == 0 && _conversationState.ClearedAt is null) {
            var storedHistory = _promptHistoryStore.Load();
            historyFromState = storedHistory
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Select(text => {
                    bool isDictated = text.EndsWith(voiceAnnotation, StringComparison.Ordinal);
                    string clean    = isDictated ? text[..^voiceAnnotation.Length] : text;
                    return new PromptHistoryEntry(clean, Array.Empty<FollowUpAttachment>(), isDictated);
                })
                .ToList();
        }
        
        _promptHistory.AddRange(historyFromState);
        if (restorePromptDraft)
            ApplyPromptText(
                _conversationState.PromptDraft ?? string.Empty,
                _conversationState.PromptDraftCaretIndex,
                _conversationState.PromptDraftSelectionStart ?? 0,
                _conversationState.PromptDraftSelectionLength ?? 0);

        var threadRestoreSw = Stopwatch.StartNew();
        // RestorePersistedAgentThreads now returns pending (thread, turns) pairs instead
        // of firing concurrent renders, so we can serialize them below.
        var agentRenders = _agentThreadRegistry.RestorePersistedAgentThreads(_conversationState.GetThreads());
        threadRestoreSw.Stop();
        SquadDashTrace.Write(TraceCategory.Performance, $"THREAD_RESTORE: {threadRestoreSw.ElapsedMilliseconds}ms");
        var turns = _conversationState.Turns;
        // Render agent threads sequentially then the coordinator turn — all in one
        // awaited Task.  Sequential execution eliminates the O(n²) dispatcher
        // queue stacking that occurred when every thread called InvokeAsync concurrently:
        // thread k used to wait for the combined render time of threads 0…k-1 before its
        // own work could start.
        // Callers restore live transcript controls immediately after this method returns.
        // Do not return while the queued FlowDocument replacement is still outstanding,
        // or those controls can be attached to the old document and silently discarded.
        await RenderAllSequentiallyAsync(agentRenders, turns, dataLoadMs);
        _syncAgentCardsWithThreads();
    }

    internal IReadOnlyList<RestoredToolReconciliation> ReconcileRestoredIncompleteTools(
        IReadOnlyList<SquadBackgroundAgentInfo> backgroundAgents,
        DateTimeOffset reconciledAt)
    {
        if (_restoredIncompleteTools.Count == 0)
            return Array.Empty<RestoredToolReconciliation>();

        var agentsByToolCallId = backgroundAgents
            .Where(agent => !string.IsNullOrWhiteSpace(agent.ToolCallId))
            .GroupBy(agent => agent.ToolCallId!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        var persistedThreads = _conversationState.GetThreads();
        var reconciliations = new List<RestoredToolReconciliation>();
        var remaining = new HashSet<RestoredToolLocator>();

        var turns = ReconcileTurns(
            _conversationState.Turns,
            threadId: null,
            agentsByToolCallId,
            backgroundAgents,
            persistedThreads,
            reconciledAt,
            reconciliations,
            remaining);
        var threads = _conversationState.GetThreads()
            .Select(thread => thread with
            {
                Turns = ReconcileTurns(
                    thread.Turns,
                    thread.ThreadId,
                    agentsByToolCallId,
                    backgroundAgents,
                    persistedThreads,
                    reconciledAt,
                    reconciliations,
                    remaining)
            })
            .ToArray();

        _restoredIncompleteTools.Clear();
        _restoredIncompleteTools.UnionWith(remaining);
        if (reconciliations.Count == 0)
            return reconciliations;

        _conversationState = _conversationState with { Turns = turns, Threads = threads };
        _coordinatorMaterialization.UpdateRecords(turns);
        foreach (var thread in threads)
            if (_agentThreadRegistry.ThreadsByKey.TryGetValue(thread.ThreadId, out var owner) &&
                _pendingAgentRenders.ContainsKey(owner))
                _pendingAgentRenders[owner] = thread.Turns;
        PersistConversationStateInBackground(
            _conversationState,
            nameof(ReconcileRestoredIncompleteTools));
        return reconciliations;
    }

    internal void PrepareRestoredIncompleteToolReconciliation()
    {
        _restoredIncompleteTools.Clear();
        Capture(_conversationState.Turns, threadId: null);
        foreach (var thread in _conversationState.GetThreads())
            Capture(thread.Turns, thread.ThreadId);

        void Capture(IReadOnlyList<TranscriptTurnRecord> turns, string? threadId)
        {
            for (var turnIndex = 0; turnIndex < turns.Count; turnIndex++)
            for (var toolIndex = 0; toolIndex < turns[turnIndex].Tools.Count; toolIndex++)
                if (!turns[turnIndex].Tools[toolIndex].IsCompleted)
                    _restoredIncompleteTools.Add(new RestoredToolLocator(threadId, turnIndex, toolIndex));
        }
    }

    private IReadOnlyList<TranscriptTurnRecord> ReconcileTurns(
        IReadOnlyList<TranscriptTurnRecord> turns,
        string? threadId,
        IReadOnlyDictionary<string, SquadBackgroundAgentInfo> agentsByToolCallId,
        IReadOnlyList<SquadBackgroundAgentInfo> backgroundAgents,
        IReadOnlyList<TranscriptThreadRecord> persistedThreads,
        DateTimeOffset reconciledAt,
        ICollection<RestoredToolReconciliation> reconciliations,
        ISet<RestoredToolLocator> remaining)
    {
        var updatedTurns = turns.ToArray();
        for (var turnIndex = 0; turnIndex < updatedTurns.Length; turnIndex++)
        {
            var turn = updatedTurns[turnIndex];
            var tools = turn.Tools.ToArray();
            var changed = false;
            for (var toolIndex = 0; toolIndex < tools.Length; toolIndex++)
            {
                var locator = new RestoredToolLocator(threadId, turnIndex, toolIndex);
                if (!_restoredIncompleteTools.Contains(locator) || tools[toolIndex].IsCompleted)
                    continue;

                var tool = tools[toolIndex];
                var evidence = ResolveRestoredWorkerEvidence(
                    tool,
                    agentsByToolCallId,
                    backgroundAgents,
                    persistedThreads);
                if (evidence?.IsLive == true)
                {
                    remaining.Add(locator);
                    continue;
                }

                var success = evidence?.Success == true;
                var finishedAt = evidence?.CompletedAt?.ToUniversalTime() ?? reconciledAt.ToUniversalTime();
                var progress = evidence is not null
                    ? success ? "Completed after reconnecting." : "Stopped before reconnecting."
                    : "Interrupted by application restart.";
                var output = string.IsNullOrWhiteSpace(tool.OutputText) && evidence is not null
                    ? evidence.OutputText?.TrimEnd()
                    : tool.OutputText;
                var detail = ToolTranscriptDetailContent.Build(new ToolTranscriptDetail(
                    tool.Descriptor,
                    tool.ArgsJson,
                    output,
                    tool.StartedAt,
                    finishedAt,
                    progress,
                    IsCompleted: true,
                    Success: success));
                tools[toolIndex] = tool with
                {
                    FinishedAt = finishedAt,
                    ProgressText = progress,
                    OutputText = output,
                    DetailContent = detail,
                    IsCompleted = true,
                    Success = success
                };
                reconciliations.Add(new RestoredToolReconciliation(
                    tool.ToolCallId,
                    tool.Descriptor,
                    tool.StartedAt,
                    finishedAt,
                    progress,
                    output,
                    detail,
                    success));
                changed = true;
            }

            if (changed)
            {
                var completedAt = turn.CompletedAt;
                if (completedAt is null && tools.All(tool => tool.IsCompleted))
                    completedAt = tools.Max(tool => tool.FinishedAt) ?? reconciledAt;
                updatedTurns[turnIndex] = turn with { Tools = tools, CompletedAt = completedAt };
            }
        }

        return updatedTurns;
    }

    private static RestoredWorkerEvidence? ResolveRestoredWorkerEvidence(
        TranscriptToolRecord tool,
        IReadOnlyDictionary<string, SquadBackgroundAgentInfo> agentsByToolCallId,
        IReadOnlyList<SquadBackgroundAgentInfo> backgroundAgents,
        IReadOnlyList<TranscriptThreadRecord> persistedThreads)
    {
        var toolCallId = tool.ToolCallId?.Trim();
        var persistedThread = string.IsNullOrWhiteSpace(toolCallId)
            ? null
            : persistedThreads.FirstOrDefault(thread =>
                string.Equals(thread.ToolCallId, toolCallId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(thread.OriginParentToolCallId, toolCallId, StringComparison.OrdinalIgnoreCase));

        SquadBackgroundAgentInfo? directSnapshot = null;
        if (!string.IsNullOrWhiteSpace(toolCallId))
            agentsByToolCallId.TryGetValue(toolCallId, out directSnapshot);
        if (directSnapshot is not null)
            return BuildSnapshotEvidence(directSnapshot, persistedThread);

        if (persistedThread is null)
            return null;

        var persistedStatus = AgentThreadRegistry.HumanizeThreadStatus(persistedThread.StatusText);
        if (AgentThreadRegistry.IsTerminalBackgroundStatus(persistedStatus))
        {
            return new RestoredWorkerEvidence(
                IsLive: false,
                Success: string.Equals(persistedStatus, "Completed", StringComparison.Ordinal),
                CompletedAt: persistedThread.CompletedAt,
                OutputText: persistedThread.LatestResponse ?? persistedThread.LastCoordinatorAnnouncedResponse);
        }

        var identityMatch = FindPersistedThreadSnapshot(backgroundAgents, persistedThread);
        if (identityMatch.IsAmbiguous)
        {
            // Ambiguous evidence cannot prove success, failure, or abandonment. Keep the
            // restored tool pending until a later authoritative snapshot disambiguates it.
            return new RestoredWorkerEvidence(
                IsLive: true,
                Success: false,
                CompletedAt: null,
                OutputText: null);
        }
        return identityMatch.Snapshot is null
            ? null
            : BuildSnapshotEvidence(identityMatch.Snapshot, persistedThread);
    }

    private static RestoredWorkerEvidence BuildSnapshotEvidence(
        SquadBackgroundAgentInfo snapshot,
        TranscriptThreadRecord? persistedThread)
    {
        var status = AgentThreadRegistry.HumanizeThreadStatus(snapshot.Status);
        if (!AgentThreadRegistry.IsTerminalBackgroundStatus(status))
            return new RestoredWorkerEvidence(
                IsLive: true,
                Success: false,
                CompletedAt: null,
                OutputText: null);

        var completedAt = DateTimeOffset.TryParse(snapshot.CompletedAt, out var snapshotCompletedAt)
            ? snapshotCompletedAt
            : persistedThread?.CompletedAt;
        var output = snapshot.LatestResponse ??
                     persistedThread?.LatestResponse ??
                     persistedThread?.LastCoordinatorAnnouncedResponse;
        return new RestoredWorkerEvidence(
            IsLive: false,
            Success: string.Equals(status, "Completed", StringComparison.Ordinal),
            CompletedAt: completedAt,
            OutputText: output);
    }

    private static RestoredSnapshotMatch FindPersistedThreadSnapshot(
        IReadOnlyList<SquadBackgroundAgentInfo> agents,
        TranscriptThreadRecord thread)
    {
        var byAgentId = FindUniqueSnapshot(
            agents.Where(agent => IdentityMatches(agent.AgentId, thread.AgentId)));
        if (byAgentId.Snapshot is not null || byAgentId.IsAmbiguous)
            return byAgentId;

        // A name is a fallback only when one side omitted its stronger agent ID. Never let
        // matching display/name text override two conflicting non-empty IDs.
        var byAgentName = FindUniqueSnapshot(agents.Where(agent =>
            (string.IsNullOrWhiteSpace(thread.AgentId) || string.IsNullOrWhiteSpace(agent.AgentId)) &&
            IdentityMatches(agent.AgentName, thread.AgentName)));
        if (byAgentName.Snapshot is not null || byAgentName.IsAmbiguous)
            return byAgentName;

        // Display text is the weakest identity. Use it only when the snapshot supplied no
        // tool, agent, or roster name identity, and only when exactly one candidate matches.
        return FindUniqueSnapshot(agents.Where(agent =>
            string.IsNullOrWhiteSpace(agent.ToolCallId) &&
            string.IsNullOrWhiteSpace(agent.AgentId) &&
            string.IsNullOrWhiteSpace(agent.AgentName) &&
            IdentityMatches(agent.AgentDisplayName, thread.AgentDisplayName)));
    }

    private static RestoredSnapshotMatch FindUniqueSnapshot(
        IEnumerable<SquadBackgroundAgentInfo> candidates)
    {
        var matches = candidates.Take(2).ToArray();
        return matches.Length switch
        {
            0 => new RestoredSnapshotMatch(null, IsAmbiguous: false),
            1 => new RestoredSnapshotMatch(matches[0], IsAmbiguous: false),
            _ => new RestoredSnapshotMatch(null, IsAmbiguous: true),
        };
    }

    private static bool IdentityMatches(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) &&
        !string.IsNullOrWhiteSpace(right) &&
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed record RestoredToolLocator(string? ThreadId, int TurnIndex, int ToolIndex);
    private sealed record RestoredWorkerEvidence(
        bool IsLive,
        bool Success,
        DateTimeOffset? CompletedAt,
        string? OutputText);
    private sealed record RestoredSnapshotMatch(
        SquadBackgroundAgentInfo? Snapshot,
        bool IsAmbiguous);

    internal static IReadOnlyList<TranscriptTurnRecord> ApplyPendingSessionBoundary(
        IReadOnlyList<TranscriptTurnRecord> existingTurns,
        TranscriptTurnRecord boundary,
        out bool replacedTailBoundary) {
        ArgumentNullException.ThrowIfNull(existingTurns);
        ArgumentNullException.ThrowIfNull(boundary);
        if (!boundary.IsSessionBoundary)
            throw new ArgumentException("Boundary turn must be marked as a session boundary.", nameof(boundary));

        if (existingTurns.Count > 0 && existingTurns[existingTurns.Count - 1].IsSessionBoundary) {
            replacedTailBoundary = true;
            return existingTurns
                .Take(existingTurns.Count - 1)
                .Append(boundary)
                .ToArray();
        }

        replacedTailBoundary = false;
        return existingTurns.Append(boundary).ToArray();
    }

    internal static bool ShouldApplyPendingSessionBoundary(WorkspaceConversationState state) =>
        state.ClearedAt is null;

    internal bool ShouldRecoverMissingAgentReportForLatestCoordinatorTurn(TranscriptThreadState thread) {
        if (thread.CompletedAt is not { } completedAt)
            return false;

        var turnIndex = FindLastInteractiveTurnIndex(_conversationState.Turns);
        if (turnIndex < 0)
            return false;

        var latestTurn = _conversationState.Turns[turnIndex];
        var completedUtc = completedAt.ToUniversalTime();
        if (completedUtc < latestTurn.StartedAt.ToUniversalTime())
            return false;

        if (latestTurn.CompletedAt is { } latestTurnCompletedAt &&
            completedUtc > latestTurnCompletedAt.ToUniversalTime().AddMinutes(5)) {
            return false;
        }

        return true;
    }

    internal IReadOnlyList<string> GetKnownSessionIds() {
        return _conversationState.GetRecentSessionIds();
    }

    // Renders the coordinator thread immediately and defers agent threads for lazy
    // on-demand rendering.  Previously all agent threads were rendered sequentially
    // before the coordinator, blocking the UI for ~4+ seconds on large workspaces.
    // Now only the coordinator (the view the user sees first) is rendered eagerly;
    // each agent thread's turns are stored in _pendingAgentRenders and flushed into
    // its FlowDocument the first time the user selects that thread.
    private async Task RenderAllSequentiallyAsync(
        IReadOnlyList<(TranscriptThreadState Thread, IReadOnlyList<TranscriptTurnRecord> Turns)> agentRenders,
        IReadOnlyList<TranscriptTurnRecord> coordinatorTurns,
        long dataLoadMs) {
        // Store agent thread turns for lazy on-demand rendering — do NOT render now.
        foreach (var (thread, turns) in agentRenders)
            _pendingAgentRenders[thread] = turns;

        if (agentRenders.Count > 0)
            SquadDashTrace.Write(TraceCategory.Performance,
                $"LAZY_DEFERRED: {agentRenders.Count} agent thread(s) queued for on-demand render");

        // Build an ordered placeholder document and materialize only the newest tail.
        // This gives the scrollbar its full logical extent immediately while keeping
        // the expensive WPF visuals out of the initial layout pass.
        var anchorIndex = FindLastInteractiveTurnIndex(coordinatorTurns);
        if (anchorIndex < 0 && coordinatorTurns.Count > 0)
            anchorIndex = coordinatorTurns.Count - 1;
        await ResetCoordinatorMaterializationAsync(
            coordinatorTurns,
            anchorIndex,
            dataLoadMs,
            scrollToEnd: true);
        if (coordinatorTurns.Count > 0) {
            StartCoordinatorIdleBackfill();
        }
        else {
            SquadDashTrace.Write("PERF", $"LOAD DATA: turns=0 data={dataLoadMs}ms (no turns to render)");
            _maybePublishRoutingIssue("workspace-loaded");
        }
    }

    private async Task ResetCoordinatorMaterializationAsync(
        IReadOnlyList<TranscriptTurnRecord> turns,
        int anchorIndex,
        long dataLoadMs,
        bool scrollToEnd)
    {
        var thread = _coordinatorThread();
        var queuedAt = Stopwatch.StartNew();
        await _dispatcher.InvokeAsync(() =>
        {
            if (_isClosing())
                return;

            // This path installs a newly loaded execution workstream. Any CurrentTurn
            // left by the previous owner is stale even if its blocks are still attached;
            // unlike a width-only rewindow it must not be preserved as the new live tail.
            thread.CurrentTurn = null;
            _setCurrentTurnNull();
            _prepareMaterializationReset(thread, false, new HashSet<Block>());
            _beginBulkDocumentLoad(thread);
            try
            {
                _coordinatorMaterialization.Reset(
                    thread,
                    turns,
                    anchorIndex,
                    _getViewportHeight(),
                    _getViewportWidth(),
                    preserveExternalTail: false);
                var allowActionableTail = thread.CurrentTurn is null;
                foreach (var index in _coordinatorMaterialization.GetImmediateIndices())
                    _coordinatorMaterialization.Materialize(index, _renderPersistedTurn, allowActionableTail);
            }
            finally
            {
                _endBulkDocumentLoad(thread);
            }
            if (_isCoordinatorViewportOwned())
                _updateScrollLayout();
            _onVirtualWindowChanged(thread);
        }, DispatcherPriority.Send);

        SquadDashTrace.Write(TraceCategory.Performance,
            $"VIRTUAL_RESET turns={turns.Count} anchor={anchorIndex} visibleQueued={_coordinatorMaterialization.PendingVisibleFillCount} " +
            $"queue={queuedAt.ElapsedMilliseconds}ms data={dataLoadMs}ms");

        if (scrollToEnd)
            await _dispatcher.InvokeAsync(() => _scrollOutputToEnd(thread), DispatcherPriority.ContextIdle);
        _maybePublishRoutingIssue("history-restored");
    }

    /// <summary>Returns <c>true</c> if the thread has turns that have not yet been
    /// rendered into its <see cref="FlowDocument"/>.</summary>
    internal bool HasPendingRender(TranscriptThreadState thread) =>
        thread.Kind == TranscriptThreadKind.Agent &&
        _pendingAgentRenders.ContainsKey(thread);

    /// <summary>
    /// Renders a deferred agent thread's conversation history on demand.
    /// Called the first time the user selects or prewarms an agent thread whose turns
    /// were not rendered at startup.  The thread's <see cref="FlowDocument"/> must
    /// already be assigned to a transcript viewer before calling this so that
    /// <c>BeginChange</c>/<c>EndChange</c> suppress intermediate layout passes.
    /// </summary>
    internal Task EnsureAgentThreadRenderedAsync(TranscriptThreadState thread) {
        if (thread.Kind != TranscriptThreadKind.Agent)
            return Task.CompletedTask;
        if (_agentRenderTasks.TryGetValue(thread, out var activeRender))
            return activeRender;
        if (!_pendingAgentRenders.TryGetValue(thread, out var turns))
            return Task.CompletedTask;

        // Remove immediately so a second rapid selection of the same thread does not
        // queue a second render while the first is still running.
        _pendingAgentRenders.Remove(thread);

        var renderTask = RenderAgentThreadHistoryAsync(thread, turns, _conversationGeneration);
        _agentRenderTasks[thread] = renderTask;
        return renderTask;
    }

    private async Task RenderAgentThreadHistoryAsync(
        TranscriptThreadState thread,
        IReadOnlyList<TranscriptTurnRecord> turns,
        int conversationGeneration)
    {
        SquadDashTrace.Write(TraceCategory.Performance,
            $"LAZY_RENDER_START: thread={thread.ThreadId} turns={turns.Count}");
        await RenderConversationHistoryAsync(
            thread,
            turns,
            0,
            () => conversationGeneration == _conversationGeneration);
        SquadDashTrace.Write(TraceCategory.Performance,
            $"LAZY_RENDER_END: thread={thread.ThreadId}");
    }

    /// <summary>
    /// Returns <c>true</c> if there are coordinator turns that have not yet been
    /// prepended to the FlowDocument (i.e. the user has not yet scrolled far enough
    /// up to trigger loading all of them).
    /// </summary>
    internal bool HasMoreTurnsAbove => _coordinatorMaterialization.GetOlderIndices(1).Count > 0;
    internal bool HasMoreTurnsBelow => _coordinatorMaterialization.GetNewerIndices(1).Count > 0;
    internal bool IsTurnRendered(int turnIndex) => _coordinatorMaterialization.IsMaterialized(turnIndex);

    /// <summary>
    /// Invalidates viewport-adjacent and idle work based on an obsolete panel layout.
    /// A turn already executing on the WPF dispatcher remains atomic, but its remaining
    /// neighbors are abandoned before the next turn starts.
    /// </summary>
    internal void SupersedeCoordinatorViewportDemand()
    {
        _viewportDemandGeneration++;
        _idleBackfillGeneration++;
    }

    /// <summary>
    /// Prepends the next batch of older coordinator turns to the top of the
    /// coordinator FlowDocument and compensates the scroll position so the visible
    /// content does not jump.
    /// </summary>
    /// <returns>
    /// <c>true</c> if turns were prepended; <c>false</c> if already at the beginning
    /// or if the materialization window was invalidated while this request was queued.
    /// </returns>
    internal async Task<bool> PrependOlderTurnsAsync(
        int maxTurns = PrependBatchSize,
        DispatcherPriority priority = DispatcherPriority.Background,
        CancellationToken cancellationToken = default) {
        var indices = _coordinatorMaterialization.GetOlderIndices(maxTurns);
        return await MaterializeCoordinatorIndicesAsync(indices, priority, preserveViewport: true, cancellationToken);
    }

    /// <summary>Appends newer persisted turns below the current anchor window.</summary>
    internal async Task<bool> AppendNewerTurnsAsync(
        int maxTurns = PrependBatchSize,
        DispatcherPriority priority = DispatcherPriority.Background,
        CancellationToken cancellationToken = default) {
        var indices = _coordinatorMaterialization.GetNewerIndices(maxTurns);
        return await MaterializeCoordinatorIndicesAsync(indices, priority, preserveViewport: false, cancellationToken);
    }

    /// <summary>Promotes placeholders reached by an active scroll gesture ahead of idle work.</summary>
    internal async Task<bool> MaterializeCoordinatorViewportAsync(
        TextPointer? pointer,
        double verticalChange,
        bool fillForwardAtTop = false,
        CancellationToken cancellationToken = default)
    {
        if (pointer is null && !fillForwardAtTop)
            return false;
        // Direct viewport demand always supersedes speculative fill work. This keeps a
        // scrollbar drag from waiting behind turns that are no longer visible.
        var demandGeneration = ++_viewportDemandGeneration;
        _idleBackfillGeneration++;
        var index = pointer is null ? -1 : _coordinatorMaterialization.FindIndex(pointer);
        if (index < 0 && fillForwardAtTop && _coordinatorMaterialization.Count > 0)
            index = 0;
        if (index < 0)
            return false;

        var direction = verticalChange < 0 ? -1 : 1;
        var applied = false;
        if (!_coordinatorMaterialization.IsMaterialized(index))
            applied = await MaterializeCoordinatorIndicesAsync(
                [index], DispatcherPriority.Background, preserveViewport: false, cancellationToken);

        // A newer layout or scroll request can arrive while one expensive turn is being
        // rendered. The render itself is atomic on the WPF dispatcher, but no stale
        // adjacent work is allowed to continue after that turn completes.
        if (demandGeneration != _viewportDemandGeneration)
            return applied;

        // The pointer is sampled at the top of the viewport, so visible content always
        // extends forward in document order regardless of the gesture direction. Filling
        // only in the wheel/thumb direction can strand newer placeholders after an upward
        // correction: the user stops moving, no further ScrollChanged event arrives, and
        // those visible slots remain static. Fill the viewport first, then prefetch the two
        // directional neighbors that make continued scrolling feel immediate.
        var viewportIndices = _coordinatorMaterialization.GetForwardViewportFillIndices(
            index,
            _getViewportHeight());
        var directionalIndices = Enumerable.Range(1, 2)
            .Select(distance => index + distance * direction)
            .Where(candidate => candidate >= 0 && candidate < _coordinatorMaterialization.Count)
            .Where(candidate => !_coordinatorMaterialization.IsMaterialized(candidate));
        var adjacentIndices = viewportIndices
            .Concat(directionalIndices)
            .Distinct()
            .ToArray();
        if (adjacentIndices.Length > 0)
            applied |= await MaterializeCoordinatorIndicesAsync(
                adjacentIndices,
                DispatcherPriority.Background,
                preserveViewport: direction < 0 && !fillForwardAtTop,
                cancellationToken);
        SquadDashTrace.Write(TraceCategory.Performance,
            $"VIRTUAL_VIEWPORT_DEMAND index={index} direction={direction} topFill={fillForwardAtTop} " +
            $"viewport={viewportIndices.Count} adjacent={adjacentIndices.Length} applied={applied}");
        return applied;
    }

    private async Task<bool> MaterializeCoordinatorIndicesAsync(
        IReadOnlyList<int> indices,
        DispatcherPriority priority,
        bool preserveViewport,
        CancellationToken cancellationToken)
    {
        if (indices.Count == 0)
            return false;
        var virtualWindowGeneration = _virtualWindowGeneration;
        var stateGeneration = _coordinatorMaterialization.Generation;
        await _prependGate.WaitAsync(cancellationToken);
        try
        {
            if (_isClosing() || virtualWindowGeneration != _virtualWindowGeneration ||
                stateGeneration != _coordinatorMaterialization.Generation)
                return false;
            var applied = false;
            await _dispatcher.InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_isClosing() || virtualWindowGeneration != _virtualWindowGeneration ||
                    stateGeneration != _coordinatorMaterialization.Generation)
                    return;

                var ownsViewport = _isCoordinatorViewportOwned();
                var scrollableBefore = ownsViewport ? _getScrollableHeight() : 0;
                var offsetBefore = ownsViewport ? _getVerticalOffset() : 0;
                var viewportPointer = ownsViewport ? _getCoordinatorViewportTopPointer() : null;
                // Resolving the pointer also wires/synchronizes the ScrollViewer. Read
                // the follow-tail state afterwards so a stale controller flag cannot
                // turn a genuine reading position into a bottom anchor.
                var wasAtBottom = ownsViewport && !_isCoordinatorScrolledAway();
                var viewportIndex = viewportPointer is null
                    ? -1
                    : _coordinatorMaterialization.FindIndex(viewportPointer);
                var viewportTurnY = TryGetPointerTop(
                    _coordinatorMaterialization.GetPointer(viewportIndex));
                var preservationVersion = ownsViewport
                    ? _beginMaterializationViewportPreservation()
                    : 0;
                var thread = _coordinatorThread();
                Action? settleViewport = null;
                try
                {
                    _beginBulkDocumentLoad(thread);
                    try
                    {
                        var allowActionableTail = thread.CurrentTurn is null;
                        foreach (var index in indices)
                            applied |= _coordinatorMaterialization.Materialize(index, _renderPersistedTurn, allowActionableTail);
                    }
                    finally
                    {
                        _endBulkDocumentLoad(thread);
                    }
                    if (!applied)
                        return;
                    if (ownsViewport)
                    {
                        _updateScrollLayout();
                        _coordinatorMaterialization.RecordMeasuredHeights(indices, _getViewportWidth());
                    }
                    if (ownsViewport)
                    {
                        settleViewport = () =>
                        {
                            if (_isClosing() || virtualWindowGeneration != _virtualWindowGeneration ||
                                stateGeneration != _coordinatorMaterialization.Generation ||
                                !_isCoordinatorViewportOwned())
                                return;
                            if (wasAtBottom)
                            {
                                _scrollToAbsoluteOffset(_getScrollableHeight());
                            }
                            else if (viewportIndex >= 0 &&
                                     viewportTurnY is { } anchorY &&
                                     TryGetPointerTop(_coordinatorMaterialization.GetPointer(viewportIndex)) is { } currentY)
                            {
                                // Anchor by the exact logical slot rather than timestamp or an
                                // estimated extent delta. Legacy conflicting variants can share
                                // both timestamp and prompt but never share a slot index.
                                _scrollToAbsoluteOffset(Math.Max(0, _getVerticalOffset() + currentY - anchorY));
                            }
                            else if (preserveViewport)
                            {
                                var extentDelta = _getScrollableHeight() - scrollableBefore;
                                if (Math.Abs(extentDelta) >= 0.5)
                                    _scrollToAbsoluteOffset(Math.Max(0, offsetBefore + extentDelta));
                            }
                        };
                        settleViewport();
                    }
                    _onVirtualWindowChanged(thread);
                }
                finally
                {
                    if (ownsViewport)
                        _endMaterializationViewportPreservation(preservationVersion, settleViewport);
                }
            }, priority, cancellationToken);
            return applied;
        }
        finally
        {
            _prependGate.Release();
        }
    }

    private static double? TryGetPointerTop(TextPointer? pointer)
    {
        if (pointer is null)
            return null;
        try
        {
            var rect = pointer.GetCharacterRect(LogicalDirection.Forward);
            return rect.IsEmpty || double.IsNaN(rect.Top) || double.IsInfinity(rect.Top)
                ? null
                : rect.Top;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Materializes only the small forward range needed to fill the current viewport.
    /// All other turns remain lightweight placeholders until scrolling, navigation, or
    /// search requests them. Rendering every historical turn in the background defeats
    /// virtualization and makes each later FlowDocument layout progressively slower.
    /// </summary>
    internal void StartCoordinatorIdleBackfill() {
        _ = StartCoordinatorIdleBackfillAsync();
    }

    internal Task StartCoordinatorIdleBackfillAsync() {
        var generation = ++_idleBackfillGeneration;
        return BackfillCoordinatorAtIdleAsync(generation);
    }

    private async Task BackfillCoordinatorAtIdleAsync(int generation) {
        try {
            while (!_isClosing() && generation == _idleBackfillGeneration &&
                   _coordinatorMaterialization.TryTakeVisibleFill(out var visibleIndex)) {
                if (!await MaterializeCoordinatorIndicesAsync([visibleIndex], DispatcherPriority.Background,
                        preserveViewport: false, CancellationToken.None) &&
                    !_coordinatorMaterialization.IsMaterialized(visibleIndex)) {
                    if (_isClosing() || generation != _idleBackfillGeneration) {
                        SquadDashTrace.Write(TraceCategory.Performance,
                            $"VIRTUAL_VIEWPORT_FILL_SUPERSEDED generation={generation} " +
                            $"currentGeneration={_idleBackfillGeneration} index={visibleIndex} " +
                            $"pending={_coordinatorMaterialization.PendingVisibleFillCount}");
                        return;
                    }
                    SquadDashTrace.Write(TraceCategory.Performance,
                        $"VIRTUAL_VIEWPORT_FILL_STALLED generation={generation} index={visibleIndex} " +
                        $"pending={_coordinatorMaterialization.PendingVisibleFillCount} " +
                        $"rendered={_coordinatorMaterialization.Slots.Count(slot => slot.IsMaterialized)} " +
                        $"total={_coordinatorMaterialization.Count}");
                    return;
                }
                await Task.Yield();
            }

            if (_isClosing() || generation != _idleBackfillGeneration) {
                SquadDashTrace.Write(TraceCategory.Performance,
                    $"VIRTUAL_VIEWPORT_FILL_SUPERSEDED generation={generation} currentGeneration={_idleBackfillGeneration} " +
                    $"pending={_coordinatorMaterialization.PendingVisibleFillCount}");
                return;
            }

            // Placeholder estimates deliberately avoid constructing WPF content, but
            // the actual rendered height can be smaller. At the followed tail that can
            // reveal another older placeholder after the estimated fill queue drains.
            // Re-read the real viewport and continue bottom-up until its visible range
            // contains no placeholders (with a safety cap against a stale scroll owner).
            // The initial load's ScrollToEnd request is itself queued at ContextIdle;
            // let it run before trusting the viewport-top pointer.
            await _dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            if (_isClosing() || generation != _idleBackfillGeneration)
                return;

            var tailFillCount = 0;
            while (tailFillCount < MaxTailViewportFillTurns) {
                var tailDemand = await CaptureTailViewportDemandAsync(generation);
                if (!tailDemand.IsTailViewport || tailDemand.Indices.Length == 0)
                    break;

                var batch = tailDemand.Indices
                    .Take(MaxTailViewportFillTurns - tailFillCount)
                    .ToArray();
                if (!await MaterializeCoordinatorIndicesAsync(
                        batch, DispatcherPriority.Background, preserveViewport: false, CancellationToken.None)) {
                    if (_isClosing() || generation != _idleBackfillGeneration)
                        return;
                    var unresolved = batch.FirstOrDefault(
                        index => !_coordinatorMaterialization.IsMaterialized(index), -1);
                    if (unresolved >= 0) {
                        SquadDashTrace.Write(TraceCategory.Performance,
                            $"VIRTUAL_TAIL_FILL_STALLED generation={generation} top={tailDemand.TopIndex} " +
                            $"index={unresolved} batch={batch.Length}");
                        return;
                    }
                }

                tailFillCount += batch.Length;
                await _dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                if (_isClosing() || generation != _idleBackfillGeneration)
                    return;
            }

            var remainingTailDemand = await CaptureTailViewportDemandAsync(generation);
            if (remainingTailDemand.IsTailViewport && remainingTailDemand.Indices.Length > 0) {
                SquadDashTrace.Write(TraceCategory.Performance,
                    $"VIRTUAL_TAIL_FILL_LIMIT generation={generation} top={remainingTailDemand.TopIndex} " +
                    $"visiblePending={remainingTailDemand.Indices.Length} materialized={tailFillCount} " +
                    $"limit={MaxTailViewportFillTurns}");
                return;
            }

            SquadDashTrace.Write(TraceCategory.Performance,
                $"VIRTUAL_VIEWPORT_READY generation={generation} pending={_coordinatorMaterialization.PendingVisibleFillCount} " +
                $"tailMaterialized={tailFillCount} " +
                $"rendered={_coordinatorMaterialization.Slots.Count(slot => slot.IsMaterialized)} total={_coordinatorMaterialization.Count}");
        }
        catch (OperationCanceledException) {
            // Workspace/search replacement cancels this best-effort backfill.
        }
        catch (Exception ex) {
            SquadDashTrace.Write(TraceCategory.Performance,
                $"VIRTUAL_IDLE_BACKFILL_FAILED error={ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<(bool IsTailViewport, int TopIndex, int[] Indices)> CaptureTailViewportDemandAsync(
        int generation)
    {
        return await _dispatcher.InvokeAsync(() =>
        {
            if (_isClosing() || generation != _idleBackfillGeneration ||
                !_isCoordinatorViewportOwned() || _isCoordinatorScrolledAway())
                return (false, -1, Array.Empty<int>());

            _updateScrollLayout();
            var pointer = _getCoordinatorViewportTopPointer();
            var topIndex = pointer is null ? -1 : _coordinatorMaterialization.FindIndex(pointer);
            if (topIndex < 0)
                return (false, -1, Array.Empty<int>());

            var indices = Enumerable.Range(topIndex, _coordinatorMaterialization.Count - topIndex)
                .Where(index => !_coordinatorMaterialization.IsMaterialized(index))
                .Reverse()
                .Take(PrependBatchSize)
                .ToArray();
            return (true, topIndex, indices);
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Records that the live document was reduced to the turn beginning at
    /// <paramref name="firstVisibleTurnStartedAt"/>. The durable turn list remains
    /// authoritative; idle backfill can safely reconstruct every older turn.
    /// </summary>
    internal void ResetCoordinatorWindowAroundAnchor(DateTimeOffset firstVisibleTurnStartedAt) {
        InvalidateCoordinatorMaterialization();
        var turns = _conversationState.Turns.Count >= _coordinatorMaterialization.Count
            ? _conversationState.Turns
            : _coordinatorMaterialization.Records;
        var index = -1;
        for (var turnIndex = 0; turnIndex < turns.Count; turnIndex++)
            if (turns[turnIndex].StartedAt == firstVisibleTurnStartedAt)
            {
                index = turnIndex;
                break;
            }
        if (turns.Count > 0 && (index < 0 || index >= turns.Count))
            index = Math.Max(0, FindLastInteractiveTurnIndex(turns));
        var thread = _coordinatorThread();
        var externalTailBlocks = _coordinatorMaterialization.GetExternalTailBlocks(thread);
        _prepareMaterializationReset(thread, true, externalTailBlocks);
        _beginBulkDocumentLoad(thread);
        try
        {
            _coordinatorMaterialization.Reset(
                thread,
                turns,
                index,
                _getViewportHeight(),
                _getViewportWidth(),
                preserveExternalTail: true,
                externalTailSnapshot: externalTailBlocks);
            var allowActionableTail = thread.CurrentTurn is null;
            foreach (var immediate in _coordinatorMaterialization.GetImmediateIndices())
                _coordinatorMaterialization.Materialize(immediate, _renderPersistedTurn, allowActionableTail);
        }
        finally
        {
            _endBulkDocumentLoad(thread);
        }
        if (_isCoordinatorViewportOwned())
            _updateScrollLayout();
        _onVirtualWindowChanged(thread);
        SquadDashTrace.Write(TraceCategory.Performance,
            $"VIRTUAL_REWINDOW firstVisible={firstVisibleTurnStartedAt:O} anchor={index} total={turns.Count}");
    }

    internal int CoordinatorTurnCount => _coordinatorMaterialization.Count;
    internal bool IsCoordinatorFullyRendered => _coordinatorMaterialization.IsFullyMaterialized;

    /// <summary>
    /// Applies cached or estimated heights for the coordinator's current wrapping width.
    /// The cache contains only scalar dimensions; it never retains detached WPF controls.
    /// </summary>
    internal bool ApplyCoordinatorPlaceholderHeightsForCurrentWidth() =>
        _coordinatorMaterialization.ApplyPlaceholderHeights(_getViewportWidth());

    /// <summary>Captures measured turn heights after WPF has completed the current reflow.</summary>
    internal void CaptureCoordinatorMaterializedHeightsForCurrentWidth() =>
        _coordinatorMaterialization.RecordMeasuredHeights(
            _coordinatorMaterialization.Slots
                .Where(slot => slot.IsMaterialized)
                .Select(slot => slot.Index),
            _getViewportWidth());

    /// <summary>
    /// Materializes the logical turn needed by prompt/question navigation without
    /// expanding unrelated transcript history.
    /// </summary>
    internal async Task<bool> EnsureCoordinatorNavigationTargetRenderedAsync(
        int direction,
        bool questionOnly,
        bool extreme = false,
        CancellationToken cancellationToken = default)
    {
        if (_coordinatorMaterialization.Count == 0 || direction == 0)
            return false;

        _idleBackfillGeneration++;
        var pointer = _getCoordinatorViewportTopPointer();
        var currentIndex = pointer is null ? -1 : _coordinatorMaterialization.FindIndex(pointer);
        if (currentIndex < 0)
            currentIndex = direction < 0 ? _coordinatorMaterialization.Count : -1;
        var records = _coordinatorMaterialization.Records;

        bool IsNavigationTurn(int index)
        {
            var record = records[index];
            if (record.IsSessionBoundary)
                return false;
            return !questionOnly || record.Prompt?.Contains('?') == true;
        }

        var targetIndex = -1;
        if (extreme)
        {
            var sequence = direction < 0
                ? Enumerable.Range(0, _coordinatorMaterialization.Count)
                : Enumerable.Range(0, _coordinatorMaterialization.Count).Reverse();
            targetIndex = sequence.FirstOrDefault(IsNavigationTurn, -1);
        }
        else
        {
            // A fast scrollbar drag can land directly on a placeholder. Materialize
            // that visible turn first; it may itself be the nearest navigation stop.
            var startIndex = currentIndex >= 0 && currentIndex < _coordinatorMaterialization.Count &&
                             !_coordinatorMaterialization.IsMaterialized(currentIndex)
                ? currentIndex
                : currentIndex + Math.Sign(direction);
            for (var index = startIndex;
                 index >= 0 && index < _coordinatorMaterialization.Count;
                 index += Math.Sign(direction))
            {
                if (!IsNavigationTurn(index))
                    continue;
                targetIndex = index;
                break;
            }
        }

        if (targetIndex < 0 || _coordinatorMaterialization.IsMaterialized(targetIndex))
            return targetIndex >= 0;

        return await MaterializeCoordinatorIndicesAsync(
            [targetIndex],
            DispatcherPriority.Background,
            preserveViewport: targetIndex < currentIndex,
            cancellationToken);
    }

    internal bool HasCoordinatorNavigationTarget(int direction)
    {
        if (_coordinatorMaterialization.Count == 0 || direction == 0)
            return false;
        var pointer = _getCoordinatorViewportTopPointer();
        var currentIndex = pointer is null ? -1 : _coordinatorMaterialization.FindIndex(pointer);
        if (currentIndex < 0)
            currentIndex = direction < 0 ? _coordinatorMaterialization.Count : -1;
        var records = _coordinatorMaterialization.Records;
        var startIndex = currentIndex >= 0 && currentIndex < records.Count &&
                         !_coordinatorMaterialization.IsMaterialized(currentIndex)
            ? currentIndex
            : currentIndex + Math.Sign(direction);
        for (var index = startIndex;
             index >= 0 && index < records.Count;
             index += Math.Sign(direction))
        {
            if (!records[index].IsSessionBoundary)
                return true;
        }
        return false;
    }

    /// <summary>Materializes the complete coordinator transcript before search adorners
    /// and match navigation are rebuilt.</summary>
    internal async Task EnsureAllCoordinatorTurnsRenderedAsync(CancellationToken cancellationToken = default) {
        _idleBackfillGeneration++;
        foreach (var index in _coordinatorMaterialization.EnumerateIdlePriority().ToArray()) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await MaterializeCoordinatorIndicesAsync([index], DispatcherPriority.Background,
                    preserveViewport: index < _coordinatorMaterialization.AnchorIndex, cancellationToken) &&
                !_coordinatorMaterialization.IsMaterialized(index))
                break;
        }
    }

    internal PromptContextDiagnostics CapturePromptContextDiagnostics() {
        var coordinatorTurns = _conversationState.Turns;
        var threads = _conversationState.GetThreads();
        var agentTurns = threads.SelectMany(thread => thread.Turns).ToArray();
        var allTurnStartTimes = coordinatorTurns
            .Select(turn => turn.StartedAt)
            .Concat(agentTurns.Select(turn => turn.StartedAt))
            .OrderBy(timestamp => timestamp)
            .ToArray();
        DateTimeOffset? transcriptStartedAt = allTurnStartTimes.Length > 0
            ? allTurnStartTimes[0]
            : null;

        return new PromptContextDiagnostics(
            _currentSessionId,
            _conversationState.SessionUpdatedAt,
            transcriptStartedAt,
            coordinatorTurns.Count,
            threads.Count,
            agentTurns.Length,
            _promptHistory.Count,
            _conversationState.GetRecentSessionIds().Count,
            coordinatorTurns.Sum(turn => CountChars(turn.Prompt)),
            coordinatorTurns.Sum(turn => CountChars(turn.ResponseText)),
            coordinatorTurns.Sum(turn => CountChars(turn.ThinkingText)),
            agentTurns.Sum(turn => CountChars(turn.Prompt)),
            agentTurns.Sum(turn => CountChars(turn.ResponseText)),
            agentTurns.Sum(turn => CountChars(turn.ThinkingText)));
    }

    internal string BuildQuickReplyHandoffContext(
        TranscriptResponseEntry sourceEntry,
        string selectedOption,
        string? targetAgentLabel,
        string? routeMode,
        string? targetAgentHandle) {
        var sourceRecord = BuildTranscriptTurnRecord(sourceEntry.Turn, DateTimeOffset.UtcNow);
        var sourceThreadTitle = ResolveQuickReplySourceThreadTitle(sourceEntry.Turn.OwnerThread);
        var boundaryOriginAt = _conversationState.ContextBoundaryOriginAt?.ToUniversalTime();
        var sourceInCurrentBoundary = boundaryOriginAt is null || sourceRecord.StartedAt >= boundaryOriginAt.Value;

        var priorTurns = _conversationState.Turns
            .Where(turn => !IsSameTranscriptTurn(turn, sourceRecord))
            .Where(turn => !turn.IsSessionBoundary)
            .Where(turn => turn.StartedAt <= sourceRecord.StartedAt)
            .Where(turn => boundaryOriginAt is null || turn.StartedAt >= boundaryOriginAt.Value)
            .TakeLast(Math.Max(0, QuickReplyHandoffCoordinatorTurnCount - 1))
            .Select(turn => BuildQuickReplyTurnContext("Coordinator", turn, isSourceTurn: false))
            .ToList();

        if (sourceInCurrentBoundary)
            priorTurns.Add(BuildQuickReplyTurnContext(sourceThreadTitle, sourceRecord, isSourceTurn: true));
        var contextWindowStart = priorTurns
            .Select(turn => turn.StartedAt)
            .DefaultIfEmpty(boundaryOriginAt ?? sourceRecord.StartedAt)
            .Min();

        return QuickReplyContextPromptBuilder.BuildHandoffContext(
            selectedOption,
            targetAgentLabel,
            routeMode,
            targetAgentHandle,
            priorTurns,
            BuildQuickReplyAgentContexts(contextWindowStart, boundaryOriginAt));
    }

    internal string? StartFreshSessionPreservingTranscript(string? preparedSessionId) {
        var workspace = _getWorkspace()
            ?? throw new InvalidOperationException("Cannot start a fresh session without an active workspace.");
        var previousSessionId = _currentSessionId;
        var prepared = NormalizeSessionId(preparedSessionId)
            ?? throw new InvalidOperationException("Session freshening requires a prepared provider session id.");
        var nextState = BuildFreshContextState(_conversationState with {
            WorkstreamStableId = _conversationState.WorkstreamStableId
                ?? _conversationStore.GetDefaultWorkstreamStableId(workspace.FolderPath)
        }, prepared, DateTimeOffset.UtcNow);
        if (string.Equals(_conversationState.SessionId, nextState.SessionId, StringComparison.Ordinal) &&
            _conversationState.CompletedCoordinatorTurnCount == 0 &&
            string.Equals(_conversationState.ContextBoundaryId, nextState.ContextBoundaryId, StringComparison.Ordinal) &&
            Nullable.Equals(_conversationState.ContextBoundaryOriginAt, nextState.ContextBoundaryOriginAt)) {
            return previousSessionId;
        }

        var version = RegisterConversationSaveRequest();
        lock (_conversationStoreSaveGate) {
            var saved = SaveConversationStateSerially(workspace.FolderPath, nextState, version, skipIfStale: false);
            EnsureSessionStateCommitted(nextState, saved);
            ApplySavedConversationStateIfCurrent(version, saved);
            _currentSessionId = saved.SessionId;
        }

        return previousSessionId;
    }

    internal static WorkspaceConversationState BuildFreshContextState(
        WorkspaceConversationState state, string prepared, DateTimeOffset now) {
        var completedTurns = GetCompletedCoordinatorTurns(state);
        var hasCompletedTurnsInCurrentBoundary = state.CompletedCoordinatorTurnCount > 0;
        var workstreamStableId = state.WorkstreamStableId
            ?? throw new InvalidOperationException("A persisted workstream identity is required.");
        var nextBoundaryId = state.ContextBoundaryId;
        var nextBoundaryOriginAt = state.ContextBoundaryOriginAt;
        if (hasCompletedTurnsInCurrentBoundary) {
            nextBoundaryId = BuildDeterministicBoundaryAnchorId(workstreamStableId, completedTurns.LastOrDefault(), now);
            nextBoundaryOriginAt = now;
        }
        else if (nextBoundaryOriginAt is null) {
            nextBoundaryOriginAt = now;
            nextBoundaryId ??= BuildDeterministicBoundaryAnchorId(workstreamStableId, null, now);
        }

        return state with {
            SessionId = prepared,
            SessionUpdatedAt = now,
            ProviderSessionIdentity = prepared,
            CoordinatorSessionIdentity = prepared,
            RecentSessionIds = BuildRecentSessionIds(state.GetRecentSessionIds(), prepared),
            ContextBoundaryId = nextBoundaryId,
            ContextBoundaryOriginAt = nextBoundaryOriginAt,
            CompletedCoordinatorTurnCount = 0,
            CompletedCoordinatorTurnIds = null
        };
    }

    // Invoked before durable I/O, never instead of it. Review can inject a failure without
    // substituting a successful state or bypassing the production save path.
    internal Action? BeforeContextPersist { get; set; }

    internal WorkspaceConversationState CommitViewedContextMutation(
        ContextCommandTarget target, WorkspaceConversationState state, string prepared,
        ContextMutation mutation, DateTimeOffset now) {
        _dispatcher.VerifyAccess();
        if (!string.Equals(_getWorkspace()?.FolderPath, target.WorkspaceFolder, StringComparison.OrdinalIgnoreCase) ||
            state.WorkstreamStableId != target.WorkstreamId)
            throw new InvalidOperationException("The workspace changed.");
        var live = _conversationState.WorkstreamStableId == target.WorkstreamId;
        lock (_conversationStoreSaveGate) {
            BeforeContextPersist?.Invoke();
            var version = live ? RegisterConversationSaveRequest() : 0;
            var expected = mutation == ContextMutation.Freshen
                ? BuildFreshContextState(state, prepared, now)
                : WorkspaceConversationState.Empty with {
                    WorkstreamStableId = target.WorkstreamId, SessionId = prepared,
                    ContextBoundaryId = BuildDeterministicBoundaryAnchorId(target.WorkstreamId, null, now),
                    ContextBoundaryOriginAt = now, CompletedCoordinatorTurnCount = 0
                };
            var saved = mutation == ContextMutation.Freshen
                ? _conversationStore.Save(target.WorkspaceFolder, expected)
                : _conversationStore.ClearWorkstream(target.WorkspaceFolder, target.WorkstreamId, prepared,
                    expected.ContextBoundaryId, expected.ContextBoundaryOriginAt);
            EnsureSessionStateCommitted(expected, saved);
            if (live) {
                ApplySavedConversationStateIfCurrent(version, saved);
                _currentSessionId = saved.SessionId;
                if (mutation == ContextMutation.Clear) {
                    _promptHistory.Clear();
                    ResetHistoryNavigation();
                }
            }
            return saved;
        }
    }

    internal static int FindContextBoundaryTurnIndex(WorkspaceConversationState state) {
        if (state.WorkstreamStableId is not { } id || state.ContextBoundaryOriginAt is not { } origin ||
            state.ContextBoundaryId is not { } boundary)
            return -1;
        for (var i = state.Turns.Count - 1; i >= 0; i--)
            if (ShouldIncrementCompletedCoordinatorTurnCount(state.Turns[i]) &&
                BuildDeterministicBoundaryAnchorId(id, state.Turns[i], origin) == boundary)
                return i;
        return -1;
    }

    internal SessionSelectionResult TryResumeSession(string sessionIdPrefix) {
        if (string.IsNullOrWhiteSpace(sessionIdPrefix))
            return SessionSelectionResult.Failure("Specify a session id or prefix to resume.");

        var normalizedPrefix = sessionIdPrefix.Trim();
        var matches = GetKnownSessionIds()
            .Where(candidate => candidate.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (matches.Length == 0)
            return SessionSelectionResult.Failure($"No remembered session matches `{normalizedPrefix}`.");

        if (matches.Length > 1) {
            return SessionSelectionResult.Failure(
                $"Session prefix `{normalizedPrefix}` is ambiguous: {string.Join(", ", matches.Select(AbbreviateSessionId))}");
        }

        SetCurrentSessionId(matches[0]);
        PersistSessionPointer();
        return SessionSelectionResult.Success(matches[0]);
    }

    internal async Task RenderConversationHistoryAsync(
        TranscriptThreadState thread,
        IReadOnlyList<TranscriptTurnRecord> turns,
        long dataLoadMs = 0,
        Func<bool>? isMaterializationCurrent = null) {
        // T1 → T2: insert all turns into the FlowDocument.
        //
        // Previous implementation: one await _dispatcher.InvokeAsync(..., Background) per turn.
        // Background priority (level 4) yields to Input (5), Loaded (6), Render (7), DataBind (8),
        // Normal (9) — so every turn render waited for a full layout/render pass, meaning
        // ~one-frame delay per turn × N turns (e.g. 142 turns × ~50 ms = ~7 s).
        //
        // Current implementation: batch all turns into a SINGLE InvokeAsync at Send priority,
        // wrapped in FlowDocument.BeginChange()/EndChange(). BeginChange defers all TextChanged
        // notifications so WPF does not attempt to layout the document after every Blocks.Add
        // call — instead it fires exactly one layout pass when EndChange() is called.
        // This collapses N=142 layout invalidations into one and eliminates 141 dispatcher
        // round-trips.  Send priority (highest) ensures the transcript appears before any
        // panel initialization work queued at lower priorities.
        var uiSw = Stopwatch.StartNew();
        var beginBulkMs   = 0L;
        var turnLoopMs    = 0L;
        var endBulkMs     = 0L;
        var dispatchWaitMs = 0L;
        // queuedAt is read inside the lambda to isolate dispatcher queue-wait time
        // from actual render time — useful for diagnosing future stacking regressions.
        var queuedAt = Stopwatch.StartNew();
        await _dispatcher.InvokeAsync(() => {
            var isStale = isMaterializationCurrent?.Invoke() == false;
            if (_isClosing() || isStale) {
                SquadDashTrace.Write(TraceCategory.Performance,
                    $"RENDER_HISTORY_SKIPPED thread={thread.ThreadId} closing={_isClosing()} stale={isStale}");
                return;
            }
            dispatchWaitMs = queuedAt.ElapsedMilliseconds;
            SquadDashTrace.Write(TraceCategory.Performance, $"DISPATCH_WAIT: {dispatchWaitMs}ms turns={turns.Count}");
            var phaseSw = Stopwatch.StartNew();
            _beginBulkDocumentLoad(thread);
            beginBulkMs = phaseSw.ElapsedMilliseconds;
            phaseSw.Restart();
            var lastInteractiveTurnIndex = FindLastInteractiveTurnIndex(turns);
            if (lastInteractiveTurnIndex >= 0 && lastInteractiveTurnIndex != turns.Count - 1)
            {
                SquadDashTrace.Write(
                    TraceCategory.UI,
                    $"RenderConversationHistory: last interactive turn index={lastInteractiveTurnIndex} totalTurns={turns.Count}; tail is session boundary or non-interactive.");
            }
            try {
                for (var i = 0; i < turns.Count; i++) {
                    if (_isClosing()) return;
                    _renderPersistedTurn(thread, turns[i], i == lastInteractiveTurnIndex);
                }
            } finally {
                turnLoopMs = phaseSw.ElapsedMilliseconds;
                phaseSw.Restart();
                _endBulkDocumentLoad(thread);
                endBulkMs = phaseSw.ElapsedMilliseconds;
            }
        }, System.Windows.Threading.DispatcherPriority.Send);
        uiSw.Stop();

        var uiMs    = uiSw.ElapsedMilliseconds;
        var totalMs = dataLoadMs + uiMs;
        SquadDashTrace.Write("PERF", $"LOAD DATA:  turns={turns.Count} data={dataLoadMs}ms");
        SquadDashTrace.Write("PERF", $"LOAD UI:    turns={turns.Count} ui={uiMs}ms");
        SquadDashTrace.Write("PERF", $"LOAD COMPLETE: data={dataLoadMs}ms ui={uiMs}ms total={totalMs}ms turns={turns.Count}");
        SquadDashTrace.Write(TraceCategory.Performance, $"DISPATCH_WAIT: {dispatchWaitMs}ms turns={turns.Count}");
        SquadDashTrace.Write(TraceCategory.Performance, $"BULK_BEGIN: {beginBulkMs}ms");
        SquadDashTrace.Write(TraceCategory.Performance, $"TURN_RENDER: turns={turns.Count} {turnLoopMs}ms");
        SquadDashTrace.Write(TraceCategory.Performance, $"LAYOUT_PASS: {endBulkMs}ms");

        thread.CurrentTurn = null;
        // Dispatch the post-load scroll fire-and-forget at ContextIdle so WPF's layout
        // and render pipeline (queued by EndChange) can drain at higher priorities first.
        // We do NOT await this — the FlowDocument content is already rendered; the scroll
        // to bottom is cosmetic and must not block the startup/load completion path.
        if (ReferenceEquals(_selectedThread() ?? _coordinatorThread(), thread))
        {
            var scrollStart = Stopwatch.GetTimestamp();
            _ = _dispatcher.InvokeAsync(() =>
            {
                var scrollMs = (long)((Stopwatch.GetTimestamp() - scrollStart) * 1000.0 / Stopwatch.Frequency);
                SquadDashTrace.Write(TraceCategory.Performance, $"SCROLL_SETTLE: {scrollMs}ms (queue wait before scroll)");
                _scrollOutputToEnd(thread);
            }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        }

        if (ReferenceEquals(thread, _coordinatorThread()))
            _maybePublishRoutingIssue("history-restored");
    }

    internal void RenderConversationHistory(IReadOnlyList<TranscriptTurnRecord> turns) {
        var coordinatorThread = _coordinatorThread();
        _beginBulkDocumentLoad(coordinatorThread);
        try {
            var lastInteractiveTurnIndex = FindLastInteractiveTurnIndex(turns);
            for (var i = 0; i < turns.Count; i++)
                _renderPersistedTurn(coordinatorThread, turns[i], i == lastInteractiveTurnIndex);
        } finally {
            _endBulkDocumentLoad(coordinatorThread);
        }
        _setCurrentTurnNull();
        _scrollOutputToEnd(coordinatorThread);
    }

    internal static int FindLastInteractiveTurnIndex(IReadOnlyList<TranscriptTurnRecord> turns) {
        for (var i = turns.Count - 1; i >= 0; i--) {
            if (!turns[i].IsSessionBoundary)
                return i;
        }

        return -1;
    }

    // ── Save operations ─────────────────────────────────────────────────────────

    internal void SaveCurrentTurnToConversation(DateTimeOffset completedAt, string reason = "current-turn",
        bool? completedProviderTurn = null) {
        var currentTurn = _getCurrentTurn();
        if (_getWorkspace() is null || currentTurn is null) {
            SquadDashTrace.Write(
                "Persistence",
                $"SaveCurrentTurnToConversation: no-op reason={reason} workspace={_getWorkspace() is not null} currentTurn={BuildCurrentTurnTrace(currentTurn)}");
            return;
        }

        SquadDashTrace.Write(
            "Persistence",
            $"SaveCurrentTurnToConversation: saving reason={reason} {BuildCurrentTurnTrace(currentTurn)}");
        SaveTranscriptTurnToConversation(currentTurn, completedAt, reason, completedProviderTurn);
    }

    internal void SaveTranscriptTurnToConversation(TranscriptTurnView turn, DateTimeOffset completedAt, string reason = "turn",
        bool? completedProviderTurn = null) {
        if (_getWorkspace() is null)
            return;

        var state = AccountCompletedCoordinatorTurn(turn, completedProviderTurn == true && reason != "local-command-execute");
        if (turn.SuppressTranscript) {
            if (!ReferenceEquals(state, _conversationState))
                PersistConversationStateInBackground(state, $"CoordinatorCompletion:{reason}",
                    includeCurrentCoordinatorTurn: false);
            return;
        }

        var turnRecord = BuildTranscriptTurnRecordPreservingAgentReports(
            turn,
            completedAt,
            _conversationState.Turns);
        turnRecord = turnRecord with {
            CountsTowardsContextPressure = turnRecord.CountsTowardsContextPressure == true ||
                (turn.OwnerThread.Kind == TranscriptThreadKind.Coordinator &&
                 reason != "local-command-execute" && completedProviderTurn == true)
        };
        var turns = _conversationState.Turns.ToList();
        var replacementIndex = FindReplacementIndex(turns, turnRecord, turn.PersistedRecord);
        if (replacementIndex >= 0)
            turns[replacementIndex] = turnRecord;
        else
            turns.Add(turnRecord);
        if (turn.OwnerThread.Kind == TranscriptThreadKind.Coordinator)
            _coordinatorMaterialization.AdoptLiveTurn(turnRecord, turn);
        else
            turn.PersistedRecord = turnRecord;
        SquadDashTrace.Write(
            "Persistence",
            $"SaveTranscriptTurnToConversation: reason={reason} beforeTurns={_conversationState.Turns.Count} afterTurns={turns.Count} " +
            $"promptChars={CountChars(turn.Prompt)} responseChars={CountChars(turn.ResponseTextBuilder.ToString())} started={turn.StartedAt:O}");

        // Save prompt history immediately to PromptHistoryStore to ensure persistence
        // even if background conversation state persistence doesn't complete.
        var promptHistoryArray = _promptHistory.Select(e => e.Text).ToArray();
        _promptHistoryStore.Save(promptHistoryArray);

        PersistConversationStateInBackground(state with {
            SessionId = _currentSessionId,
            SessionUpdatedAt = _currentSessionId is null
                ? _conversationState.SessionUpdatedAt
                : DateTimeOffset.UtcNow,
            PromptDraft = _getPromptText(),
            PromptHistory = promptHistoryArray,
            Turns = turns,
            Threads = BuildPersistedAgentThreadRecords(includeCurrentTurns: false)
        }, $"SaveTranscriptTurnToConversation:{reason}",
            includeCurrentCoordinatorTurn: !ReferenceEquals(_getCurrentTurn(), turn));
    }

    private WorkspaceConversationState AccountCompletedCoordinatorTurn(TranscriptTurnView turn, bool completedProviderTurn) {
        var state = _conversationState;
        if (!completedProviderTurn || turn.OwnerThread.Kind != TranscriptThreadKind.Coordinator ||
            (state.ContextBoundaryOriginAt is { } origin && turn.StartedAt < origin) ||
            state.CompletedCoordinatorTurnIds?.Contains(turn.CompletionId) == true)
            return state;

        // Completion receipts contain no transcript content and survive transcript retention.
        return state with {
            CompletedCoordinatorTurnCount = (state.CompletedCoordinatorTurnCount ?? 0) + 1,
            CompletedCoordinatorTurnIds = [.. state.CompletedCoordinatorTurnIds ?? [], turn.CompletionId]
        };
    }

    internal void SaveAgentThreadToConversation(TranscriptThreadState thread, DateTimeOffset completedAt) {
        if (_getWorkspace() is null || thread.CurrentTurn is null)
            return;

        var turnRecord = BuildTranscriptTurnRecordPreservingAgentReports(
            thread.CurrentTurn,
            completedAt,
            thread.SavedTurns);
        var replacementIndex = FindReplacementIndex(thread.SavedTurns, turnRecord, thread.CurrentTurn.PersistedRecord);
        if (replacementIndex >= 0)
            thread.SavedTurns[replacementIndex] = turnRecord;
        else
            thread.SavedTurns.Add(turnRecord);
        thread.CurrentTurn.PersistedRecord = turnRecord;

        PersistConversationState(_conversationState with {
            SessionId = _currentSessionId,
            SessionUpdatedAt = _currentSessionId is null
                ? _conversationState.SessionUpdatedAt
                : DateTimeOffset.UtcNow,
            PromptDraft = _getPromptText(),
            PromptHistory = _promptHistory.Select(e => e.Text).ToArray(),
            Threads = BuildPersistedAgentThreadRecords(includeCurrentTurns: false)
        }, $"SaveAgentThreadToConversation:{thread.ThreadId}");
    }

    internal void PersistAgentThreadSnapshot(TranscriptThreadState thread) {
        if (_getWorkspace() is null || !AgentThreadRegistry.HasPersistableThreadContent(thread))
            return;

        CancelScheduledAgentThreadSnapshotPersist();
        PersistConversationStateInBackground(_conversationState with {
            SessionId = _currentSessionId,
            SessionUpdatedAt = _currentSessionId is null
                ? _conversationState.SessionUpdatedAt
                : DateTimeOffset.UtcNow,
            PromptDraft = _getPromptText(),
            PromptHistory = _promptHistory.Select(e => e.Text).ToArray(),
            Threads = BuildPersistedAgentThreadRecords(includeCurrentTurns: true)
        }, $"PersistAgentThreadSnapshot:{thread.ThreadId}");
    }

    /// <summary>
    /// Persists a live transcript mutation against the exact turn object that received it.
    /// The turn may have finalized while an asynchronous operation was awaiting an external
    /// acknowledgement, so this deliberately does not rely only on <c>CurrentTurn</c>.
    /// </summary>
    internal void PersistTranscriptTurnSnapshot(
        TranscriptThreadState thread,
        TranscriptTurnView turn,
        string reason) {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(turn);
        if (_getWorkspace() is null || turn.SuppressTranscript)
            return;
        if (!ReferenceEquals(turn.OwnerThread, thread))
            throw new InvalidOperationException("The transcript turn does not belong to the target thread.");

        var state = _conversationState;
        if (thread.Kind == TranscriptThreadKind.Coordinator && !ReferenceEquals(_getCurrentTurn(), turn)) {
            var existingIndex = FindReplacementIndex(
                state.Turns,
                BuildTranscriptTurnRecord(turn, completedAt: null),
                turn.PersistedRecord);
            var existing = existingIndex >= 0 ? state.Turns[existingIndex] : null;
            var snapshot = BuildTranscriptTurnRecordPreservingAgentReports(
                turn,
                existing?.CompletedAt ?? DateTimeOffset.UtcNow,
                state.Turns);
            // A finalized record is authoritative for response/tool content. Merge only the
            // late host-owned notices so an ack race cannot regress already-saved output.
            var record = existing is null
                ? snapshot
                : existing with { HostNotices = snapshot.HostNotices };
            var turns = state.Turns.ToList();
            if (existingIndex >= 0)
                turns[existingIndex] = record;
            else
                turns.Add(record);
            turn.PersistedRecord = record;
            state = state with { Turns = turns };
        }
        else if (thread.Kind == TranscriptThreadKind.Agent && !ReferenceEquals(thread.CurrentTurn, turn)) {
            var existingIndex = FindReplacementIndex(
                thread.SavedTurns,
                BuildTranscriptTurnRecord(turn, completedAt: null),
                turn.PersistedRecord);
            var existing = existingIndex >= 0 ? thread.SavedTurns[existingIndex] : null;
            var snapshot = BuildTranscriptTurnRecordPreservingAgentReports(
                turn,
                existing?.CompletedAt ?? DateTimeOffset.UtcNow,
                thread.SavedTurns);
            var record = existing is null
                ? snapshot
                : existing with { HostNotices = snapshot.HostNotices };
            if (existingIndex >= 0)
                thread.SavedTurns[existingIndex] = record;
            else
                thread.SavedTurns.Add(record);
            turn.PersistedRecord = record;
        }

        CancelScheduledAgentThreadSnapshotPersist();
        PersistConversationStateInBackground(state with {
            SessionId = _currentSessionId,
            SessionUpdatedAt = _currentSessionId is null
                ? state.SessionUpdatedAt
                : DateTimeOffset.UtcNow,
            PromptDraft = _getPromptText(),
            PromptHistory = _promptHistory.Select(entry => entry.Text).ToArray(),
            Threads = BuildPersistedAgentThreadRecords(includeCurrentTurns: true)
        }, $"PersistTranscriptTurnSnapshot:{thread.Kind}:{thread.ThreadId}:" +
           $"{turn.CompletionId:D}:{turn.StartedAt.UtcTicks}:{reason}");
    }

    internal void SchedulePersistAgentThreadSnapshot(TranscriptThreadState thread) {
        if (_getWorkspace() is null || !AgentThreadRegistry.HasPersistableThreadContent(thread))
            return;

        _hasPendingAgentThreadSnapshotPersist = true;
        _pendingAgentThreadSnapshotIds.Add(thread.ThreadId);
        _agentThreadSnapshotPersistTimer.Stop();
        _agentThreadSnapshotPersistTimer.Start();
    }

    internal void PersistConversationState(WorkspaceConversationState state, string reason = "unspecified") {
        // Always use the background queue — never block the UI thread with synchronous file I/O.
        // EmergencySave() calls SaveConversationStateSerially() directly for shutdown safety.
        PersistConversationStateInBackground(state, reason);
    }

    internal void AppendDurableCoordinatorHostNotice(string text)
    {
        if (_getWorkspace() is null || string.IsNullOrWhiteSpace(text))
            return;

        var turns = _conversationState.Turns.ToList();
        var targetIndex = FindLastInteractiveTurnIndex(turns);
        var occurredAt = DateTimeOffset.UtcNow;
        if (targetIndex < 0)
        {
            turns.Add(new TranscriptTurnRecord(
                occurredAt,
                occurredAt,
                "SquadDash plan validation",
                string.Empty,
                string.Empty,
                true,
                Array.Empty<TranscriptToolRecord>(),
                HostNotices: [new TranscriptHostNoticeRecord(text.Trim(), 1, occurredAt)])
            {
                IsSystemInjected = true,
            });
        }
        else
        {
            var turn = turns[targetIndex];
            var nextSequence = turn.GetThoughts().Select(item => item.Sequence ?? 0)
                .Concat(turn.Tools.Select(item => item.ThinkingBlockSequence ?? 0))
                .Concat(turn.GetResponseSegments().Select(item => item.Sequence ?? 0))
                .Concat(turn.GetCommentarySegments().Select(item => item.Sequence ?? 0))
                .Concat(turn.GetHostNotices().Select(item => item.Sequence ?? 0))
                .DefaultIfEmpty(0)
                .Max() + 1;
            turns[targetIndex] = turn with
            {
                HostNotices = turn.GetHostNotices()
                    .Append(new TranscriptHostNoticeRecord(text.Trim(), nextSequence, occurredAt))
                    .ToArray(),
            };
        }

        PersistConversationState(_conversationState with { Turns = turns },
            "AppendDurableCoordinatorHostNotice");
    }

    internal bool SupersedeLatestPlanStagingFailure(
        string groupId,
        bool includeLegacy = true)
    {
        var reconciliation = PlanProposalTranscriptPolicy.SupersedeLatestStagingFailure(
            _conversationState.Turns,
            groupId,
            includeLegacy);
        if (!reconciliation.RemovedFailure)
            return false;

        PersistConversationState(
            _conversationState with { Turns = reconciliation.Turns },
            "SupersedeLatestPlanStagingFailure");
        return true;
    }

    /// <summary>Marks the latest saved coordinator turn as new-project onboarding.</summary>
    internal void TagLastTurnAsNewProjectOnboarding()
    {
        if (_getWorkspace() is null)
            return;

        var turns = _conversationState.Turns;
        if (turns.Count == 0)
            return;

        var lastTurn = turns[^1];
        var newTurns = turns.ToList();
        newTurns[^1] = lastTurn with { IsNewProjectOnboarding = true };

        PersistConversationState(_conversationState with {
            Turns = newTurns
        }, "TagLastTurnAsNewProjectOnboarding");
    }

    /// <summary>
    /// Replaces the newest completed coordinator response that exactly matches one of the
    /// supplied operational status messages. Raw protocol payloads are deliberately dropped
    /// from the replacement segment; the durable diagnostic stores remain authoritative.
    /// </summary>
    internal bool ReplaceLatestCoordinatorResponse(
        IReadOnlyCollection<string> expectedResponses,
        string replacement)
    {
        if (_getWorkspace() is null || expectedResponses.Count == 0 || string.IsNullOrWhiteSpace(replacement))
            return false;

        var expected = new HashSet<string>(
            expectedResponses.Select(value => value.Trim()),
            StringComparer.Ordinal);
        var turns = _conversationState.Turns.ToList();
        var targetIndex = -1;
        for (var index = turns.Count - 1; index >= 0; index--)
        {
            if (expected.Contains((turns[index].ResponseText ?? string.Empty).Trim()))
            {
                targetIndex = index;
                break;
            }
        }
        if (targetIndex < 0)
            return false;

        var original = turns[targetIndex];
        var replacementSegment = new TranscriptResponseSegmentRecord(replacement.Trim())
        {
            Sequence = original.GetResponseSegments().LastOrDefault()?.Sequence,
        };
        var updated = original with
        {
            ResponseText = replacement.Trim(),
            ResponseSegments = [replacementSegment],
        };
        turns[targetIndex] = updated;

        _coordinatorMaterialization.UpdateRecord(original, updated);

        PersistConversationState(_conversationState with { Turns = turns },
            "ReplaceLatestCoordinatorResponse");
        return true;
    }

    internal bool TryResolveAgentReportTarget(string? toolCallId, out AgentReportTarget target) {
        target = null!;
        if (_getWorkspace() is null || string.IsNullOrWhiteSpace(toolCallId))
            return false;

        var normalizedToolCallId = toolCallId.Trim();
        var currentTurn = _getCurrentTurn();
        if (currentTurn is not null && currentTurn.ToolEntries.Any(entry =>
                string.Equals(entry.ToolCallId, normalizedToolCallId, StringComparison.OrdinalIgnoreCase))) {
            target = new AgentReportTarget(
                BuildTranscriptTurnRecord(currentTurn, completedAt: null),
                currentTurn,
                normalizedToolCallId);
            return true;
        }

        for (var index = _conversationState.Turns.Count - 1; index >= 0; index--) {
            var turn = _conversationState.Turns[index];
            if (turn.IsSessionBoundary || !turn.Tools.Any(tool =>
                    string.Equals(tool.ToolCallId, normalizedToolCallId, StringComparison.OrdinalIgnoreCase)))
                continue;

            target = new AgentReportTarget(turn, LiveView: null, normalizedToolCallId);
            return true;
        }

        return false;
    }

    internal bool HasPersistedAgentReport(
        TranscriptThreadState thread,
        IReadOnlySet<string> legacyLabels) {
        foreach (var turn in _conversationState.Turns) {
            if (turn.AgentReports is not { Count: > 0 })
                continue;

            foreach (var report in turn.AgentReports) {
                // Modern identity remains authoritative even if the optional Markdown
                // file is unavailable; the persisted Transcript link is still useful,
                // and recovery must not create a duplicate marker/file.
                if (!string.IsNullOrWhiteSpace(report.ThreadId) &&
                    string.Equals(report.ThreadId, thread.ThreadId, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrWhiteSpace(report.ToolCallId) &&
                    !string.IsNullOrWhiteSpace(thread.ToolCallId) &&
                    string.Equals(report.ToolCallId, thread.ToolCallId, StringComparison.OrdinalIgnoreCase))
                    return true;

                // Legacy records have no stable identity. Require both the historical
                // label match and an existing report file to avoid false ownership.
                if (File.Exists(report.ReportPath) &&
                    string.IsNullOrWhiteSpace(report.ThreadId) &&
                    string.IsNullOrWhiteSpace(report.ToolCallId) &&
                    legacyLabels.Contains(report.AgentLabel) &&
                    (string.IsNullOrWhiteSpace(thread.ToolCallId) ||
                     turn.Tools.Any(tool => string.Equals(
                         tool.ToolCallId,
                         thread.ToolCallId,
                         StringComparison.OrdinalIgnoreCase))))
                    return true;
            }
        }

        return false;
    }

    internal bool AppendAgentReportToTarget(
        AgentReportTarget target,
        AgentReportInfo report,
        out AgentReportInfo attachedReport) {
        attachedReport = report;
        if (_getWorkspace() is null)
            return false;

        var currentTurn = _getCurrentTurn();
        if (target.LiveView is not null && ReferenceEquals(target.LiveView, currentTurn) &&
            IsSameTranscriptTurn(target.Turn, target.LiveView) &&
            target.LiveView.ToolEntries.Any(entry =>
                string.Equals(entry.ToolCallId, target.ToolCallId, StringComparison.OrdinalIgnoreCase))) {
            attachedReport = report with {
                Sequence = report.Sequence ?? currentTurn!.NextNarrativeSequence++,
                OccurredAt = report.OccurredAt?.ToUniversalTime(),
            };
            AddAgentReportToTurnView(currentTurn!, attachedReport);
            PersistConversationState(_conversationState, "AppendAgentReportToOwningCurrentTurn");
            return true;
        }

        var turns = _conversationState.Turns.ToList();
        var targetIndex = turns.FindLastIndex(candidate =>
            TranscriptTurnIdentity.AreSame(candidate, target.Turn) &&
            candidate.Tools.Any(tool =>
                string.Equals(tool.ToolCallId, target.ToolCallId, StringComparison.OrdinalIgnoreCase)));
        if (targetIndex < 0)
            return false;

        var targetTurn = turns[targetIndex];
        attachedReport = report with {
            Sequence = report.Sequence ?? NextNarrativeSequence(targetTurn),
            OccurredAt = report.OccurredAt?.ToUniversalTime(),
        };
        var updated = AddAgentReportToTurnRecord(targetTurn, attachedReport);
        turns[targetIndex] = updated;
        _coordinatorMaterialization.UpdateRecord(targetTurn, updated);
        PersistConversationState(
            _conversationState with { Turns = turns },
            "AppendAgentReportToOwningPersistedTurn");
        return true;
    }

    private static int NextNarrativeSequence(TranscriptTurnRecord turn) =>
        turn.GetThoughts().Select(entry => entry.Sequence ?? 0)
            .Concat(turn.Tools.Select(entry => entry.ThinkingBlockSequence ?? 0))
            .Concat(turn.GetResponseSegments().Select(entry => entry.Sequence ?? 0))
            .Concat(turn.GetCommentarySegments().Select(entry => entry.Sequence ?? 0))
            .Concat(turn.GetHostNotices().Select(entry => entry.Sequence ?? 0))
            .Concat((turn.AgentReports ?? []).Select(entry => entry.Sequence ?? 0))
            .DefaultIfEmpty(0)
            .Max() + 1;

    internal void SaveWorkspaceInputState() {
        if (_getWorkspace() is null)
            return;

        PersistConversationState(_conversationState with {
            SessionId = _currentSessionId,
            PromptDraft = _getPromptText(),
            PromptHistory = _promptHistory.Select(e => e.Text).ToArray(),
            Threads = BuildPersistedAgentThreadRecords(includeCurrentTurns: false)
        }, "SaveWorkspaceInputState");
    }

    /// <summary>
    /// Seals the current workspace state before the window changes its workspace pointer.
    /// This deliberately performs the final write synchronously: a background save for the
    /// next workspace must never supersede the old workspace's queue snapshot.
    /// </summary>
    internal bool TrySaveWorkspaceStateForTransition(string reason) {
        var workspace = _getWorkspace();
        if (workspace is null)
            return true;

        try {
            var (caretIndex, selectionStart, selectionLength) = _getPromptCaretState();
            var state = IncludeCurrentCoordinatorTurnIfPresent(_conversationState with {
                SessionId = _currentSessionId,
                PromptDraft = _getPromptText(),
                PromptDraftCaretIndex = caretIndex,
                PromptDraftSelectionStart = selectionStart,
                PromptDraftSelectionLength = selectionLength,
                PromptHistory = _promptHistory.Select(entry => entry.Text).ToArray(),
                Threads = BuildPersistedAgentThreadRecords(includeCurrentTurns: true),
            }, $"WorkspaceTransition:{reason}");

            // Registering a newer version makes any older queued snapshot stale. If an
            // older write is already in progress, the store's serialization gate ensures
            // this final snapshot runs after it and wins deterministically.
            var version = RegisterConversationSaveRequest();
            _conversationState = state;
            var savedState = SaveConversationStateSerially(
                workspace.FolderPath,
                state,
                version,
                skipIfStale: false);
            ApplySavedConversationStateIfCurrent(version, savedState);
            SquadDashTrace.Write(
                "Persistence",
                $"Workspace transition state sealed reason={reason} workspace={workspace.FolderPath} queueCount={state.QueuedPromptEntries?.Count ?? 0}.");
            return true;
        }
        catch (Exception ex) {
            SquadDashTrace.Write(
                "Persistence",
                $"Workspace transition state save failed reason={reason} workspace={workspace.FolderPath}: {ex}");
            return false;
        }
    }

    internal void CaptureWorkspaceInputState() {
        var workspace = _getWorkspace();
        if (workspace is null)
            return;

        try {
            var (caretIndex, selectionStart, selectionLength) = _getPromptCaretState();
            _pendingConversationSave = (
                workspace.FolderPath,
                IncludeCurrentCoordinatorTurnIfPresent(_conversationState with {
                    SessionId          = _currentSessionId,
                    PromptDraft        = _getPromptText(),
                    PromptDraftCaretIndex    = caretIndex,
                    PromptDraftSelectionStart  = selectionStart,
                    PromptDraftSelectionLength = selectionLength,
                    PromptHistory      = _promptHistory.Select(e => e.Text).ToArray(),
                    Threads            = BuildPersistedAgentThreadRecords(includeCurrentTurns: false)
                }, "CaptureWorkspaceInputState"));
        }
        catch {
        }
    }

    internal void EmergencySave(string reason = "shutdown") {
        var workspace = _getWorkspace();
        if (workspace is null)
            return;

        try {
            // Signal any in-flight background save to abort after it acquires the named mutex.
            // This prevents a 5-7 second UI-thread freeze when EmergencySave races with an
            // ongoing background save that is holding _conversationStoreSaveGate.
            var cts = _backgroundSaveCts;
            if (cts is not null) {
                _backgroundSaveCts = null;
                cts.Cancel();
                cts.Dispose();
            }

            var (caretIndex, selectionStart, selectionLength) = _getPromptCaretState();
            SquadDashTrace.Write(
                "Shutdown",
                $"EmergencySave: begin reason={reason} currentTurn={BuildCurrentTurnTrace(_getCurrentTurn())} stateTurns={_conversationState.Turns.Count} stateThreads={_conversationState.GetThreads().Count} {ConversationTraceFingerprint(_conversationState)}");
            var state = IncludeCurrentCoordinatorTurnIfPresent(_conversationState with {
                SessionId          = _currentSessionId,
                PromptDraft        = _getPromptText(),
                PromptDraftCaretIndex    = caretIndex,
                PromptDraftSelectionStart  = selectionStart,
                PromptDraftSelectionLength = selectionLength,
                PromptHistory      = _promptHistory.Select(e => e.Text).ToArray(),
                Threads            = BuildPersistedAgentThreadRecords(includeCurrentTurns: true)
            }, $"EmergencySave:{reason}");

            var version = RegisterConversationSaveRequest();
            _conversationState = state;
            var emergencySaveSw = Stopwatch.StartNew();
            var savedState = SaveConversationStateSerially(workspace.FolderPath, state, version, skipIfStale: false);
            emergencySaveSw.Stop();
            ApplySavedConversationStateIfCurrent(version, savedState);
            SquadDashTrace.Write(
                "Shutdown",
                $"EmergencySave: saved reason={reason} turns={state.Turns.Count} threads={state.GetThreads().Count} {ConversationTraceFingerprint(savedState)} saveMs={emergencySaveSw.ElapsedMilliseconds}ms.");
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Shutdown", $"EmergencySave failed: {ex.Message}");
        }
    }

    private static int CountChars(string? text) => text?.Length ?? 0;

    private WorkspaceConversationState IncludeCurrentCoordinatorTurnIfPresent(WorkspaceConversationState state, string reason) {
        var currentTurn = _getCurrentTurn();
        if (currentTurn is null || currentTurn.SuppressTranscript)
            return state;

        var partialRecord = BuildTranscriptTurnRecordPreservingAgentReports(
            currentTurn,
            completedAt: null,
            existingTurns: state.Turns);
        var turns = state.Turns.ToList();
        var replacementIndex = FindReplacementIndex(turns, partialRecord, currentTurn.PersistedRecord);
        var replaced = replacementIndex >= 0;
        if (replaced)
            turns[replacementIndex] = partialRecord;
        else
            turns.Add(partialRecord);
        currentTurn.PersistedRecord = partialRecord;

        SquadDashTrace.Write(
            "Persistence",
            $"Coordinator current turn folded into save reason={reason} replaced={replaced} beforeTurns={state.Turns.Count} afterTurns={turns.Count} {BuildCurrentTurnTrace(currentTurn)}");

        return state with { Turns = turns };
    }

    private static string BuildCurrentTurnTrace(TranscriptTurnView? turn) {
        if (turn is null)
            return "none";

        return $"started={turn.StartedAt:O} promptChars={CountChars(turn.Prompt)} responseChars={CountChars(turn.ResponseTextBuilder.ToString())} " +
               $"thoughts={turn.ThoughtEntries.Count} responses={turn.ResponseEntries.Count} tools={turn.ToolEntries.Count}";
    }

    private IReadOnlyList<QuickReplyHandoffAgentContext> BuildQuickReplyAgentContexts(
        DateTimeOffset windowStart,
        DateTimeOffset? boundaryOriginAt) =>
        _agentThreadRegistry.ThreadOrder
            .Where(thread => thread.Kind == TranscriptThreadKind.Agent && !thread.IsPlaceholderThread)
            .Select(BuildQuickReplyAgentContext)
            .Where(context =>
                (context.LastActivityAt ?? DateTimeOffset.MinValue) >= windowStart &&
                (boundaryOriginAt is null || (context.LastActivityAt ?? DateTimeOffset.MinValue) >= boundaryOriginAt.Value) &&
                (!string.IsNullOrWhiteSpace(context.UserPrompt) ||
                 !string.IsNullOrWhiteSpace(context.AssistantResponse) ||
                 context.RecentActivity.Count > 0))
            .OrderByDescending(context => context.LastActivityAt ?? DateTimeOffset.MinValue)
            .Take(QuickReplyHandoffAgentContextCount)
            .ToArray();

    private QuickReplyHandoffAgentContext BuildQuickReplyAgentContext(TranscriptThreadState thread) {
        var latestTurn = GetLatestTurnRecord(thread);
        var prompt = latestTurn?.Prompt ?? thread.Prompt;
        var response = latestTurn?.ResponseText ?? thread.LatestResponse ?? thread.LastCoordinatorAnnouncedResponse;
        var label = AgentThreadRegistry.ResolveThreadDisplayName(
            thread.AgentDisplayName,
            thread.AgentName,
            thread.AgentId);

        return new QuickReplyHandoffAgentContext(
            label,
            prompt,
            response,
            thread.RecentActivity,
            AgentThreadRegistry.GetThreadLastActivityAt(thread));
    }

    private TranscriptTurnRecord? GetLatestTurnRecord(TranscriptThreadState thread) {
        if (thread.CurrentTurn is not null)
            return BuildTranscriptTurnRecord(thread.CurrentTurn, DateTimeOffset.UtcNow);

        return thread.SavedTurns
            .OrderByDescending(turn => turn.Timestamp)
            .FirstOrDefault();
    }

    private static QuickReplyHandoffTurnContext BuildQuickReplyTurnContext(
        string threadTitle,
        TranscriptTurnRecord turn,
        bool isSourceTurn) =>
        new(
            threadTitle,
            turn.Prompt,
            turn.ResponseText,
            turn.StartedAt,
            isSourceTurn);

    private static string ResolveQuickReplySourceThreadTitle(TranscriptThreadState thread) =>
        thread.Kind == TranscriptThreadKind.Coordinator
            ? "Coordinator"
            : AgentThreadRegistry.ResolveThreadDisplayName(
                thread.AgentDisplayName,
                thread.AgentName,
                thread.AgentId);

    private static bool IsSameTranscriptTurn(TranscriptTurnRecord left, TranscriptTurnRecord right) =>
        TranscriptTurnIdentity.AreSame(left, right);

    private static bool IsSameTranscriptTurn(TranscriptTurnRecord record, TranscriptTurnView view) =>
        TranscriptTurnIdentity.AreSame(
            record,
            view.CompletionId,
            view.StartedAt,
            view.Prompt);

    private static int FindReplacementIndex(
        IReadOnlyList<TranscriptTurnRecord> turns,
        TranscriptTurnRecord candidate,
        TranscriptTurnRecord? sourceRecord = null)
    {
        if (sourceRecord is not null)
        {
            for (var index = 0; index < turns.Count; index++)
                if (ReferenceEquals(turns[index], sourceRecord))
                    return index;
        }

        if (candidate.MaterializationId is { } materializationId)
        {
            for (var index = 0; index < turns.Count; index++)
                if (turns[index].MaterializationId == materializationId)
                    return index;
        }

        var legacyIndex = -1;
        for (var index = 0; index < turns.Count; index++)
        {
            if (turns[index].MaterializationId is not null ||
                !TranscriptTurnIdentity.AreSameLegacy(turns[index], candidate))
                continue;
            if (legacyIndex >= 0)
                return -1;
            legacyIndex = index;
        }
        return legacyIndex;
    }

    private static void AddAgentReportToTurnView(TranscriptTurnView turn, AgentReportInfo report) {
        if (!ContainsAgentReport(turn.AgentReports, report))
            turn.AgentReports.Add(report);
    }

    private static TranscriptTurnRecord AddAgentReportToTurnRecord(
        TranscriptTurnRecord record,
        AgentReportInfo report) {
        var merged = MergeAgentReportLists(record.AgentReports, [report]);
        return record with {
            AgentReports = merged.Length > 0 ? merged : null
        };
    }

    private TranscriptTurnRecord BuildTranscriptTurnRecordPreservingAgentReports(
        TranscriptTurnView turn,
        DateTimeOffset? completedAt,
        IReadOnlyList<TranscriptTurnRecord> existingTurns) {
        var record = BuildTranscriptTurnRecord(turn, completedAt);
        var existingIndex = FindReplacementIndex(existingTurns, record, turn.PersistedRecord);
        var existingRecord = existingIndex >= 0 ? existingTurns[existingIndex] : null;
        if (existingRecord is not null)
            record = record with {
                CompletedAt = record.CompletedAt ?? existingRecord.CompletedAt,
                CountsTowardsContextPressure = existingRecord.CountsTowardsContextPressure
            };
        if (existingRecord?.AgentReports is not { Count: > 0 })
            return record;

        var merged = MergeAgentReportLists(record.AgentReports, existingRecord.AgentReports);
        return record with {
            AgentReports = merged.Length > 0 ? merged : null
        };
    }

    private static AgentReportInfo[] MergeAgentReportLists(
        IReadOnlyList<AgentReportInfo>? primary,
        IReadOnlyList<AgentReportInfo>? secondary) {
        var merged = new List<AgentReportInfo>();
        AddRange(primary);
        AddRange(secondary);
        return merged.ToArray();

        void AddRange(IReadOnlyList<AgentReportInfo>? reports) {
            if (reports is null)
                return;

            foreach (var report in reports)
                if (!ContainsAgentReport(merged, report))
                    merged.Add(report);
        }
    }

    private static bool ContainsAgentReport(
        IEnumerable<AgentReportInfo> reports,
        AgentReportInfo report) =>
        reports.Any(existing =>
            string.Equals(existing.ReportPath, report.ReportPath, StringComparison.OrdinalIgnoreCase));

    // ── Record builders ─────────────────────────────────────────────────────────

    internal TranscriptTurnRecord BuildTranscriptTurnRecord(
        TranscriptTurnView turn,
        DateTimeOffset? completedAt) {
        var rawResponseText = MainWindow.GetSanitizedTurnResponseText(turn);

        var toolEntries = _getToolEntries();
        var tools = toolEntries.Values
            .Where(entry => ReferenceEquals(entry.Turn, turn))
            .OrderBy(entry => entry.StartedAt)
            .Select(BuildTranscriptToolRecord)
            .ToArray();
        var thoughts = turn.ThoughtEntries
            .Select(BuildTranscriptThoughtRecord)
            .Where(thought => !string.IsNullOrWhiteSpace(thought.Text))
            .ToArray();
        var applicationRoot = _getWorkspace()?.FolderPath;
        var responseSegments = turn.ResponseEntries
            .Select(entry => BuildTranscriptResponseSegmentRecord(entry, applicationRoot))
            .ToArray();
        var commentarySegments = turn.CommentaryEntries
            .Select(entry => new TranscriptCommentaryRecord(
                entry.RawTextBuilder.ToString(),
                entry.Sequence,
                entry.MessageId,
                entry.Speaker))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Text))
            .ToArray();
        var hostNotices = turn.HostNotices
            .Select(notice => new TranscriptHostNoticeRecord(
                notice.Text,
                notice.Sequence,
                notice.OccurredAt.ToUniversalTime()))
            .ToArray();

        return new TranscriptTurnRecord(
            turn.StartedAt.ToUniversalTime(),
            completedAt?.ToUniversalTime(),
            turn.Prompt,
            string.Join(
                Environment.NewLine + Environment.NewLine,
                thoughts.Select(thought => thought.Text).Where(text => !string.IsNullOrWhiteSpace(text))),
            rawResponseText,
            turn.ThinkingBlocks.Count == 0 || turn.ThinkingBlocks.All(block => !block.Expander.IsExpanded),
            tools,
            thoughts,
            responseSegments,
            hostNotices) {
            MaterializationId = turn.CompletionId,
            AgentReports     = turn.AgentReports.Count > 0 ? turn.AgentReports.ToArray() : null,
            CommentarySegments = commentarySegments.Length > 0 ? commentarySegments : null,
            IsSystemInjected = turn.IsSystemInjected,
            CountsTowardsContextPressure = false,
            PlanId           = turn.PlanId,
            PlanWorkItemKind = turn.PlanWorkItemKind,
            PlanWorkItemId   = turn.PlanWorkItemId,
        };
    }

    private static TranscriptThoughtRecord BuildTranscriptThoughtRecord(TranscriptThoughtEntry entry) {
        var placement = entry.Turn.ThinkingBlocks.Any(block => block.Sequence < entry.Sequence)
            ? TranscriptThoughtPlacement.AfterTools
            : TranscriptThoughtPlacement.BeforeTools;
        return new TranscriptThoughtRecord(
            entry.Speaker,
            MainWindow.FormatThinkingText(entry.RawTextBuilder.ToString()),
            placement) {
            Sequence = entry.Sequence
        };
    }

    private static TranscriptToolRecord BuildTranscriptToolRecord(ToolTranscriptEntry entry) {
        var capturedEdits = entry.CapturedEdits ??
            ToolTranscriptFormatter.TryExtractCapturedEdits(
                entry.Descriptor, entry.OutputText, entry.ArgsJson);
        return new TranscriptToolRecord(
            entry.ToolCallId,
            entry.Descriptor,
            entry.ArgsJson,
            entry.StartedAt.ToUniversalTime(),
            entry.FinishedAt?.ToUniversalTime(),
            entry.ProgressText,
            entry.OutputText,
            entry.DetailContent ?? ToolTranscriptFormatter.BuildDetailContent(new ToolTranscriptDetail(
                entry.Descriptor,
                entry.ArgsJson,
                entry.OutputText,
                entry.StartedAt,
                entry.FinishedAt,
                entry.ProgressText,
                entry.IsCompleted,
                entry.Success)),
            entry.IsCompleted,
            entry.Success) {
            ThinkingBlockSequence = entry.ThinkingBlock.Sequence,
            CapturedEdits = capturedEdits.Count > 0 ? capturedEdits : null
        };
    }

    private static TranscriptResponseSegmentRecord BuildTranscriptResponseSegmentRecord(
        TranscriptResponseEntry entry,
        string? applicationRoot) {
        var rawText = entry.RawTextBuilder.ToString();
        var text = entry.Turn.HistoricalResponse?.ExpandResponse(rawText) ??
                   MainWindow.SanitizeResponseText(rawText);
        if (entry.Turn.HistoricalResponse is null && !string.IsNullOrWhiteSpace(applicationRoot))
            text = AgentArtifactBlockExpander.ExpandDisplayArtifacts(text, applicationRoot);
        var protocolJsonBlocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(rawText);

        return new TranscriptResponseSegmentRecord(text) {
            Sequence = entry.Sequence,
            ProtocolJsonBlocks = protocolJsonBlocks.Count > 0 ? protocolJsonBlocks : null
        };
    }

    internal TranscriptThreadRecord BuildTranscriptThreadRecord(TranscriptThreadState thread, bool includeCurrentTurn) {
        var turns = thread.SavedTurns.ToList();

        if (includeCurrentTurn && thread.CurrentTurn is not null) {
            var currentIdentity = BuildTranscriptTurnRecord(thread.CurrentTurn, completedAt: null);
            var matchingIndex = FindReplacementIndex(
                turns,
                currentIdentity,
                thread.CurrentTurn.PersistedRecord);
            var matchingSavedTurn = matchingIndex >= 0 ? turns[matchingIndex] : null;
            var partialTurn = BuildTranscriptTurnRecordPreservingAgentReports(
                thread.CurrentTurn,
                matchingSavedTurn?.CompletedAt,
                turns);
            if (matchingIndex >= 0)
                turns[matchingIndex] = partialTurn;
            else
                turns.Add(partialTurn);
            thread.CurrentTurn.PersistedRecord = partialTurn;
        }

        return new TranscriptThreadRecord(
            thread.ThreadId,
            thread.Title,
            thread.AgentId,
            thread.ToolCallId,
            thread.AgentName,
            thread.AgentDisplayName,
            thread.AgentDescription,
            thread.AgentType,
            thread.AgentCardKey,
            thread.Prompt,
            MainWindow.SanitizeResponseTextOrNull(thread.LatestResponse),
            MainWindow.SanitizeResponseTextOrNull(thread.LastCoordinatorAnnouncedResponse),
            thread.LatestIntent,
            thread.RecentActivity,
            thread.ErrorText,
            thread.StatusText,
            thread.DetailText,
            thread.StartedAt,
            thread.CompletedAt,
            turns,
            thread.OriginAgentDisplayName,
            thread.OriginParentToolCallId,
            thread.WasObservedAsBackgroundTask ? true : null,
            thread.RosterIdentityVerified,
            thread.AssignedPlanTaskId,
            string.IsNullOrEmpty(thread.CompletionFooterProfileAlias) ? null : thread.CompletionFooterProfileAlias,
            thread.PlanId,
            thread.PlanWorkItemKind,
            thread.PlanWorkItemId,
            thread.SuppressCoordinatorPromotion ? true : null,
            thread.InternalPlanProtocolSourceTag);
    }

    internal IReadOnlyList<TranscriptThreadRecord> BuildPersistedAgentThreadRecords(bool includeCurrentTurns) {
        return _agentThreadRegistry.ThreadOrder
            .Where(thread => !thread.IsPlaceholderThread)
            .Select(thread => BuildTranscriptThreadRecord(thread, includeCurrentTurns))
            .Where(record => record.Turns.Count > 0 ||
                             !string.IsNullOrWhiteSpace(record.Prompt) ||
                             !string.IsNullOrWhiteSpace(record.DetailText) ||
                             !string.IsNullOrWhiteSpace(record.LatestResponse))
            .ToArray();
    }

    // ── Prompt history ──────────────────────────────────────────────────────────

    internal void AddPromptToHistory(string prompt, IReadOnlyList<FollowUpAttachment>? attachments = null) {
        const string voiceAnnotation = "\n(some or all of this prompt was dictated by voice)";
        bool isDictated = prompt.EndsWith(voiceAnnotation, StringComparison.Ordinal);
        string cleanText = isDictated ? prompt[..^voiceAnnotation.Length] : prompt;

        var entry = new PromptHistoryEntry(cleanText, attachments ?? Array.Empty<FollowUpAttachment>(), isDictated);
        if (_promptHistory.Count == 0 || _promptHistory[^1].Text != cleanText)
            _promptHistory.Add(entry);
        _conversationState = _conversationState with {
            PromptHistory = _promptHistory.Select(e => e.Text).ToArray()
        };
        
        // Persist prompt history immediately to ensure aborted prompts are preserved,
        // even if background conversation persistence doesn't complete.
        _promptHistoryStore.Save(_promptHistory.Select(e => e.Text).ToArray());
    }

    internal void UpdatePromptDraftState(string promptDraft) {
        _conversationState = _conversationState with {
            PromptDraft = promptDraft
        };
    }

    internal void UpdateQueuedPromptsState(
        IReadOnlyList<PromptQueueItem> items,
        Dictionary<string, List<FollowUpAttachment>>? attachments = null,
        bool queueRightmostHeld = false,
        bool loopQueuedToDequeue = false,
        (string SimResponse, int SimDelaySeconds)? activeDraftSimEntry = null,
        int? activeTabIndex = null,
        int? queueDayCounter = null,
        string? queueCounterDate = null) {
        if (!_queuedPromptsStateHydrated)
        {
            SquadDashTrace.Write(
                "Queue",
                $"UpdateQueuedPromptsState suppressed during hydration: incomingCount={items.Count} held={queueRightmostHeld} activeTabIndex={activeTabIndex?.ToString() ?? "null"} loopQueued={loopQueuedToDequeue}");
            return;
        }

        IReadOnlyList<QueuedPromptEntry>? entries = null;
        if (items.Count > 0)
        {
            entries = items.Select(i => {
                List<FollowUpAttachmentDto>? dtos = null;
                if (attachments is not null &&
                    attachments.TryGetValue(i.Id, out var list) && list.Count > 0)
                {
                    dtos = list
                        .Select(a => new FollowUpAttachmentDto
                        {
                            CommitSha         = a.CommitSha,
                            Description       = a.Description,
                            OriginalPrompt    = a.OriginalPrompt,
                            TranscriptQuote   = a.TranscriptQuote,
                            ContentBlock      = a.ContentBlock,
                            ImagePath         = a.ImagePath,
                            ImageSubmittedAt  = a.ImageSubmittedAt?.ToString("O"),
                            InboxMessageId    = a.InboxMessageId,
                            FileReferencePath = a.FileReferencePath,
                            RequiresRemovalConfirmation = a.RequiresRemovalConfirmation,
                            RemovalWarning = a.RemovalWarning,
                            Notes = a.Notes,
                            TranscriptSource = a.TranscriptSource,
                        })
                        .ToList();
                }
                return new QueuedPromptEntry(
                    i.Text, i.IsDictated, i.IsSystemInjected, dtos, i.IsSimEntry, i.SimResponse,
                    i.SimDelaySeconds, i.QueueNumber, i.SourceTag, i.IsLocked, i.DisplayLabel,
                    i.ReadOnlyDisplayText, i.CaretIndex, i.SelectionStart, i.SelectionLength,
                    i.IsEditing, HoldReason: i.HoldReason, IsHeld: i.IsHeld,
                    TargetPlanId: i.PlanScopeId,
                    TargetWorkstreamStableId: i.TargetWorkstreamStableId,
                    SourceQueueItemId: i.Id, DispatchError: i.DispatchError);
            }).ToArray();
        }
        var previousState = _conversationState;
        var updatedState = _conversationState with {
            QueuedPromptEntries        = entries,
            QueueRightmostHeld         = queueRightmostHeld ? true : null,
            QueueActiveTabIndex        = activeTabIndex,
            QueueDayCounter            = queueDayCounter ?? _conversationState.QueueDayCounter,
            QueueCounterDate           = queueCounterDate ?? _conversationState.QueueCounterDate,
            LoopQueuedToDequeue        = loopQueuedToDequeue ? true : null,
            ActiveDraftSimResponse     = activeDraftSimEntry?.SimResponse,
            ActiveDraftSimDelaySeconds = activeDraftSimEntry?.SimDelaySeconds,
        };

        if (QueuePersistenceStateChanged(previousState, updatedState))
        {
            updatedState = updatedState with { QueueLastChangedAt = DateTimeOffset.UtcNow };
            _conversationState = updatedState;
            SquadDashTrace.Write(
                "Queue",
                $"UpdateQueuedPromptsState: count={entries?.Count ?? 0} changedAt={FormatQueueTimestamp(updatedState.QueueLastChangedAt)} held={queueRightmostHeld} activeTabIndex={activeTabIndex?.ToString() ?? "null"} loopQueued={loopQueuedToDequeue} draftSim={activeDraftSimEntry.HasValue} {ConversationTraceFingerprint(updatedState)} entries={DescribeQueuedEntriesForTrace(entries)}");
            PersistConversationStateInBackground(_conversationState, nameof(UpdateQueuedPromptsState));
        }
        else
        {
            _conversationState = updatedState;
        }
    }

    internal void BeginQueuedPromptsStateHydration() => _queuedPromptsStateHydrated = false;

    internal void CompleteQueuedPromptsStateHydration() => _queuedPromptsStateHydrated = true;

    private static bool QueuePersistenceStateChanged(
        WorkspaceConversationState previous,
        WorkspaceConversationState current) =>
        !QueuedPromptEntriesEqual(previous.QueuedPromptEntries, current.QueuedPromptEntries) ||
        previous.QueueRightmostHeld         != current.QueueRightmostHeld ||
        previous.QueueActiveTabIndex        != current.QueueActiveTabIndex ||
        previous.QueueDayCounter            != current.QueueDayCounter ||
        previous.QueueCounterDate           != current.QueueCounterDate ||
        previous.LoopQueuedToDequeue        != current.LoopQueuedToDequeue ||
        previous.ActiveDraftSimResponse     != current.ActiveDraftSimResponse ||
        previous.ActiveDraftSimDelaySeconds != current.ActiveDraftSimDelaySeconds;

    private static bool QueuedPromptEntriesEqual(
        IReadOnlyList<QueuedPromptEntry>? left,
        IReadOnlyList<QueuedPromptEntry>? right) {
        var leftCount = left?.Count ?? 0;
        var rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
            return false;

        for (var i = 0; i < leftCount; i++)
        {
            var a = left![i];
            var b = right![i];
            if (a.Text             != b.Text ||
                a.IsDictated       != b.IsDictated ||
                a.IsSystemInjected != b.IsSystemInjected ||
                a.IsSimEntry       != b.IsSimEntry ||
                a.SimResponse      != b.SimResponse ||
                a.SimDelaySeconds  != b.SimDelaySeconds ||
                a.QueueNumber      != b.QueueNumber ||
                a.SourceTag        != b.SourceTag ||
                a.IsLocked         != b.IsLocked ||
                a.DisplayLabel     != b.DisplayLabel ||
                a.ReadOnlyDisplayText != b.ReadOnlyDisplayText ||
                a.CaretIndex       != b.CaretIndex ||
                a.SelectionStart   != b.SelectionStart ||
                a.SelectionLength  != b.SelectionLength ||
                a.HoldReason       != b.HoldReason ||
                a.IsHeld           != b.IsHeld ||
                a.TargetPlanId     != b.TargetPlanId ||
                a.TargetWorkstreamStableId != b.TargetWorkstreamStableId ||
                a.SourceQueueItemId != b.SourceQueueItemId ||
                a.DispatchError != b.DispatchError ||
                !FollowUpAttachmentDtosEqual(a.Attachments, b.Attachments))
                return false;
        }

        return true;
    }

    private static bool FollowUpAttachmentDtosEqual(
        IReadOnlyList<FollowUpAttachmentDto>? left,
        IReadOnlyList<FollowUpAttachmentDto>? right) {
        var leftCount = left?.Count ?? 0;
        var rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
            return false;

        for (var i = 0; i < leftCount; i++)
        {
            var a = left![i];
            var b = right![i];
            if (a.CommitSha        != b.CommitSha ||
                a.Description      != b.Description ||
                a.OriginalPrompt   != b.OriginalPrompt ||
                a.TranscriptQuote  != b.TranscriptQuote ||
                a.ContentBlock     != b.ContentBlock ||
                a.Notes            != b.Notes ||
                a.ImagePath        != b.ImagePath ||
                a.ImageSubmittedAt != b.ImageSubmittedAt ||
                !Equals(a.TranscriptSource, b.TranscriptSource))
                return false;
        }

        return true;
    }

    private static string DescribeQueuedEntriesForTrace(IReadOnlyList<QueuedPromptEntry>? entries) {
        if (entries is null || entries.Count == 0)
            return "[]";

        return "[" + string.Join(", ", entries.Select((entry, index) =>
            $"#{index + 1}:chars={entry.Text.Length}:hash={PromptTraceMetrics.StableTextHash(entry.Text)}:dictated={entry.IsDictated}:system={entry.IsSystemInjected}")) + "]";
    }

    private static string FormatQueueTimestamp(DateTimeOffset? timestamp) =>
        timestamp?.ToUniversalTime().ToString("O") ?? "null";

    private static string ConversationTraceFingerprint(WorkspaceConversationState state) =>
        $"ws={PromptTraceMetrics.CompactId(state.WorkstreamStableId)} draftHash={PromptTraceMetrics.DraftHash(state.PromptDraft)}";

    internal void UpdateLoopSettingsState(LoopMode mode, bool continuousContext) {
        _conversationState = _conversationState with {
            LoopMode              = mode,
            LoopContinuousContext = continuousContext,
        };
    }

    internal void UpdateActiveLoopExecutionState(ActiveLoopExecutionState? execution) {
        var normalized = ActiveLoopExecutionState.Normalize(execution);
        if (normalized is not null && normalized.WorkstreamStableId is null)
            normalized = normalized with { WorkstreamStableId = _conversationState.WorkstreamStableId };
        if (Equals(_conversationState.ActiveLoopExecution, normalized) &&
            string.Equals(
                _conversationState.ActiveExecutingPlanGroupId,
                normalized?.DecomposeGroupId,
                StringComparison.Ordinal))
            return;

        _conversationState = _conversationState with {
            ActiveLoopExecution = normalized,
            // Keep the legacy field synchronized so an older build can still resume a plan
            // through the dedicated execution path rather than a generic loop.
            ActiveExecutingPlanGroupId = normalized?.DecomposeGroupId,
        };
        PersistConversationStateInBackground(
            _conversationState,
            nameof(UpdateActiveLoopExecutionState));
    }

    internal void UpdatePendingManualLoopResumeState(ActiveLoopExecutionState? execution) {
        var normalized = ActiveLoopExecutionState.Normalize(execution);
        if (Equals(_conversationState.PendingManualLoopResume, normalized))
            return;

        _conversationState = _conversationState with {
            PendingManualLoopResume = normalized,
        };
        PersistConversationStateInBackground(
            _conversationState,
            nameof(UpdatePendingManualLoopResumeState));
    }

    internal void UpdatePendingPlanContinuationState(PendingPlanContinuationState? continuation)
    {
        var normalized = PendingPlanContinuationState.Normalize(continuation);
        if (Equals(_conversationState.PendingPlanContinuation, normalized))
            return;

        _conversationState = _conversationState with
        {
            PendingPlanContinuation = normalized,
        };
        PersistConversationStateInBackground(
            _conversationState,
            nameof(UpdatePendingPlanContinuationState));
    }

    internal void NavigateHistory(int direction) {
        var result = PromptHistoryNavigator.Navigate(
            _promptHistory,
            _historyIndex,
            _historyDraft,
            _historyDraftAttachments,
            _getPromptText(),
            _getDraftAttachments(),
            direction);

        if (!result.Changed)
            return;

        _historyDraft = result.HistoryDraft;
        _historyDraftAttachments = result.HistoryDraftAttachments;
        _historyIndex = result.HistoryIndex;
        ApplyPromptText(result.Text);
        _applyDraftAttachments(result.Attachments ?? Array.Empty<FollowUpAttachment>());
        _setPromptIsDictated?.Invoke(result.IsDictated);
    }

    internal void ResetHistoryNavigation() {
        _historyIndex = null;
        _historyDraft = null;
        _historyDraftAttachments = null;
    }

    /// <summary>
    /// Resets the virtual-window state so that stale coordinator turns and
    /// pending agent renders from a previous session can never reappear after
    /// a /clear.  Must be called from ClearSessionView() alongside the
    /// FlowDocument and ConversationState resets.
    /// </summary>
    internal void ResetVirtualWindow()
    {
        InvalidateConversationMaterialization();
        _coordinatorMaterialization.Clear();
        _pendingAgentRenders.Clear();
        _agentRenderTasks.Clear();
    }

    private void InvalidateCoordinatorMaterialization()
    {
        _idleBackfillGeneration++;
        _virtualWindowGeneration++;
    }

    private void InvalidateConversationMaterialization()
    {
        _conversationLoadGeneration++;
        _conversationGeneration++;
        InvalidateCoordinatorMaterialization();
    }

    internal void ApplyPromptText(string text, int? caretIndex = null, int selectionStart = 0, int selectionLength = 0) {
        _isApplyingHistoryEntry = true;

        try {
            _setPromptText(text, caretIndex ?? text.Length, selectionStart, selectionLength);
        }
        finally {
            _isApplyingHistoryEntry = false;
        }
    }

    internal void RestorePromptDraft(string text, IReadOnlyList<FollowUpAttachment> attachments) {
        ResetHistoryNavigation();
        ApplyPromptText(text);
        _applyDraftAttachments(attachments ?? Array.Empty<FollowUpAttachment>());
        _setPromptIsDictated?.Invoke(false);
    }

    private void SetCurrentSessionId(string? sessionId) {
        var normalizedSessionId = NormalizeSessionId(sessionId);
        // Session-only transitions invalidate pending commands without cancelling
        // transcript materialization. Returning to the same session is still a transition.
        if (!string.Equals(_currentSessionId, normalizedSessionId, StringComparison.Ordinal))
            ++_sessionPointerGeneration;
        _currentSessionId = normalizedSessionId;
        _conversationState = _conversationState with {
            SessionId = _currentSessionId,
            RecentSessionIds = BuildRecentSessionIds(_conversationState.GetRecentSessionIds(), _currentSessionId)
        };
    }

    internal bool TryPersistSessionReady(string sessionId, out string? error) {
        error = null;
        var workspace = _getWorkspace();
        var normalizedSessionId = NormalizeSessionId(sessionId);
        if (workspace is null || normalizedSessionId is null) {
            error = "An active workspace and a prepared provider session id are required.";
            return false;
        }
        var nextState = _conversationState with {
            SessionId = normalizedSessionId,
            SessionUpdatedAt = DateTimeOffset.UtcNow,
            CoordinatorSessionIdentity = normalizedSessionId,
            ProviderSessionIdentity = normalizedSessionId,
            RecentSessionIds = BuildRecentSessionIds(_conversationState.GetRecentSessionIds(), normalizedSessionId)
        };

        var version = RegisterConversationSaveRequest();
        var previousState = _conversationState;
        var previousSessionId = _currentSessionId;
        try {
            lock (_conversationStoreSaveGate) {
                var saved = SaveConversationStateSerially(workspace.FolderPath, nextState, version, skipIfStale: false);
                EnsureSessionStateCommitted(nextState, saved);
                ApplySavedConversationStateIfCurrent(version, saved);
                _currentSessionId = saved.SessionId;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
            _conversationState = previousState;
            _currentSessionId = previousSessionId;
            error = ex.Message;
            return false;
        }
    }

    internal bool TryPersistSessionReset(out string? error) {
        error = null;
        var workspace = _getWorkspace();
        if (workspace is null) {
            error = "An active workspace is required to persist a provider session reset.";
            return false;
        }

        var nextState = _conversationState with {
            SessionId = null,
            SessionUpdatedAt = DateTimeOffset.UtcNow,
            CoordinatorSessionIdentity = null,
            ProviderSessionIdentity = null
        };
        var version = RegisterConversationSaveRequest();
        var previousState = _conversationState;
        var previousSessionId = _currentSessionId;
        try {
            lock (_conversationStoreSaveGate) {
                var saved = SaveConversationStateSerially(workspace.FolderPath, nextState, version, skipIfStale: false);
                EnsureSessionStateCommitted(nextState, saved);
                ApplySavedConversationStateIfCurrent(version, saved);
                _currentSessionId = saved.SessionId;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
            _conversationState = previousState;
            _currentSessionId = previousSessionId;
            error = ex.Message;
            return false;
        }
    }

    private static void EnsureSessionStateCommitted(WorkspaceConversationState expected, WorkspaceConversationState saved) {
        if (!string.Equals(expected.SessionId, saved.SessionId, StringComparison.Ordinal) ||
            (expected.ContextBoundaryId is not null &&
             !string.Equals(expected.ContextBoundaryId, saved.ContextBoundaryId, StringComparison.Ordinal)) ||
            (expected.ContextBoundaryOriginAt is not null &&
             expected.ContextBoundaryOriginAt != saved.ContextBoundaryOriginAt) ||
            (expected.CompletedCoordinatorTurnCount is not null &&
             expected.CompletedCoordinatorTurnCount != saved.CompletedCoordinatorTurnCount))
            throw new InvalidOperationException("The conversation store rejected the prepared session state. Reload the workstream before retrying.");
    }

    private void PersistSessionPointer() {
        PersistConversationState(_conversationState with {
            SessionId = _currentSessionId,
            SessionUpdatedAt = DateTimeOffset.UtcNow,
            PromptDraft = _getPromptText(),
            PromptHistory = _promptHistory.Select(e => e.Text).ToArray(),
            Threads = BuildPersistedAgentThreadRecords(includeCurrentTurns: false)
        }, "PersistSessionPointer");
    }

    private void CancelScheduledAgentThreadSnapshotPersist() {
        _hasPendingAgentThreadSnapshotPersist = false;
        _pendingAgentThreadSnapshotIds.Clear();
        _agentThreadSnapshotPersistTimer.Stop();
    }

    private void OnAgentThreadSnapshotPersistTimerTick(object? sender, EventArgs e) {
        _agentThreadSnapshotPersistTimer.Stop();
        if (!_hasPendingAgentThreadSnapshotPersist)
            return;

        _hasPendingAgentThreadSnapshotPersist = false;
        var threadIds = _pendingAgentThreadSnapshotIds.ToArray();
        _pendingAgentThreadSnapshotIds.Clear();
        PersistConversationStateInBackground(_conversationState with {
            SessionId = _currentSessionId,
            SessionUpdatedAt = _currentSessionId is null
                ? _conversationState.SessionUpdatedAt
                : DateTimeOffset.UtcNow,
            PromptDraft = _getPromptText(),
            PromptHistory = _promptHistory.Select(e => e.Text).ToArray(),
            Threads = BuildPersistedAgentThreadRecords(includeCurrentTurns: true)
        }, $"AgentThreadSnapshotTimer:{string.Join(',', threadIds)}");
    }

    private void PersistConversationStateInBackground(
        WorkspaceConversationState state,
        string reason = "unspecified",
        bool includeCurrentCoordinatorTurn = true) {
        var workspace = _getWorkspace();
        if (includeCurrentCoordinatorTurn)
            state = IncludeCurrentCoordinatorTurnIfPresent(state, reason);
        var version = RegisterConversationSaveRequest();
        if (workspace is null) {
            _conversationState = state;
            return;
        }

        _conversationState = state;
        QueueConversationSave(workspace.FolderPath, state, version, reason);
    }

    private void QueueConversationSave(string folderPath, WorkspaceConversationState state, long version, string reason) {
        var shouldStartWorker = false;
        var workerToken = CancellationToken.None;
        var replacedPendingSave = false;
        lock (_backgroundSaveGate) {
            replacedPendingSave = _queuedConversationSave is not null;
            var combinedReason = _queuedConversationSave is { } pending
                ? pending.Reason + "|" + reason
                : reason;
            _queuedConversationSave = (folderPath, state, version, combinedReason);
            if (!_backgroundSaveLoopRunning) {
                _backgroundSaveLoopRunning = true;
                if (_backgroundSaveWorkers == 0)
                    _backgroundSaveFailure = null;
                _backgroundSaveWorkers++;
                _backgroundSaveCts = new CancellationTokenSource();
                workerToken = _backgroundSaveCts.Token;
                shouldStartWorker = true;
            }
        }

        SquadDashTrace.Write(
            "Persistence",
            $"QueueConversationSave: queued background save version={version} workerStart={shouldStartWorker} coalesced={replacedPendingSave} turns={state.Turns.Count} threads={state.GetThreads().Count} {ConversationTraceFingerprint(state)}");

        if (shouldStartWorker)
            _ = Task.Run(() => ProcessQueuedConversationSavesAsync(workerToken));
    }

    internal async Task WaitForPendingSavesAsync() {
        while (true) {
            lock (_backgroundSaveGate) {
                if (_backgroundSaveWorkers == 0) {
                    if (_backgroundSaveFailure is { } failure)
                        throw new InvalidOperationException("Workstream persistence failed; execution remains blocked.", failure);
                    if (_queuedConversationSave is not null)
                        throw new InvalidOperationException("Workstream persistence was interrupted before completion.");
                    return;
                }
            }
            await Task.Delay(25).ConfigureAwait(false);
        }
    }

    private Task ProcessQueuedConversationSavesAsync(CancellationToken ct) {
        try {
            while (true) {
                (string FolderPath, WorkspaceConversationState State, long Version, string Reason)? nextSave;
                lock (_backgroundSaveGate) {
                    nextSave = _queuedConversationSave;
                    _queuedConversationSave = null;
                    if (nextSave is null) {
                        _backgroundSaveLoopRunning = false;
                        SquadDashTrace.Write("Persistence", "ProcessQueuedConversationSavesAsync: queue drained");
                        return Task.CompletedTask;
                    }
                }

                try {
                    var saveSw = Stopwatch.StartNew();
                    if (HasNewerConversationSaveRequest(nextSave.Value.Version)) {
                        SquadDashTrace.Write(
                            "Persistence",
                            $"ProcessQueuedConversationSavesAsync: skipped stale background save version={nextSave.Value.Version} {ConversationTraceFingerprint(nextSave.Value.State)}");
                        continue;
                    }

                    SquadDashTrace.Write(
                        "Persistence",
                        $"ProcessQueuedConversationSavesAsync: starting background save version={nextSave.Value.Version} turns={nextSave.Value.State.Turns.Count} threads={nextSave.Value.State.GetThreads().Count} {ConversationTraceFingerprint(nextSave.Value.State)}");
                    var savedState = SaveConversationStateSerially(
                        nextSave.Value.FolderPath,
                        nextSave.Value.State,
                        nextSave.Value.Version,
                        skipIfStale: true,
                        reason: nextSave.Value.Reason,
                        ct: ct);
                    saveSw.Stop();
                    ApplySavedConversationStateIfCurrent(nextSave.Value.Version, savedState);
                    var moreQueued = false;
                    lock (_backgroundSaveGate)
                        moreQueued = _queuedConversationSave is not null;
                    SquadDashTrace.Write(
                        "Persistence",
                        $"ProcessQueuedConversationSavesAsync: finished background save version={nextSave.Value.Version} elapsedMs={saveSw.ElapsedMilliseconds} newerSaveQueued={moreQueued} {ConversationTraceFingerprint(savedState)}");
                }
                catch (OperationCanceledException) {
                    // EmergencySave canceled us — exit immediately so the UI-thread save can proceed.
                    SquadDashTrace.Write("Persistence", "ProcessQueuedConversationSavesAsync: canceled by EmergencySave, yielding to shutdown save.");
                    break;
                }
                catch (Exception ex) {
                    lock (_backgroundSaveGate)
                        _backgroundSaveFailure = ex;
                    SquadDashTrace.Write("Persistence", $"Background conversation save failed: {ex.Message}");
                }
            }
        }
        finally {
            lock (_backgroundSaveGate) {
                _backgroundSaveWorkers--;
                if (_backgroundSaveWorkers == 0)
                    _backgroundSaveLoopRunning = false;
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Atomically marks the conversation as explicitly cleared, cancels any pending
    /// background saves (so stale queued content cannot overwrite the clear), and
    /// persists the cleared state synchronously to disk.
    /// Must be called before ClearSessionView() resets the UI.
    /// </summary>
    internal WorkspaceConversationState ClearAndPersist(string workspaceFolderPath, string? preparedSessionId = null) {
        var id = _conversationState.WorkstreamStableId ?? _conversationStore.GetDefaultWorkstreamStableId(workspaceFolderPath);
        var normalizedPreparedSessionId = NormalizeSessionId(preparedSessionId);
        var now = DateTimeOffset.UtcNow;
        var clearedState = WorkspaceConversationState.Empty with {
            ClearedAt = now,
            WorkstreamStableId = id,
            SessionId = normalizedPreparedSessionId,
            SessionUpdatedAt = normalizedPreparedSessionId is null ? null : now,
            ContextBoundaryId = BuildDeterministicBoundaryAnchorId(id, null, now),
            ContextBoundaryOriginAt = now,
            CoordinatorSessionIdentity = normalizedPreparedSessionId,
            ProviderSessionIdentity = normalizedPreparedSessionId,
            CompletedCoordinatorTurnCount = 0,
            RecentSessionIds = BuildRecentSessionIds(_conversationState.GetRecentSessionIds(), normalizedPreparedSessionId)
        };
        // Bump the version so any pending background save becomes stale and is skipped.
        RegisterConversationSaveRequest();
        // Keep the live state usable until the durable clear succeeds.
        lock (_conversationStoreSaveGate) {
            var saved = _conversationStore.ClearWorkstream(
                workspaceFolderPath,
                id,
                normalizedPreparedSessionId,
                clearedState.ContextBoundaryId,
                clearedState.ContextBoundaryOriginAt);
            InvalidateConversationMaterialization();
            _conversationState = saved;
            _currentSessionId = _conversationState.SessionId;
            return _conversationState;
        }
    }

    private long RegisterConversationSaveRequest() {
        lock (_backgroundSaveGate) {
            var version = ++_nextConversationSaveVersion;
            _latestRequestedConversationSaveVersion = version;
            return version;
        }
    }

    private bool HasNewerConversationSaveRequest(long version) {
        lock (_backgroundSaveGate)
            return version < _latestRequestedConversationSaveVersion;
    }

    private WorkspaceConversationState SaveConversationStateSerially(
        string folderPath,
        WorkspaceConversationState state,
        long version,
        bool skipIfStale,
        string reason = "unspecified",
        CancellationToken ct = default) {
        lock (_conversationStoreSaveGate) {
            if (skipIfStale && HasNewerConversationSaveRequest(version)) {
                SquadDashTrace.Write(
                    "Persistence",
                    $"SaveConversationStateSerially: skipped stale save version={version} {ConversationTraceFingerprint(state)}");
                return state;
            }

            return _conversationStore.Save(folderPath, state, ct, reason);
        }
    }

    private void ApplySavedConversationStateIfCurrent(long version, WorkspaceConversationState state) {
        if (!_dispatcher.CheckAccess()) {
            // Never wait for the dispatcher while saving: it may be waiting for the
            // store gate. Recheck freshness on adoption, not on the worker thread.
            _ = _dispatcher.BeginInvoke(new Action(() => ApplySavedConversationStateIfCurrent(version, state)));
            return;
        }

        lock (_conversationStoreSaveGate) {
            if (HasNewerConversationSaveRequest(version))
                return;

            _conversationState = state;
            _coordinatorMaterialization.UpdateRecords(state.Turns);
        }
    }

    private static string? NormalizeSessionId(string? sessionId) {
        return string.IsNullOrWhiteSpace(sessionId)
            ? null
            : sessionId.Trim();
    }

    private static IReadOnlyList<TranscriptTurnRecord> GetCompletedCoordinatorTurns(WorkspaceConversationState state) =>
        state.Turns
            .Where(ShouldIncrementCompletedCoordinatorTurnCount)
            .ToArray();

    private static bool ShouldIncrementCompletedCoordinatorTurnCount(TranscriptTurnRecord turnRecord) {
        if (turnRecord.IsSessionBoundary || turnRecord.IsTourInjected ||
            !(turnRecord.CountsTowardsContextPressure ?? !turnRecord.IsSystemInjected))
            return false;

        if (turnRecord.CompletedAt is null)
            return false;

        if (string.IsNullOrWhiteSpace(turnRecord.Prompt) && string.IsNullOrWhiteSpace(turnRecord.ResponseText))
            return false;

        return true;
    }

    private static string BuildDeterministicBoundaryAnchorId(
        string workstreamStableId,
        TranscriptTurnRecord? anchorTurn,
        DateTimeOffset epochStartUtc) {
        var anchorKey = anchorTurn is null
            ? "none"
            : $"{anchorTurn.StartedAt.UtcDateTime:O}|{anchorTurn.CompletedAt?.UtcDateTime:O}|{HashDeterministicBoundaryText(anchorTurn.Prompt)}|{HashDeterministicBoundaryText(anchorTurn.ResponseText)}";
        var source = $"{workstreamStableId}|{anchorKey}|{epochStartUtc.UtcDateTime:O}";
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(source));
        return $"boundary-{Convert.ToHexString(hash).ToLowerInvariant()[..24]}";
    }

    private static string HashDeterministicBoundaryText(string? value) {
        if (string.IsNullOrWhiteSpace(value))
            return "empty";

        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(value.Trim()));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    private static IReadOnlyList<string> BuildRecentSessionIds(
        IReadOnlyList<string> existingIds,
        string? prioritizedSessionId) {
        var ordered = new List<string>();

        void Add(string? candidate) {
            var normalized = NormalizeSessionId(candidate);
            if (normalized is null)
                return;

            if (ordered.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                return;

            ordered.Add(normalized);
        }

        Add(prioritizedSessionId);
        foreach (var existingId in existingIds)
            Add(existingId);

        return ordered.ToArray();
    }

    internal static string AbbreviateSessionId(string sessionId) {
        var normalized = NormalizeSessionId(sessionId) ?? string.Empty;
        return normalized.Length <= 12 ? normalized : normalized[..12] + "...";
    }

    // ── Transcript search ────────────────────────────────────────────────────────

    /// <summary>
    /// Returns plain text for a coordinator turn that can be used for substring
    /// search.  The result is the concatenation of the user prompt and the
    /// assistant response, separated by a double newline.  Searching both fields
    /// separately (see <see cref="SearchTurnsAsync"/>) gives finer-grained
    /// <see cref="TurnSearchMatch"/> records; this helper is provided for callers
    /// that need a single string representation (e.g. clipboard copy, plain-text
    /// export).
    /// </summary>
    /// <param name="turnIndex">0-based index into <c>_allCoordinatorTurns</c>.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///   Thrown if <paramref name="turnIndex"/> is outside the valid range.
    /// </exception>
    /// <summary>
    /// Returns the <see cref="DateTimeOffset"/> of the coordinator turn at
    /// <paramref name="turnIndex"/>, or <c>null</c> if the index is out of range.
    /// Used by search navigation in MainWindow to locate the correct
    /// <see cref="PromptEntry"/> after <see cref="EnsureTurnRenderedAsync"/> prepends
    /// batches in non-chronological render order.
    /// </summary>
    internal DateTimeOffset? GetCoordinatorTurnStartedAt(int turnIndex) {
        return _coordinatorMaterialization.GetStartedAt(turnIndex);
    }

    /// <summary>
    /// Returns the 0-based index of the coordinator turn whose <c>StartedAt</c>
    /// matches <paramref name="timestamp"/>, or -1 if no such turn exists.
    /// </summary>
    internal int FindCoordinatorTurnIndexByTimestamp(DateTimeOffset timestamp) {
        return _coordinatorMaterialization.FindIndex(timestamp);
    }

    internal int FindCoordinatorTurnIndex(Guid? materializationId, DateTimeOffset timestamp) =>
        materializationId is { } id && _coordinatorMaterialization.FindIndex(id) is var exact && exact >= 0
            ? exact
            : _coordinatorMaterialization.FindIndex(timestamp);

    internal DateTimeOffset? FindCoordinatorTurnStartedAt(TextPointer pointer)
    {
        var index = _coordinatorMaterialization.FindIndex(pointer);
        return _coordinatorMaterialization.GetStartedAt(index);
    }

    internal int FindCoordinatorTurnIndex(TextPointer pointer) =>
        _coordinatorMaterialization.FindIndex(pointer);

    internal TextPointer? GetCoordinatorTurnPointer(DateTimeOffset timestamp) =>
        _coordinatorMaterialization.GetPointer(timestamp);

    internal TextPointer? GetCoordinatorTurnPointer(int turnIndex) =>
        _coordinatorMaterialization.GetPointer(turnIndex);

    internal TextPointer? GetCoordinatorSearchPointer(int turnIndex, bool afterPrompt) =>
        _coordinatorMaterialization.GetPromptPointer(turnIndex, afterPrompt);

    internal Paragraph? GetCoordinatorPromptParagraph(int turnIndex) =>
        _coordinatorMaterialization.GetPromptParagraph(turnIndex);

    internal string GetTurnText(int turnIndex) {
        return _coordinatorMaterialization.GetTurnText(turnIndex);
    }

    internal double GetCoordinatorTurnRelativePosition(int turnIndex)
    {
        var count = _coordinatorMaterialization.Count;
        return count <= 0
            ? 0
            : _coordinatorMaterialization.GetEstimatedRelativePosition(turnIndex);
    }

    /// <summary>
    /// Searches every coordinator turn (including turns that have not yet been
    /// rendered into the FlowDocument) for occurrences of <paramref name="query"/>
    /// and returns one <see cref="TurnSearchMatch"/> per occurrence.
    ///
    /// <para>
    /// Matching is case-insensitive.  The search is run on a thread-pool thread
    /// via <c>Task.Run</c> to keep the UI thread responsive.  The
    /// <c>_allCoordinatorTurns</c> list reference is captured <em>before</em> the
    /// background work starts; because the reference is replaced atomically (never
    /// mutated in-place) and reads/writes to a reference are atomic on all .NET
    /// platforms, this is safe without a lock.
    /// </para>
    ///
    /// <para>
    /// Each turn is searched in two passes — first the user <c>Prompt</c>, then the
    /// assistant <c>ResponseText</c> — so the <c>TurnRole</c> field unambiguously
    /// tells the UI which part of the turn matched.  Multiple matches within the
    /// same field each produce a separate <see cref="TurnSearchMatch"/>.
    /// </para>
    /// </summary>
    internal async Task<IReadOnlyList<TurnSearchMatch>> SearchTurnsAsync(
        string query,
        CancellationToken ct = default) {

        if (string.IsNullOrEmpty(query))
            return [];

        // Snapshot the reference before going off-thread.
        // _allCoordinatorTurns is replaced atomically; we read a stable snapshot.
        var turns = _coordinatorMaterialization.Records;

        return await Task.Run(() => {
            var results = new List<TurnSearchMatch>();
            const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
            const int MaxExcerptLength = 120;
            const int ExcerptPad       = 40; // chars of context on each side of the match

            for (var i = 0; i < turns.Count; i++) {
                ct.ThrowIfCancellationRequested();
                var turn = turns[i];

                ScanField(turn.Prompt ?? string.Empty, "user", i, query, cmp, MaxExcerptLength, ExcerptPad, results);

                // Strip quick-reply blocks before scanning — the renderer also strips them
                // (via TryExtractQuickReplyOptionMetadata), so leaving them in causes phantom
                // match counts that cascade into skip-count errors across all later turns.
                var responseText = turn.ResponseText ?? string.Empty;
                if (QuickReplyOptionParser.TryExtractWithMetadata(responseText, out var cleanedResponse, out _))
                    responseText = cleanedResponse;
                ScanField(responseText, "assistant", i, query, cmp, MaxExcerptLength, ExcerptPad, results);
            }

            return (IReadOnlyList<TurnSearchMatch>)results;
        }, ct);
    }

    private static void ScanField(
        string text,
        string role,
        int turnIndex,
        string query,
        StringComparison cmp,
        int maxExcerptLength,
        int excerptPad,
        List<TurnSearchMatch> results) {

        var searchFrom = 0;
        while (searchFrom < text.Length) {
            var offset = text.IndexOf(query, searchFrom, cmp);
            if (offset < 0) break;

            var excerptStart = Math.Max(0, offset - excerptPad);
            var excerptEnd   = Math.Min(text.Length, offset + query.Length + excerptPad);
            var rawExcerpt   = text[excerptStart..excerptEnd];

            // Truncate to MaxExcerptLength and add ellipsis markers.
            string excerpt;
            if (rawExcerpt.Length > maxExcerptLength) {
                excerpt = rawExcerpt[..maxExcerptLength] + "…";
            } else {
                var prefix = excerptStart > 0             ? "…" : string.Empty;
                var suffix = excerptEnd   < text.Length   ? "…" : string.Empty;
                excerpt    = prefix + rawExcerpt + suffix;
            }

            results.Add(new TurnSearchMatch(turnIndex, role, excerpt, offset));
            searchFrom = offset + query.Length;
        }
    }

    /// <summary>
    /// Ensures that the coordinator turn at <paramref name="turnIndex"/> is
    /// rendered in the FlowDocument, prepending batches of older turns as needed.
    ///
    /// <para>
    /// Must be called from a context that can safely dispatch to the UI thread.
    /// The method marshals all FlowDocument mutations through the
    /// <see cref="Dispatcher"/> injected at construction time.
    /// </para>
    ///
    /// <para>
    /// If the turn is already inside the rendered range this returns immediately.
    /// Otherwise it expands the range toward the target, using the same serialized
    /// materialization gate as idle loading.
    /// </para>
    /// </summary>
    /// <param name="turnIndex">
    ///   0-based index into <c>_allCoordinatorTurns</c> of the turn that must be
    ///   visible after this call returns.
    /// </param>
    internal async Task EnsureTurnRenderedAsync(int turnIndex) {
        if (turnIndex < 0 || turnIndex >= _coordinatorMaterialization.Count)
            return;

        // Fast path: already rendered.
        if (IsTurnRendered(turnIndex))
            return;

        SquadDashTrace.Write(TraceCategory.Performance,
            $"SEARCH_ENSURE_RENDER: target={turnIndex}");
        await MaterializeCoordinatorIndicesAsync([turnIndex], DispatcherPriority.Background,
            preserveViewport: turnIndex < _coordinatorMaterialization.AnchorIndex, CancellationToken.None);

        SquadDashTrace.Write(TraceCategory.Performance,
            $"SEARCH_ENSURE_RENDER_DONE: target={turnIndex} rendered={IsTurnRendered(turnIndex)}");
    }
}

internal readonly record struct SessionSelectionResult(
    bool Succeeded,
    string? SelectedSessionId,
    string? ErrorMessage) {

    internal static SessionSelectionResult Success(string sessionId) =>
        new(true, sessionId, null);

    internal static SessionSelectionResult Failure(string message) =>
        new(false, null, message);
}

/// <summary>
/// A single substring match found by <see cref="TranscriptConversationManager.SearchTurnsAsync"/>.
/// </summary>
/// <param name="TurnIndex">
///   0-based index into <c>_allCoordinatorTurns</c>.  Pass this to
///   <see cref="TranscriptConversationManager.EnsureTurnRenderedAsync"/> to make the
///   turn visible before navigating to it.
/// </param>
/// <param name="TurnRole">
///   Which part of the turn contained the match: <c>"user"</c> for the
///   <see cref="TranscriptTurnRecord.Prompt"/> field or <c>"assistant"</c>
///   for the <see cref="TranscriptTurnRecord.ResponseText"/> field.
/// </param>
/// <param name="MatchExcerpt">
///   A ≤120-character snippet of text surrounding the match, with leading/trailing
///   <c>…</c> markers when the excerpt is not at a field boundary.
/// </param>
/// <param name="MatchOffset">
///   Character offset of the match within the <em>searched field</em>
///   (<c>Prompt</c> or <c>ResponseText</c>).  The UI layer can use this for
///   in-excerpt highlighting.
/// </param>
/// <param name="Thread">
///   The agent transcript thread that contains this match, or <c>null</c> for the
///   main coordinator transcript.
/// </param>
internal record TurnSearchMatch(
    int    TurnIndex,
    string TurnRole,
    string MatchExcerpt,
    int    MatchOffset,
    TranscriptThreadState? Thread = null);

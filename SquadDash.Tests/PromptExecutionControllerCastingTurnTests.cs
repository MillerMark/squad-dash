using System.Reflection;
using System.Threading;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace SquadDash.Tests;

[TestFixture, Apartment(ApartmentState.STA)]
internal sealed class PromptExecutionControllerCastingTurnTests {
    private string _root = null!;
    private string _storeRoot = null!;
    private SessionWorkspace _workspace = null!;
    private SquadCliAdapter _adapter = null!;
    private TranscriptThreadState _thread = null!;
    private TranscriptConversationManager _conversation = null!;
    private readonly List<TranscriptTurnView> _turns = [];
    private readonly List<TranscriptTurnView> _finalized = [];
    private bool _running;
    private int _runnerCalls;

    [SetUp]
    public void SetUp() {
        _root = Path.GetFullPath(Path.Combine("artifacts", "casting-turn-tests", Guid.NewGuid().ToString("N")));
        _storeRoot = Path.Combine(_root, "store");
        var folder = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(Path.Combine(folder, ".squad"));
        File.WriteAllText(Path.Combine(folder, ".squad", "team.md"), "# Team");
        _workspace = new SessionWorkspace(folder, null, null);
        _adapter = new SquadCliAdapter(new WorkspacePathsProvider(folder),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0")));
        SquadRuntimeCapabilityConsistencyTests.Publish(_adapter, folder,
            SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        _thread = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Squad", DateTimeOffset.UtcNow);
        _turns.Clear();
        _finalized.Clear();
        _running = false;
        _runnerCalls = 0;
    }

    [TearDown]
    public void TearDown() {
        _conversation?.WaitForPendingSavesAsync().GetAwaiter().GetResult();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [TestCase("/cast list", "success")]
    [TestCase("/cast list", "failure")]
    [TestCase("/cast list", "exception")]
    [TestCase("/roster add rai", "success")]
    [TestCase("/roster add rai", "failure")]
    [TestCase("/roster add rai", "exception")]
    public void DelayedCastingResultStaysWithOriginAndPersists(string command, string outcome) => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task);
        var execution = controller.ExecutePromptAsync(command, false, false);
        var origin = _turns.Single();
        Assert.Multiple(() => {
            Assert.That(_runnerCalls, Is.EqualTo(1));
            Assert.That(execution.IsCompleted, Is.False);
            Assert.That(_finalized, Is.Empty);
            Assert.That(origin.PersistedRecord, Is.Null);
        });

        // A synchronous local command must still complete immediately, without completing
        // the pending casting turn. Then leave an unrelated live turn in CurrentTurn.
        Assert.That(controller.TryHandleLocalCommand("/version", false, false), Is.True);
        var version = _turns.Last();
        Assert.That(_finalized, Is.EqualTo(new[] { version }));
        var later = BeginTurn("unrelated later prompt");
        AppendLine("later response", null);
        var resultText = "delayed casting " + outcome;
        if (outcome == "exception")
            runner.SetException(new IOException(resultText));
        else
            runner.SetResult(new SquadCommandResult(outcome == "success", outcome == "success" ? 0 : 1, "", "", resultText));
        await execution;
        await _conversation.WaitForPendingSavesAsync();

        Assert.Multiple(() => {
            Assert.That(origin.ResponseTextBuilder.ToString(), Does.Contain(resultText));
            Assert.That(_finalized.Count(turn => ReferenceEquals(turn, origin)), Is.EqualTo(1));
            Assert.That(_finalized, Does.Not.Contain(later));
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("later response"));
            Assert.That(version.ResponseTextBuilder.ToString(), Does.Not.Contain(resultText));
        });
        var reopenedOrigin = Reopen().Turns.Single(turn => turn.Prompt == command);
        Assert.That(reopenedOrigin.ResponseText, Does.Contain(resultText));
        Assert.That(reopenedOrigin.CompletedAt, Is.Not.Null);

        _conversation.SaveTranscriptTurnToConversation(later, DateTimeOffset.Now, "local-command-execute");
        await _conversation.WaitForPendingSavesAsync();
        var reopened = Reopen();
        Assert.Multiple(() => {
            Assert.That(reopened.Turns.Single(turn => turn.Prompt == command).ResponseText, Does.Contain(resultText));
            Assert.That(reopened.Turns.Single(turn => turn.Prompt == later.Prompt).ResponseText, Is.EqualTo("later response"));
            Assert.That(reopened.Turns.Single(turn => turn.Prompt == "/version").ResponseText, Does.Not.Contain(resultText));
        });
    });

    [TestCase("/cast list")]
    [TestCase("/roster add rai")]
    public void DelayedCastingCompletionClearsOriginWithoutLaterTurn(string command) => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task);
        var execution = controller.ExecutePromptAsync(command, false, false);
        var origin = _turns.Single();
        Assert.That(_thread.CurrentTurn, Is.SameAs(origin));
        Assert.That(_finalized, Is.Empty);
        runner.SetResult(new SquadCommandResult(true, 0, "", "", "delayed result"));
        await execution;
        await _conversation.WaitForPendingSavesAsync();
        Assert.Multiple(() => {
            Assert.That(_thread.CurrentTurn, Is.Null);
            Assert.That(_finalized, Is.EqualTo(new[] { origin }));
            Assert.That(Reopen().Turns.Single().ResponseText, Does.Contain("delayed result"));
            Assert.That(Reopen().Turns.Single().CompletedAt, Is.Not.Null);
        });
    });

    [Test]
    public void DelayedRosterRefreshFailureStaysWithOriginAndPersists() => RunOnDispatcher(async () => {
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(
            () => Task.FromResult(new SquadCommandResult(true, 0, "", "", "roster updated")),
            refresh: () => refresh.Task);
        var execution = controller.ExecutePromptAsync("/roster add rai", false, false);
        var origin = _turns.Single();
        Assert.That(execution.IsCompleted, Is.False);
        Assert.That(_finalized, Is.Empty);
        var later = BeginTurn("later prompt during refresh");
        AppendLine("later response", null);
        refresh.SetException(new IOException("delayed refresh failure"));
        await execution;
        await _conversation.WaitForPendingSavesAsync();
        var persisted = Reopen().Turns.Single(turn => turn.Prompt == "/roster add rai");
        Assert.Multiple(() => {
            Assert.That(_finalized, Is.EqualTo(new[] { origin }));
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("later response"));
            Assert.That(persisted.ResponseText, Does.Contain("roster updated").And.Contain("delayed refresh failure"));
            Assert.That(persisted.CompletedAt, Is.Not.Null);
        });
    });

    [TestCase("/cast list")]
    [TestCase("/roster add rai")]
    public void RejectedCastingTurnIsFinalizedAndPersisted(string command) => RunOnDispatcher(async () => {
        var controller = CreateController(() => throw new AssertionException("Rejected command reached runner."));
        _adapter.BeginRuntimeRefresh(_workspace.FolderPath);
        await controller.ExecutePromptAsync(command, false, false);
        await _conversation.WaitForPendingSavesAsync();
        Assert.Multiple(() => {
            Assert.That(_runnerCalls, Is.Zero);
            Assert.That(_finalized, Is.EqualTo(_turns));
            Assert.That(_thread.CurrentTurn, Is.Null);
            Assert.That(Reopen().Turns.Single().ResponseText, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(Reopen().Turns.Single().CompletedAt, Is.Not.Null);
        });
    });

    [Test]
    public void DeclinedRosterConfirmationStillFinalizesAndPersistsTurn() => RunOnDispatcher(async () => {
        var controller = CreateController(() => throw new AssertionException("Declined command reached runner."), confirm: false);
        await controller.ExecutePromptAsync("/roster add rai", false, false);
        await _conversation.WaitForPendingSavesAsync();
        Assert.Multiple(() => {
            Assert.That(_runnerCalls, Is.Zero);
            Assert.That(_finalized, Is.EqualTo(_turns));
            Assert.That(_thread.CurrentTurn, Is.Null);
            Assert.That(Reopen().Turns.Single().Prompt, Is.EqualTo("/roster add rai"));
            Assert.That(Reopen().Turns.Single().CompletedAt, Is.Not.Null);
        });
    });

    [Test]
    public void BusyCastingRejectionRestoresSuspendedProviderTurn() => RunOnDispatcher(async () => {
        var controller = CreateController(() => throw new AssertionException("Busy command reached runner."));
        var provider = BeginTurn("provider prompt");
        AppendLine("provider response", null);
        _running = true;
        await controller.ExecutePromptAsync("/cast list", false, false);
        await _conversation.WaitForPendingSavesAsync();
        var rejected = _turns.Last();
        Assert.Multiple(() => {
            Assert.That(_runnerCalls, Is.Zero);
            Assert.That(_finalized, Is.EqualTo(new[] { rejected }));
            Assert.That(_thread.CurrentTurn, Is.SameAs(provider));
            Assert.That(provider.ResponseTextBuilder.ToString(), Is.EqualTo("provider response"));
            Assert.That(Reopen().Turns.Single(turn => turn.Prompt == "/cast list").ResponseText,
                Does.Contain("Finish the current operation"));
            Assert.That(Reopen().Turns.Single(turn => turn.Prompt == "/cast list").CompletedAt, Is.Not.Null);
        });
    });

    private WorkspaceConversationState Reopen() => new WorkspaceConversationStore(_storeRoot).Load(_workspace.FolderPath);

    private TranscriptTurnView BeginTurn(string prompt) {
        var section = new Section();
        _thread.Document.Blocks.Add(section);
        var turn = new TranscriptTurnView(_thread, prompt, DateTimeOffset.UtcNow, section, [section]);
        _turns.Add(turn);
        return _thread.CurrentTurn = turn;
    }

    private void AppendLine(string text, Brush? _) {
        var turn = _thread.CurrentTurn ?? throw new AssertionException("Output escaped its transcript turn.");
        if (turn.ResponseTextBuilder.Length > 0)
            turn.ResponseTextBuilder.AppendLine();
        turn.ResponseTextBuilder.Append(text);
        var section = new Section(new Paragraph(new Run(text)));
        turn.NarrativeSection.Blocks.Add(section);
        var entry = new TranscriptResponseEntry(turn, turn.NextNarrativeSequence++, section);
        entry.RawTextBuilder.Append(text);
        turn.ResponseEntries.Add(entry);
    }

    private PromptExecutionController CreateController(
        Func<Task<SquadCommandResult>> runner, bool confirm = true, Func<Task>? refresh = null) {
        var registry = new AgentThreadRegistry(
            beginTranscriptTurn: (_, _) => { }, finalizeCurrentTurnResponse: _ => { },
            collapseCurrentTurnThinking: _ => { }, renderToolEntry: _ => { },
            updateToolSpinnerState: () => { }, syncActiveToolName: () => { },
            syncThreadChip: _ => { }, syncTaskToolTranscriptLink: _ => { }, appendText: (_, _) => { },
            syncAgentCards: () => { }, syncAgentCardsWithThreads: () => { },
            getKnownTeamAgentDescriptors: () => [], updateTranscriptThreadBadge: () => { },
            isThreadActiveForDisplay: _ => false, observeBackgroundAgentActivity: (_, _) => { },
            renderConversationHistory: (_, _) => Task.CompletedTask,
            resolveBackgroundAgentDisplayLabel: _ => "", buildAgentLabel: _ => "");
        var store = new WorkspaceConversationStore(_storeRoot);
        _conversation = new TranscriptConversationManager(
            getWorkspace: () => _workspace, getPromptText: () => "",
            setPromptText: (_, _, _, _) => { }, getPromptCaretState: () => (0, 0, 0),
            isClosing: () => false, renderPersistedTurn: (_, _, _) => { },
            coordinatorThread: () => _thread, selectedThread: () => _thread,
            maybePublishRoutingIssue: _ => { }, syncAgentCardsWithThreads: () => { },
            dispatcher: Dispatcher.CurrentDispatcher, scrollOutputToEnd: _ => { },
            agentThreadRegistry: registry, getToolEntries: () => new Dictionary<string, ToolTranscriptEntry>(),
            getCurrentTurn: () => _thread.CurrentTurn, setCurrentTurnNull: () => _thread.CurrentTurn = null,
            beginBulkDocumentLoad: _ => { }, endBulkDocumentLoad: _ => { },
            getScrollableHeight: () => 0, getVerticalOffset: () => 0,
            scrollToAbsoluteOffset: _ => { }, updateScrollLayout: () => { }, conversationStore: store);
        var historyStore = new PromptHistoryStore();
        typeof(PromptHistoryStore).GetField("_historyPath", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(historyStore, Path.Combine(_root, "prompt-history.json"));
        typeof(TranscriptConversationManager).GetField("_promptHistoryStore", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_conversation, historyStore);
        _conversation.ConversationState = store.Load(_workspace.FolderPath);
        var sink = new TranscriptPanelController(
            beginTranscriptTurn: BeginTurn,
            finalizeCurrentTurnResponse: () => _finalized.Add(_thread.CurrentTurn!),
            appendLine: AppendLine, selectTranscriptThread: _ => { }, getCoordinatorThread: () => _thread,
            getLastQuickReplyEntry: () => null, clearLastQuickReplyEntry: () => { },
            renderResponseEntry: _ => { }, ensureThreadFooterAtEnd: _ => { }, scrollToEndIfAtBottom: () => { },
            getToolEntries: () => [], renderToolEntry: _ => { }, updateToolSpinnerState: () => { });
        var background = new BackgroundTaskPresenter(
            agentThreadRegistry: registry, appendLine: (_, _) => { }, syncAgentCards: () => { },
            isPromptRunning: () => _running, currentTurn: () => _thread.CurrentTurn, themeBrush: _ => Brushes.Transparent,
            tryPostToUi: (action, _) => action(), isClosing: () => false, updateLeadAgent: (_, _, _) => { },
            updateSessionState: _ => { }, persistAgentThreadSnapshot: _ => { },
            currentTurnSnapshot: () => new CurrentTurnStatusSnapshot(false, false, false),
            agentActiveDisplayLinger: TimeSpan.Zero, dynamicAgentHistoryRetention: TimeSpan.Zero);
        return new PromptExecutionController(
            runPromptAsync: (_, _, _, _, _) => throw new AssertionException("Unexpected provider dispatch."),
            runNamedAgentDelegationAsync: (_, _, _, _, _) => throw new AssertionException("Unexpected delegation."),
            runNamedAgentDirectAsync: (_, _, _, _, _, _) => throw new AssertionException("Unexpected direct dispatch."),
            workspaceContext: new WorkspaceContext(_workspace),
            promptBoxState: new PromptBoxState(),
            transcriptSink: sink, agentRosterView: new AgentRosterController(() => [], () => null),
            conversationManager: _conversation, backgroundTaskPresenter: background, squadCliAdapter: _adapter,
            getIsPromptRunning: () => _running, setIsPromptRunning: value => _running = value,
            getIsClosing: () => false, getRestartPending: () => false, close: () => { },
            getPendingRoutingRepairRecheck: () => false, setPendingRoutingRepairRecheck: _ => { },
            getPendingSupplementalInstruction: () => null, clearPendingSupplementalInstruction: () => { },
            getPendingQuickReplyRoutingInstruction: () => null, getPendingQuickReplyRouteMode: () => null,
            updateInteractiveControlState: () => { }, updateLeadAgent: (_, _, _) => { },
            updateSessionState: _ => { }, refreshAgentCards: () => { }, refreshSidebar: () => { },
            setInstallStatus: _ => { }, canShowOwnedWindow: () => false, showTextWindow: (_, _) => { },
            clearSessionView: () => { }, showTasksStatusWindow: () => { }, hideTasksStatusWindow: () => { },
            showApprovalWindow: () => { }, showLiveTraceWindow: () => { }, showScreenshotHealthWindow: () => { },
            runDoctor: () => { }, showCastAgentWindow: () => null,
            enqueuePrompt: (_, _) => throw new AssertionException("Unexpected legacy fallback."),
            showScreenshotOverlay: () => { }, triggerCodeHealthCycle: () => { },
            showRuntimeIssue: _ => new WorkspaceIssuePresentation("test", "test"), clearRuntimeIssue: () => { },
            waitForRoutingRepairSettleAsync: () => Task.CompletedTask, maybePublishRoutingIssue: (_, _) => { },
            promptHealthTimer: new DispatcherTimer(), waitForBridgeUiEventsAppliedAsync: () => Task.CompletedTask,
            getModelObservedThisSession: () => false, workspacePaths: new WorkspacePathsProvider(_workspace.FolderPath),
            executeCastingAsync: (_, _) => { _runnerCalls++; return runner(); },
            confirmCasting: _ => confirm, refreshCastingAsync: _ => refresh?.Invoke() ?? Task.CompletedTask);
    }

    private sealed class WorkspaceContext(SessionWorkspace workspace) : IWorkspaceContext {
        public SessionWorkspace GetCurrentWorkspace() => workspace;
        public ApplicationSettingsSnapshot GetSettingsSnapshot() => throw new AssertionException("Unexpected settings read.");
    }

    private sealed class PromptBoxState : IPromptBoxState {
        public void ClearPromptTextBox() { }
        public void FocusPromptTextBox() { }
        public bool IsPromptTextBoxEnabled => true;
        public int QueueCount => 0;
        public string PromptBoxText => "";
        public void SetPromptBoxText(string text) { }
        public void EnqueueSimItem(PromptQueueItem item) { }
    }

    private static void RunOnDispatcher(Func<Task> test) {
        var previousContext = SynchronizationContext.Current;
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try {
            var task = test();
            if (!task.IsCompleted) {
                var frame = new DispatcherFrame();
                var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
                timeout.Tick += (_, _) => frame.Continue = false;
                _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
                timeout.Start();
                try {
                    Dispatcher.PushFrame(frame);
                }
                finally {
                    timeout.Stop();
                }
            }
            Assert.That(task.IsCompleted, Is.True, "Local command did not complete within the dispatcher timeout.");
            task.GetAwaiter().GetResult();
        }
        finally {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }
}

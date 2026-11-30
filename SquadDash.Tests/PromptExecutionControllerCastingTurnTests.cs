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
    private readonly List<string> _uiEvents = [];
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
        _uiEvents.Clear();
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
    [TestCase("/cast", "success")]
    [TestCase("/cast", "failure")]
    [TestCase("/cast", "exception")]
    [TestCase("/hire", "success")]
    [TestCase("/hire", "failure")]
    [TestCase("/hire", "exception")]
    public void DelayedCastingResultStaysWithOriginAndPersists(string command, string outcome) => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task, submission: VerifiedSubmission());
        var execution = controller.ExecutePromptAsync(command, false, false);
        var origin = _turns.Single();
        Assert.Multiple(() => {
            Assert.That(_runnerCalls, Is.EqualTo(1));
            Assert.That(execution.IsCompleted, Is.False);
            Assert.That(_finalized, Is.Empty);
            Assert.That(origin.PersistedRecord, Is.Null);
            Assert.That(controller.LastDispatchSucceeded, Is.False);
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
        var dispatchOutcome = await execution;
        await _conversation.WaitForPendingSavesAsync();

        Assert.Multiple(() => {
            Assert.That(origin.ResponseTextBuilder.ToString(), Does.Contain(resultText));
            Assert.That(_finalized.Count(turn => ReferenceEquals(turn, origin)), Is.EqualTo(1));
            Assert.That(_finalized, Does.Not.Contain(later));
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("later response"));
            Assert.That(version.ResponseTextBuilder.ToString(), Does.Not.Contain(resultText));
            Assert.That(dispatchOutcome.Status, Is.EqualTo(outcome == "success" ? PromptDispatchStatus.Succeeded : PromptDispatchStatus.Failed));
            Assert.That(dispatchOutcome.FailureKind, Is.EqualTo(outcome == "success" ? PromptDispatchFailureKind.None : PromptDispatchFailureKind.ProviderFailure));
            Assert.That(controller.LastDispatchSucceeded, Is.EqualTo(outcome == "success"));
        });
        if (outcome != "success")
            Assert.That(dispatchOutcome.Error, Does.Contain(resultText));
        if (command is "/cast" or "/hire")
            Assert.That(origin.ResponseTextBuilder.ToString(),
                Does.Contain(SquadCastingService.MutationDisclosure).And.Contain("Casting mutation confirmed."));
        if (command == "/hire")
            Assert.That(origin.ResponseTextBuilder.ToString(), Does.Contain("`/hire` is an alias"));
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
    [TestCase("/cast")]
    [TestCase("/hire")]
    public void DelayedCastingCompletionClearsOriginWithoutLaterTurn(string command) => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task, submission: VerifiedSubmission());
        var execution = controller.ExecutePromptAsync(command, false, false);
        var origin = _turns.Single();
        Assert.That(_thread.CurrentTurn, Is.Null, "Pending casting must not own ambient provider output.");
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

    [TestCase("/roster add rai")]
    [TestCase("/cast")]
    [TestCase("/hire")]
    public void DelayedCastingRefreshFailureStaysWithOriginAndPersists(string command) => RunOnDispatcher(async () => {
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(
            () => Task.FromResult(new SquadCommandResult(true, 0, "", "", "roster updated")),
            refresh: () => refresh.Task, submission: VerifiedSubmission());
        var execution = controller.ExecutePromptAsync(command, false, false);
        var origin = _turns.Single();
        Assert.That(execution.IsCompleted, Is.False);
        Assert.That(_finalized, Is.Empty);
        var later = BeginTurn("later prompt during refresh");
        AppendLine("later response", null);
        refresh.SetException(new IOException("delayed refresh failure"));
        var outcome = await execution;
        await _conversation.WaitForPendingSavesAsync();
        var persisted = Reopen().Turns.Single(turn => turn.Prompt == command);
        Assert.Multiple(() => {
            Assert.That(_finalized, Is.EqualTo(new[] { origin }));
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("later response"));
            Assert.That(persisted.ResponseText, Does.Contain("roster updated").And.Contain("delayed refresh failure"));
            Assert.That(persisted.CompletedAt, Is.Not.Null);
            Assert.That(outcome.Status, Is.EqualTo(PromptDispatchStatus.Failed));
            Assert.That(outcome.FailureKind, Is.EqualTo(PromptDispatchFailureKind.ProviderFailure));
            Assert.That(outcome.Error, Does.Contain("delayed refresh failure"));
            Assert.That(controller.LastDispatchSucceeded, Is.False);
        });
    });

    [TestCase("/cast list")]
    [TestCase("/roster add rai")]
    public void RejectedCastingTurnIsFinalizedAndPersisted(string command) => RunOnDispatcher(async () => {
        var controller = CreateController(() => throw new AssertionException("Rejected command reached runner."));
        _adapter.BeginRuntimeRefresh(_workspace.FolderPath);
        var outcome = await controller.ExecutePromptAsync(command, false, false);
        await _conversation.WaitForPendingSavesAsync();
        Assert.Multiple(() => {
            Assert.That(_runnerCalls, Is.Zero);
            Assert.That(_finalized, Is.EqualTo(_turns));
            Assert.That(_thread.CurrentTurn, Is.Null);
            Assert.That(Reopen().Turns.Single().ResponseText, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(Reopen().Turns.Single().CompletedAt, Is.Not.Null);
            // Like other local-command admission rejections, rendered guidance is handled,
            // not an attempted execution failure.
            Assert.That(outcome.Status, Is.EqualTo(PromptDispatchStatus.Succeeded));
            Assert.That(outcome.FailureKind, Is.EqualTo(PromptDispatchFailureKind.None));
            Assert.That(controller.LastDispatchSucceeded, Is.True);
        });
    });

    [TestCase("/roster add rai")]
    [TestCase("/cast")]
    [TestCase("/hire")]
    public void DeclinedCastingConfirmationStillFinalizesAndPersistsTurn(string command) => RunOnDispatcher(async () => {
        var controller = CreateController(() => throw new AssertionException("Declined command reached runner."),
            confirm: false, submission: VerifiedSubmission());
        var outcome = await controller.ExecutePromptAsync(command, false, false);
        await _conversation.WaitForPendingSavesAsync();
        Assert.Multiple(() => {
            Assert.That(_runnerCalls, Is.Zero);
            Assert.That(_finalized, Is.EqualTo(_turns));
            Assert.That(_thread.CurrentTurn, Is.Null);
            Assert.That(Reopen().Turns.Single().Prompt, Is.EqualTo(command));
            Assert.That(Reopen().Turns.Single().CompletedAt, Is.Not.Null);
            Assert.That(Reopen().Turns.Single().ResponseText,
                Does.Contain(SquadCastingService.MutationDisclosure).And.Contain("Casting cancelled"));
            Assert.That(outcome.Status, Is.EqualTo(PromptDispatchStatus.Succeeded));
            Assert.That(controller.LastDispatchSucceeded, Is.True);
        });
    });

    [Test]
    public void CastMenuAwaitsDialogDispatchAndPersistsDelayedCompletion() => RunOnDispatcher(async () => {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "squad-dash.slnx")))
            directory = directory.Parent;
        Assert.That(directory, Is.Not.Null);
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "SquadDash", "MainWindow.xaml.cs"));
        var start = source.IndexOf("castMenuItem.Click +=", StringComparison.Ordinal);
        var end = source.IndexOf("WorkspaceMenuItem.Items.Add(castMenuItem)", start, StringComparison.Ordinal);
        Assert.That(source[start..end],
            Does.Contain("async (_, _)").And.Contain("await _pec.ExecutePromptAsync(\"/cast\", addToHistory: false, clearPromptBox: false)"));

        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task, submission: VerifiedSubmission());
        var execution = controller.ExecutePromptAsync("/cast", addToHistory: false, clearPromptBox: false);
        var origin = _turns.Single();
        var later = BeginTurn("later menu turn");
        AppendLine("later response", null);
        Assert.That(execution.IsCompleted, Is.False);
        runner.SetResult(new SquadCommandResult(true, 0, "", "", "menu result"));
        Assert.That((await execution).Succeeded, Is.True);
        Assert.Multiple(() => {
            Assert.That(_finalized, Is.EqualTo(new[] { origin }));
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("later response"));
            Assert.That(Reopen().Turns.Single(turn => turn.Prompt == "/cast").ResponseText, Does.Contain("menu result"));
        });
    });

    [Test]
    public void DirectDialogSubmissionPersistsDelayedResultWithoutAmbientTurn() => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task);
        var execution = controller.SubmitCastAgentAsync(VerifiedSubmission());
        Assert.That(_thread.CurrentTurn, Is.Null);
        Assert.That(execution.IsCompleted, Is.False);
        var later = BeginTurn("later direct-submission turn");
        AppendLine("later response", null);
        runner.SetResult(new SquadCommandResult(false, 1, "", "", "direct submission diagnostic"));
        await execution;
        Assert.Multiple(() => {
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("later response"));
            Assert.That(Reopen().Turns.Single(turn => turn.Prompt == "/cast").ResponseText,
                Does.Contain("direct submission diagnostic").And.Contain(SquadCastingService.MutationDisclosure));
            Assert.That(Reopen().Turns.Single(turn => turn.Prompt == "/cast").CompletedAt, Is.Not.Null);
        });
    });

    [TestCase("/cast")]
    [TestCase("/hire")]
    public void StaleDialogAdmissionIsOwnedAndPersisted(string command) => RunOnDispatcher(async () => {
        var submission = VerifiedSubmission();
        var controller = CreateController(() => throw new AssertionException("Stale dialog reached runner."),
            submission: submission);
        _adapter.BeginRuntimeRefresh(_workspace.FolderPath);
        var later = BeginTurn("unrelated existing prompt");
        AppendLine("existing response", null);
        _running = true;
        var outcome = await controller.ExecutePromptAsync(command, false, false);
        Assert.Multiple(() => {
            Assert.That(_runnerCalls, Is.Zero);
            Assert.That(outcome.Succeeded, Is.True);
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("existing response"));
            Assert.That(Reopen().Turns.Single(turn => turn.Prompt == command).ResponseText, Does.Contain(SquadRuntimeBinding.StaleMessage));
        });
    });

    [TestCase("/cast")]
    [TestCase("/hire")]
    public void DialogAndPersistenceWaitNeverRedirectLiveProviderOutput(string command) => RunOnDispatcher(async () => {
        TranscriptTurnView? provider = null;
        var submission = VerifiedSubmission();
        var controller = CreateController(() => throw new AssertionException("Busy dialog reached runner."),
            showDialog: appendLine => {
                Assert.That(_thread.CurrentTurn, Is.SameAs(provider));
                AppendLine("provider output during dialog", null);
                appendLine("dialog admission message", null);
                Assert.That(_thread.CurrentTurn, Is.SameAs(provider));
                return submission;
            });
        provider = BeginTurn("provider prompt");
        _running = true;
        var saveGate = typeof(TranscriptConversationManager).GetField("_conversationStoreSaveGate",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_conversation)!;
        Task<PromptDispatchOutcome> execution;
        lock (saveGate) {
            execution = controller.ExecutePromptAsync(command, false, false);
            Assert.That(execution.IsCompleted, Is.False, "The real store write is waiting on the save gate.");
            Assert.That(_thread.CurrentTurn, Is.SameAs(provider));
            AppendLine("provider output during persistence", null);
        }
        Assert.That((await execution).Succeeded, Is.True);
        var response = Reopen().Turns.Single(turn => turn.Prompt == command).ResponseText;
        Assert.Multiple(() => {
            Assert.That(_thread.CurrentTurn, Is.SameAs(provider));
            Assert.That(response, Does.Contain("dialog admission message").And.Contain("Finish the current operation"));
            Assert.That(response, Does.Not.Contain("provider output"));
            Assert.That(provider.ResponseTextBuilder.ToString(),
                Does.Contain("provider output during dialog").And.Contain("provider output during persistence"));
            Assert.That(provider.ResponseTextBuilder.ToString(), Does.Not.Contain("dialog admission message"));
        });
    });

    [TestCase("/cast list", false)]
    [TestCase("/cast list", true)]
    [TestCase("/cast", false)]
    [TestCase("/hire", true)]
    [TestCase("/roster add rai", true)]
    public void ConfirmedClearInvalidatesDelayedCastingWithoutResurrectingTurns(
        string command, bool replacementTurn) => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task, submission: VerifiedSubmission());
        var execution = controller.ExecutePromptAsync(command, false, false);
        var origin = _turns.Single();
        var clear = typeof(PromptExecutionController).GetMethod("HandleClearConfirmed",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.That(clear.Invoke(controller, ["/clear", false]), Is.True);
        await _conversation.WaitForPendingSavesAsync();
        var cleared = Reopen();
        Assert.That(cleared.Turns, Is.Empty);
        Assert.That(cleared.ClearedAt, Is.Not.Null);
        Assert.That(cleared.SessionId, Is.EqualTo("prepared-after-clear"));
        TranscriptTurnView? later = null;
        if (replacementTurn) {
            later = BeginTurn("replacement conversation prompt");
            AppendLine("replacement response", null);
            _conversation.SaveTranscriptTurnToConversation(later, DateTimeOffset.Now, "local-command-execute");
            await _conversation.WaitForPendingSavesAsync();
        }
        runner.SetResult(new SquadCommandResult(true, 0, "", "", "obsolete casting result"));
        var outcome = await execution;
        var reopened = Reopen();
        Assert.Multiple(() => {
            Assert.That(outcome.Succeeded, Is.False);
            Assert.That(outcome.Error, Does.Contain("originating conversation changed"));
            Assert.That(controller.LastDispatchSucceeded, Is.False);
            Assert.That(_finalized, Does.Not.Contain(origin));
            Assert.That(origin.PersistedRecord, Is.Null);
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(reopened.Turns.Any(turn => turn.Prompt == command), Is.False);
            Assert.That(reopened.SessionId, Is.EqualTo(cleared.SessionId));
        });
        if (later is null) {
            Assert.That(reopened.Turns, Is.Empty);
            Assert.That(reopened.ClearedAt, Is.EqualTo(cleared.ClearedAt));
        }
        else {
            Assert.That(reopened.Turns.Single().ResponseText, Is.EqualTo("replacement response"));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("replacement response"));
        }
    });

    [Test]
    public void ClearWithUnchangedSessionInvalidatesCastingGenerationBeforeViewReset() => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task);
        var sessionId = _conversation.CurrentSessionId;
        var workstreamId = _conversation.ConversationState.WorkstreamStableId;
        var generation = _conversation.ConversationGeneration;
        var execution = controller.ExecutePromptAsync("/cast list", false, false);
        _conversation.ClearAndPersist(_workspace.FolderPath, sessionId);
        Assert.Multiple(() => {
            Assert.That(_conversation.CurrentSessionId, Is.EqualTo(sessionId));
            Assert.That(_conversation.ConversationState.WorkstreamStableId, Is.EqualTo(workstreamId));
            Assert.That(_conversation.ConversationGeneration, Is.Not.EqualTo(generation));
        });
        runner.SetResult(new SquadCommandResult(true, 0, "", "", "obsolete same-session result"));
        Assert.That((await execution).Succeeded, Is.False);
        Assert.Multiple(() => {
            Assert.That(_finalized, Is.Empty);
            Assert.That(Reopen().Turns, Is.Empty);
            Assert.That(Reopen().ClearedAt, Is.Not.Null);
            Assert.That(_thread.CurrentTurn, Is.Null);
        });
    });

    [TestCase(false)]
    [TestCase(true)]
    public void ConversationReloadInvalidatesCastingEvenWhenReturningToOrigin(bool switchWorkstream) => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task);
        var store = _conversation.ConversationStore;
        var originalId = _conversation.ConversationState.WorkstreamStableId!;
        var execution = controller.ExecutePromptAsync("/cast list", false, false);
        if (switchWorkstream) {
            var other = store.CreateWorkstream(_workspace.FolderPath, "Replacement");
            await _conversation.LoadWorkstreamForExecutionAsync(other.StableId);
        }
        await _conversation.LoadWorkstreamForExecutionAsync(originalId);
        var later = BeginTurn("after conversation reload");
        AppendLine("reloaded response", null);
        runner.SetResult(new SquadCommandResult(true, 0, "", "", "obsolete reloaded result"));
        Assert.That((await execution).Succeeded, Is.False);
        _conversation.SaveTranscriptTurnToConversation(later, DateTimeOffset.Now, "local-command-execute");
        await _conversation.WaitForPendingSavesAsync();
        var reopened = new WorkspaceConversationStore(_storeRoot).LoadWorkstream(_workspace.FolderPath, originalId, markViewed: false);
        Assert.Multiple(() => {
            Assert.That(_finalized, Is.Empty);
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("reloaded response"));
            Assert.That(reopened.Turns.Single().ResponseText, Is.EqualTo("reloaded response"));
        });
    });

    [TestCase("/roster add rai", false)]
    [TestCase("/cast", false)]
    [TestCase("/hire", true)]
    public void DelayedMutationCannotRefreshReplacementWorkspace(string command, bool returnToOrigin) => RunOnDispatcher(async () => {
        var resolver = UseRealAdapter();
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task, submission: VerifiedSubmission(), useProductionRefresh: true,
            castingService: new SquadCastingService(new CastingCommands(() => runner.Task), resolver));
        var originFolder = _workspace.FolderPath;
        var originBinding = _adapter.RuntimeBinding!;
        var execution = controller.ExecutePromptAsync(command, false, false);
        var origin = _turns.Single();
        SwitchWorkspace(Path.Combine(_root, "replacement"));
        if (returnToOrigin)
            SwitchWorkspace(originFolder);
        var replacementBinding = _adapter.RuntimeBinding!;
        var later = BeginTurn("replacement prompt");
        AppendLine("replacement response", null);
        _conversation.SaveTranscriptTurnToConversation(later, DateTimeOffset.Now, "local-command-execute");
        await _conversation.WaitForPendingSavesAsync();
        var uiBeforeCompletion = _uiEvents.ToArray();

        // Simulate partial CLI writes in A after the host has selected B.
        WriteUnqualifiedCastingState(originFolder);
        runner.SetResult(new SquadCommandResult(false, 1, "", "", "obsolete partial mutation"));
        var outcome = await execution;
        await _conversation.WaitForPendingSavesAsync();
        Assert.Multiple(() => {
            Assert.That(resolver.Workspaces, Is.Empty, "Stale cleanup must not even begin a shared refresh.");
            Assert.That(_adapter.RuntimeBinding, Is.SameAs(replacementBinding));
            Assert.That(replacementBinding.IsCurrent(), Is.True);
            Assert.That(originBinding.IsCurrent(), Is.False);
            Assert.That(_uiEvents, Is.EqualTo(uiBeforeCompletion));
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("replacement response"));
            Assert.That(origin.ResponseTextBuilder.ToString(), Does.Not.Contain("obsolete partial mutation"));
            Assert.That(origin.PersistedRecord, Is.Null);
            Assert.That(_finalized, Does.Not.Contain(origin));
            Assert.That(Reopen().Turns.Single().ResponseText, Is.EqualTo("replacement response"));
            Assert.That(new WorkspaceConversationStore(_storeRoot).Load(originFolder).Turns.Any(t => t.Prompt == command), Is.False);
            Assert.That(outcome.Succeeded, Is.False);
            Assert.That(controller.LastDispatchSucceeded, Is.False);
        });
    });

    [TestCase("/roster add rai", false, false)]
    [TestCase("/cast", false, false)]
    [TestCase("/hire", true, false)]
    [TestCase("/cast", false, true)]
    public void DelayedRealAdapterRefreshCannotPublishOrTouchReplacementUi(
        string command, bool returnToOrigin, bool refreshFails) => RunOnDispatcher(async () => {
        var resolver = UseRealAdapter();
        var refresh = new TaskCompletionSource<ResolvedCliCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
        resolver.Resolve = _ => refresh.Task;
        var controller = CreateController(
            () => Task.FromResult(new SquadCommandResult(true, 0, "", "", "origin mutation completed")),
            submission: VerifiedSubmission(), useProductionRefresh: true,
            castingService: new SquadCastingService(new CastingCommands(
                () => Task.FromResult(new SquadCommandResult(true, 0, "", "", "origin mutation completed"))), resolver));
        var originFolder = _workspace.FolderPath;
        var execution = controller.ExecutePromptAsync(command, false, false);
        var origin = _turns.Single();
        Assert.That(resolver.Workspaces, Is.EqualTo(new[] { originFolder }));
        Assert.That(execution.IsCompleted, Is.False);
        SwitchWorkspace(Path.Combine(_root, "replacement"));
        if (returnToOrigin)
            SwitchWorkspace(originFolder);
        var replacementBinding = _adapter.RuntimeBinding!;
        var later = BeginTurn("replacement during refresh");
        AppendLine("replacement response", null);
        _conversation.SaveTranscriptTurnToConversation(later, DateTimeOffset.Now, "local-command-execute");
        await _conversation.WaitForPendingSavesAsync();
        var uiBeforeCompletion = _uiEvents.ToArray();
        if (refreshFails)
            refresh.SetException(new IOException("obsolete refresh failure"));
        else
            refresh.SetResult(SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        var outcome = await execution;
        await _conversation.WaitForPendingSavesAsync();
        Assert.Multiple(() => {
            Assert.That(_adapter.RuntimeBinding, Is.SameAs(replacementBinding));
            Assert.That(replacementBinding.IsCurrent(), Is.True);
            Assert.That(_uiEvents, Is.EqualTo(uiBeforeCompletion));
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("replacement response"));
            Assert.That(origin.ResponseTextBuilder.ToString(), Does.Not.Contain("obsolete refresh failure"));
            Assert.That(origin.PersistedRecord, Is.Null);
            Assert.That(_finalized, Does.Not.Contain(origin));
            Assert.That(Reopen().Turns.Single().ResponseText, Is.EqualTo("replacement response"));
            Assert.That(new WorkspaceConversationStore(_storeRoot).Load(originFolder).Turns.Any(t => t.Prompt == command), Is.False);
            Assert.That(outcome.Succeeded, Is.False);
            Assert.That(controller.LastDispatchSucceeded, Is.False);
        });
    });

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void RealAdapterRejectsStaleCastingRefreshBeforeResolution(
        bool invalidateOrigin, bool returnToOrigin) => RunOnDispatcher(async () => {
        var resolver = UseRealAdapter();
        var origin = _adapter.RuntimeBinding!;
        if (invalidateOrigin)
            Assert.That(origin.InvalidateIfCurrent!(), Is.True);
        var replacement = SquadRuntimeCapabilityConsistencyTests.Publish(_adapter, Path.Combine(_root, "replacement"),
            SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0"));
        if (returnToOrigin)
            replacement = SquadRuntimeCapabilityConsistencyTests.Publish(_adapter, origin.WorkspaceDirectory,
                SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        Assert.That(await _adapter.RefreshCastingRuntimeAsync(origin), Is.False);
        Assert.Multiple(() => {
            Assert.That(resolver.Workspaces, Is.Empty);
            Assert.That(_adapter.RuntimeBinding, Is.SameAs(replacement));
            Assert.That(replacement.IsCurrent(), Is.True);
        });
    });

    [TestCase("success")]
    [TestCase("failure")]
    [TestCase("exception")]
    public void RealCastingMutationRefreshesOwnInvalidationAndObservesPartialChanges(string result) => RunOnDispatcher(async () => {
        var resolver = UseRealAdapter();
        var original = _adapter.RuntimeBinding!;
        Assert.That(original.WorkspaceSafety.ProtectCasting, Is.False);
        Task<SquadCommandResult> Mutate() {
            WriteUnqualifiedCastingState(_workspace.FolderPath);
            return result == "exception"
                ? Task.FromException<SquadCommandResult>(new IOException("partial CLI result"))
                : Task.FromResult(new SquadCommandResult(result == "success", result == "success" ? 0 : 1, "", "", "partial CLI result"));
        }
        var controller = CreateController(Mutate, useProductionRefresh: true,
            castingService: new SquadCastingService(new CastingCommands(Mutate), resolver));
        var outcome = await controller.ExecutePromptAsync("/roster add rai", false, false);
        Assert.Multiple(() => {
            Assert.That(outcome.Succeeded, Is.EqualTo(result == "success"));
            Assert.That(resolver.Workspaces, Is.EqualTo(new[] { _workspace.FolderPath }));
            Assert.That(_adapter.RuntimeBinding!.IsCurrent(), Is.True);
            Assert.That(_adapter.RuntimeBinding.WorkspaceSafety.ProtectCasting, Is.True);
            Assert.That(original.IsCurrent(), Is.False);
            Assert.That(_uiEvents, Does.Contain("cards").And.Contain("sidebar").And.Contain("controls"));
            Assert.That(Reopen().Turns.Single().ResponseText, Does.Contain("partial CLI result"));
        });
    });

    [TestCase("/cast list")]
    [TestCase("/roster add rai")]
    [TestCase("/cast")]
    [TestCase("/hire")]
    public void ProductionResumeRoundTripInvalidatesDelayedCasting(string command) => RunOnDispatcher(async () => {
        var resolver = UseRealAdapter();
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task, submission: VerifiedSubmission(), useProductionRefresh: true);
        _conversation.CurrentSessionId = "session-two";
        _conversation.CurrentSessionId = "session-one";
        Assert.That(_conversation.TryResumeSession("session-one").Succeeded, Is.True);
        await _conversation.WaitForPendingSavesAsync();
        var generation = _conversation.ConversationGeneration;
        var execution = controller.ExecutePromptAsync(command, false, false);
        var origin = _turns.Single();
        Assert.That((await controller.ExecutePromptAsync("/resume session-two", false, false)).Succeeded, Is.True);
        Assert.That(_conversation.CurrentSessionId, Is.EqualTo("session-two"));
        Assert.That((await controller.ExecutePromptAsync("/resume session-one", false, false)).Succeeded, Is.True);
        Assert.That(_conversation.CurrentSessionId, Is.EqualTo("session-one"));
        Assert.That(_conversation.ConversationGeneration, Is.Not.EqualTo(generation));
        await _conversation.WaitForPendingSavesAsync();
        var persistedBefore = Reopen();
        var later = BeginTurn("after resume round trip");
        AppendLine("replacement response", null);
        var uiBeforeCompletion = _uiEvents.ToArray();
        runner.SetResult(new SquadCommandResult(true, 0, "", "", "obsolete session result"));
        var outcome = await execution;
        await _conversation.WaitForPendingSavesAsync();
        var reopened = Reopen();
        Assert.Multiple(() => {
            Assert.That(outcome.Succeeded, Is.False);
            Assert.That(outcome.Error, Does.Contain("originating conversation changed"));
            Assert.That(controller.LastDispatchSucceeded, Is.False);
            Assert.That(origin.ResponseTextBuilder.ToString(), Does.Not.Contain("obsolete session result"));
            Assert.That(origin.PersistedRecord, Is.Null);
            Assert.That(_finalized, Does.Not.Contain(origin));
            Assert.That(_thread.CurrentTurn, Is.SameAs(later));
            Assert.That(later.ResponseTextBuilder.ToString(), Is.EqualTo("replacement response"));
            Assert.That(_uiEvents, Is.EqualTo(uiBeforeCompletion));
            Assert.That(resolver.Workspaces, Is.Empty);
            Assert.That(reopened.SessionId, Is.EqualTo("session-one"));
            Assert.That(reopened.Turns.Select(t => (t.Prompt, t.ResponseText)),
                Is.EqualTo(persistedBefore.Turns.Select(t => (t.Prompt, t.ResponseText))));
            Assert.That(reopened.Turns.Any(t => t.Prompt == command || t.ResponseText.Contains("obsolete session result")), Is.False);
        });
    });

    [Test]
    public void SessionSetterInvalidatesOnlyActualPointerTransitions() => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task);
        _conversation.CurrentSessionId = "session-one";
        var generation = _conversation.ConversationGeneration;
        var execution = controller.ExecutePromptAsync("/cast list", false, false);
        _conversation.CurrentSessionId = " session-one ";
        Assert.That(_conversation.ConversationGeneration, Is.EqualTo(generation));
        Assert.That(_conversation.TryResumeSession("unknown").Succeeded, Is.False);
        Assert.That(_conversation.ConversationGeneration, Is.EqualTo(generation));
        _conversation.CurrentSessionId = null;
        _conversation.CurrentSessionId = "session-one";
        Assert.That(_conversation.ConversationGeneration, Is.Not.EqualTo(generation));
        runner.SetResult(new SquadCommandResult(true, 0, "", "", "obsolete setter result"));
        Assert.That((await execution).Succeeded, Is.False);
        Assert.That(_turns.Single().ResponseTextBuilder.ToString(), Does.Not.Contain("obsolete setter result"));
        Assert.That(Reopen().Turns, Is.Empty);
    });

    [TestCase("success")]
    [TestCase("failure")]
    [TestCase("exception")]
    public void DelayedCastingDispatchOutcomeControlsWorkstreamCompletion(string result) => RunOnDispatcher(async () => {
        var runner = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = CreateController(() => runner.Task);
        var host = new PromptQueueCoordinator(new PromptQueue());
        host.ConfigureWorkstreams(_conversation.ConversationStore, _workspace.FolderPath, () => true);
        controller.WorkstreamCoordinator = host;
        host.Queue.Enqueue("/cast list", 1);
        var item = host.Queue.Items.Single();
        controller.CurrentDispatchedItem = item;
        await controller.BeginContinuousExecutionAsync();
        var execution = controller.ExecutePromptAsync("/cast list", false, false);
        Assert.Multiple(() => {
            Assert.That(_runnerCalls, Is.EqualTo(1));
            Assert.That(execution.IsCompleted, Is.False);
            Assert.That(controller.LastDispatchSucceeded, Is.False);
            Assert.That(host.RunningWorkstreamId, Is.Not.Null);
            Assert.That(item.IsClaimed, Is.True);
        });
        if (result == "exception")
            runner.SetException(new IOException("delayed execution exception"));
        else
            runner.SetResult(new SquadCommandResult(result == "success", result == "success" ? 0 : 1, "", "", "delayed " + result));
        var outcome = await execution;
        await controller.EndContinuousExecutionAsync(outcome.Succeeded);
        Assert.Multiple(() => {
            Assert.That(outcome.Succeeded, Is.EqualTo(result == "success"));
            Assert.That(outcome.FailureKind, Is.EqualTo(result == "success" ? PromptDispatchFailureKind.None : PromptDispatchFailureKind.ProviderFailure));
            Assert.That(controller.LastDispatchSucceeded, Is.EqualTo(result == "success"));
            Assert.That(host.RunningWorkstreamId, Is.Null);
            Assert.That(item.IsClaimed, Is.False);
            Assert.That(Reopen().Turns.Single().CompletedAt, Is.Not.Null);
            Assert.That(Reopen().Turns.Single().ResponseText, Does.Contain("delayed"));
        });
        if (result == "success")
            Assert.That(host.Queue.Items, Is.Empty);
        else {
            Assert.That(host.Queue.Items, Is.EqualTo(new[] { item }));
            Assert.That(item.DispatchError, Is.Not.Empty);
            Assert.That(host.Queue.GetAutoDispatchCandidate(null, false), Is.Null);
        }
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

    private CastingResolver UseRealAdapter() {
        var resolver = new CastingResolver();
        _adapter = new SquadCliAdapter(new WorkspacePathsProvider(_workspace.FolderPath), resolver);
        SquadRuntimeCapabilityConsistencyTests.Publish(_adapter, _workspace.FolderPath,
            SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        return resolver;
    }

    private void SwitchWorkspace(string folder) {
        Directory.CreateDirectory(Path.Combine(folder, ".squad"));
        File.WriteAllText(Path.Combine(folder, ".squad", "team.md"), "# Replacement team");
        _workspace = new SessionWorkspace(folder, null, null);
        _conversation.ConversationState = _conversation.ConversationStore.Load(folder);
        _thread.CurrentTurn = null;
        _thread.Document.Blocks.Clear();
        SquadRuntimeCapabilityConsistencyTests.Publish(_adapter, folder,
            SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0"));
    }

    private static void WriteUnqualifiedCastingState(string folder) {
        Directory.CreateDirectory(Path.Combine(folder, ".squad", "casting"));
        File.WriteAllText(Path.Combine(folder, ".squad", "casting", "registry.json"), """{"managed":true}""");
    }

    private CastAgentWindow.CastAgentSubmission VerifiedSubmission() =>
        CastAgentWindow.CreateVerifiedSubmission("Test", "Bob", "Engineer", null, _adapter.RuntimeBinding!);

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
        Func<Task<SquadCommandResult>> runner, bool confirm = true, Func<Task>? refresh = null,
        CastAgentWindow.CastAgentSubmission? submission = null,
        Func<Action<string, Brush?>, CastAgentWindow.CastAgentSubmission?>? showDialog = null,
        bool useProductionRefresh = false, SquadCastingService? castingService = null) {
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
            workspaceContext: new WorkspaceContext(() => _workspace),
            promptBoxState: new PromptBoxState(() => _uiEvents.Add("focus")),
            transcriptSink: sink, agentRosterView: new AgentRosterController(() => [], () => null),
            conversationManager: _conversation, backgroundTaskPresenter: background, squadCliAdapter: _adapter,
            getIsPromptRunning: () => _running, setIsPromptRunning: value => _running = value,
            getIsClosing: () => false, getRestartPending: () => false, close: () => { },
            getPendingRoutingRepairRecheck: () => false, setPendingRoutingRepairRecheck: _ => { },
            getPendingSupplementalInstruction: () => null, clearPendingSupplementalInstruction: () => { },
            getPendingQuickReplyRoutingInstruction: () => null, getPendingQuickReplyRouteMode: () => null,
            updateInteractiveControlState: () => _uiEvents.Add("controls"), updateLeadAgent: (_, _, _) => { },
            updateSessionState: _ => { }, refreshAgentCards: () => _uiEvents.Add("cards"), refreshSidebar: () => _uiEvents.Add("sidebar"),
            setInstallStatus: _ => { }, canShowOwnedWindow: () => false, showTextWindow: (_, _) => { },
            clearSessionView: () => {
                _conversation.ResetVirtualWindow();
                _thread.CurrentTurn = null;
                _thread.Document.Blocks.Clear();
            }, showTasksStatusWindow: () => { }, hideTasksStatusWindow: () => { },
            showApprovalWindow: () => { }, showLiveTraceWindow: () => { }, showScreenshotHealthWindow: () => { },
            runDoctor: () => { }, showCastAgentWindow: showDialog ?? (_ => submission),
            enqueuePrompt: (_, _) => throw new AssertionException("Unexpected legacy fallback."),
            showScreenshotOverlay: () => { }, triggerCodeHealthCycle: () => { },
            showRuntimeIssue: _ => new WorkspaceIssuePresentation("test", "test"), clearRuntimeIssue: () => { },
            waitForRoutingRepairSettleAsync: () => Task.CompletedTask, maybePublishRoutingIssue: (_, _) => { },
            promptHealthTimer: new DispatcherTimer(), waitForBridgeUiEventsAppliedAsync: () => Task.CompletedTask,
            getModelObservedThisSession: () => false, workspacePaths: new WorkspacePathsProvider(_workspace.FolderPath),
            prepareSessionAsync: (_, _, _) => Task.FromResult("prepared-after-clear"),
            executeCastingAsync: (binding, request) => {
                _runnerCalls++;
                return castingService?.ExecuteAsync(binding, request) ?? runner();
            },
            confirmCasting: _ => confirm,
            refreshCastingAsync: useProductionRefresh ? null : _ => refresh?.Invoke() ?? Task.CompletedTask);
    }

    private sealed class CastingCommands(Func<Task<SquadCommandResult>> run) : ISquadCommandRunner {
        public Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string activeDirectory) =>
            throw new AssertionException("Casting must use its captured candidate.");
        public Task<SquadCommandResult> RunAsync(ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments) => run();
    }

    private sealed class CastingResolver : ISquadCliResolutionService {
        public List<string> Workspaces { get; } = [];
        public Func<string, Task<ResolvedCliCandidate>> Resolve { get; set; } =
            _ => Task.FromResult(SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir) {
            Workspaces.Add(workspaceDir);
            return Resolve(workspaceDir);
        }
        public Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string workspaceDir) => ResolveAsync(workspaceDir);
        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate input) => Task.FromResult(input);
    }

    private sealed class WorkspaceContext(Func<SessionWorkspace> workspace) : IWorkspaceContext {
        public SessionWorkspace GetCurrentWorkspace() => workspace();
        public ApplicationSettingsSnapshot GetSettingsSnapshot() => throw new AssertionException("Unexpected settings read.");
    }

    private sealed class PromptBoxState(Action focus) : IPromptBoxState {
        public void ClearPromptTextBox() { }
        public void FocusPromptTextBox() => focus();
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

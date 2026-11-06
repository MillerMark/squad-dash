namespace SquadDash.Tests;

[TestFixture]
internal sealed class PromptQueueWorkstreamTests {
    private TestWorkspace _sandbox = null!;
    private WorkspaceConversationStore _store = null!;
    private PromptQueueCoordinator _host = null!;
    private string _folder = null!;
    private string _a = null!;
    private string _b = null!;
    private bool _idle;

    [SetUp]
    public void SetUp() {
        _sandbox = new();
        _folder = _sandbox.GetPath("repo");
        Directory.CreateDirectory(_folder);
        _store = new(_sandbox.GetPath("private"));
        _a = _store.Load(_folder).WorkstreamStableId!;
        _b = Guid.NewGuid().ToString("D");
        _store.SaveWorkstream(_folder, _b, WorkspaceConversationState.Empty);
        _idle = true;
        _host = new(new PromptQueue());
        _host.ConfigureWorkstreams(_store, _folder, () => _idle);
    }

    [TearDown]
    public void TearDown() {
        _idle = true;
        if (_host.RunningWorkstreamId is not null) {
            _host.IsContinuousExecution = false;
            _host.FinishWorkstreamDispatch(false);
        }
        _sandbox.Dispose();
    }

    private PromptQueueItem Enqueue(string text = "prompt", bool system = false) {
        _host.Queue.Enqueue(text, _host.NextSequenceNumber(), isSystemInjected: system);
        return _host.Queue.Items[^1];
    }

    [Test]
    public void DraftFollowsViewed_QueuedTargetFreezes_RetargetPersistsWithoutReordering() {
        Assert.That(_host.ExecutionWorkstreamId, Is.EqualTo(_a));
        var first = Enqueue("already typed");
        _host.SelectViewedWorkstream(_b);
        var second = Enqueue("another");
        Assert.That(_host.DraftTargetWorkstreamId, Is.EqualTo(_b));
        Assert.That(first.TargetWorkstreamStableId, Is.EqualTo(_a));
        _host.RetargetQueuedItem(first.Id, _b);
        _host.SelectDraftTarget(_a);
        Assert.Multiple(() => {
            Assert.That(_host.ViewedWorkstreamId, Is.EqualTo(_a));
            Assert.That(_host.Queue.Items, Is.EqualTo(new[] { first, second }));
            Assert.That(first.TargetWorkstreamStableId, Is.EqualTo(_b));
            Assert.That(new WorkspaceConversationStore(_sandbox.GetPath("private"))
                .LoadWorkstreams(_folder).Queue.Entries.Select(e => e.TargetWorkstreamStableId),
                Is.EqualTo(new[] { _b, _b }));
        });
    }

    [Test]
    public async Task Dispatch_ClaimsBeforeActivation_NotifiesBeforeSend_AndWaitsForFullIdle() {
        var item = Enqueue();
        var order = new List<string>();
        _host.RunningWorkstreamChanged += () => order.Add("running");
        _host.LastRunWorkstreamChanged += () => order.Add("last-run");
        _host.CoordinatorActivationRequested += request => {
            Assert.That(request, Is.EqualTo(new WorkstreamActivationRequest(_a, true, true, true)));
            order.Add("focus-flash");
        };
        _host.QueuedIndicatorsChanged += () => order.Add("indicators");
        await _host.BeginWorkstreamDispatchAsync(item.TargetWorkstreamStableId!, item, _ => {
            Assert.That(item.IsClaimed, Is.True);
            Assert.That(_host.Queue.WaitingItems, Is.Empty,
                "claimed work remains internally owned but is no longer presented as waiting");
            Assert.That(_host.RunningWorkstreamId, Is.EqualTo(_a));
            order.Add("session");
            return Task.CompletedTask;
        });
        order.Add("send");
        Assert.That(order, Is.EqualTo(new[] { "running", "session", "last-run", "focus-flash", "indicators", "send" }));
        _idle = false;
        Assert.Throws<InvalidOperationException>(() => _host.FinishWorkstreamDispatch(true));
        Assert.That(_host.RunningWorkstreamId, Is.EqualTo(_a));
        Assert.That(item.IsClaimed, Is.True);
        Assert.That(_host.Queue.WaitingItems, Is.Empty);
        Assert.That(WorkspaceExecutionLease.TryAcquire(_folder), Is.Null);
        _idle = true;
        _host.FinishWorkstreamDispatch(true);
        Assert.That(_host.Queue.Items, Is.Empty);
        Assert.That(_host.ExecutionWorkstreamId, Is.EqualTo(_a));
    }

    [Test]
    public async Task Ownership_IsAtomicAcrossAsyncActivationAndIndependentHostInstances() {
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatch = _host.BeginWorkstreamDispatchAsync(_a, null, _ => activated.Task);
        var other = new PromptQueueCoordinator(new PromptQueue());
        other.ConfigureWorkstreams(new WorkspaceConversationStore(_sandbox.GetPath("other-private")), _folder, () => true);
        try {
            Assert.ThrowsAsync<InvalidOperationException>(() =>
                _host.BeginWorkstreamDispatchAsync(_b, null, _ => Task.CompletedTask));
            Assert.ThrowsAsync<InvalidOperationException>(() =>
                other.BeginWorkstreamDispatchAsync(other.DraftTargetWorkstreamId!, null, _ => Task.CompletedTask));
        }
        finally {
            activated.SetResult();
            await dispatch;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedDispatch_RemainsFirstAndCanBeRetargetedAndRetried(bool activationFailure) {
        var first = Enqueue("first");
        var second = Enqueue("second");
        if (activationFailure)
            Assert.ThrowsAsync<IOException>(() => _host.BeginWorkstreamDispatchAsync(_a, first,
                _ => Task.FromException(new IOException("activation failed"))));
        else {
            await _host.BeginWorkstreamDispatchAsync(_a, first, _ => Task.CompletedTask);
            _host.FinishWorkstreamDispatch(false, "provider failed");
        }
        Assert.Multiple(() => {
            Assert.That(_host.Queue.Items, Is.EqualTo(new[] { first, second }));
            Assert.That(_host.Queue.WaitingItems, Is.EqualTo(new[] { first, second }));
            Assert.That(first.IsClaimed, Is.False);
            Assert.That(first.DispatchError, Is.Not.Empty);
            Assert.That(_host.Queue.GetAutoDispatchCandidate(null, false), Is.Null);
        });
        _host.RetargetQueuedItem(first.Id, _b);
        Assert.That(_host.Queue.GetAutoDispatchCandidate(null, false), Is.SameAs(first));
        await _host.BeginWorkstreamDispatchAsync(_b, first, _ => Task.CompletedTask);
        _host.FinishWorkstreamDispatch(true);
        Assert.That(_host.Queue.Items.Single(), Is.SameAs(second));
    }

    [Test]
    public void FailedRetryCandidate_MatchesOnlyTheFirstFailedUserPromptExactly() {
        var first = Enqueue("retry me");
        first.DispatchError = "provider failed";
        var second = Enqueue("later retry");
        second.DispatchError = "provider failed later";

        Assert.Multiple(() => {
            Assert.That(_host.Queue.FindFailedRetryCandidate(" retry me "), Is.SameAs(first));
            Assert.That(_host.Queue.FindFailedRetryCandidate("later retry"), Is.Null,
                "a later failure cannot bypass the first failed queue item");
            Assert.That(_host.Queue.FindFailedRetryCandidate("different"), Is.Null);
        });

        first.IsSystemInjected = true;
        Assert.That(_host.Queue.FindFailedRetryCandidate("retry me"), Is.Null);
    }

    [Test]
    public void MissingTarget_IsNotSubstitutedOrConsumed() {
        var item = Enqueue();
        item.TargetWorkstreamStableId = Guid.NewGuid().ToString("D");
        Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.BeginWorkstreamDispatchAsync(item.TargetWorkstreamStableId, item, _ => Task.CompletedTask));
        Assert.That(item.DispatchError, Does.Contain("missing"));
        Assert.That(_host.Queue.Items.Single(), Is.SameAs(item));
        Assert.That(_host.RunningWorkstreamId, Is.Null);
    }

    [TestCase("claimed")]
    [TestCase("locked")]
    [TestCase("system")]
    public void ManagedItemsCannotBeRetargeted(string kind) {
        var item = Enqueue(system: kind == "system");
        item.IsClaimed = kind == "claimed";
        item.IsLocked = kind == "locked";
        Assert.Throws<InvalidOperationException>(() => _host.RetargetQueuedItem(item.Id, _b));
        Assert.That(item.TargetWorkstreamStableId, Is.EqualTo(_a));
    }

    [Test]
    public async Task SystemContinuationsFollowExecution_NotViewed_LoopRetainsOwnerBetweenTurns() {
        await _host.BeginWorkstreamDispatchAsync(_a, null, _ => Task.CompletedTask);
        _host.IsContinuousExecution = true;
        _host.SelectViewedWorkstream(_b);
        var continuation = Enqueue(system: true);
        Assert.That(continuation.TargetWorkstreamStableId, Is.EqualTo(_a));
        await _host.BeginWorkstreamDispatchAsync(_a, continuation, _ => Task.CompletedTask);
        _host.FinishWorkstreamDispatch(true);
        Assert.That(_host.RunningWorkstreamId, Is.EqualTo(_a));
        Assert.That(WorkspaceExecutionLease.TryAcquire(_folder), Is.Null);
        Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.BeginWorkstreamDispatchAsync(_b, null, _ => Task.CompletedTask));
    }

    [Test]
    public void HoldsEditingAndExplicitPrioritizationArePreserved() {
        var held = Enqueue("held");
        held.IsHeld = true;
        var editing = Enqueue("editing");
        editing.IsEditing = true;
        var first = Enqueue("first eligible");
        var later = Enqueue("later");
        Assert.That(_host.Queue.GetAutoDispatchCandidate(null, false), Is.SameAs(first));
        _host.Queue.MoveToFront(later.Id);
        Assert.That(_host.Queue.GetAutoDispatchCandidate(null, false), Is.SameAs(later));
        Assert.That(_host.Queue.GetAutoDispatchCandidate(null, true), Is.Null);
    }

    [Test]
    public async Task FourNotificationsAreObservable() {
        var targets = 0; var running = 0; var lastRun = 0; var restored = 0;
        _host.QueuedTargetChanged += _ => targets++;
        _host.RunningWorkstreamChanged += () => running++;
        _host.LastRunWorkstreamChanged += () => lastRun++;
        _host.QueueRestored += () => restored++;
        var item = Enqueue();
        _host.RetargetQueuedItem(item.Id, _b);
        _host.NotifyQueueRestored();
        await _host.BeginWorkstreamDispatchAsync(_b, item, _ => Task.CompletedTask);
        _host.FinishWorkstreamDispatch(true);
        Assert.That((targets, running, lastRun, restored), Is.EqualTo((1, 2, 1, 1)));
    }

    [Test]
    public async Task DeletionRejectsRunningQueuedDraftOrLastStream_ButAllowsIdlePeer() {
        _host.SelectViewedWorkstream(_b);
        Assert.That(_host.GetDeletionBlockReason(_b, "typed"), Does.Contain("draft"));
        var queued = Enqueue();
        Assert.That(_host.GetDeletionBlockReason(_b, ""), Does.Contain("queued"));
        _host.Queue.Remove(queued.Id);
        await _host.BeginWorkstreamDispatchAsync(_a, null, _ => Task.CompletedTask);
        Assert.That(_host.GetDeletionBlockReason(_a, ""), Does.Contain("running"));
        _host.DeleteWorkstream(_b, "");
        Assert.That(_host.ViewedWorkstreamId, Is.EqualTo(_a));
        _host.FinishWorkstreamDispatch(true);
        Assert.That(_host.GetDeletionBlockReason(_a, ""), Does.Contain("remain"));
    }

    [Test]
    public void ViewedDeletionSelectsMostRecentRemaining_NotArrayOrder() {
        var c = Guid.NewGuid().ToString("D");
        _store.SaveWorkstream(_folder, c, WorkspaceConversationState.Empty);
        _host.SelectViewedWorkstream(_b);
        _host.SelectViewedWorkstream(c);
        _host.DeleteWorkstream(c, "");
        Assert.That(_host.ViewedWorkstreamId, Is.EqualTo(_b));
        Assert.That(_store.LoadWorkstreams(_folder).ActiveWorkstreamId, Is.EqualTo(_b));
    }

    [Test]
    public void ViewedDeletionFallsBackToDefaultWhenRemainingStreamsHaveNoRecency() {
        var c = Guid.NewGuid().ToString("D");
        _store.SaveWorkstream(_folder, c, WorkspaceConversationState.Empty);
        foreach (var id in new[] { _a, _b })
            _store.SaveWorkstream(_folder, id, _store.LoadWorkstream(_folder, id, markViewed: false)
                with { LastViewedAt = DateTimeOffset.MinValue });
        _host.SelectViewedWorkstream(c);
        _host.DeleteWorkstream(c, "");
        Assert.That(_host.ViewedWorkstreamId, Is.EqualTo(_a));
    }

    [Test]
    public void TrackerRetainsChildrenToolsAndBackgroundShellsPastCoordinatorDone() {
        var tracker = new WorkstreamActivityTracker();
        tracker.Observe(new() { Type = "subagent_started", SessionId = "s", AgentId = "a" });
        tracker.Observe(new() { Type = "tool_start", SessionId = "s", ToolCallId = "t" });
        tracker.Observe(new() { Type = "background_tasks_changed", SessionId = "s",
            BackgroundShells = [new() { ShellId = "shell", Status = "running" }] });
        tracker.Observe(new() { Type = "done" });
        Assert.That(tracker.IsIdle, Is.False);
        tracker.Observe(new() { Type = "subagent_completed", SessionId = "s", AgentId = "a" });
        tracker.Observe(new() { Type = "tool_complete", SessionId = "s", ToolCallId = "t" });
        Assert.That(tracker.IsIdle, Is.False);
        tracker.Observe(new() { Type = "background_tasks_changed", SessionId = "s",
            BackgroundShells = [new() { ShellId = "shell", Status = "completed" }] });
        Assert.That(tracker.IsIdle, Is.True);
    }

    [Test]
    public void CancelledAgentAndRetiredProcessReleaseOnlyTheirOwnActivity() {
        var tracker = new WorkstreamActivityTracker();
        tracker.Observe(new() { Type = "subagent_started", SessionId = "s", AgentId = "a", BridgeProcessGeneration = 1 });
        tracker.Observe(new() { Type = "subagent_tool_start", SessionId = "s", AgentId = "a", ToolCallId = "t", BridgeProcessGeneration = 1 });
        tracker.Observe(new() { Type = "subagent_cancelled", SessionId = "s", AgentId = "a", BridgeProcessGeneration = 1 });
        Assert.That(tracker.IsIdle, Is.True);
        tracker.Observe(new() { Type = "tool_start", SessionId = "s", ToolCallId = "old", BridgeProcessGeneration = 1 });
        tracker.Observe(new() { Type = "tool_start", SessionId = "s", ToolCallId = "new", BridgeProcessGeneration = 2 });
        tracker.RetireProcess(1);
        Assert.That(tracker.IsIdle, Is.False);
        tracker.Observe(new() { Type = "tool_complete", SessionId = "s", ToolCallId = "new", BridgeProcessGeneration = 2 });
        Assert.That(tracker.IsIdle, Is.True);
    }

    [TestCase(null)]
    [TestCase("32700f76-deb7-44cb-8f07-690d7c068c6a")]
    public void MissingPersistedTargetRestoresAsBlockedWithoutDefaultSubstitution(string? missingTarget) {
        var state = _store.Load(_folder) with {
            QueuedPromptEntries = [new("keep me", false, TargetWorkstreamStableId: missingTarget, SourceQueueItemId: "stable")]
        };
        _store.Save(_folder, state);
        _store.SaveWorkstream(_folder, Guid.NewGuid().ToString("D"), WorkspaceConversationState.Empty);
        var restored = new WorkspaceConversationStore(_sandbox.GetPath("private")).LoadWorkstreams(_folder).Queue.Entries.Single();
        var hydrated = new PromptQueueItem {
            Text = restored.Text, TargetWorkstreamStableId = restored.TargetWorkstreamStableId,
            DispatchError = restored.DispatchError
        };
        _host.Queue.EnqueueItem(hydrated);
        Assert.Multiple(() => {
            Assert.That(restored.TargetWorkstreamStableId, Is.EqualTo(missingTarget));
            Assert.That(restored.DispatchError, Does.Contain("missing"));
            Assert.That(restored.SourceQueueItemId, Is.EqualTo("stable"));
            Assert.That(hydrated.TargetWorkstreamStableId, Is.EqualTo(missingTarget));
            Assert.That(_host.Queue.GetAutoDispatchCandidate(null, false), Is.Null);
            Assert.That(_host.Queue.DequeueFirstReady(), Is.Null);
        });
    }

    [Test]
    public void PersistedPressureIgnoresIncompleteAndPreBoundaryTurns_AndSurvivesRetentionAndRestart() {
        var now = DateTimeOffset.UtcNow;
        TranscriptTurnRecord Turn(string prompt, DateTimeOffset start, bool? count = null) =>
            new(start, start.AddSeconds(1), prompt, "", "result", false, []) { CountsTowardsContextPressure = count };
        var state = _store.Load(_folder) with {
            ContextBoundaryOriginAt = now.AddDays(-2),
            CompletedCoordinatorTurnCount = 0,
            Turns = [
                Turn("completed", now.AddDays(-1)),
                Turn("provider loop", now.AddHours(-1), true) with { IsSystemInjected = true },
                Turn("aborted", now.AddHours(-2), false),
                Turn("local command", now.AddHours(-3), false),
                Turn("pre-boundary", now.AddDays(-3)),
                Turn("incomplete", now.AddHours(-4)) with { CompletedAt = null },
                Turn("status fragment", now.AddHours(-5)) with { IsSystemInjected = true },
                Turn("tour", now.AddHours(-6)) with { IsTourInjected = true }
            ]
        };
        var saved = _store.SaveWorkstream(_folder, _a, state);
        Assert.That(saved.CompletedCoordinatorTurnCount, Is.EqualTo(2));
        saved = _store.SaveWorkstream(_folder, _a, saved with {
            Turns = saved.Turns.Select(t => t with { StartedAt = now.AddDays(-40), CompletedAt = now.AddDays(-39) }).ToArray()
        });
        var restored = new WorkspaceConversationStore(_sandbox.GetPath("private")).Load(_folder);
        Assert.That(restored.CompletedCoordinatorTurnCount, Is.EqualTo(2));
        Assert.That(restored.ContextBoundaryOriginAt, Is.EqualTo(state.ContextBoundaryOriginAt));
    }
}

using System.Threading;
using System.Windows;
using System.Windows.Controls;
using NUnit.Framework;

namespace SquadDash.Tests;

// Shares the owned-profile setup/cleanup, not the legacy fixture Start/Complete implementation.
internal sealed partial class WorkstreamReviewSessionTests {
    private sealed class ReviewDispatchHarness : IDisposable {
        public PromptQueueCoordinator Host { get; } = new(new PromptQueue());
        public WorkstreamReviewDispatcher Dispatcher { get; }
        public List<string> Loaded { get; } = [];
        public Func<string, Task>? Loading { get; set; }
        public Func<Task>? Saving { get; set; }
        public bool ExternalIdle { get; set; } = true;
        public string? Workspace { get; set; }
        private bool _disposing;

        public ReviewDispatchHarness(WorkstreamReviewSession session) {
            Workspace = session.WorkspacePath;
            var stored = session.Store.LoadWorkstreams(session.WorkspacePath).Queue;
            Dispatcher = new(Host, () => Workspace, async id => {
                Assert.That(Host.Queue.Items.Single(item => item.IsClaimed).TargetWorkstreamStableId, Is.EqualTo(id));
                Loaded.Add(id);
                if (Loading is not null) await Loading(id);
                session.Store.LoadWorkstream(session.WorkspacePath, id, markViewed: false);
            }, async () => {
                if (Saving is not null) await Saving();
                // Use the coordinator's production queue persistence callback, also used by retargeting.
                Host.Queue.PersistTargetChange!(new PromptQueueItem());
            }, () => (stored.DayCounter ?? 0) + Host.Queue.Count + 1);
            Host.ConfigureWorkstreams(session.Store, session.WorkspacePath,
                () => _disposing || (ExternalIdle && Dispatcher.IsIdle));
            foreach (var entry in stored.Entries)
                Host.Queue.EnqueueItem(new PromptQueueItem {
                    Id = entry.SourceQueueItemId ?? Guid.NewGuid().ToString("N"),
                    Text = entry.Text,
                    TargetWorkstreamStableId = entry.TargetWorkstreamStableId,
                    QueueNumber = entry.QueueNumber,
                    IsDictated = entry.IsDictated,
                    IsSimEntry = entry.IsSimEntry,
                    SimResponse = entry.SimResponse,
                    SourceTag = entry.SourceTag,
                    IsHeld = entry.IsHeld,
                    HoldReason = entry.HoldReason,
                    IsEditing = entry.IsEditing,
                    IsLocked = entry.IsLocked,
                    IsSystemInjected = entry.IsSystemInjected,
                    DispatchError = entry.DispatchError
                });
        }

        public void Dispose() {
            _disposing = true;
            Host.IsContinuousExecution = false;
            if (Host.RunningWorkstreamId is not null)
                Host.FinishWorkstreamDispatch(false, "Test cleanup");
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task ReviewDispatcher_ProductionButtonsClaimStoredTargetAndRemoveOnlyAfterOrderedFinalization() {
        var session = Open("QueuedTargets");
        using (var harness = new ReviewDispatchHarness(session)) {
            var host = harness.Host;
            var dispatcher = harness.Dispatcher;
            var controls = new WorkstreamReviewControls(session.Scenario);
            var first = host.Queue.Items[0];
            var second = host.Queue.Items[1];
            var b = WorkstreamReviewSession.WorkstreamId("B");
            var c = WorkstreamReviewSession.WorkstreamId("C");
            host.SelectViewedWorkstream(c);
            var finalization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? actionTask = null;
            controls.CommandRequested += action => {
                switch (action) {
                    case WorkstreamReviewAction.DispatchFirstWaiting:
                        actionTask = dispatcher.DispatchFirstWaitingAsync();
                        break;
                    case WorkstreamReviewAction.CompleteCoordinator:
                        dispatcher.CompleteCoordinator(() => { });
                        actionTask = Task.CompletedTask;
                        break;
                    case WorkstreamReviewAction.CompleteAgent:
                        actionTask = dispatcher.CompleteAgentAndFinalizationAsync(() => finalization.Task);
                        break;
                }
            };
            void Click(string label) => controls.Children.OfType<Button>()
                .Single(button => Equals(button.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click("Dispatch first waiting queued item");
            await actionTask!;
            Assert.Multiple(() => {
                Assert.That(dispatcher.ActiveItem, Is.SameAs(first));
                Assert.That(first.IsClaimed, Is.True);
                Assert.That(host.Queue.Items, Is.EqualTo(new[] { first, second }));
                Assert.That(harness.Loaded, Is.EqualTo(new[] { b }));
                Assert.That(host.ViewedWorkstreamId, Is.EqualTo(c));
                Assert.That(host.RunningWorkstreamId, Is.EqualTo(b));
                Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).RunningWorkstreamIdentity, Is.EqualTo(b));
                Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Queue.Entries[0].SourceQueueItemId, Is.EqualTo(first.Id));
            });
            Assert.Throws<InvalidOperationException>(() => host.RetargetQueuedItem(first.Id, c));
            Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.CompleteAgentAndFinalizationAsync(() => Task.CompletedTask));
            Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.EnqueueAndDispatchSyntheticAsync("A"));
            Assert.Throws<InvalidOperationException>(WorkstreamReviewSession.ThrowIfProviderExecutionForbidden);
            Assert.That(host.Queue.GetAutoDispatchCandidate(null, false), Is.Null);
            Click("Complete coordinator");
            Assert.That(dispatcher.CoordinatorActive, Is.False);
            Assert.That(dispatcher.AgentActive, Is.True);
            Assert.That(first.IsClaimed, Is.True);
            Assert.Throws<InvalidOperationException>(() => dispatcher.CompleteCoordinator(() => Assert.Fail("Duplicate completion")));
            Assert.Throws<InvalidOperationException>(() => host.FinishWorkstreamDispatch(true));
            Click("Complete agent and finalization");
            Assert.That(actionTask!.IsCompleted, Is.False);
            Assert.That(first.IsClaimed, Is.True);
            Assert.That(WorkspaceExecutionLease.TryAcquire(session.WorkspacePath), Is.Null);
            Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Queue.Entries.Count, Is.EqualTo(2));
            Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.DispatchFirstWaitingAsync());
            finalization.SetResult();
            await actionTask;
            Assert.Multiple(() => {
                Assert.That(first.IsClaimed, Is.False);
                Assert.That(dispatcher.IsIdle, Is.True);
                Assert.That(dispatcher.ActiveItem, Is.Null);
                Assert.That(host.RunningWorkstreamId, Is.Null);
                Assert.That(host.Queue.Items, Is.EqualTo(new[] { second }));
                Assert.That(host.Queue.GetAutoDispatchCandidate(null, false), Is.Null);
                Assert.That(host.Queue.DequeueFirstReady(), Is.Null);
                Assert.That(harness.Loaded, Has.Count.EqualTo(1));
            });
            using var released = WorkspaceExecutionLease.TryAcquire(session.WorkspacePath);
            Assert.That(released, Is.Not.Null);
            Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.CompleteAgentAndFinalizationAsync(() => Task.CompletedTask));
        }
        session = Reopen(session);
        var persisted = session.Store.LoadWorkstreams(session.WorkspacePath);
        Assert.That(persisted.Queue.Entries.Select(entry => entry.TargetWorkstreamStableId),
            Is.EqualTo(new[] { WorkstreamReviewSession.WorkstreamId("C") }));
        Assert.That(persisted.RunningWorkstreamIdentity, Is.Null);
        Assert.That(persisted.LastRunWorkstreamIdentity, Is.EqualTo(WorkstreamReviewSession.WorkstreamId("B")));
        session = Reopen(session, reset: true);
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Queue.Entries.Count, Is.EqualTo(2));
    }

    [TestCaseSource(nameof(ScenarioNames))]
    public async Task ReviewDispatcher_SyntheticActivityUsesDedicatedQueuedItemWithoutConsumingExistingFixture(string scenario) {
        var session = Open(scenario);
        using var harness = new ReviewDispatchHarness(session);
        var before = harness.Host.Queue.Items.ToArray();
        harness.Host.SelectViewedWorkstream(WorkstreamReviewSession.WorkstreamId("C"));
        var item = await harness.Dispatcher.EnqueueAndDispatchSyntheticAsync("A");
        Assert.That(item.Text, Is.EqualTo("Dedicated synthetic A review activity"));
        Assert.That(item.TargetWorkstreamStableId, Is.EqualTo(WorkstreamReviewSession.WorkstreamId("A")));
        Assert.That(item.IsClaimed, Is.True);
        Assert.That(harness.Host.Queue.Items, Is.EqualTo(before.Append(item)));
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Queue.Entries.Last().SourceQueueItemId, Is.EqualTo(item.Id));
        harness.Dispatcher.CompleteCoordinator(() => { });
        await harness.Dispatcher.CompleteAgentAndFinalizationAsync(() => Task.CompletedTask);
        Assert.That(harness.Host.Queue.Items, Is.EqualTo(before));
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Queue.Entries.Select(entry => entry.SourceQueueItemId),
            Is.EqualTo(before.Select(entry => entry.Id)));
    }

    [TestCase("claimed")]
    [TestCase("editing")]
    [TestCase("locked")]
    [TestCase("system")]
    [TestCase("error")]
    [TestCase("other-hold")]
    [TestCase("tour")]
    [TestCase("missing-target")]
    [TestCase("deleted-target")]
    [TestCase("busy")]
    [TestCase("loop")]
    [TestCase("workspace")]
    [TestCase("empty")]
    public void ReviewDispatcher_BlockedHeadNeverDispatchesLaterItemOrViewedTarget(string guard) {
        var session = Open();
        using var harness = new ReviewDispatchHarness(session);
        var first = harness.Host.Queue.Items[0];
        switch (guard) {
            case "claimed": first.IsClaimed = true; break;
            case "editing": first.IsEditing = true; break;
            case "locked": first.IsLocked = true; break;
            case "system": first.IsSystemInjected = true; break;
            case "error": first.DispatchError = "failed"; break;
            case "other-hold": first.HoldReason = "plan-paused"; break;
            case "tour": first.SourceTag = "guided-tour-dummy"; break;
            case "missing-target": first.TargetWorkstreamStableId = null; break;
            case "deleted-target": first.TargetWorkstreamStableId = Guid.NewGuid().ToString("D"); break;
            case "busy": harness.ExternalIdle = false; break;
            case "loop": harness.Host.IsContinuousExecution = true; break;
            case "workspace": harness.Workspace = _repo; break;
            case "empty": harness.Host.Queue.Clear(); break;
        }
        var before = harness.Host.Queue.Items.ToArray();
        Assert.ThrowsAsync<InvalidOperationException>(() => harness.Dispatcher.DispatchFirstWaitingAsync());
        Assert.That(harness.Host.Queue.Items, Is.EqualTo(before));
        Assert.That(harness.Loaded, Is.Empty);
        Assert.That(harness.Host.RunningWorkstreamId, Is.Null);
        Assert.That(harness.Dispatcher.IsIdle, Is.True);
        Assert.That(first.IsClaimed, Is.EqualTo(guard == "claimed"));
    }

    [Test]
    public void ReviewDispatcher_RequiresReviewAndConfiguredWorkspace() {
        var host = new PromptQueueCoordinator(new PromptQueue());
        var dispatcher = new WorkstreamReviewDispatcher(host, () => _repo,
            _ => throw new AssertionException("Must not load"), () => Task.CompletedTask, () => 1);
        Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.DispatchFirstWaitingAsync());
        var session = Open();
        dispatcher = new(host, () => session.WorkspacePath,
            _ => throw new AssertionException("Must not load"), () => Task.CompletedTask, () => 1);
        Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.EnqueueAndDispatchSyntheticAsync("A"));
        Assert.That(host.Queue.Items, Is.Empty);
    }

    [Test]
    public async Task ReviewDispatcher_ActivationFailurePersistsErrorAndExplicitRetargetAllowsRetry() {
        var session = Open();
        using var harness = new ReviewDispatchHarness(session);
        var first = harness.Host.Queue.Items[0];
        harness.Loading = _ => Task.FromException(new IOException("controlled load failure"));
        Assert.ThrowsAsync<IOException>(() => harness.Dispatcher.DispatchFirstWaitingAsync());
        Assert.That(first.IsClaimed, Is.False);
        Assert.That(harness.Dispatcher.ActiveItem, Is.Null);
        Assert.That(harness.Host.Queue.Items[0], Is.SameAs(first));
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Queue.Entries[0].DispatchError,
            Does.Contain("controlled load failure"));
        Assert.ThrowsAsync<InvalidOperationException>(() => harness.Dispatcher.DispatchFirstWaitingAsync());
        harness.Loading = null;
        harness.Host.RetargetQueuedItem(first.Id, WorkstreamReviewSession.WorkstreamId("C"));
        await harness.Dispatcher.DispatchFirstWaitingAsync();
        harness.Dispatcher.CompleteCoordinator(() => { });
        await harness.Dispatcher.CompleteAgentAndFinalizationAsync(() => Task.CompletedTask);
        Assert.That(harness.Host.Queue.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task ReviewDispatcher_FinalizationFailureRetainsClaimAndCanBeRetried() {
        var session = Open();
        using var harness = new ReviewDispatchHarness(session);
        var item = await harness.Dispatcher.DispatchFirstWaitingAsync();
        Assert.Throws<IOException>(() => harness.Dispatcher.CompleteCoordinator(() => throw new IOException("save failed")));
        Assert.That(harness.Dispatcher.CoordinatorActive, Is.True);
        harness.Dispatcher.CompleteCoordinator(() => { });
        Assert.ThrowsAsync<IOException>(() => harness.Dispatcher.CompleteAgentAndFinalizationAsync(
            () => Task.FromException(new IOException("save failed"))));
        Assert.That(item.IsClaimed, Is.True);
        Assert.That(harness.Dispatcher.AgentActive, Is.True);
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Queue.Entries[0].SourceQueueItemId, Is.EqualTo(item.Id));
        await harness.Dispatcher.CompleteAgentAndFinalizationAsync(() => Task.CompletedTask);
        Assert.That(harness.Host.Queue.Items.Contains(item), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReviewDispatcher_FinalQueueSaveKeepsOwnershipUntilSuccess(bool failSave) {
        var session = Open();
        using var harness = new ReviewDispatchHarness(session);
        var item = await harness.Dispatcher.DispatchFirstWaitingAsync();
        harness.Dispatcher.CompleteCoordinator(() => { });
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Saving = () => saving.Task;
        var completion = harness.Dispatcher.CompleteAgentAndFinalizationAsync(() => Task.CompletedTask);
        Assert.That(completion.IsCompleted, Is.False);
        Assert.That(item.IsClaimed, Is.True);
        Assert.That(harness.Dispatcher.IsIdle, Is.False);
        Assert.That(WorkspaceExecutionLease.TryAcquire(session.WorkspacePath), Is.Null);
        Assert.ThrowsAsync<InvalidOperationException>(() => harness.Dispatcher.DispatchFirstWaitingAsync());
        if (failSave) {
            saving.SetException(new IOException("queue save failed"));
            Assert.ThrowsAsync<IOException>(async () => await completion);
            Assert.That(item.IsClaimed, Is.True);
            Assert.That(harness.Dispatcher.AgentActive, Is.True);
            harness.Saving = null;
            await harness.Dispatcher.CompleteAgentAndFinalizationAsync(() => Task.CompletedTask);
        }
        else {
            saving.SetResult();
            await completion;
        }
        Assert.That(harness.Host.RunningWorkstreamId, Is.Null);
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Queue.Entries.Select(entry => entry.SourceQueueItemId),
            Does.Not.Contain(item.Id));
    }

    [Test]
    public async Task ReviewDispatcher_QueueReorderDuringSaveDoesNotSkipNewBlockedHead() {
        var session = Open();
        using var harness = new ReviewDispatchHarness(session);
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Saving = () => saving.Task;
        var dispatch = harness.Dispatcher.DispatchFirstWaitingAsync();
        var second = harness.Host.Queue.Items[1];
        second.IsEditing = true;
        harness.Host.Queue.MoveToFront(second.Id);
        saving.SetResult();
        Assert.ThrowsAsync<InvalidOperationException>(async () => await dispatch);
        Assert.That(harness.Loaded, Is.Empty);
        Assert.That(harness.Host.Queue.Items[0], Is.SameAs(second));
        Assert.That(harness.Host.Queue.Items.Any(item => item.IsClaimed), Is.False);
        await Task.CompletedTask;
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task ReviewDispatcher_NavigationButtonUsesPanelSelectionWithoutChangingClaim() {
        var session = Open("Navigation");
        using var harness = new ReviewDispatchHarness(session);
        using var catalog = new WorkstreamCatalogController(session.Store, session.WorkspacePath, harness.Host, () => "");
        var errors = new List<Exception>();
        using var panel = new WorkstreamsPanel(catalog, errors.Add, _ => false, _ => { });
        var controls = new WorkstreamReviewControls("Navigation");
        var item = await harness.Dispatcher.DispatchFirstWaitingAsync();
        var running = harness.Host.RunningWorkstreamId!;
        panel.SelectWorkstream(WorkstreamReviewSession.WorkstreamId("C"));
        var selections = new List<string?>();
        harness.Host.ViewedWorkstreamChanged += () => selections.Add(harness.Host.ViewedWorkstreamId);
        controls.CommandRequested += action => {
            if (action == WorkstreamReviewAction.ActivateCoordinator) {
                harness.Dispatcher.RequireActivity();
                panel.SelectWorkstream(harness.Host.RunningWorkstreamId!);
            }
        };
        controls.Children.OfType<Button>().Single(button => Equals(button.Content, "Activate running coordinator"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(selections, Is.EqualTo(new[] { running }));
        Assert.That(panel.ViewedName, Is.EqualTo("B"));
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).ActiveWorkstreamId, Is.EqualTo(running));
        Assert.That(item.IsClaimed, Is.True);
        Assert.That(harness.Loaded, Has.Count.EqualTo(1));
        Assert.That(errors, Is.Empty);
        harness.Dispatcher.CompleteCoordinator(() => { });
        await harness.Dispatcher.CompleteAgentAndFinalizationAsync(() => Task.CompletedTask);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReviewDispatcher_RechecksQueuedItemAfterPendingSave(bool remove) {
        var session = Open();
        using var harness = new ReviewDispatchHarness(session);
        var item = harness.Host.Queue.Items[0];
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Saving = () => saving.Task;
        var dispatch = harness.Dispatcher.DispatchFirstWaitingAsync();
        Assert.ThrowsAsync<InvalidOperationException>(() => harness.Dispatcher.DispatchFirstWaitingAsync());
        if (remove) harness.Host.Queue.Remove(item.Id);
        else harness.Host.RetargetQueuedItem(item.Id, WorkstreamReviewSession.WorkstreamId("C"));
        saving.SetResult();
        if (remove) {
            Assert.ThrowsAsync<InvalidOperationException>(async () => await dispatch);
            Assert.That(harness.Loaded, Is.Empty);
        }
        else {
            await dispatch;
            Assert.That(harness.Loaded, Is.EqualTo(new[] { WorkstreamReviewSession.WorkstreamId("C") }));
            harness.Dispatcher.CompleteCoordinator(() => { });
            await harness.Dispatcher.CompleteAgentAndFinalizationAsync(() => Task.CompletedTask);
        }
    }
}

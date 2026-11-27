using System.Threading;
using System.Windows.Threading;

namespace SquadDash.Tests;

[TestFixture, Apartment(ApartmentState.STA), NonParallelizable]
internal sealed class SquadRuntimePromptAdmissionTests {
    [TestCase(false)]
    [TestCase(true)]
    public async Task FreshnessPreparation_PreservesAdmissionOrRejectsReplacement(bool replaceRuntime) {
        using var workspace = new TestWorkspace();
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var admitted = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, candidate);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = 0;
        SquadRuntimeBinding? dispatchedBinding = null;
        var controller = PromptExecutionControllerTests.BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], workspace: new SessionWorkspace(workspace.RootPath, null, null),
            store: new WorkspaceConversationStore(workspace.GetPath("private")), squadCliAdapter: adapter,
            consumeFreshness: () => {
                entered.SetResult();
                return release.Task;
            },
            runBoundProvider: (prompt, binding) => {
                dispatches++;
                dispatchedBinding = binding;
                Assert.That(prompt, Does.Contain("freshness evidence"));
                return Task.CompletedTask;
            });

        var pending = controller.ExecutePromptAsync("Review this change", false, false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (replaceRuntime)
            SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath,
                SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        release.SetResult("freshness evidence");
        var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() => {
            Assert.That(dispatches, Is.EqualTo(replaceRuntime ? 0 : 1));
            Assert.That(controller.LastDispatchSucceeded, Is.EqualTo(!replaceRuntime));
            Assert.That(outcome.Status, Is.EqualTo(replaceRuntime ? PromptDispatchStatus.Failed : PromptDispatchStatus.Succeeded));
            if (replaceRuntime)
                Assert.That(outcome.Error, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            else
                Assert.That(dispatchedBinding, Is.SameAs(admitted));
            Assert.That(controller.HasPendingCoordinatorFinalization, Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GateWait_BindsQueuedAdmissionBeforeExecutionEntry(bool replaceRuntime) {
        using var workspace = new TestWorkspace();
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var admitted = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, candidate);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedDispatches = 0;
        var controller = PromptExecutionControllerTests.BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], workspace: new SessionWorkspace(workspace.RootPath, null, null),
            store: new WorkspaceConversationStore(workspace.GetPath("private")), squadCliAdapter: adapter,
            runBoundProvider: async (prompt, binding) => {
                if (prompt.StartsWith("First request", StringComparison.Ordinal)) {
                    entered.SetResult();
                    await release.Task;
                }
                else {
                    queuedDispatches++;
                    Assert.That(binding, Is.SameAs(admitted));
                }
            });

        var first = controller.ExecutePromptAsync("First request", false, false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = controller.ExecutePromptAsync("Queued request", false, false);
        Assert.That(queued.IsCompleted, Is.False);
        if (replaceRuntime)
            SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath,
                SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        var outcome = await queued.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() => {
            Assert.That(queuedDispatches, Is.EqualTo(replaceRuntime ? 0 : 1));
            Assert.That(outcome.Status, Is.EqualTo(replaceRuntime ? PromptDispatchStatus.Failed : PromptDispatchStatus.Succeeded));
            if (replaceRuntime)
                Assert.That(outcome.Error, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(controller.HasPendingCoordinatorFinalization, Is.False);
        });
    }

    [Test]
    public void IntentionalWorkstreamRouting_KeepsAdmittedRuntime() {
        using var workspace = new TestWorkspace();
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var admitted = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, candidate);
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var target = Guid.NewGuid().ToString("D");
        store.Load(workspace.RootPath);
        store.SaveWorkstream(workspace.RootPath, target, WorkspaceConversationState.Empty);
        var host = new PromptQueueCoordinator(new PromptQueue());
        host.ConfigureWorkstreams(store, workspace.RootPath, () => true);
        TranscriptConversationManager? conversation = null;
        var dispatches = 0;
        var controller = PromptExecutionControllerTests.BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], workspace: new SessionWorkspace(workspace.RootPath, null, null),
            store: store, squadCliAdapter: adapter, persistConversation: true,
            observeConversation: value => conversation = value,
            runBoundProvider: (_, binding) => {
                dispatches++;
                Assert.That(binding, Is.SameAs(admitted));
                Assert.That(conversation!.ConversationState.WorkstreamStableId, Is.EqualTo(target));
                return Task.CompletedTask;
            });
        controller.WorkstreamCoordinator = host;

        var pending = controller.ExecutePromptAsync("Route this request", false, false,
            targetWorkstreamIdOverride: target).WaitAsync(TimeSpan.FromSeconds(10));
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        _ = pending.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        var outcome = pending.GetAwaiter().GetResult();

        Assert.That(outcome.Succeeded, Is.True, outcome.Error);
        Assert.That(dispatches, Is.EqualTo(1));
        Assert.That(host.RunningWorkstreamId, Is.Null);
    }

    [Test]
    public void PromptConstruction_RejectsExpectedBindingInsteadOfReadingReplacement() {
        using var workspace = new TestWorkspace();
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var admitted = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, candidate);
        var builder = new SquadBridgePromptBuilder {
            RuntimeBindingProvider = () => throw new AssertionException("A bound prompt must not recapture the runtime.")
        };
        Assert.That(builder.Build("Hire a teammate", "", null, null, null, workspace.RootPath,
            expectedRuntimeBinding: admitted).PromptText, Does.Contain("Hire a teammate"));
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath,
            SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));

        Assert.That(() => builder.Build("Hire a teammate", "", null, null, null, workspace.RootPath,
            expectedRuntimeBinding: admitted), Throws.TypeOf<SquadRuntimeChangedException>());
    }

    [Test]
    public async Task ProviderDispatch_RejectsExpectedBindingWithoutStartingReplacement() {
        using var workspace = new TestWorkspace();
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var admitted = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, candidate);
        var starts = 0;
        await using var bridge = new SquadSdkProcess(() => {
            starts++;
            throw new AssertionException("Stale requests must not start a provider.");
        }) {
            RuntimeBindingProvider = () => throw new AssertionException("Dispatch must not recapture the runtime.")
        };
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath,
            SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));

        Assert.That(async () => await bridge.RunBoundPromptAsync("Review", workspace.RootPath,
            expectedRuntimeBinding: admitted), Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(starts, Is.Zero);
    }
}

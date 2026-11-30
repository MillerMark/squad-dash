using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PromptExecutionControllerTests {
    [TestCase("0.12.0", false, true)]
    [TestCase("0.13.0", false, true)]
    [TestCase("1.0.0", false, true)]
    [TestCase("2.0.0", false, true)]
    [TestCase("0.12.0", true, true)]
    [TestCase("0.12.0", false, false)]
    [TestCase("2.0.0", false, false)]
    [Apartment(System.Threading.ApartmentState.STA)]
    public void Constructor_ConfiguresConcretePromptBuilderWithLiveRuntime(
        string version, bool managedWorkspace, bool injectBuilder) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\universes\squaddash.md", "# SquadDash Universe");
        var adapter = new SquadCliAdapter(new FakeWorkspacePaths(), new StubResolutionService());
        var injectedBuilder = injectBuilder ? new SquadBridgePromptBuilder() : null;
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], squadCliAdapter: adapter, promptBuilder: injectedBuilder);
        var builder = (SquadBridgePromptBuilder)typeof(PromptExecutionController)
            .GetField("_promptBuilder", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(controller)!;
        if (injectBuilder)
            Assert.That(builder, Is.SameAs(injectedBuilder));

        string BuildPrompt() => builder.Build(
            "Please hire a lead architect.", "Quick replies enabled.", null, null, null,
            workspace.RootPath).PromptText;

        Assert.That(BuildPrompt(), Does.Contain("Targeted Squad casting protection is active"));
        var candidate = new ResolvedCliCandidate(
            CliSelectionMode.Auto, CliInstallSource.Unknown, CliRuntimeType.NativeExecutable,
            "squad", null, version, true, CliCapabilityStatus.Unknown, null,
            new CliUpdateInstruction(null, false, null, null));
        var state = new SquadInstallationState(
            workspace.RootPath, workspace.GetPath(".squad"), workspace.GetPath(".squad", "team.md"),
            workspace.GetPath("package.json"), "squad", true, false, false, true,
            MutationSafety: new SquadWorkspaceMutationSafety(managedWorkspace, "Test workspace safety."));
        var generation = adapter.BeginRuntimeRefresh(workspace.RootPath);
        Assert.That(adapter.TryPublishRuntime(generation, workspace.RootPath, candidate, state), Is.True);

        var prompt = BuildPrompt();
        var protectCasting = managedWorkspace || version == "2.0.0";
        Assert.Multiple(() => {
            Assert.That(builder.RuntimeBindingProvider!(), Is.SameAs(adapter.RuntimeBinding));
            Assert.That(prompt.Contains("Squad casting safety:"), Is.EqualTo(protectCasting));
            Assert.That(prompt.Contains(workspace.GetPath(".squad", "universes", "squaddash.md")),
                Is.EqualTo(!protectCasting));
            Assert.That(prompt.Contains(workspace.GetPath(".squad", "casting", "policy.json")),
                Is.EqualTo(!protectCasting));
            Assert.That(prompt, Does.EndWith("Quick replies enabled."));
        });

        adapter.BeginRuntimeRefresh(workspace.RootPath);
        Assert.That(BuildPrompt(), Does.Contain("Targeted Squad casting protection is active"));
    }

    [Test, Apartment(System.Threading.ApartmentState.STA)]
    public void Constructor_PreservesCustomPromptBuilder() {
        var builder = new StubPromptBuilder();
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], promptBuilder: builder);

        Assert.That(typeof(PromptExecutionController)
            .GetField("_promptBuilder", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(controller), Is.SameAs(builder));
    }

    [TestCase(0)]
    [TestCase(2)]
    [Apartment(System.Threading.ApartmentState.STA)]
    public async Task SuppressedCoordinatorCompletion_CountsOnceThroughProviderAndFinalization_AndReload(int doneNotifications) {
        using var sandbox = new TestWorkspace();
        var folder = sandbox.GetPath("repo");
        Directory.CreateDirectory(folder);
        var store = new WorkspaceConversationStore(sandbox.GetPath("private"));
        TranscriptConversationManager? manager = null;
        TranscriptTurnView? turn = null;
        PromptExecutionController? controller = null;
        controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], workspace: new SessionWorkspace(folder, null, null), store: store,
            persistConversation: true, observeConversation: value => manager = value,
            beginTurn: (thread, prompt) => turn = new TranscriptTurnView(
                thread, prompt, DateTimeOffset.UtcNow, new System.Windows.Documents.Section(), []) {
                SuppressTranscript = true, IsSystemInjected = true
            },
            runProvider: () => {
                turn!.ResponseTextBuilder.Append("hidden provider result");
                manager!.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow, "tool-complete");
                Assert.That(manager.ConversationState.CompletedCoordinatorTurnCount, Is.Zero);
                for (var i = 0; i < doneNotifications; i++)
                    manager.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow, "bridge-done-event",
                        completedProviderTurn: !controller!.HasPendingCoordinatorFinalization);
                return Task.CompletedTask;
            });

        await controller.ExecutePromptAsync("hidden coordinator prompt", clearPromptBox: false, addToHistory: false);

        var restored = new WorkspaceConversationStore(sandbox.GetPath("private")).Load(folder);
        Assert.Multiple(() => {
            Assert.That(controller.LastDispatchSucceeded, Is.True);
            Assert.That(restored.CompletedCoordinatorTurnCount, Is.EqualTo(1));
            Assert.That(restored.CompletedCoordinatorTurnIds, Is.EqualTo(new[] { turn!.CompletionId }));
            Assert.That(restored.Turns, Is.Empty);
            Assert.That(restored.PromptHistory, Is.Empty);
            Assert.That(System.Text.Json.JsonSerializer.Serialize(restored),
                Does.Not.Contain("hidden coordinator prompt").And.Not.Contain("hidden provider result"));
            Assert.That(controller.PressureMonitor.Evaluate(restored, DateTimeOffset.UtcNow).Score,
                Is.EqualTo(50d / 30).Within(.000001));
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [Apartment(System.Threading.ApartmentState.STA)]
    public async Task CoordinatorFinalization_RejectsSwitchDuringDrainWithoutPersistingCompletion(
        bool switchWorkspace, bool idleDrain) {
        using var sandbox = new TestWorkspace();
        var folder = sandbox.GetPath("repo");
        Directory.CreateDirectory(folder);
        var store = new WorkspaceConversationStore(sandbox.GetPath("private"));
        var adapter = new SquadCliAdapter(new FakeWorkspacePaths(), new StubResolutionService());
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, folder, candidate);
        TranscriptConversationManager? manager = null;
        PromptExecutionController? controller = null;
        Task SwitchRuntime() {
            Assert.That(controller!.LastDispatchSucceeded, Is.False, "Success must wait for finalization.");
            SquadRuntimeCapabilityConsistencyTests.Publish(adapter,
                switchWorkspace ? sandbox.GetPath("other") : folder,
                switchWorkspace ? candidate : SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
            return Task.CompletedTask;
        }
        controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], workspace: new SessionWorkspace(folder, null, null), store: store,
            persistConversation: true, observeConversation: value => manager = value,
            squadCliAdapter: adapter,
            waitForBridgeUiEventsApplied: idleDrain ? null : SwitchRuntime,
            beginTurn: (thread, prompt) => new TranscriptTurnView(
                thread, prompt, DateTimeOffset.UtcNow, new System.Windows.Documents.Section(), []),
            runProvider: () => {
                manager!.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow, "bridge-done-event",
                    completedProviderTurn: !controller!.HasPendingCoordinatorFinalization);
                Assert.That(manager.ConversationState.CompletedCoordinatorTurnCount, Is.Zero);
                return Task.CompletedTask;
            });
        if (idleDrain)
            controller.WaitForWorkspaceFullyIdleAsync = SwitchRuntime;

        var outcome = await controller.ExecutePromptAsync("test", clearPromptBox: false, addToHistory: false);
        var restored = new WorkspaceConversationStore(sandbox.GetPath("private")).Load(folder);
        Assert.Multiple(() => {
            Assert.That(controller.LastDispatchSucceeded, Is.False);
            Assert.That(outcome.Status, Is.EqualTo(PromptDispatchStatus.Failed));
            Assert.That(outcome.Error, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(restored.CompletedCoordinatorTurnCount, Is.Zero);
            Assert.That(restored.CompletedCoordinatorTurnIds, Is.Null.Or.Empty);
        });
    }

    [Test, Apartment(System.Threading.ApartmentState.STA)]
    public async Task CodeHealthFinalization_RejectsStaleWorkBeforeCapturePersistenceAndDecomposition(
        [Values("none", "idle", "ui", "provider", "handoff", "decomposition")] string phase,
        [Values(false, true)] bool switchWorkspace,
        [Values(false, true)] bool captureResponse) {
        using var sandbox = new TestWorkspace();
        var folder = sandbox.GetPath("repo");
        Directory.CreateDirectory(folder);
        var store = new WorkspaceConversationStore(sandbox.GetPath("private"));
        var stateDirectory = sandbox.GetPath("health-state");
        var state = new CodeHealthStateStore(stateDirectory);
        var adapter = new SquadCliAdapter(new FakeWorkspacePaths(), new StubResolutionService());
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, folder, candidate);
        var runtime = adapter.RuntimeBinding!;
        var pendingHandoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeHandoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task WaitForSwitch() {
            pendingHandoff.SetResult();
            await resumeHandoff.Task;
        }
        var host = new PromptQueueCoordinator(new PromptQueue());
        host.ConfigureWorkstreams(store, folder, () => true);
        var isRunning = false;
        var providerCalls = 0;
        Task SwitchRuntime() {
            SquadRuntimeCapabilityConsistencyTests.Publish(adapter,
                switchWorkspace ? sandbox.GetPath("other") : folder,
                switchWorkspace ? candidate : SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
            return Task.CompletedTask;
        }
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], workspace: new SessionWorkspace(folder, null, null), store: store,
            squadCliAdapter: adapter, setIsPromptRunning: value => isRunning = value,
            waitForBridgeUiEventsApplied: phase == "ui" ? SwitchRuntime : null,
            runProvider: async () => {
                providerCalls++;
                if (phase == "provider") {
                    await SwitchRuntime();
                    throw new SquadRuntimeChangedException();
                }
            });
        controller.WorkstreamCoordinator = host;
        if (phase == "idle")
            controller.WaitForWorkspaceFullyIdleAsync = SwitchRuntime;

        const string response = """
            TASKS_JSON:
            {"groupId":"HEALTH-20260101","groupTitle":"Follow-up","branch":"health",
             "summary":"Follow-up work","tasks":[
               {"id":"HEALTH-20260101-001","title":"Fix","description":"Fix it","dependsOn":[],"priority":"high"}]}
            """;
        Assert.That(TasksJsonParser.TryParse(response, out _), Is.True);
        var inboxSaves = 0;
        var decompositions = 0;
        var completionAnchors = new List<int>();
        CodeHealthReport? report = null;
        async Task<int> Execute(string prompt, CancellationToken _) {
            var result = await controller.ExecuteCodeHealthTurnAndCaptureAsync("argus-weld", prompt, () => {
                inboxSaves++;
                return 7;
            });
            if (phase == "handoff") await WaitForSwitch();
            return result;
        }
        async Task<(int, string)> Capture(string prompt, CancellationToken _) {
            var result = await controller.ExecuteCodeHealthTurnAndCaptureAsync("argus-weld", prompt, () => {
                inboxSaves++;
                return (7, response);
            });
            if (phase == "handoff") await WaitForSwitch();
            return result;
        }
        var runner = new CodeHealthRunner(Execute, state, _ => { },
            (_, _, anchor, _, _) => completionAnchors.Add(anchor), value => report = value,
            wasInboxSavedSince: _ => inboxSaves > 0,
            executePromptAndCaptureAsync: captureResponse ? Capture : null,
            onDecomposeGroupReady: async _ => {
                if (phase == "decomposition") await WaitForSwitch();
                runtime.EnsureCurrent();
                decompositions++;
            },
            ensureRuntimeCurrent: runtime.EnsureCurrent);
        var run = runner.StartAsync(new CodeHealthMdConfig(IdleTimeout: 15, MaxTasksPerSession: 1, Safety: "report-only",
            Tasks: [new CodeHealthTask("health", true, "daily", "report-only", "Review", "Review code")]),
            folder, CancellationToken.None);
        if (phase == "handoff" || (phase == "decomposition" && captureResponse)) {
            await pendingHandoff.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await SwitchRuntime();
            resumeHandoff.SetResult();
        }
        await run;

        var accepted = phase == "none" || (phase == "decomposition" && !captureResponse);
        var restored = new CodeHealthStateStore(stateDirectory);
        restored.Reload();
        Assert.Multiple(() => {
            Assert.That(report!.TaskResults.Single().Outcome,
                Is.EqualTo(accepted ? CodeHealthTaskOutcome.Completed : CodeHealthTaskOutcome.Error));
            if (!accepted)
                Assert.That(report.TaskResults.Single().ErrorMessage, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(inboxSaves, Is.EqualTo(accepted || phase is "handoff" or "decomposition" ? 1 : 0));
            Assert.That(decompositions, Is.EqualTo(accepted && captureResponse ? 1 : 0));
            Assert.That(state.GetLastRunAt("health").HasValue, Is.EqualTo(accepted));
            Assert.That(restored.GetLastRunAt("health").HasValue, Is.EqualTo(accepted));
            Assert.That(File.Exists(Path.Combine(stateDirectory, "code-health-state.json")), Is.EqualTo(accepted));
            Assert.That(completionAnchors, Is.EqualTo(new[] { accepted ? 7 : -1 }));
            Assert.That(providerCalls, Is.EqualTo(1), "Rejected work must not launch an inbox recovery prompt.");
            Assert.That(store.Load(folder).CompletedCoordinatorTurnCount, Is.Zero);
            Assert.That(host.RunningWorkstreamId, Is.Null, "Rejection must release local execution ownership.");
            Assert.That(isRunning, Is.False);
            Assert.That(runner.IsRunning, Is.False);
        });
        using var lease = WorkspaceExecutionLease.TryAcquire(folder);
        Assert.That(lease, Is.Not.Null);
    }

    [TestCase("prompt")]
    [TestCase("delegation")]
    [TestCase("direct")]
    [TestCase("code-health")]
    [TestCase("recovery")]
    [TestCase("plan")]
    [TestCase("activate")]
    [Apartment(System.Threading.ApartmentState.STA)]
    public async Task WorkstreamOwnership_AllProviderEntryPointsRetainLeaseThroughFinalization(string entryPoint) {
        using var sandbox = new TestWorkspace();
        var folder = sandbox.GetPath("repo");
        Directory.CreateDirectory(folder);
        var store = new WorkspaceConversationStore(sandbox.GetPath("private"));
        var id = store.Load(folder).WorkstreamStableId!;
        var host = new PromptQueueCoordinator(new PromptQueue());
        var idle = true;
        host.ConfigureWorkstreams(store, folder, () => idle);
        var order = new List<string>();
        host.CoordinatorActivationRequested += _ => order.Add("activation");
        host.QueuedIndicatorsChanged += () => order.Add("indicators");
        var waitingForFinalization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(folder),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, folder, candidate);
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [],
            workspace: new SessionWorkspace(folder, null, null), store: store, squadCliAdapter: adapter,
            runProvider: () => {
                Assert.That(host.RunningWorkstreamId, Is.EqualTo(id));
                Assert.That(order.Take(2), Is.EqualTo(new[] { "activation", "indicators" }));
                Assert.That(WorkspaceExecutionLease.TryAcquire(folder), Is.Null);
                idle = false;
                order.Add("provider-done");
                return Task.CompletedTask;
            });
        controller.WorkstreamCoordinator = host;
        controller.IsWorkspaceFullyIdle = () => idle;
        controller.WaitForWorkspaceFullyIdleAsync = async () => {
            waitingForFinalization.TrySetResult();
            await finish.Task;
            idle = true;
        };
        host.Queue.Enqueue("queued", 1);
        var item = host.Queue.Items.Single();
        if (entryPoint != "code-health")
            controller.CurrentDispatchedItem = item;
        var execution = entryPoint switch {
            "delegation" => controller.ExecuteNamedAgentDelegationAsync("continue", "worker", false, false),
            "direct" => controller.ExecuteNamedAgentDirectAsync("worker", "continue", null, false, false),
            "code-health" => controller.ExecuteCodeHealthTurnAsync("worker", "check"),
            "recovery" => controller.ExecutePromptAsync("recover", false, false,
                preserveExistingRecovery: true, targetWorkstreamIdOverride: id),
            "plan" => controller.ExecutePromptAsync("/plan add a feature", false, false),
            "activate" => controller.ExecutePromptAsync("/activate worker", false, false),
            _ => controller.ExecutePromptAsync("continue", false, false)
        };
        try {
            await waitingForFinalization.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Multiple(() => {
                Assert.That(order, Does.Contain("provider-done"));
                Assert.That(execution.IsCompleted, Is.False);
                Assert.That(host.RunningWorkstreamId, Is.EqualTo(id));
                Assert.That(host.Queue.Items, Does.Contain(item));
                Assert.That(WorkspaceExecutionLease.TryAcquire(folder), Is.Null);
            });
        }
        finally {
            finish.TrySetResult();
            await execution;
        }
        Assert.That(host.RunningWorkstreamId, Is.Null);
        Assert.That(store.LoadWorkstreams(folder).LastRunWorkstreamIdentity, Is.EqualTo(id));
        if (entryPoint != "code-health")
            Assert.That(host.Queue.Items, Is.Empty);
    }

    [TestCase("continue")]
    [TestCase("/plan add a feature")]
    [Apartment(System.Threading.ApartmentState.STA)]
    public async Task WorkstreamOwnership_ProviderFailureDoesNotConsumeOrSkipQueueItem(string prompt) {
        using var sandbox = new TestWorkspace();
        var folder = sandbox.GetPath("repo");
        Directory.CreateDirectory(folder);
        var store = new WorkspaceConversationStore(sandbox.GetPath("private"));
        var host = new PromptQueueCoordinator(new PromptQueue());
        host.ConfigureWorkstreams(store, folder, () => true);
        var lines = new List<string>();
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null, lines,
            workspace: new SessionWorkspace(folder, null, null), store: store,
            runProvider: () => Task.FromException(new InvalidOperationException("provider rejected the request")));
        controller.WorkstreamCoordinator = host;
        host.Queue.Enqueue("first", 1);
        host.Queue.Enqueue("second", 2);
        var first = host.Queue.Items[0];
        controller.CurrentDispatchedItem = first;
        await controller.ExecutePromptAsync(prompt, false, false);
        Assert.Multiple(() => {
            Assert.That(controller.LastDispatchSucceeded, Is.False);
            Assert.That(host.Queue.Items, Has.Count.EqualTo(2));
            Assert.That(host.Queue.Items[0], Is.SameAs(first));
            Assert.That(first.DispatchError, Is.Not.Empty);
            Assert.That(first.IsClaimed, Is.False);
            Assert.That(host.Queue.GetAutoDispatchCandidate(null, false), Is.Null);
            Assert.That(host.RunningWorkstreamId, Is.Null);
        });
    }

    [Test, Apartment(System.Threading.ApartmentState.STA)]
    public async Task PlanProviderFailure_ReturnsCorrelatedRetryingOutcomeWithoutGenericTerminalError() {
        using var sandbox = new TestWorkspace();
        var folder = sandbox.GetPath("repo");
        Directory.CreateDirectory(folder);
        var lines = new List<string>();
        const string error =
            "The provider rejected the owned session context; automatic fresh-session fallback is disabled for this send.";
        var context = new PlanRuntimeDispatchContext(
            "plan-1", "revision-1", "operation-1", "send-1", "task-3", 1);
        PlanRuntimeDispatchContext? observedContext = null;
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null,
            lines,
            workspace: new SessionWorkspace(folder, null, null),
            store: new WorkspaceConversationStore(sandbox.GetPath("private")),
            runProvider: () => Task.FromException(new InvalidOperationException(error)));
        controller.TryHandlePlanRuntimeFailure = _ => {
            observedContext = controller.CurrentPlanRuntimeDispatch;
            return Task.FromResult(PlanRuntimeFailureHandling.Retrying);
        };

        var outcome = await controller.ExecutePromptAsync(
            "execute task 3",
            addToHistory: false,
            clearPromptBox: false,
            planRuntimeDispatch: context);

        Assert.Multiple(() => {
            Assert.That(outcome.Status, Is.EqualTo(PromptDispatchStatus.Failed));
            Assert.That(outcome.FailureKind, Is.EqualTo(PromptDispatchFailureKind.ProviderRejectedOwnedSession));
            Assert.That(outcome.Error, Is.EqualTo(error));
            Assert.That(outcome.PlanRuntime, Is.SameAs(context));
            Assert.That(outcome.PlanFailureHandling, Is.EqualTo(PlanRuntimeFailureHandling.Retrying));
            Assert.That(observedContext, Is.SameAs(context));
            Assert.That(controller.CurrentPlanRuntimeDispatch, Is.Null);
            Assert.That(controller.LastDispatchSucceeded, Is.False);
            Assert.That(lines, Has.None.Contains("[error]"));
        });
    }

    [TestCase("continue")]
    [TestCase("/plan add a feature")]
    [TestCase("/resume missing-session")]
    [TestCase("/freshen")]
    [TestCase("/session fresh")]
    [Apartment(System.Threading.ApartmentState.STA)]
    public void WorkstreamOwnership_QueuedTargetLoadsItsSessionWithoutChangingViewed(string prompt) {
        using var sandbox = new TestWorkspace();
        var folder = sandbox.GetPath("repo");
        Directory.CreateDirectory(folder);
        var store = new WorkspaceConversationStore(sandbox.GetPath("private"));
        var viewed = store.Load(folder).WorkstreamStableId!;
        var target = Guid.NewGuid().ToString("D");
        store.SaveWorkstream(folder, target, WorkspaceConversationState.Empty with { SessionId = "target-session" });
        var host = new PromptQueueCoordinator(new PromptQueue());
        host.ConfigureWorkstreams(store, folder, () => true);
        TranscriptConversationManager? manager = null;
        var sent = false;
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], workspace: new SessionWorkspace(folder, null, null), store: store,
            persistConversation: true, observeConversation: value => manager = value,
            prepareSession: (_, _, configDirectory) => {
                Assert.That(manager!.ConversationState.WorkstreamStableId, Is.EqualTo(target));
                Assert.That(configDirectory, Is.EqualTo(store.GetSessionConfigDirectory(folder, target)));
                Assert.That(WorkspaceExecutionLease.TryAcquire(folder), Is.Null);
                return prompt == "/session fresh"
                    ? Task.FromException<string>(new InvalidOperationException("preparation failed"))
                    : Task.FromResult("target-new-session");
            },
            runProvider: () => {
                sent = true;
                Assert.That(manager!.CurrentSessionId, Is.EqualTo("target-session"));
                Assert.That(manager.ConversationState.WorkstreamStableId, Is.EqualTo(target));
                Assert.That(host.ViewedWorkstreamId, Is.EqualTo(viewed));
                Assert.That(WorkspaceExecutionLease.TryAcquire(folder), Is.Null);
                return Task.CompletedTask;
            });
        controller.WorkstreamCoordinator = host;
        host.Queue.Enqueue(prompt, 1);
        var item = host.Queue.Items.Single();
        host.RetargetQueuedItem(item.Id, target);
        controller.CurrentDispatchedItem = item;
        var task = controller.ExecutePromptAsync(prompt, false, false);
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        if (prompt.StartsWith("/resume", StringComparison.Ordinal) || prompt == "/session fresh") {
            Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
            Assert.That(item.DispatchError, Is.Not.Empty);
            Assert.That(host.Queue.Items, Does.Contain(item));
            Assert.That(sent, Is.False);
            Assert.That(store.LoadWorkstream(folder, target, markViewed: false).SessionId, Is.EqualTo("target-session"));
        }
        else {
            task.GetAwaiter().GetResult();
            Assert.That(sent, Is.EqualTo(prompt != "/freshen"));
            Assert.That(host.Queue.Items, Is.Empty);
            if (prompt == "/freshen")
                Assert.That(store.LoadWorkstream(folder, target, markViewed: false).SessionId, Is.EqualTo("target-new-session"));
        }
        Assert.That(host.RunningWorkstreamId, Is.Null);
        Assert.That(store.LoadWorkstreams(folder).ActiveWorkstreamId, Is.EqualTo(viewed));
    }

    [Test, Apartment(System.Threading.ApartmentState.STA)]
    public async Task WorkstreamOwnership_ContinuousExecutionRetainsOwnerUntilExplicitStop() {
        using var sandbox = new TestWorkspace();
        var folder = sandbox.GetPath("repo");
        Directory.CreateDirectory(folder);
        var store = new WorkspaceConversationStore(sandbox.GetPath("private"));
        var host = new PromptQueueCoordinator(new PromptQueue());
        host.ConfigureWorkstreams(store, folder, () => true);
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], workspace: new SessionWorkspace(folder, null, null), store: store);
        controller.WorkstreamCoordinator = host;
        await controller.BeginContinuousExecutionAsync();
        try {
            await controller.ExecutePromptAsync("first iteration", false, false);
            Assert.That(host.RunningWorkstreamId, Is.Not.Null);
            Assert.That(WorkspaceExecutionLease.TryAcquire(folder), Is.Null);
            await controller.ExecutePromptAsync("second iteration", false, false);
            Assert.That(host.RunningWorkstreamId, Is.Not.Null);
        }
        finally {
            await controller.EndContinuousExecutionAsync(true);
        }
        Assert.That(host.RunningWorkstreamId, Is.Null);
    }

    [Test]
    public void ShouldInjectTasksContext_SuppressesOrdinaryBacklogDuringPlanIteration()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PromptExecutionController.ShouldInjectTasksContext(false), Is.True);
            Assert.That(PromptExecutionController.ShouldInjectTasksContext(true), Is.False);
        });
    }

    [Test]
    public void ShouldConsumeInterruptedPromptFreshness_OnlyForOrdinaryUserDispatches()
    {
        var planDispatch = new PlanRuntimeDispatchContext(
            "PLAN-1", "revision-1", "operation-1", "send-1", "PLAN-1-001", 1);

        Assert.Multiple(() =>
        {
            Assert.That(
                PromptExecutionController.ShouldConsumeInterruptedPromptFreshness(
                    planDispatch, isLoopRunning: true, dispatchedItem: null),
                Is.False,
                "authoritative plan prompts must never inherit stale-user-work warnings");
            Assert.That(
                PromptExecutionController.ShouldConsumeInterruptedPromptFreshness(
                    planRuntimeDispatch: null,
                    isLoopRunning: false,
                    dispatchedItem: new PromptQueueItem { IsSystemInjected = true }),
                Is.False,
                "host-managed prompts must leave the warning for a future user prompt");
            Assert.That(
                PromptExecutionController.ShouldConsumeInterruptedPromptFreshness(
                    planRuntimeDispatch: null,
                    isLoopRunning: false,
                    dispatchedItem: new PromptQueueItem { IsSystemInjected = false }),
                Is.True);
            Assert.That(
                PromptExecutionController.ShouldConsumeInterruptedPromptFreshness(
                    planRuntimeDispatch: null,
                    isLoopRunning: false,
                    dispatchedItem: null),
                Is.True);
        });
    }
    [Test]
    public void PromptDispatchDiagnosticsStore_AppendsExactPromptTextAndQueueMetadata() {
        using var workspace = new TestWorkspace();
        var item = new PromptQueueItem {
            Text = "Can you tell me what model you are?",
            QueueNumber = 53,
            SequenceNumber = 1,
            IsDictated = true,
            SourceTag = "voice"
        };

        var record = PromptDispatchDiagnosticsStore.CreateRecord(
            workspace.RootPath,
            sessionId: "session-123",
            configDirectory: Path.Combine(workspace.RootPath, ".squad", "sessions", "session-123"),
            queueItem: item,
            pendingQueueItemCount: 4,
            visiblePrompt: "Can you tell me what model you are?\n(some or all of this prompt was dictated by voice)",
            bridgePrompt: "FULL BRIDGE PROMPT\nTASK CONTEXT\nCan you tell me what model you are?",
            capturedAt: new DateTimeOffset(2026, 6, 17, 20, 2, 0, TimeSpan.Zero));

        PromptDispatchDiagnosticsStore.Append(workspace.RootPath, record);

        var saved = System.Text.Json.JsonSerializer.Deserialize<PromptDispatchDiagnosticRecord[]>(
            File.ReadAllText(PromptDispatchDiagnosticsStore.GetPath(workspace.RootPath)))!;

        Assert.Multiple(() => {
            Assert.That(saved, Has.Length.EqualTo(1));
            Assert.That(saved[0].QueueNumber, Is.EqualTo(53));
            Assert.That(saved[0].QueueItemId, Is.EqualTo(item.Id));
            Assert.That(saved[0].PendingQueueItemCount, Is.EqualTo(4));
            Assert.That(saved[0].IsDictated, Is.True);
            Assert.That(saved[0].SourceTag, Is.EqualTo("voice"));
            Assert.That(saved[0].VisiblePrompt, Does.Contain("what model you are"));
            Assert.That(saved[0].BridgePrompt, Does.Contain("TASK CONTEXT"));
            Assert.That(saved[0].BridgePromptLength, Is.EqualTo(saved[0].BridgePrompt.Length));
        });
    }

    [Test]
    public void PromptDispatchDiagnosticsStore_PrunesToMostRecentTwentyRecords() {
        using var workspace = new TestWorkspace();

        for (var i = 0; i < 25; i++) {
            var record = PromptDispatchDiagnosticsStore.CreateRecord(
                workspace.RootPath,
                sessionId: null,
                configDirectory: null,
                queueItem: null,
                pendingQueueItemCount: 0,
                visiblePrompt: $"visible-{i}",
                bridgePrompt: $"bridge-{i}",
                capturedAt: new DateTimeOffset(2026, 6, 17, 20, 0, 0, TimeSpan.Zero).AddMinutes(i));
            PromptDispatchDiagnosticsStore.Append(workspace.RootPath, record);
        }

        var saved = System.Text.Json.JsonSerializer.Deserialize<PromptDispatchDiagnosticRecord[]>(
            File.ReadAllText(PromptDispatchDiagnosticsStore.GetPath(workspace.RootPath)))!;

        Assert.Multiple(() => {
            Assert.That(saved, Has.Length.EqualTo(20));
            Assert.That(saved[0].VisiblePrompt, Is.EqualTo("visible-5"));
            Assert.That(saved[^1].VisiblePrompt, Is.EqualTo("visible-24"));
        });
    }

    [Test]
    public void ShouldCountPromptActivity_IgnoresDelayOnlyPowerShellReads_WhenRestartPending() {
        var evt = new SquadSdkEvent {
            Type = "tool_complete",
            ToolName = "read_powershell",
            Args = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                """{"delay":60,"shellId":"0"}""")
        };

        Assert.That(PromptExecutionController.ShouldCountPromptActivity(evt, restartPending: true), Is.False);
    }

    [Test]
    public void ShouldCountPromptActivity_IgnoresSubagentDelayOnlyPowerShellReads_WhenRestartPending() {
        var evt = new SquadSdkEvent {
            Type = "subagent_tool_complete",
            ToolName = "read_powershell",
            Args = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                """{"delay":120,"shellId":"0"}""")
        };

        Assert.That(PromptExecutionController.ShouldCountPromptActivity(evt, restartPending: true), Is.False);
    }

    [Test]
    public void ShouldCountPromptActivity_CountsDelayOnlyPowerShellReads_WhenRestartIsNotPending() {
        var evt = new SquadSdkEvent {
            Type = "tool_complete",
            ToolName = "read_powershell",
            Args = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                """{"delay":60,"shellId":"0"}""")
        };

        Assert.That(PromptExecutionController.ShouldCountPromptActivity(evt, restartPending: false), Is.True);
    }

    [Test]
    public void ShouldCountPromptActivity_IgnoresUsageBookkeeping_WhenRestartPending() {
        var evt = new SquadSdkEvent { Type = "usage" };

        Assert.That(PromptExecutionController.ShouldCountPromptActivity(evt, restartPending: true), Is.False);
    }

    [Test]
    public void ShouldCountPromptActivity_CountsRealToolWork_WhenRestartPending() {
        var evt = new SquadSdkEvent {
            Type = "tool_complete",
            ToolName = "powershell",
            Args = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                """{"command":"dotnet build","initial_wait":120}""")
        };

        Assert.That(PromptExecutionController.ShouldCountPromptActivity(evt, restartPending: true), Is.True);
    }

    [Test]
    public void ShouldCountPromptActivity_CountsStreamingContent_WhenRestartPending() {
        var evt = new SquadSdkEvent { Type = "response_delta", Chunk = "still working" };

        Assert.That(PromptExecutionController.ShouldCountPromptActivity(evt, restartPending: true), Is.True);
    }

    [Test]
    public void SilentCompletionWatchdog_InjectsFollowUp_WhenOnlyHiddenProtocolResponseArrives() {
        var enqueued = new List<(string Prompt, bool IsSystemInjected)>();
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            showCastAgentWindow: () => null,
            transcriptLines: [],
            getIsPromptRunning: () => true,
            enqueuePrompt: (prompt, isSystemInjected) => enqueued.Add((prompt, isSystemInjected)),
            getVisibleCoordinatorResponseLength: () => 0);
        var thread = BuildCompletedBackgroundAgentThread();

        controller.NotifySubagentCompletedDuringTurn(thread, "Cassian Rook");
        controller.MarkActivity(new SquadSdkEvent {
            Type = "response_delta",
            Chunk = "<system_notification>{\"notification\":\"Done.\"}</system_notification>"
        });
        controller.StopPromptHealthMonitoringForTests("completed");

        Assert.Multiple(() => {
            Assert.That(enqueued, Has.Count.EqualTo(1));
            Assert.That(enqueued[0].IsSystemInjected, Is.True);
            Assert.That(enqueued[0].Prompt, Does.Contain("Cassian Rook"));
            Assert.That(enqueued[0].Prompt, Does.Contain("agent-1"));
            Assert.That(enqueued[0].Prompt, Does.Contain("Committed responsiveness changes."));
        });
    }

    [Test]
    public void SilentCompletionWatchdog_DoesNotInject_WhenVisibleCoordinatorResponseAppearsAfterAgentReport() {
        var visibleResponseChars = 0;
        var enqueued = new List<(string Prompt, bool IsSystemInjected)>();
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            showCastAgentWindow: () => null,
            transcriptLines: [],
            getIsPromptRunning: () => true,
            enqueuePrompt: (prompt, isSystemInjected) => enqueued.Add((prompt, isSystemInjected)),
            getVisibleCoordinatorResponseLength: () => visibleResponseChars);
        var thread = BuildCompletedBackgroundAgentThread();

        controller.NotifySubagentCompletedDuringTurn(thread, "Cassian Rook");
        visibleResponseChars = "I reviewed Cassian Rook's completed work.".Length;
        controller.StopPromptHealthMonitoringForTests("completed");

        Assert.That(enqueued, Is.Empty);
    }

    [Test]
    public void FormatCharsPerSecond_ReturnsExpectedRate_WhenThinkingWindowIsKnown() {
        var first = new DateTimeOffset(2026, 4, 21, 12, 0, 0, TimeSpan.FromHours(-4));
        var last = first.AddSeconds(10);

        var rate = PromptTraceMetrics.FormatCharsPerSecond(120, first, last);

        Assert.That(rate, Is.EqualTo("12.0"));
    }

    [Test]
    public void FormatCharsPerSecond_ReturnsNotApplicable_WhenWindowIsMissing() {
        var first = new DateTimeOffset(2026, 4, 21, 12, 0, 0, TimeSpan.FromHours(-4));

        var rate = PromptTraceMetrics.FormatCharsPerSecond(120, first, null);

        Assert.That(rate, Is.EqualTo("n/a"));
    }

    [Test]
    public void FormatAverageChunkSize_ReturnsExpectedValue() {
        var average = PromptTraceMetrics.FormatAverageChunkSize(96, 12);

        Assert.That(average, Is.EqualTo("8.0"));
    }

    [Test]
    public void BuildSilentCompletionFollowUpPrompt_IncludesExactThreadReportAndStaleLookupGuard() {
        var completedAt = new DateTimeOffset(2026, 5, 17, 12, 31, 4, TimeSpan.FromHours(-4));

        var prompt = SilentCompletionFollowUpPromptBuilder.Build([
            new SilentCompletionFollowUpReport(
                "Orion Vale",
                "thread-123",
                completedAt,
                "Use explicit key list (safer hue filter)",
                "Created TintKeys.cs with 74 explicit keys.")
        ]);

        Assert.Multiple(() => {
            Assert.That(prompt, Does.Contain("Orion Vale"));
            Assert.That(prompt, Does.Contain("Thread ID: thread-123"));
            Assert.That(prompt, Does.Contain("Use explicit key list (safer hue filter)"));
            Assert.That(prompt, Does.Contain("Created TintKeys.cs with 74 explicit keys."));
            Assert.That(prompt, Does.Contain("do not search by agent name"));
        });
    }

    // ── InteractiveControlStateCalculator ────────────────────────────────────
    // Tests for state transitions in the prompt-execution lifecycle.

    [Test]
    public void Calculate_DisablesInstallButton_WhenNoWorkspaceOpen() {
        var state = InteractiveControlStateCalculator.Calculate(
            hasWorkspace: false,
            squadInstalled: false,
            isInstallingSquad: false,
            isPromptRunning: false,
            canAbortBackgroundTask: false,
            currentPromptText: null);

        Assert.That(state.InstallSquadEnabled, Is.False);
    }

    [Test]
    public void Calculate_EnablesInstallButton_WhenWorkspaceExistsAndSquadNotInstalled() {
        var state = InteractiveControlStateCalculator.Calculate(
            hasWorkspace: true,
            squadInstalled: false,
            isInstallingSquad: false,
            isPromptRunning: false,
            canAbortBackgroundTask: false,
            currentPromptText: null);

        Assert.That(state.InstallSquadEnabled, Is.True);
    }

    [Test]
    public void Calculate_DisablesAllInteractions_WhileSquadIsInstalling() {
        var state = InteractiveControlStateCalculator.Calculate(
            hasWorkspace: true,
            squadInstalled: false,
            isInstallingSquad: true,
            isPromptRunning: false,
            canAbortBackgroundTask: false,
            currentPromptText: null);

        Assert.Multiple(() => {
            Assert.That(state.PromptEnabled, Is.False);
            Assert.That(state.RunEnabled, Is.False);
            Assert.That(state.AgentItemsEnabled, Is.False);
            Assert.That(state.OutputEnabled, Is.False);
            Assert.That(state.InstallSquadEnabled, Is.False);
        });
    }

    [Test]
    public void Calculate_DisablesAbort_WhenPromptIsIdle() {
        var state = InteractiveControlStateCalculator.Calculate(
            hasWorkspace: true,
            squadInstalled: true,
            isInstallingSquad: false,
            isPromptRunning: false,
            canAbortBackgroundTask: false,
            currentPromptText: string.Empty);

        Assert.That(state.AbortEnabled, Is.False);
    }

    [Test]
    public void Calculate_EnablesAbort_WhenPromptIsRunning() {
        var state = InteractiveControlStateCalculator.Calculate(
            hasWorkspace: true,
            squadInstalled: true,
            isInstallingSquad: false,
            isPromptRunning: true,
            canAbortBackgroundTask: false,
            currentPromptText: "building something");

        Assert.That(state.AbortEnabled, Is.True);
    }

    [Test]
    public void Calculate_EnablesRunDoctor_WhenIdleAndSquadInstalled() {
        var state = InteractiveControlStateCalculator.Calculate(
            hasWorkspace: true,
            squadInstalled: true,
            isInstallingSquad: false,
            isPromptRunning: false,
            canAbortBackgroundTask: false,
            currentPromptText: string.Empty);

        Assert.That(state.RunDoctorEnabled, Is.True);
    }

    [Test]
    public void Calculate_DisablesRunDoctor_WhenPromptIsRunning() {
        var state = InteractiveControlStateCalculator.Calculate(
            hasWorkspace: true,
            squadInstalled: true,
            isInstallingSquad: false,
            isPromptRunning: true,
            canAbortBackgroundTask: false,
            currentPromptText: "running");

        Assert.That(state.RunDoctorEnabled, Is.False);
    }

    [Test]
    public void Calculate_EnablesAllInteractiveControls_WhenFullyReadyAndIdle() {
        var state = InteractiveControlStateCalculator.Calculate(
            hasWorkspace: true,
            squadInstalled: true,
            isInstallingSquad: false,
            isPromptRunning: false,
            canAbortBackgroundTask: false,
            currentPromptText: "some prompt");

        Assert.Multiple(() => {
            Assert.That(state.PromptEnabled, Is.True);
            Assert.That(state.RunEnabled, Is.True);
            Assert.That(state.AgentItemsEnabled, Is.True);
            Assert.That(state.OutputEnabled, Is.True);
            Assert.That(state.CopyEnabled, Is.True);
        });
    }

    // ── PromptHistoryNavigator ────────────────────────────────────────────────

    [Test]
    public void Navigate_EmptyHistory_ReturnsUnchangedResult() {
        var result = PromptHistoryNavigator.Navigate(
            history: Array.Empty<PromptHistoryEntry>(),
            historyIndex: null,
            historyDraft: null,
            historyDraftAttachments: null,
            currentText: "current", currentAttachments: [],
            direction: -1);

        Assert.Multiple(() => {
            Assert.That(result.Changed, Is.False);
            Assert.That(result.Text, Is.EqualTo("current"));
        });
    }

    [Test]
    public void Navigate_FromNullIndex_NavigatingBack_LoadsMostRecentEntry() {
        PromptHistoryEntry[] history = [new("oldest", []), new("newest", [])];

        var result = PromptHistoryNavigator.Navigate(
            history,
            historyIndex: null,
            historyDraft: null,
            historyDraftAttachments: null,
            currentText: "current draft", currentAttachments: [],
            direction: -1);

        Assert.Multiple(() => {
            Assert.That(result.Changed, Is.True);
            Assert.That(result.Text, Is.EqualTo("newest")); // last = most recent
            Assert.That(result.HistoryIndex, Is.EqualTo(1));
            Assert.That(result.HistoryDraft, Is.EqualTo("current draft"));
        });
    }

    [Test]
    public void Navigate_AtCurrentDraftPosition_NavigatingForward_ReturnsUnchanged() {
        // historyIndex == null means we're already at the "live" draft position.
        // Navigating forward (direction = +1) should clamp and return unchanged.
        PromptHistoryEntry[] history = [new("first", [])];

        var result = PromptHistoryNavigator.Navigate(
            history,
            historyIndex: null,
            historyDraft: null,
            historyDraftAttachments: null,
            currentText: "draft", currentAttachments: [],
            direction: +1);

        Assert.Multiple(() => {
            Assert.That(result.Changed, Is.False);
            Assert.That(result.Text, Is.EqualTo("draft"));
        });
    }

    [Test]
    public void Navigate_AtOldestEntry_NavigatingBackFurther_ReturnsUnchanged() {
        PromptHistoryEntry[] history = [new("oldest", []), new("newest", [])];

        // Navigate backward twice to reach index 0 (oldest).
        var step1 = PromptHistoryNavigator.Navigate(history, null, null, null, "draft", [], -1);
        var atOldest = PromptHistoryNavigator.Navigate(history, step1.HistoryIndex, step1.HistoryDraft, step1.HistoryDraftAttachments, step1.Text, [], -1);

        Assert.That(atOldest.HistoryIndex, Is.EqualTo(0), "Precondition: should be at oldest entry");

        // Attempt to navigate further back — must clamp.
        var result = PromptHistoryNavigator.Navigate(
            history,
            atOldest.HistoryIndex,
            atOldest.HistoryDraft,
            atOldest.HistoryDraftAttachments,
            atOldest.Text,
            currentAttachments: [],
            direction: -1);

        Assert.Multiple(() => {
            Assert.That(result.Changed, Is.False);
            Assert.That(result.HistoryIndex, Is.EqualTo(0));
        });
    }

    [Test]
    public void Navigate_FromMidHistory_BackwardStep_LoadsOlderEntry() {
        PromptHistoryEntry[] history = [new("oldest", []), new("middle", []), new("newest", [])];

        // Navigate to "newest" (index 2).
        var atNewest = PromptHistoryNavigator.Navigate(history, null, null, null, "draft", [], -1);
        Assert.That(atNewest.HistoryIndex, Is.EqualTo(2), "Precondition: at newest entry");

        // Navigate back one step → should load "middle" (index 1).
        var atMiddle = PromptHistoryNavigator.Navigate(
            history,
            atNewest.HistoryIndex,
            atNewest.HistoryDraft,
            atNewest.HistoryDraftAttachments,
            atNewest.Text,
            currentAttachments: [],
            direction: -1);

        Assert.Multiple(() => {
            Assert.That(atMiddle.Changed, Is.True);
            Assert.That(atMiddle.Text, Is.EqualTo("middle"));
            Assert.That(atMiddle.HistoryIndex, Is.EqualTo(1));
        });
    }

    // ── PromptExecutionController local-command behavior ─────────────────────

    [Test]
    public void TryHandleLocalCommand_Cast_IsHandledAndShowsCastAgentWindow() {
        var transcriptLines = new List<string>();
        var showCastAgentWindowCallCount = 0;

        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            showCastAgentWindow: () => {
                showCastAgentWindowCallCount++;
                return null;
            },
            transcriptLines: transcriptLines);

        var handled = controller.TryHandleLocalCommand("/cast", addToHistory: false, clearPromptBox: false);

        Assert.Multiple(() => {
            Assert.That(handled, Is.True);
            Assert.That(showCastAgentWindowCallCount, Is.EqualTo(1));
            Assert.That(transcriptLines, Has.Count.EqualTo(0));
        });
    }

    [TestCase("/hire")]
    [TestCase(" /HIRE ")]
    public void TryHandleLocalCommand_HireAlias_IsHandledShowsCastAgentWindowAndEmitsDeprecationHint(string command) {
        var transcriptLines = new List<string>();
        var showCastAgentWindowCallCount = 0;
        const string expectedHint = "💡 `/hire` is an alias — use `/cast` going forward.";

        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            showCastAgentWindow: () => {
                showCastAgentWindowCallCount++;
                return null;
            },
            transcriptLines: transcriptLines);

        var handled = controller.TryHandleLocalCommand(command, addToHistory: false, clearPromptBox: false);

        Assert.Multiple(() => {
            Assert.That(handled, Is.True);
            Assert.That(showCastAgentWindowCallCount, Is.EqualTo(1));
            Assert.That(transcriptLines, Has.One.EqualTo(expectedHint));
            Assert.That(transcriptLines.Any(line => line.Contains("/hire", StringComparison.Ordinal)), Is.True);
        });
    }

    [TestCase("/freshen")]
    [TestCase(" /FRESHEN ")]
    public void TryHandleLocalCommand_FreshenAlias_IsHandled(string command) {
        var transcriptLines = new List<string>();
        var controller = BuildPromptExecutionControllerForLocalCommandTests(
            showCastAgentWindow: () => null,
            transcriptLines: transcriptLines);

        var handled = controller.TryHandleLocalCommand(command, addToHistory: false, clearPromptBox: false);

        Assert.That(handled, Is.True);
    }

    // ── LocalPromptSubmissionPolicy.CanSubmitWhilePromptRunning ──────────────
    // This method is tested independently of ShouldRetainPromptAfterLocalSubmit.

    [TestCase("/activate")]
    [TestCase("/agents")]
    [TestCase("/deactivate")]
    [TestCase("/cast")]
    [TestCase("/doctor")]
    [TestCase("/dropTasks")]
    [TestCase("/health")]
    [TestCase("/help")]
    [TestCase("/hire")]
    [TestCase("/model")]
    [TestCase("/retire")]
    [TestCase("/status")]
    [TestCase("/tasks")]
    [TestCase("/version")]
    public void CanSubmitWhilePromptRunning_ForBusySafeCommand_ReturnsTrue(string command) {
        Assert.That(LocalPromptSubmissionPolicy.CanSubmitWhilePromptRunning(command), Is.True);
    }

    [Test]
    public void CanSubmitWhilePromptRunning_ForRegularFreeformPrompt_ReturnsFalse() {
        Assert.That(
            LocalPromptSubmissionPolicy.CanSubmitWhilePromptRunning("build the authentication module"),
            Is.False);
    }

    [Test]
    public void CanSubmitWhilePromptRunning_ForNullPrompt_ReturnsFalse() {
        Assert.That(LocalPromptSubmissionPolicy.CanSubmitWhilePromptRunning(null), Is.False);
    }

    [Test]
    public void CanSubmitWhilePromptRunning_ForEmptyPrompt_ReturnsFalse() {
        Assert.That(LocalPromptSubmissionPolicy.CanSubmitWhilePromptRunning(string.Empty), Is.False);
    }

    [Test]
    public void CanSubmitWhilePromptRunning_ForClearCommand_ReturnsFalse() {
        // /clear is intentionally absent from the busy-safe list.
        Assert.That(LocalPromptSubmissionPolicy.CanSubmitWhilePromptRunning("/clear"), Is.False);
    }

    [Test]
    public void CanSubmitWhilePromptRunning_ForSessionCommand_ReturnsFalse() {
        // /sessions and /session are not in the busy-safe list.
        Assert.That(LocalPromptSubmissionPolicy.CanSubmitWhilePromptRunning("/sessions"), Is.False);
    }

    [Test]
    public void CanSubmitWhilePromptRunning_IsCaseInsensitive() {
        Assert.Multiple(() => {
            Assert.That(LocalPromptSubmissionPolicy.CanSubmitWhilePromptRunning("/TASKS"), Is.True);
            Assert.That(LocalPromptSubmissionPolicy.CanSubmitWhilePromptRunning("/Status"), Is.True);
        });
    }

    // ── SlashCommandParameterPolicy ───────────────────────────────────────────

    [TestCase("/activate")]
    [TestCase("/deactivate")]
    [TestCase("/retire")]
    public void RequiresParameter_ForParameterRequiredCommand_ReturnsTrue(string command) {
        Assert.That(SlashCommandParameterPolicy.RequiresParameter(command), Is.True);
    }

    [TestCase("/help")]
    [TestCase("/tasks")]
    [TestCase("/status")]
    [TestCase("/agents")]
    [TestCase("/model")]
    [TestCase("/version")]
    [TestCase("/clear")]
    public void RequiresParameter_ForSimpleOrUnknownCommand_ReturnsFalse(string command) {
        Assert.That(SlashCommandParameterPolicy.RequiresParameter(command), Is.False);
    }

    [Test]
    public void RequiresParameter_IsCaseInsensitive() {
        Assert.Multiple(() => {
            Assert.That(SlashCommandParameterPolicy.RequiresParameter("/ACTIVATE"), Is.True);
            Assert.That(SlashCommandParameterPolicy.RequiresParameter("/Deactivate"), Is.True);
            Assert.That(SlashCommandParameterPolicy.RequiresParameter("/RETIRE"), Is.True);
        });
    }

    [Test]
    public void RequiresParameter_TrimsWhitespaceBeforeChecking() {
        Assert.That(SlashCommandParameterPolicy.RequiresParameter("  /activate  "), Is.True);
    }

    // ── Attachment-strip history algorithm (PEC lines 1964–1966) ──────────────

    [Test]
    public void AttachmentStrip_PromptWithAttachmentBlock_HistoryTextIsCleanUserMessage() {
        // Reproduce the exact 3-line algorithm from
        // PromptExecutionController.ExecuteCoordinatorTurnAsync (lines 1964–1966).
        var block = AttachmentBlockFormatter.BuildTypedAttachmentBlock("code", "snippet.cs", "int x = 1;");
        var visiblePrompt = block + "\n\nPlease review the above.";

        var historyText = visiblePrompt;
        var bodyStart = AttachmentBlockFormatter.StripTypedAttachmentHeaders(visiblePrompt);
        if (bodyStart >= 0) historyText = visiblePrompt[bodyStart..];

        Assert.That(historyText, Is.EqualTo("Please review the above."));
    }

    [Test]
    public void AttachmentStrip_PlainPromptWithoutAttachmentBlock_HistoryTextIsUnchanged() {
        // When there is no attachment block, StripTypedAttachmentHeaders returns -1
        // and the algorithm leaves visiblePrompt untouched.
        var visiblePrompt = "Just a plain prompt.";

        var historyText = visiblePrompt;
        var bodyStart = AttachmentBlockFormatter.StripTypedAttachmentHeaders(visiblePrompt);
        if (bodyStart >= 0) historyText = visiblePrompt[bodyStart..];

        Assert.That(historyText, Is.EqualTo(visiblePrompt));
    }

    [Test]
    public void AttachmentStrip_PlainMultiParagraphPrompt_HistoryTextIsUnchanged() {
        var visiblePrompt = "First paragraph.\n\nSecond paragraph.";

        var historyText = visiblePrompt;
        var bodyStart = AttachmentBlockFormatter.StripTypedAttachmentHeaders(visiblePrompt);
        if (bodyStart >= 0) historyText = visiblePrompt[bodyStart..];

        Assert.That(historyText, Is.EqualTo(visiblePrompt));
    }

    internal static PromptExecutionController BuildPromptExecutionControllerForLocalCommandTests(
        Func<CastAgentWindow.CastAgentSubmission?> showCastAgentWindow,
        List<string> transcriptLines,
        Func<bool>? getIsPromptRunning = null,
        Action<string, bool>? enqueuePrompt = null,
        Func<int>? getVisibleCoordinatorResponseLength = null,
        SessionWorkspace? workspace = null,
        WorkspaceConversationStore? store = null,
        Func<Task>? runProvider = null,
        bool persistConversation = false,
        Action<TranscriptConversationManager>? observeConversation = null,
        Func<string, string?, string?, Task<string>>? prepareSession = null,
        Func<TranscriptThreadState, string, TranscriptTurnView>? beginTurn = null,
        SquadCliAdapter? squadCliAdapter = null,
        ISquadBridgePromptBuilder? promptBuilder = null,
        Func<Task>? waitForBridgeUiEventsApplied = null,
        Action<bool>? setIsPromptRunning = null,
        Func<Task<string?>>? consumeFreshness = null,
        Func<string, SquadRuntimeBinding?, Task>? runBoundProvider = null,
        Func<SquadRuntimeBinding, SquadCastingRequest, Task<SquadCommandResult>>? executeCastingAsync = null,
        Func<string, bool>? confirmCasting = null,
        Func<string, Task>? refreshCastingAsync = null) {
        IWorkspaceContext workspaceContext = new StubWorkspaceContext(workspace);
        IPromptBoxState promptBoxState = new StubPromptBoxState();

        var coordinatorThread = new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Squad",
            DateTimeOffset.UtcNow);

        ITranscriptRenderSink transcriptSink = new TranscriptPanelController(
            beginTranscriptTurn: prompt => coordinatorThread.CurrentTurn = beginTurn?.Invoke(coordinatorThread, prompt)!,
            finalizeCurrentTurnResponse: () => { },
            appendLine: (text, _) => transcriptLines.Add(text),
            selectTranscriptThread: _ => { },
            getCoordinatorThread: () => coordinatorThread,
            getLastQuickReplyEntry: () => null,
            clearLastQuickReplyEntry: () => { },
            renderResponseEntry: _ => { },
            ensureThreadFooterAtEnd: _ => { },
            scrollToEndIfAtBottom: () => { },
            getToolEntries: () => [],
            renderToolEntry: _ => { },
            updateToolSpinnerState: () => { });

        IAgentRosterView agentRosterView = new AgentRosterController(
            getAgents: () => [],
            getCurrentSessionState: () => null);

        var conversationManager = MakeConversationManager(coordinatorThread, store,
            persistConversation ? workspace : null);
        observeConversation?.Invoke(conversationManager);
        if (workspace is not null && store is not null) {
            conversationManager.ConversationState = store.Load(workspace.FolderPath);
            conversationManager.CurrentSessionId = "test-session";
        }
        var backgroundTaskPresenter = MakeBackgroundTaskPresenter();
        squadCliAdapter ??= new SquadCliAdapter(new FakeWorkspacePaths(), new StubResolutionService());

        return new PromptExecutionController(
            runPromptAsync: (prompt, _, _, _, binding) =>
                runBoundProvider?.Invoke(prompt, binding) ?? runProvider?.Invoke() ?? Task.CompletedTask,
            runNamedAgentDelegationAsync: (_, _, _, _, _) => runProvider?.Invoke() ?? Task.CompletedTask,
            runNamedAgentDirectAsync: (_, _, _, _, _, _) => runProvider?.Invoke() ?? Task.CompletedTask,
            workspaceContext: workspaceContext,
            promptBoxState: promptBoxState,
            transcriptSink: transcriptSink,
            agentRosterView: agentRosterView,
            conversationManager: conversationManager,
            backgroundTaskPresenter: backgroundTaskPresenter,
            squadCliAdapter: squadCliAdapter,
            getIsPromptRunning: getIsPromptRunning ?? (() => false),
            setIsPromptRunning: setIsPromptRunning ?? (_ => { }),
            getIsClosing: () => false,
            getRestartPending: () => false,
            close: () => { },
            getPendingRoutingRepairRecheck: () => false,
            setPendingRoutingRepairRecheck: _ => { },
            getPendingSupplementalInstruction: () => null,
            clearPendingSupplementalInstruction: () => { },
            getPendingQuickReplyRoutingInstruction: () => null,
            getPendingQuickReplyRouteMode: () => null,
            updateInteractiveControlState: () => { },
            updateLeadAgent: (_, _, _) => { },
            updateSessionState: _ => { },
            refreshAgentCards: () => { },
            refreshSidebar: () => { },
            setInstallStatus: _ => { },
            canShowOwnedWindow: () => false,
            showTextWindow: (_, _) => { },
            clearSessionView: () => { },
            showTasksStatusWindow: () => { },
            hideTasksStatusWindow: () => { },
            showApprovalWindow: () => { },
            showLiveTraceWindow: () => { },
            showScreenshotHealthWindow: () => { },
            runDoctor: () => { },
            showCastAgentWindow: _ => showCastAgentWindow(),
            enqueuePrompt: enqueuePrompt ?? ((_, _) => { }),
            showScreenshotOverlay: () => { },
            triggerCodeHealthCycle: () => { },
            showRuntimeIssue: _ => new WorkspaceIssuePresentation("test", "test"),
            clearRuntimeIssue: () => { },
            waitForRoutingRepairSettleAsync: () => Task.CompletedTask,
            maybePublishRoutingIssue: (_, _) => { },
            promptHealthTimer: new DispatcherTimer(),
            waitForBridgeUiEventsAppliedAsync: waitForBridgeUiEventsApplied ?? (() => Task.CompletedTask),
            getModelObservedThisSession: () => false,
            workspacePaths: new FakeWorkspacePaths(),
            getVisibleCoordinatorResponseLength: getVisibleCoordinatorResponseLength,
            prepareSessionAsync: prepareSession,
            promptBuilder: promptBuilder,
            consumeInterruptedPromptFreshnessInstructionAsync: consumeFreshness,
            executeCastingAsync: executeCastingAsync,
            confirmCasting: confirmCasting,
            refreshCastingAsync: refreshCastingAsync);
    }

    private static TranscriptThreadState BuildCompletedBackgroundAgentThread() {
        var thread = new TranscriptThreadState(
            "agent-1",
            TranscriptThreadKind.Agent,
            "Cassian Rook",
            new DateTimeOffset(2026, 10, 15, 20, 0, 0, TimeSpan.FromHours(-4))) {
            WasObservedAsBackgroundTask = true,
            StatusText = "Completed",
            CompletedAt = new DateTimeOffset(2026, 10, 15, 20, 49, 17, TimeSpan.FromHours(-4)),
            Prompt = "Fix the audio-start slowdown.",
            LatestResponse = "Committed responsiveness changes.",
            LastCoordinatorAnnouncedResponse = "Committed responsiveness changes."
        };

        return thread;
    }

    private static TranscriptConversationManager MakeConversationManager(
        TranscriptThreadState coordinatorThread, WorkspaceConversationStore? store = null,
        SessionWorkspace? workspace = null) {
        return new TranscriptConversationManager(
            getWorkspace: () => workspace,
            getPromptText: () => string.Empty,
            setPromptText: (_, _, _, _) => { },
            getPromptCaretState: () => (0, 0, 0),
            isClosing: () => false,
            renderPersistedTurn: (_, _, _) => { },
            coordinatorThread: () => coordinatorThread,
            selectedThread: () => null,
            maybePublishRoutingIssue: _ => { },
            syncAgentCardsWithThreads: () => { },
            dispatcher: Dispatcher.CurrentDispatcher,
            scrollOutputToEnd: _ => { },
            agentThreadRegistry: MakeRegistry(),
            getToolEntries: () => new Dictionary<string, ToolTranscriptEntry>(),
            getCurrentTurn: () => coordinatorThread.CurrentTurn,
            setCurrentTurnNull: () => coordinatorThread.CurrentTurn = null,
            beginBulkDocumentLoad: _ => { },
            endBulkDocumentLoad: _ => { },
            getScrollableHeight: () => 0d,
            getVerticalOffset: () => 0d,
            scrollToAbsoluteOffset: _ => { },
            updateScrollLayout: () => { },
            conversationStore: store);
    }

    private static BackgroundTaskPresenter MakeBackgroundTaskPresenter() {
        return new BackgroundTaskPresenter(
            agentThreadRegistry: MakeRegistry(),
            appendLine: (_, _) => { },
            syncAgentCards: () => { },
            isPromptRunning: () => false,
            currentTurn: () => null,
            themeBrush: _ => Brushes.Transparent,
            tryPostToUi: (action, _) => action(),
            isClosing: () => false,
            updateLeadAgent: (_, _, _) => { },
            updateSessionState: _ => { },
            persistAgentThreadSnapshot: _ => { },
            currentTurnSnapshot: () => new CurrentTurnStatusSnapshot(false, false, false),
            agentActiveDisplayLinger: TimeSpan.FromSeconds(30),
            dynamicAgentHistoryRetention: TimeSpan.FromDays(7));
    }

    private static AgentThreadRegistry MakeRegistry() =>
        new(
            beginTranscriptTurn: (_, _) => { },
            finalizeCurrentTurnResponse: _ => { },
            collapseCurrentTurnThinking: _ => { },
            renderToolEntry: _ => { },
            updateToolSpinnerState: () => { },
            syncActiveToolName: () => { },
            syncThreadChip: _ => { },
            syncTaskToolTranscriptLink: _ => { },
            appendText: (_, _) => { },
            syncAgentCards: () => { },
            syncAgentCardsWithThreads: () => { },
            getKnownTeamAgentDescriptors: () => Array.Empty<TeamAgentDescriptor>(),
            updateTranscriptThreadBadge: () => { },
            isThreadActiveForDisplay: _ => false,
            observeBackgroundAgentActivity: (_, _) => { },
            renderConversationHistory: (_, _) => Task.CompletedTask,
            resolveBackgroundAgentDisplayLabel: _ => string.Empty,
            buildAgentLabel: _ => string.Empty);

    private sealed class StubPromptBuilder : ISquadBridgePromptBuilder {
        public BuildResult Build(
            string prompt,
            string quickReplyInstruction,
            string? quickReplyRoutingInstruction,
            string? quickReplyRouteMode,
            string? supplementalInstruction,
            string? workspaceFolder,
            string? coordinatorDelegationAccountabilityInstruction = null,
            SquadRuntimeBinding? expectedRuntimeBinding = null) => new(prompt, "custom");
    }

    private sealed class StubResolutionService : ISquadCliResolutionService {
        private static readonly ResolvedCliCandidate Candidate = new(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.Unknown,
            RuntimeType: CliRuntimeType.NativeExecutable,
            ExecutablePath: "squad",
            EntryScriptPath: null,
            Version: null,
            IsAvailable: false,
            AgentCmdSupport: CliCapabilityStatus.Unknown,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));

        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir) => Task.FromResult(Candidate);
        public Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string workspaceDir) => Task.FromResult(Candidate);
        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate candidate) => Task.FromResult(candidate);
    }

    private sealed class FakeWorkspacePaths : IWorkspacePaths {
        public string ApplicationRoot => @"C:\fake\app";
        public string SquadSdkDirectory => Path.Combine(ApplicationRoot, "Squad.SDK");
        public string RunRootDirectory => Path.Combine(ApplicationRoot, "Run");
        public string AgentImageAssetsDirectory => Path.Combine(ApplicationRoot, "Assets", "Agents");
        public string RoleIconAssetsDirectory => Path.Combine(ApplicationRoot, "Assets", "Roles");
        public string ScreenshotsDirectory => Path.Combine(ApplicationRoot, "docs", "screenshots");
    }

    private sealed class StubWorkspaceContext(SessionWorkspace? workspace = null) : IWorkspaceContext {
        public SessionWorkspace? GetCurrentWorkspace() => workspace;

        public ApplicationSettingsSnapshot GetSettingsSnapshot() =>
            new(
                LastOpenedFolder: null,
                RecentFolders: Array.Empty<string>(),
                AgentAccentColorsByWorkspace: new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase),
                WindowPlacementByWorkspace: new Dictionary<string, WorkspaceWindowPlacement>(StringComparer.OrdinalIgnoreCase),
                PromptFontSize: 14,
                AgentImagePathsByWorkspace: new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase),
                IgnoredRoutingIssueFingerprintsByWorkspace: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    private sealed class StubPromptBoxState : IPromptBoxState {
        public void ClearPromptTextBox() { }
        public void FocusPromptTextBox() { }
        public bool IsPromptTextBoxEnabled => true;
        public int QueueCount => 0;
        public string PromptBoxText => string.Empty;
        public void SetPromptBoxText(string text) { }
        public void EnqueueSimItem(PromptQueueItem item) { }
    }
}

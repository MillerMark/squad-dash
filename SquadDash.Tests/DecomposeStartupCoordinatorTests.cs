using System.Threading;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture, Apartment(ApartmentState.STA), NonParallelizable]
internal sealed class DecomposeStartupCoordinatorTests {
    [Test]
    public async Task GitHeadSwitch_RollsBackOwnershipAndAllowsQueuedPromptToDrain() {
        using var workspace = new TestWorkspace();
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var binding = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, candidate);
        var startup = new DecomposeStartupCoordinator();
        var groupRunner = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("tasks.md"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var queue = new PromptQueue();
        var host = new PromptQueueCoordinator(queue);
        host.ConfigureWorkstreams(store, workspace.RootPath, () => true);
        var promptDispatches = 0;
        TranscriptConversationManager? conversation = null;
        var controller = PromptExecutionControllerTests.BuildPromptExecutionControllerForLocalCommandTests(
            () => null, [], workspace: new SessionWorkspace(workspace.RootPath, null, null),
            store: store, squadCliAdapter: adapter, persistConversation: true,
            observeConversation: value => conversation = value,
            runProvider: () => { promptDispatches++; return Task.CompletedTask; });
        controller.WorkstreamCoordinator = host;
        var priorExecution = new ActiveLoopExecutionState(workspace.GetPath("loop.md"), "retained resume");
        conversation!.UpdateActiveLoopExecutionState(priorExecution);
        await conversation.WaitForPendingSavesAsync();
        var priorExecutionJson = JsonSerializer.Serialize(conversation.ConversationState.ActiveLoopExecution);
        var priorStoredExecutionJson = JsonSerializer.Serialize(store.Load(workspace.RootPath).ActiveLoopExecution);
        var loopStarts = 0;
        var loop = new LoopController((_, _) => Task.CompletedTask, () => { },
            _ => loopStarts++, () => { }, _ => { }, _ => { }, _ => { });
        var log = new PlanExecutionLog(workspace.RootPath);
        var stateDirectory = workspace.GetPath("health");
        var state = new CodeHealthStateStore(stateDirectory);
        CodeHealthReport? report = null;
        var planPublications = 0;
        const string response = """
            TASKS_JSON:
            {"groupId":"HEALTH-20260101","groupTitle":"Follow-up","branch":"health",
             "summary":"Follow-up work","tasks":[
               {"id":"HEALTH-20260101-001","title":"Fix","description":"Fix it","dependsOn":[],"priority":"high"}]}
            """;
        var runner = new CodeHealthRunner(
            (_, _) => Task.FromResult(7), state, _ => { }, (_, _, _, _, _) => { }, value => report = value,
            wasInboxSavedSince: _ => true,
            executePromptAndCaptureAsync: (_, _) => Task.FromResult((7, response)),
            onDecomposeGroupReady: async group => {
                await startup.PrepareAsync(group.GroupId, groupRunner, () => {
                    entered.SetResult();
                    return release.Task;
                }, binding.EnsureCurrent);
                planPublications++;
                conversation.UpdateActiveLoopExecutionState(new ActiveLoopExecutionState(
                    workspace.GetPath("loop.md"), group.GroupId, group.GroupId));
                log.Append(new PlanExecutionLogEntry("plan_started", DateTimeOffset.UtcNow.ToString("O"),
                    group.GroupId, null, null, null, null, null, null));
                await loop.StartAsync(new LoopMdConfig(1, 5, "", "test"), true);
            },
            ensureRuntimeCurrent: binding.EnsureCurrent);

        var run = runner.StartAsync(new CodeHealthMdConfig(IdleTimeout: 15, MaxTasksPerSession: 1, Safety: "report-only",
            Tasks: [new CodeHealthTask("health", true, "daily", "report-only", "Review", "Review")]),
            workspace.RootPath, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        queue.Enqueue("Ordinary queued prompt", 1);
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.EqualTo("HEALTH-20260101"));
            Assert.That(startup.GroupRunner, Is.SameAs(groupRunner));
            Assert.That(startup.BlocksQueueDispatch, Is.True);
        });
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath,
            SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        release.SetResult("abc123\n");
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() => {
            Assert.That(report!.TaskResults.Single().Outcome, Is.EqualTo(CodeHealthTaskOutcome.Error));
            Assert.That(report.TaskResults.Single().ErrorMessage, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(state.GetLastRunAt("health"), Is.Null);
            Assert.That(File.Exists(Path.Combine(stateDirectory, "code-health-state.json")), Is.False);
            Assert.That(loopStarts, Is.Zero);
            Assert.That(loop.IsRunning, Is.False);
            Assert.That(planPublications, Is.Zero);
            Assert.That(log.Load(), Is.Empty);
            Assert.That(JsonSerializer.Serialize(conversation.ConversationState.ActiveLoopExecution), Is.EqualTo(priorExecutionJson));
            Assert.That(JsonSerializer.Serialize(store.Load(workspace.RootPath).ActiveLoopExecution), Is.EqualTo(priorStoredExecutionJson));
            Assert.That(startup.ActiveGroupId, Is.Null);
            Assert.That(startup.GroupRunner, Is.Null);
            Assert.That(startup.BlocksQueueDispatch, Is.False);
        });

        if (!startup.BlocksQueueDispatch) {
            var item = queue.Items.Single();
            controller.CurrentDispatchedItem = item;
            var outcome = await controller.ExecutePromptAsync(item.Text, false, false);
            Assert.That(outcome.Succeeded, Is.True);
        }
        Assert.That(promptDispatches, Is.EqualTo(1));
        Assert.That(queue.Items, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GitHeadSwitch_PreservesReplacementOwnershipEvenForSameGroup(bool sameGroup) {
        using var workspace = new TestWorkspace();
        var startup = new DecomposeStartupCoordinator();
        var original = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("original.md"));
        var unrelated = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("unrelated.md"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = true;
        var pending = startup.PrepareAsync("original", original, () => {
            entered.SetResult();
            return release.Task;
        }, () => { if (!current) throw new SquadRuntimeChangedException(); });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        startup.ActiveGroupId = sameGroup ? "original" : "unrelated";
        startup.GroupRunner = unrelated;
        current = false;
        release.SetResult("head");

        Assert.That(async () => await pending, Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.EqualTo(sameGroup ? "original" : "unrelated"));
            Assert.That(startup.GroupRunner, Is.SameAs(unrelated));
            Assert.That(startup.BlocksQueueDispatch, Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Preparation_RestoresPriorReservationWithoutStoppingIt(bool fail) {
        using var workspace = new TestWorkspace();
        var previousRunner = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("previous.md"));
        var startup = new DecomposeStartupCoordinator { ActiveGroupId = "previous", GroupRunner = previousRunner };
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var validations = 0;
        var pending = startup.PrepareAsync("new",
            new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("new.md")),
            () => release.Task,
            () => { if (++validations == 2 && fail) throw new SquadRuntimeChangedException(); });
        Assert.That(startup.ActiveGroupId, Is.EqualTo("new"));
        release.SetResult(" head \n");
        if (fail)
            Assert.That(async () => await pending, Throws.TypeOf<SquadRuntimeChangedException>());
        else
            Assert.That(await pending, Is.EqualTo("head"));
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.EqualTo("previous"));
            Assert.That(startup.GroupRunner, Is.SameAs(previousRunner));
            Assert.That(startup.BlocksQueueDispatch, Is.True);
        });
    }
}

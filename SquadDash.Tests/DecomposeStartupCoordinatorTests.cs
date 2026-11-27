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
            onDecomposeGroupReady: group =>
                startup.StartAsync(group.GroupId, groupRunner, () => {
                    entered.SetResult();
                    return release.Task;
                }, binding.EnsureCurrent,
                _ => {
                    planPublications++;
                    conversation.UpdateActiveLoopExecutionState(new ActiveLoopExecutionState(
                        workspace.GetPath("loop.md"), group.GroupId, group.GroupId));
                    log.Append(new PlanExecutionLogEntry("plan_started", DateTimeOffset.UtcNow.ToString("O"),
                        group.GroupId, null, null, null, null, null, null));
                    return true;
                },
                () => loop.StartAsync(new LoopMdConfig(1, 5, "", "test"), true)),
            ensureRuntimeCurrent: binding.EnsureCurrent);

        Task DrainAsync() => startup.DrainQueueIfAllowedAsync(async () => {
            var item = queue.Items.Single();
            controller.CurrentDispatchedItem = item;
            var outcome = await controller.ExecutePromptAsync(item.Text, false, false);
            Assert.That(outcome.Succeeded, Is.True);
        });

        var run = runner.StartAsync(new CodeHealthMdConfig(IdleTimeout: 15, MaxTasksPerSession: 1, Safety: "report-only",
            Tasks: [new CodeHealthTask("health", true, "daily", "report-only", "Review", "Review")]),
            workspace.RootPath, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        queue.Enqueue("Ordinary queued prompt", 1);
        await DrainAsync();
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.EqualTo("HEALTH-20260101"));
            Assert.That(startup.GroupRunner, Is.SameAs(groupRunner));
            Assert.That(startup.BlocksQueueDispatch, Is.True);
            Assert.That(promptDispatches, Is.Zero);
            Assert.That(queue.Items, Has.Count.EqualTo(1));
        });
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath,
            SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        release.SetResult("abc123\n");
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await conversation.WaitForPendingSavesAsync();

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

        await DrainAsync();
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
        var pending = startup.StartAsync("original", original, () => {
            entered.SetResult();
            return release.Task;
        }, () => { if (!current) throw new SquadRuntimeChangedException(); },
        _ => throw new AssertionException("A stale startup must not publish."),
        () => throw new AssertionException("A stale startup must not start a loop."));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        startup.ActiveGroupId = sameGroup ? "original" : "unrelated";
        startup.GroupRunner = unrelated;
        current = false;
        release.SetResult("head");

        await Assert.ThatAsync(async () => await pending, Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.EqualTo(sameGroup ? "original" : "unrelated"));
            Assert.That(startup.GroupRunner, Is.SameAs(unrelated));
            Assert.That(startup.BlocksQueueDispatch, Is.True);
        });
    }

    [TestCase("git")]
    [TestCase("runtime")]
    [TestCase("publication-rejected")]
    [TestCase("publication-error")]
    [TestCase("loop-start")]
    public async Task FailedStartup_RestoresGenuinePriorOwnership(string failure) {
        using var workspace = new TestWorkspace();
        var previousRunner = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("previous.md"));
        var startup = new DecomposeStartupCoordinator { ActiveGroupId = "previous", GroupRunner = previousRunner };
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var validations = 0;
        var publications = 0;
        var loopStarts = 0;
        var pending = startup.StartAsync("new",
            new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("new.md")),
            () => release.Task,
            () => { if (++validations == 2 && failure == "runtime") throw new SquadRuntimeChangedException(); },
            _ => {
                publications++;
                if (failure == "publication-error") throw new IOException("publication failed");
                return failure != "publication-rejected";
            },
            () => {
                loopStarts++;
                throw new IOException("loop start failed");
            });
        Assert.That(startup.ActiveGroupId, Is.EqualTo("new"));
        if (failure == "git")
            release.SetException(new IOException("Git read failed"));
        else
            release.SetResult(" head \n");
        if (failure == "runtime")
            await Assert.ThatAsync(async () => await pending, Throws.TypeOf<SquadRuntimeChangedException>());
        else if (failure == "publication-rejected")
            Assert.That(await pending, Is.False);
        else
            await Assert.ThatAsync(async () => await pending, Throws.TypeOf<IOException>());
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.EqualTo("previous"));
            Assert.That(startup.GroupRunner, Is.SameAs(previousRunner));
            Assert.That(startup.BlocksQueueDispatch, Is.True);
            Assert.That(publications, Is.EqualTo(failure is "git" or "runtime" ? 0 : 1));
            Assert.That(loopStarts, Is.EqualTo(failure == "loop-start" ? 1 : 0));
        });
        var drains = 0;
        await startup.DrainQueueIfAllowedAsync(() => { drains++; return Task.CompletedTask; });
        Assert.That(drains, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PendingOverlap_IsRejectedWithoutReplacingOwnership_EvenForSameGroup(bool sameGroup) {
        using var workspace = new TestWorkspace();
        var startup = new DecomposeStartupCoordinator();
        var firstRunner = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("first.md"));
        var secondRunner = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("second.md"));
        var releaseGit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoopStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startingLoop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publications = 0;
        var first = startup.StartAsync("first", firstRunner, () => releaseGit.Task, () => { },
            head => {
                Assert.That(head, Is.EqualTo("head"));
                publications++;
                return true;
            },
            () => { startingLoop.SetResult(); return releaseLoopStart.Task; });

        Task<bool> StartOverlapping() => startup.StartAsync(sameGroup ? "first" : "second", secondRunner,
            () => throw new AssertionException("Rejected overlap must not read Git."),
            () => throw new AssertionException("Rejected overlap must not enter startup."),
            _ => throw new AssertionException("Rejected overlap must not publish."),
            () => throw new AssertionException("Rejected overlap must not start a loop."));

        var second = StartOverlapping();
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.EqualTo("first"));
            Assert.That(startup.GroupRunner, Is.SameAs(firstRunner));
        });
        releaseGit.SetResult(" head \n");
        await startingLoop.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThatAsync(async () => await StartOverlapping(),
            Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo(DecomposeStartupCoordinator.PendingStartupMessage));
        releaseLoopStart.SetResult();
        Assert.That(await first, Is.True);
        // Observe B's rejection after A completes. B must not roll back or resurrect anything.
        await Assert.ThatAsync(async () => await second,
            Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo(DecomposeStartupCoordinator.PendingStartupMessage));
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.EqualTo("first"));
            Assert.That(startup.GroupRunner, Is.SameAs(firstRunner));
            Assert.That(publications, Is.EqualTo(1));
        });
        var drains = 0;
        await startup.DrainQueueIfAllowedAsync(() => { drains++; return Task.CompletedTask; });
        Assert.That(drains, Is.Zero, "A's running loop still owns dispatch.");

        // The loop's normal stop path releases its genuine ownership.
        startup.ActiveGroupId = null;
        startup.GroupRunner = null;
        await Assert.ThatAsync(async () => await startup.StartAsync("second", secondRunner,
            () => Task.FromException<string>(new IOException("Git read failed after A completed.")),
            () => { },
            _ => throw new AssertionException("Failed preparation must not publish."),
            () => throw new AssertionException("Failed preparation must not start a loop.")),
            Throws.TypeOf<IOException>());
        await startup.DrainQueueIfAllowedAsync(() => { drains++; return Task.CompletedTask; });
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.Null);
            Assert.That(startup.GroupRunner, Is.Null);
            Assert.That(startup.BlocksQueueDispatch, Is.False);
            Assert.That(drains, Is.EqualTo(1));
        });
    }

    [TestCase("git")]
    [TestCase("runtime")]
    public async Task RuntimeRejection_ThenRetriedOverlapFailure_LeavesNoExpiredOwnership(string secondFailure) {
        using var workspace = new TestWorkspace();
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0")));
        var binding = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath,
            SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0"));
        var startup = new DecomposeStartupCoordinator();
        var firstRunner = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("first.md"));
        var secondRunner = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("second.md"));
        var releaseFirst = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publications = 0;
        var loopStarts = 0;
        bool Publish(string _) { publications++; return true; }
        Task StartLoop() { loopStarts++; return Task.CompletedTask; }
        var first = startup.StartAsync("first", firstRunner, () => releaseFirst.Task,
            binding.EnsureCurrent, Publish, StartLoop);
        var overlap = startup.StartAsync("second", secondRunner,
            () => throw new AssertionException("Rejected overlap must not read Git."),
            binding.EnsureCurrent, Publish, StartLoop);
        await Assert.ThatAsync(async () => await overlap,
            Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo(DecomposeStartupCoordinator.PendingStartupMessage));
        var nextBinding = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath,
            SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        releaseFirst.SetResult("first-head");
        await Assert.ThatAsync(async () => await first, Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.Null);
            Assert.That(startup.GroupRunner, Is.Null);
            Assert.That(startup.BlocksQueueDispatch, Is.False);
        });

        var second = startup.StartAsync("second", secondRunner, () => releaseSecond.Task,
            nextBinding.EnsureCurrent, Publish, StartLoop);
        Assert.That(startup.ActiveGroupId, Is.EqualTo("second"));
        if (secondFailure == "git") {
            releaseSecond.SetException(new IOException("Git read failed"));
            await Assert.ThatAsync(async () => await second, Throws.TypeOf<IOException>());
        }
        else {
            SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath,
                SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0"));
            releaseSecond.SetResult("second-head");
            await Assert.ThatAsync(async () => await second, Throws.TypeOf<SquadRuntimeChangedException>());
        }
        var drains = 0;
        await startup.DrainQueueIfAllowedAsync(() => { drains++; return Task.CompletedTask; });
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.Null);
            Assert.That(startup.GroupRunner, Is.Null);
            Assert.That(startup.BlocksQueueDispatch, Is.False);
            Assert.That(publications, Is.Zero);
            Assert.That(loopStarts, Is.Zero);
            Assert.That(drains, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task InitialRuntimeRejection_ReleasesGateWithoutTouchingPriorOwnership() {
        using var workspace = new TestWorkspace();
        var previous = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("previous.md"));
        var startup = new DecomposeStartupCoordinator { ActiveGroupId = "previous", GroupRunner = previous };
        var candidate = new CodeHealthGroupRunner(new DecomposedTasksWriter(), workspace.GetPath("candidate.md"));
        await Assert.ThatAsync(async () => await startup.StartAsync("candidate", candidate,
            () => throw new AssertionException("Rejected runtime must not read Git."),
            () => throw new SquadRuntimeChangedException(),
            _ => throw new AssertionException("Rejected runtime must not publish."),
            () => throw new AssertionException("Rejected runtime must not start a loop.")),
            Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.Multiple(() => {
            Assert.That(startup.ActiveGroupId, Is.EqualTo("previous"));
            Assert.That(startup.GroupRunner, Is.SameAs(previous));
        });
        startup.ActiveGroupId = null;
        startup.GroupRunner = null;
        var drained = false;
        await startup.DrainQueueIfAllowedAsync(() => { drained = true; return Task.CompletedTask; });
        Assert.That(drained, Is.True);
    }
}

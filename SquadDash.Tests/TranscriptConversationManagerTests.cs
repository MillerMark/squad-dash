using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class TranscriptConversationManagerTests {

    [Test, Apartment(ApartmentState.STA)]
    public async Task RepeatedSnapshotAfterStoreNormalization_ReplacesActiveTurn() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("repo");
        Directory.CreateDirectory(workspacePath);
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var thread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", DateTimeOffset.UtcNow);
        var section = new Section();
        var turn = new TranscriptTurnView(
            thread,
            "  prompt whose persistence form is trimmed  ",
            DateTimeOffset.UtcNow,
            section,
            [section]);
        var manager = MakeManager(
            workspace: SessionWorkspace.Create(workspacePath),
            coordinatorThread: thread,
            currentTurn: turn,
            conversationStore: store);
        manager.ConversationState = store.Load(workspacePath);

        manager.SaveWorkspaceInputState();
        await manager.WaitForPendingSavesAsync();
        manager.ConversationState = store.Load(workspacePath);
        Assert.That(manager.ConversationState.Turns.Single().Prompt,
            Is.EqualTo("prompt whose persistence form is trimmed"));

        manager.SaveWorkspaceInputState();
        await manager.WaitForPendingSavesAsync();
        manager.SaveWorkspaceInputState();
        await manager.WaitForPendingSavesAsync();

        Assert.Multiple(() => {
            Assert.That(manager.ConversationState.Turns, Has.Count.EqualTo(1));
            Assert.That(store.Load(workspacePath).Turns, Has.Count.EqualTo(1));
            Assert.That(manager.ConversationState.Turns[0].MaterializationId,
                Is.EqualTo(turn.CompletionId));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    [Apartment(ApartmentState.STA)]
    public async Task PressureCountsOnlyAuthoritativeCompletion_AndPreservesItAcrossRepeatedSnapshots(bool suppressed) {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var thread = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator,
            "Squad", DateTimeOffset.UtcNow);
        var section = new Section();
        var turn = new TranscriptTurnView(thread, "prompt", DateTimeOffset.UtcNow, section, [section]) {
            SuppressTranscript = suppressed, IsSystemInjected = suppressed
        };
        turn.ResponseTextBuilder.Append("streamed text");
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath),
            coordinatorThread: thread, currentTurn: turn, conversationStore: store);
        manager.ConversationState = store.Load(workspace.RootPath) with {
            ContextBoundaryOriginAt = turn.StartedAt.AddMinutes(-1)
        };
        manager.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow, "snapshot");
        Assert.That(manager.ConversationState.CompletedCoordinatorTurnCount, Is.EqualTo(0));
        manager.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow, "completed", completedProviderTurn: true);
        Assert.That(manager.ConversationState.CompletedCoordinatorTurnCount, Is.EqualTo(1));
        await manager.WaitForPendingSavesAsync();
        manager.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow, "late-snapshot");
        manager.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow, "failed-finalization", completedProviderTurn: false);
        await manager.WaitForPendingSavesAsync();
        manager.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow, "completed-again", completedProviderTurn: true);
        Assert.That(manager.ConversationState.CompletedCoordinatorTurnCount, Is.EqualTo(1));
        await manager.WaitForPendingSavesAsync();
        var restoredStore = new WorkspaceConversationStore(workspace.GetPath("private"));
        var restored = restoredStore.Load(workspace.RootPath);
        Assert.Multiple(() => {
            Assert.That(restored.CompletedCoordinatorTurnCount, Is.EqualTo(1));
            Assert.That(restored.CompletedCoordinatorTurnIds, Is.EqualTo(new[] { turn.CompletionId }));
            Assert.That(restored.Turns.Count, Is.EqualTo(suppressed ? 0 : 1));
        });
        if (!suppressed)
            Assert.That(restored.Turns.Single().CountsTowardsContextPressure, Is.True);
        else {
            var json = JsonSerializer.Serialize(restored);
            Assert.That(json, Does.Not.Contain("streamed text").And.Not.Contain("\"prompt\""));
        }

        var replayedTurn = new TranscriptTurnView(thread, turn.Prompt, turn.StartedAt, new Section(), []) {
            CompletionId = turn.CompletionId, SuppressTranscript = suppressed, IsSystemInjected = suppressed
        };
        var recreated = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath),
            coordinatorThread: thread, currentTurn: replayedTurn, conversationStore: restoredStore);
        recreated.ConversationState = restored;
        recreated.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow, "replayed-completion", completedProviderTurn: true);
        await recreated.WaitForPendingSavesAsync();
        Assert.That(restoredStore.Load(workspace.RootPath).CompletedCoordinatorTurnCount, Is.EqualTo(1));
    }

    [TestCase("incomplete")]
    [TestCase("agent")]
    [TestCase("tool")]
    [TestCase("pre-boundary")]
    [TestCase("local-command")]
    [Apartment(ApartmentState.STA)]
    public async Task SuppressedPressure_ExcludesNonCoordinatorCompletions(string excluded) {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var thread = new TranscriptThreadState("owner",
            excluded == "agent" ? TranscriptThreadKind.Agent : TranscriptThreadKind.Coordinator,
            "Owner", DateTimeOffset.UtcNow);
        var turn = new TranscriptTurnView(thread, "hidden prompt", DateTimeOffset.UtcNow, new Section(), []) {
            SuppressTranscript = true, IsSystemInjected = true
        };
        turn.ResponseTextBuilder.Append("hidden result");
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath),
            coordinatorThread: thread, currentTurn: turn, conversationStore: store);
        manager.ConversationState = store.Load(workspace.RootPath) with {
            ContextBoundaryOriginAt = turn.StartedAt.AddMinutes(excluded == "pre-boundary" ? 1 : -1)
        };
        manager.SaveCurrentTurnToConversation(DateTimeOffset.UtcNow,
            excluded == "local-command" ? "local-command-execute" : excluded,
            completedProviderTurn: excluded is not ("incomplete" or "tool"));
        await manager.WaitForPendingSavesAsync();
        Assert.Multiple(() => {
            Assert.That(manager.ConversationState.CompletedCoordinatorTurnCount, Is.Zero);
            Assert.That(manager.ConversationState.CompletedCoordinatorTurnIds, Is.Null.Or.Empty);
            Assert.That(manager.ConversationState.Turns, Is.Empty);
            Assert.That(store.Load(workspace.RootPath).CompletedCoordinatorTurnCount, Is.Zero);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public async Task SuppressedPressure_AfterClearPersists_AndFresheningResetsBoundaryWithoutTranscript() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var thread = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Squad", DateTimeOffset.UtcNow);
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath), conversationStore: store);
        manager.ConversationState = store.Load(workspace.RootPath);
        manager.ClearAndPersist(workspace.RootPath);
        var queued = new QueuedPromptEntry("queued after clear", false) {
            TargetWorkstreamStableId = manager.ConversationState.WorkstreamStableId
        };
        manager.ConversationState = manager.ConversationState with { QueuedPromptEntries = [queued] };
        var turn = new TranscriptTurnView(thread, "hidden", DateTimeOffset.UtcNow, new Section(), []) {
            SuppressTranscript = true
        };
        manager.SaveTranscriptTurnToConversation(turn, DateTimeOffset.UtcNow, completedProviderTurn: true);
        await manager.WaitForPendingSavesAsync();
        var beforeFresh = store.Load(workspace.RootPath);
        Assert.That(beforeFresh.CompletedCoordinatorTurnCount, Is.EqualTo(1));
        Assert.That(beforeFresh.QueuedPromptEntries, Has.Count.EqualTo(1));
        manager.StartFreshSessionPreservingTranscript("fresh-provider-session");
        var fresh = new WorkspaceConversationStore(workspace.GetPath("private")).Load(workspace.RootPath);
        Assert.Multiple(() => {
            Assert.That(fresh.CompletedCoordinatorTurnCount, Is.Zero);
            Assert.That(fresh.CompletedCoordinatorTurnIds, Is.Null.Or.Empty);
            Assert.That(fresh.ContextBoundaryId, Is.Not.EqualTo(beforeFresh.ContextBoundaryId));
            Assert.That(fresh.ContextBoundaryOriginAt, Is.GreaterThan(beforeFresh.ContextBoundaryOriginAt!.Value));
            Assert.That(fresh.Turns, Is.Empty);
            Assert.That(fresh.QueuedPromptEntries, Has.Count.EqualTo(1));
        });
        manager.SaveTranscriptTurnToConversation(turn, DateTimeOffset.UtcNow, completedProviderTurn: true);
        Assert.That(manager.ConversationState.CompletedCoordinatorTurnCount, Is.Zero, "late pre-boundary completion");
    }

    [Test, Apartment(ApartmentState.STA)]
    public async Task PressureCompletionReceipts_PreserveLegacyCount_AndCountDistinctSuppressedTurns() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var thread = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Squad", DateTimeOffset.UtcNow);
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath), conversationStore: store);
        manager.ConversationState = store.Save(workspace.RootPath, store.Load(workspace.RootPath) with {
            CompletedCoordinatorTurnCount = 30
        });
        var startedAt = DateTimeOffset.UtcNow;
        foreach (var suppressed in new[] { true, true, false }) {
            var turn = new TranscriptTurnView(thread, "same prompt", startedAt, new Section(), []) {
                SuppressTranscript = suppressed
            };
            turn.ResponseTextBuilder.Append(suppressed ? "hidden result" : "visible result");
            manager.SaveTranscriptTurnToConversation(turn, DateTimeOffset.UtcNow, completedProviderTurn: true);
            await manager.WaitForPendingSavesAsync();
            manager.SaveTranscriptTurnToConversation(turn, DateTimeOffset.UtcNow, completedProviderTurn: true);
            await manager.WaitForPendingSavesAsync();
        }
        var restored = new WorkspaceConversationStore(workspace.GetPath("private")).Load(workspace.RootPath);
        Assert.Multiple(() => {
            Assert.That(restored.CompletedCoordinatorTurnCount, Is.EqualTo(33));
            Assert.That(restored.CompletedCoordinatorTurnIds, Has.Count.EqualTo(3));
            Assert.That(restored.Turns, Has.Count.EqualTo(1));
            Assert.That(JsonSerializer.Serialize(restored), Does.Not.Contain("hidden result"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void RestoredIncompleteTool_RemainsPendingUntilAuthoritativeSnapshotIsTerminal()
    {
        var manager = MakeManager();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        manager.ConversationState = BuildPendingToolState(startedAt);
        manager.PrepareRestoredIncompleteToolReconciliation();
        var liveResult = manager.ReconcileRestoredIncompleteTools(
            [new SquadBackgroundAgentInfo { ToolCallId = "delegate-1", Status = "working" }],
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(liveResult, Is.Empty);
            Assert.That(manager.ConversationState.Turns.Single().Tools.Single().IsCompleted, Is.False);
        });

        var completedAt = DateTimeOffset.UtcNow;
        var terminalResult = manager.ReconcileRestoredIncompleteTools(
            [new SquadBackgroundAgentInfo
            {
                ToolCallId = "delegate-1",
                Status = "completed",
                CompletedAt = completedAt.ToString("O"),
                LatestResponse = "Finished the delegated work."
            }],
            completedAt);

        var tool = manager.ConversationState.Turns.Single().Tools.Single();
        Assert.Multiple(() =>
        {
            Assert.That(terminalResult, Has.Count.EqualTo(1));
            Assert.That(tool.IsCompleted, Is.True);
            Assert.That(tool.Success, Is.True);
            Assert.That(tool.OutputText, Is.EqualTo("Finished the delegated work."));
            Assert.That(manager.ConversationState.Turns.Single().CompletedAt, Is.Not.Null);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void RestoredIncompleteTool_WithoutSnapshotMatchIsInterruptedOnce()
    {
        var manager = MakeManager();
        manager.ConversationState = BuildPendingToolState(DateTimeOffset.UtcNow.AddMinutes(-3));
        manager.PrepareRestoredIncompleteToolReconciliation();
        var first = manager.ReconcileRestoredIncompleteTools(
            Array.Empty<SquadBackgroundAgentInfo>(),
            DateTimeOffset.UtcNow);
        var second = manager.ReconcileRestoredIncompleteTools(
            Array.Empty<SquadBackgroundAgentInfo>(),
            DateTimeOffset.UtcNow.AddSeconds(1));

        var tool = manager.ConversationState.Turns.Single().Tools.Single();
        Assert.Multiple(() =>
        {
            Assert.That(first, Has.Count.EqualTo(1));
            Assert.That(second, Is.Empty);
            Assert.That(tool.IsCompleted, Is.True);
            Assert.That(tool.Success, Is.False);
            Assert.That(tool.ProgressText, Is.EqualTo("Interrupted by application restart."));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void RestoredIncompleteTool_UsesPersistedCompletedWorkerWhenSnapshotNoLongerListsIt()
    {
        var manager = MakeManager();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        var completedAt = startedAt.AddMinutes(2);
        manager.ConversationState = BuildPendingToolState(startedAt) with
        {
            Threads = [BuildWorkerThread(startedAt, "Completed", completedAt)]
        };
        manager.PrepareRestoredIncompleteToolReconciliation();

        var result = manager.ReconcileRestoredIncompleteTools(
            Array.Empty<SquadBackgroundAgentInfo>(),
            DateTimeOffset.UtcNow);

        var tool = manager.ConversationState.Turns.Single().Tools.Single();
        Assert.Multiple(() =>
        {
            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(tool.IsCompleted, Is.True);
            Assert.That(tool.Success, Is.True);
            Assert.That(tool.FinishedAt, Is.EqualTo(completedAt));
            Assert.That(tool.OutputText, Is.EqualTo("Persisted worker result."));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void RestoredIncompleteTool_MatchesLiveWorkerByPersistedAgentIdentity()
    {
        var manager = MakeManager();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        manager.ConversationState = BuildPendingToolState(startedAt) with
        {
            Threads = [BuildWorkerThread(startedAt, "Running", completedAt: null)]
        };
        manager.PrepareRestoredIncompleteToolReconciliation();

        var result = manager.ReconcileRestoredIncompleteTools(
            [new SquadBackgroundAgentInfo { AgentId = "worker-1", Status = "running" }],
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Empty);
            Assert.That(manager.ConversationState.Turns.Single().Tools.Single().IsCompleted, Is.False);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void RestoredIncompleteTool_PersistedCompletionWinsOverReusedLiveAgentIdentity()
    {
        var manager = MakeManager();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        var completedAt = startedAt.AddMinutes(2);
        manager.ConversationState = BuildPendingToolState(startedAt) with
        {
            Threads = [BuildWorkerThread(startedAt, "Completed", completedAt)]
        };
        manager.PrepareRestoredIncompleteToolReconciliation();

        var result = manager.ReconcileRestoredIncompleteTools(
            [new SquadBackgroundAgentInfo { AgentId = "worker-1", Status = "running" }],
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(manager.ConversationState.Turns.Single().Tools.Single().Success, Is.True);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void RestoredIncompleteTool_DoesNotMatchDisplayNameWhenAgentIdsConflict()
    {
        var manager = MakeManager();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        manager.ConversationState = BuildPendingToolState(startedAt) with
        {
            Threads = [BuildWorkerThread(startedAt, "Running", completedAt: null)]
        };
        manager.PrepareRestoredIncompleteToolReconciliation();

        var result = manager.ReconcileRestoredIncompleteTools(
            [new SquadBackgroundAgentInfo
            {
                AgentId = "different-worker",
                AgentName = "worker",
                AgentDisplayName = "Worker",
                Status = "running"
            }],
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(manager.ConversationState.Turns.Single().Tools.Single().Success, Is.False);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void RestoredIncompleteTool_AmbiguousFallbackIdentityRemainsPending()
    {
        var manager = MakeManager();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        manager.ConversationState = BuildPendingToolState(startedAt) with
        {
            Threads = [BuildWorkerThread(startedAt, "Running", completedAt: null, agentId: null)]
        };
        manager.PrepareRestoredIncompleteToolReconciliation();

        var result = manager.ReconcileRestoredIncompleteTools(
            [
                new SquadBackgroundAgentInfo { AgentId = "worker-a", AgentName = "worker", Status = "running" },
                new SquadBackgroundAgentInfo { AgentId = "worker-b", AgentName = "worker", Status = "running" }
            ],
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Empty);
            Assert.That(manager.ConversationState.Turns.Single().Tools.Single().IsCompleted, Is.False);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void PersistConversationState_DoesNotFoldSuppressedCoordinatorTurnIntoTranscript()
    {
        using var workspace = new TestWorkspace();
        var sessionWorkspace = SessionWorkspace.Create(workspace.RootPath);
        var thread = new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Squad",
            DateTimeOffset.UtcNow);
        var suppressed = new TranscriptTurnView(
            thread,
            "internal repair",
            DateTimeOffset.UtcNow,
            new Section(),
            Array.Empty<Block>())
        {
            SuppressTranscript = true,
        };
        var manager = MakeManager(
            workspace: sessionWorkspace,
            coordinatorThread: thread,
            currentTurn: suppressed);
        var visible = MakeTurn("Visible coordinator response");
        manager.ConversationState = manager.ConversationState with { Turns = [visible] };

        manager.PersistConversationState(manager.ConversationState, "test-suppressed-turn");

        Assert.Multiple(() =>
        {
            Assert.That(manager.ConversationState.Turns, Has.Count.EqualTo(1));
            Assert.That(manager.ConversationState.Turns[0].ResponseText,
                Is.EqualTo("Visible coordinator response"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void AppendDurableCoordinatorHostNotice_AttachesOutcomeToVisibleHistory()
    {
        using var workspace = new TestWorkspace();
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath));
        manager.ConversationState = manager.ConversationState with
        {
            Turns = [MakeTurn("Visible coordinator response")],
        };

        manager.AppendDurableCoordinatorHostNotice("Plan was not staged. Invalid transport envelope.");

        var notice = manager.ConversationState.Turns.Single().GetHostNotices().Single();
        Assert.That(notice.Text, Is.EqualTo("Plan was not staged. Invalid transport envelope."));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void PersistTranscriptTurnSnapshot_FinalizedTurnRetainsLateAcceptedSteering()
    {
        using var workspace = new TestWorkspace();
        var thread = new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Squad",
            DateTimeOffset.UtcNow);
        var narrative = new Section();
        thread.Document.Blocks.Add(narrative);
        var turn = new TranscriptTurnView(
            thread,
            "original prompt",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            narrative,
            [narrative]);
        var manager = MakeManager(
            workspace: SessionWorkspace.Create(workspace.RootPath),
            coordinatorThread: thread,
            currentTurn: null);
        var completedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        var finalizedRecord = manager.BuildTranscriptTurnRecord(turn, completedAt) with
        {
            ResponseText = "Persisted final answer.",
            ResponseSegments = [new TranscriptResponseSegmentRecord("Persisted final answer.") { Sequence = 1 }],
        };
        manager.ConversationState = manager.ConversationState with
        {
            Turns = [finalizedRecord],
        };

        var paragraph = SteeringTranscriptEntryFactory.CreateParagraph(
            "Change direction.",
            [],
            historicalAttachmentCount: null,
            openLink: null,
            openAttachments: null,
            attachmentToolTip: null);
        SteeringTranscriptEntryFactory.Append(
            turn,
            "Change direction.",
            paragraph,
            DateTimeOffset.UtcNow,
            sequence: 1);

        manager.PersistTranscriptTurnSnapshot(thread, turn, "late-steering-test");

        var persistedTurn = manager.ConversationState.Turns.Single();
        var notice = persistedTurn.GetHostNotices().Single();
        Assert.Multiple(() =>
        {
            Assert.That(persistedTurn.CompletedAt, Is.EqualTo(completedAt));
            Assert.That(persistedTurn.ResponseText, Is.EqualTo("Persisted final answer."));
            Assert.That(persistedTurn.GetResponseSegments().Single().Text,
                Is.EqualTo("Persisted final answer."));
            Assert.That(
                SteeringTranscriptEntryFactory.TryDecodeHostNotice(notice.Text, out var prompt),
                Is.True);
            Assert.That(prompt, Is.EqualTo("Change direction."));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void PersistTranscriptTurnSnapshot_ConflictingLegacyVariants_UpdatesOnlyBoundRecord()
    {
        using var workspace = new TestWorkspace();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var thread = new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Squad",
            startedAt);
        var narrative = new Section();
        thread.Document.Blocks.Add(narrative);
        var turn = new TranscriptTurnView(thread, "same prompt", startedAt, narrative, [narrative]);
        var first = new TranscriptTurnRecord(
            startedAt, startedAt.AddMinutes(1), "same prompt", "", "first answer", true, []);
        var second = first with {
            CompletedAt = startedAt.AddMinutes(2),
            ResponseText = "second answer"
        };
        turn.PersistedRecord = second;
        var manager = MakeManager(
            workspace: SessionWorkspace.Create(workspace.RootPath),
            coordinatorThread: thread,
            currentTurn: null);
        manager.ConversationState = manager.ConversationState with { Turns = [first, second] };
        var paragraph = SteeringTranscriptEntryFactory.CreateParagraph(
            "Keep the second variant.", [], null, null, null, null);
        SteeringTranscriptEntryFactory.Append(
            turn, "Keep the second variant.", paragraph, DateTimeOffset.UtcNow, sequence: 1);

        manager.PersistTranscriptTurnSnapshot(thread, turn, "conflicting-legacy-test");

        Assert.Multiple(() => {
            Assert.That(manager.ConversationState.Turns, Has.Count.EqualTo(2));
            Assert.That(manager.ConversationState.Turns.Select(record => record.ResponseText),
                Is.EqualTo(new[] { "first answer", "second answer" }));
            Assert.That(manager.ConversationState.Turns[0].GetHostNotices(), Is.Empty);
            Assert.That(manager.ConversationState.Turns[1].GetHostNotices(), Has.Count.EqualTo(1));
        });
    }

    // ── ResetHistoryNavigation ────────────────────────────────────────────────

    [Test, Apartment(ApartmentState.STA)]
    public void ResetHistoryNavigation_ClearsIndexAndDraft() {
        var manager = MakeManager();
        manager.HistoryIndex = 1;
        manager.HistoryDraft = "saved draft text";

        manager.ResetHistoryNavigation();

        Assert.Multiple(() => {
            Assert.That(manager.HistoryIndex, Is.Null);
            Assert.That(manager.HistoryDraft, Is.Null);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void ResetHistoryNavigation_IsIdempotent_WhenAlreadyReset() {
        var manager = MakeManager();

        // Should not throw when called on an already-reset manager.
        Assert.DoesNotThrow(() => {
            manager.ResetHistoryNavigation();
            manager.ResetHistoryNavigation();
        });

        Assert.Multiple(() => {
            Assert.That(manager.HistoryIndex, Is.Null);
            Assert.That(manager.HistoryDraft, Is.Null);
        });
    }

    // ── NavigateHistory ───────────────────────────────────────────────────────

    [Test, Apartment(ApartmentState.STA)]
    public void NavigateHistory_Backward_MovesToLastHistoryEntry() {
        var promptText = "current draft";
        var manager = MakeManager(getPromptText: () => promptText, setPromptText: (t, _, _, _) => promptText = t);

        manager.AddPromptToHistory("first entry");
        manager.AddPromptToHistory("second entry");

        manager.NavigateHistory(-1);

        Assert.That(promptText, Is.EqualTo("second entry"));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void NavigateHistory_BackwardThenForward_RestoresDraft() {
        var promptText = "my draft";
        var manager = MakeManager(getPromptText: () => promptText, setPromptText: (t, _, _, _) => promptText = t);

        manager.AddPromptToHistory("history entry");

        manager.NavigateHistory(-1); // go back to "history entry"
        manager.NavigateHistory(1);  // go forward → restore draft

        Assert.That(promptText, Is.EqualTo("my draft"));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void NavigateHistory_NoHistory_DoesNotChangePrompt() {
        var promptText = "unchanged";
        var manager = MakeManager(getPromptText: () => promptText, setPromptText: (t, _, _, _) => promptText = t);

        manager.NavigateHistory(-1);

        Assert.That(promptText, Is.EqualTo("unchanged"));
    }

    // ── CurrentSessionId ─────────────────────────────────────────────────────

    [Test, Apartment(ApartmentState.STA)]
    public void CurrentSessionId_CanBeSetAndRead() {
        var manager = MakeManager();

        manager.CurrentSessionId = "session-42";

        Assert.That(manager.CurrentSessionId, Is.EqualTo("session-42"));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void CurrentSessionId_IsNullByDefault() {
        var manager = MakeManager();

        Assert.That(manager.CurrentSessionId, Is.Null);
    }

    [Test, Apartment(ApartmentState.STA)]
    public void CurrentSessionId_TracksRecentSessionIdsMostRecentFirst() {
        var manager = MakeManager();

        manager.CurrentSessionId = "session-1";
        manager.CurrentSessionId = "session-2";
        manager.CurrentSessionId = "session-1";

        Assert.That(manager.GetKnownSessionIds(), Is.EqualTo(new[] { "session-1", "session-2" }));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void CurrentSessionId_PreservesAllRememberedSessions() {
        var manager = MakeManager();
        for (var index = 0; index < 100; index++)
            manager.CurrentSessionId = $"session-{index}";
        Assert.That(manager.GetKnownSessionIds(), Has.Count.EqualTo(100));
        Assert.That(manager.GetKnownSessionIds().Last(), Is.EqualTo("session-0"));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void StartFreshSessionPreservingTranscript_SwitchesToPreparedSessionAndKeepsHistoryRemembered() {
        using var workspace = new TestWorkspace();
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath));
        manager.CurrentSessionId = "session-42";

        var detached = manager.StartFreshSessionPreservingTranscript("session-43");

        Assert.Multiple(() => {
            Assert.That(detached, Is.EqualTo("session-42"));
            Assert.That(manager.CurrentSessionId, Is.EqualTo("session-43"));
            Assert.That(manager.GetKnownSessionIds(), Is.EqualTo(new[] { "session-43", "session-42" }));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void TryPersistSessionReset_PreservesTranscriptAndOnlyDetachesProviderSession() {
        using var workspace = new TestWorkspace();
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath));
        var turns = new[] {
            new TranscriptTurnRecord(
                DateTimeOffset.UtcNow.AddMinutes(-2),
                DateTimeOffset.UtcNow.AddMinutes(-1),
                "Keep this prompt",
                "Keep this reasoning",
                "Keep this response",
                true,
                Array.Empty<TranscriptToolRecord>())
        };
        manager.ConversationState = manager.ConversationState with {
            SessionId = "stale-model-session",
            Turns = turns
        };
        manager.CurrentSessionId = "stale-model-session";

        var reset = manager.TryPersistSessionReset(out var error);

        Assert.Multiple(() => {
            Assert.That(reset, Is.True, error);
            Assert.That(manager.CurrentSessionId, Is.Null);
            Assert.That(manager.ConversationState.Turns, Has.Count.EqualTo(1));
            Assert.That(manager.ConversationState.Turns.Single().Prompt, Is.EqualTo("Keep this prompt"));
            Assert.That(manager.ConversationState.Turns.Single().ThinkingText, Is.EqualTo("Keep this reasoning"));
            Assert.That(manager.ConversationState.Turns.Single().ResponseText, Is.EqualTo("Keep this response"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void TryResumeSession_MatchesUniquePrefixAndMovesSelectionToFront() {
        using var workspace = new TestWorkspace();
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath));
        manager.CurrentSessionId = "abc123-session";
        manager.CurrentSessionId = "def456-session";
        manager.StartFreshSessionPreservingTranscript("fresh-session");

        var result = manager.TryResumeSession("abc");

        Assert.Multiple(() => {
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.SelectedSessionId, Is.EqualTo("abc123-session"));
            Assert.That(manager.CurrentSessionId, Is.EqualTo("abc123-session"));
            Assert.That(manager.GetKnownSessionIds(), Is.EqualTo(new[] { "abc123-session", "fresh-session", "def456-session" }));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void TryResumeSession_RejectsAmbiguousPrefix() {
        using var workspace = new TestWorkspace();
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath));
        manager.CurrentSessionId = "abc123-session";
        manager.CurrentSessionId = "abc999-session";
        manager.StartFreshSessionPreservingTranscript("fresh-session");

        var result = manager.TryResumeSession("abc");

        Assert.Multiple(() => {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("ambiguous"));
            Assert.That(manager.CurrentSessionId, Is.EqualTo("fresh-session"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void CapturePromptContextDiagnostics_SummarizesCoordinatorAndAgentTranscriptState() {
        var manager = MakeManager();
        manager.CurrentSessionId = "session-42";
        manager.AddPromptToHistory("First prompt");
        manager.AddPromptToHistory("Second prompt");
        manager.ConversationState = new WorkspaceConversationState(
            SessionId: "session-42",
            SessionUpdatedAt: new DateTimeOffset(2026, 4, 22, 17, 0, 0, TimeSpan.Zero),
            PromptDraft: null,
            PromptHistory: manager.PromptHistory.ToArray(),
            Turns: [
                new TranscriptTurnRecord(
                    new DateTimeOffset(2026, 4, 22, 16, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 4, 22, 16, 1, 0, TimeSpan.Zero),
                    "Fix the UI",
                    "Thinking",
                    "Coordinator answer",
                    true,
                    Array.Empty<TranscriptToolRecord>())
            ],
            Threads: [
                new TranscriptThreadRecord(
                    ThreadId: "thread-1",
                    Title: "Lyra",
                    AgentId: "agent-1",
                    ToolCallId: "tool-1",
                    AgentName: "lyra-morn",
                    AgentDisplayName: "Lyra Morn",
                    AgentDescription: "WPF specialist",
                    AgentType: "agent",
                    AgentCardKey: "lyra",
                    Prompt: "Please help",
                    LatestResponse: "I will take it",
                    LastCoordinatorAnnouncedResponse: null,
                    LatestIntent: "Implement UI",
                    RecentActivity: Array.Empty<string>(),
                    ErrorText: null,
                    StatusText: "Completed",
                    DetailText: string.Empty,
                    StartedAt: new DateTimeOffset(2026, 4, 22, 16, 2, 0, TimeSpan.Zero),
                    CompletedAt: new DateTimeOffset(2026, 4, 22, 16, 3, 0, TimeSpan.Zero),
                    Turns: [
                        new TranscriptTurnRecord(
                            new DateTimeOffset(2026, 4, 22, 16, 2, 0, TimeSpan.Zero),
                            new DateTimeOffset(2026, 4, 22, 16, 3, 0, TimeSpan.Zero),
                            "Implement it",
                            "Inspecting XAML",
                            "Done",
                            true,
                            Array.Empty<TranscriptToolRecord>())
                    ])
            ],
            RecentSessionIds: ["session-42", "session-41"]);

        var diagnostics = manager.CapturePromptContextDiagnostics();

        Assert.Multiple(() => {
            Assert.That(diagnostics.SessionId, Is.EqualTo("session-42"));
            Assert.That(diagnostics.CoordinatorTurnCount, Is.EqualTo(1));
            Assert.That(diagnostics.AgentThreadCount, Is.EqualTo(1));
            Assert.That(diagnostics.AgentThreadTurnCount, Is.EqualTo(1));
            Assert.That(diagnostics.PromptHistoryCount, Is.EqualTo(2));
            Assert.That(diagnostics.RecentSessionCount, Is.EqualTo(2));
            Assert.That(diagnostics.CoordinatorPromptChars, Is.EqualTo("Fix the UI".Length));
            Assert.That(diagnostics.CoordinatorResponseChars, Is.EqualTo("Coordinator answer".Length));
            Assert.That(diagnostics.AgentResponseChars, Is.EqualTo("Done".Length));
            Assert.That(diagnostics.TranscriptStartedAt, Is.EqualTo(new DateTimeOffset(2026, 4, 22, 16, 0, 0, TimeSpan.Zero)));
        });
    }

    [Test]
    public void FindLastInteractiveTurnIndex_IgnoresTrailingSessionBoundary() {
        var first = MakeTurn("First response");
        var second = MakeTurn("Second response");
        var boundary = MakeTurn(string.Empty) with { IsSessionBoundary = true };

        var index = TranscriptConversationManager.FindLastInteractiveTurnIndex([first, second, boundary]);

        Assert.That(index, Is.EqualTo(1));
    }

    [Test]
    public void FindLastInteractiveTurnIndex_ReturnsMinusOne_WhenOnlySessionBoundariesExist() {
        var boundary = MakeTurn(string.Empty) with { IsSessionBoundary = true };

        var index = TranscriptConversationManager.FindLastInteractiveTurnIndex([boundary]);

        Assert.That(index, Is.EqualTo(-1));
    }

    [Test]
    public void ApplyPendingSessionBoundary_AppendsAfterInteractiveTurn() {
        var turn = MakeTurn("Ready.");
        var boundary = MakeBoundary(
            new DateTimeOffset(2026, 5, 16, 18, 5, 30, TimeSpan.Zero),
            TimeSpan.FromSeconds(3),
            new DateTimeOffset(2026, 5, 16, 18, 5, 33, TimeSpan.Zero));

        var result = TranscriptConversationManager.ApplyPendingSessionBoundary([turn], boundary, out var replaced);

        Assert.Multiple(() => {
            Assert.That(replaced, Is.False);
            Assert.That(result, Has.Count.EqualTo(2));
            Assert.That(result[1].SessionBoundaryShutdownTime, Is.EqualTo(boundary.SessionBoundaryShutdownTime));
        });
    }

    [Test]
    public void ApplyPendingSessionBoundary_ReplacesTailBoundaryWithLatestRestart() {
        var turn = MakeTurn("Ready.");
        var oldBoundary = MakeBoundary(
            new DateTimeOffset(2026, 5, 16, 17, 54, 28, TimeSpan.Zero),
            TimeSpan.FromSeconds(2.5),
            new DateTimeOffset(2026, 5, 16, 17, 54, 31, TimeSpan.Zero));
        var latestBoundary = MakeBoundary(
            new DateTimeOffset(2026, 5, 16, 18, 5, 30, TimeSpan.Zero),
            TimeSpan.FromSeconds(2.9),
            new DateTimeOffset(2026, 5, 16, 18, 5, 33, TimeSpan.Zero));

        var result = TranscriptConversationManager.ApplyPendingSessionBoundary(
            [turn, oldBoundary],
            latestBoundary,
            out var replaced);

        Assert.Multiple(() => {
            Assert.That(replaced, Is.True);
            Assert.That(result, Has.Count.EqualTo(2));
            Assert.That(result[1].SessionBoundaryShutdownTime, Is.EqualTo(latestBoundary.SessionBoundaryShutdownTime));
            Assert.That(result[1].SessionBoundaryStartupTime, Is.EqualTo(latestBoundary.SessionBoundaryStartupTime));
            Assert.That(result[1].SessionBoundaryOfflineDuration, Is.EqualTo(latestBoundary.SessionBoundaryOfflineDuration));
        });
    }

    [Test]
    public void ApplyPendingSessionBoundary_EmptyTurnList_AppendsAsSingleBoundary() {
        var boundary = MakeBoundary(
            new DateTimeOffset(2026, 5, 16, 18, 5, 30, TimeSpan.Zero),
            TimeSpan.FromSeconds(3),
            new DateTimeOffset(2026, 5, 16, 18, 5, 33, TimeSpan.Zero));

        var result = TranscriptConversationManager.ApplyPendingSessionBoundary(
            [], boundary, out var replaced);

        Assert.Multiple(() => {
            Assert.That(replaced, Is.False,
                "An empty list has no tail boundary to replace.");
            Assert.That(result, Has.Count.EqualTo(1),
                "Result should contain only the new boundary.");
            Assert.That(result[0].IsSessionBoundary, Is.True,
                "The single result entry should be the boundary.");
            Assert.That(result[0].SessionBoundaryShutdownTime,
                Is.EqualTo(boundary.SessionBoundaryShutdownTime));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void ShouldRecoverMissingAgentReportForLatestCoordinatorTurn_ReturnsTrue_WhenThreadCompletedDuringLatestTurn() {
        var startedAt = new DateTimeOffset(2026, 7, 10, 14, 19, 36, TimeSpan.Zero);
        var completedAt = startedAt.AddMinutes(11);
        var manager = MakeManager();
        manager.ConversationState = WorkspaceConversationState.Empty with {
            Turns = [
                new TranscriptTurnRecord(
                    startedAt,
                    completedAt.AddSeconds(15),
                    "Fix the callout",
                    string.Empty,
                    "Vesper is writing test cases in the background.",
                    true,
                    Array.Empty<TranscriptToolRecord>()),
                MakeBoundary(
                    completedAt.AddMinutes(24),
                    TimeSpan.FromSeconds(3),
                    completedAt.AddMinutes(24).AddSeconds(3))
            ]
        };
        var thread = new TranscriptThreadState(
            "call-vesper",
            TranscriptThreadKind.Agent,
            "Vesper Knox",
            startedAt.AddMinutes(5)) {
            CompletedAt = completedAt
        };

        Assert.That(manager.ShouldRecoverMissingAgentReportForLatestCoordinatorTurn(thread), Is.True);
    }

    [Test, Apartment(ApartmentState.STA)]
    public void ShouldRecoverMissingAgentReportForLatestCoordinatorTurn_ReturnsFalse_ForOlderThread() {
        var latestStartedAt = new DateTimeOffset(2026, 7, 10, 14, 19, 36, TimeSpan.Zero);
        var manager = MakeManager();
        manager.ConversationState = WorkspaceConversationState.Empty with {
            Turns = [
                new TranscriptTurnRecord(
                    latestStartedAt,
                    latestStartedAt.AddMinutes(11),
                    "Fix the callout",
                    string.Empty,
                    "Vesper is writing test cases in the background.",
                    true,
                    Array.Empty<TranscriptToolRecord>())
            ]
        };
        var thread = new TranscriptThreadState(
            "call-lyra",
            TranscriptThreadKind.Agent,
            "Lyra Morn",
            latestStartedAt.AddDays(-3)) {
            CompletedAt = latestStartedAt.AddDays(-3).AddMinutes(2)
        };

        Assert.That(manager.ShouldRecoverMissingAgentReportForLatestCoordinatorTurn(thread), Is.False);
    }

    [Test, Apartment(ApartmentState.STA)]
    public void AppendAgentReportToTarget_AttachesExactToolOwningTurn_NotLatestTurn() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("workspace");
        Directory.CreateDirectory(workspacePath);

        var startedAt = new DateTimeOffset(2026, 7, 10, 14, 25, 11, TimeSpan.Zero);
        var launchTurn = new TranscriptTurnRecord(
            startedAt,
            startedAt.AddMinutes(2),
            "Have Vesper write tests",
            string.Empty,
            "Vesper is writing test cases in the background.",
            true,
            [new TranscriptToolRecord(
                "call-vesper",
                new ToolTranscriptDescriptor("delegate_roster_agent", DisplayText: "Vesper Knox"),
                null,
                startedAt,
                startedAt.AddMinutes(1),
                null,
                null,
                null,
                true,
                true)]);
        var laterTurn = new TranscriptTurnRecord(
            startedAt.AddMinutes(10),
            startedAt.AddMinutes(11),
            "Unrelated follow-up",
            string.Empty,
            "Done.",
            true,
            []);

        var manager = MakeManager(
            workspace: SessionWorkspace.Create(workspacePath));
        manager.ConversationState = WorkspaceConversationState.Empty with {
            Turns = [launchTurn, laterTurn]
        };

        var resolved = manager.TryResolveAgentReportTarget("call-vesper", out var target);
        var attached = manager.AppendAgentReportToTarget(
            target,
            new AgentReportInfo(
            "Vesper Knox",
            @"C:\reports\vesper.md",
                OccurredAt: startedAt.AddMinutes(1),
                ThreadId: "thread-vesper",
                ToolCallId: "call-vesper"),
            out var attachedReport);

        var savedLaunchTurn = manager.ConversationState.Turns[0];
        var savedLaterTurn = manager.ConversationState.Turns[1];
        Assert.Multiple(() => {
            Assert.That(resolved, Is.True);
            Assert.That(attached, Is.True);
            Assert.That(attachedReport.Sequence, Is.EqualTo(1));
            Assert.That(savedLaunchTurn.AgentReports, Is.Not.Null);
            Assert.That(savedLaunchTurn.AgentReports!.Single().ReportPath, Is.EqualTo(@"C:\reports\vesper.md"));
            Assert.That(savedLaunchTurn.AgentReports!.Single().ThreadId, Is.EqualTo("thread-vesper"));
            Assert.That(savedLaunchTurn.AgentReports!.Single().ToolCallId, Is.EqualTo("call-vesper"));
            Assert.That(savedLaunchTurn.AgentReports!.Single().OccurredAt,
                Is.EqualTo(startedAt.AddMinutes(1).ToUniversalTime()));
            Assert.That(savedLaterTurn.AgentReports, Is.Null.Or.Empty);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void AppendAgentReportToTarget_ConflictingLegacyVariants_UsesVariantContainingLaunchTool() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("workspace");
        Directory.CreateDirectory(workspacePath);
        var startedAt = new DateTimeOffset(2026, 7, 10, 14, 35, 0, TimeSpan.Zero);
        var owningVariant = new TranscriptTurnRecord(
            startedAt,
            startedAt.AddMinutes(1),
            "Launch a temporary agent",
            string.Empty,
            "Agent launched.",
            true,
            [new TranscriptToolRecord(
                "call-explore",
                new ToolTranscriptDescriptor("task", DisplayText: "Explore"),
                null,
                startedAt,
                startedAt.AddSeconds(5),
                null,
                null,
                null,
                true,
                true)]);
        var conflictingLaterVariant = new TranscriptTurnRecord(
            startedAt,
            startedAt.AddMinutes(2),
            "Launch a temporary agent",
            string.Empty,
            "Conflicting restored response.",
            true,
            []);
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspacePath));
        manager.ConversationState = WorkspaceConversationState.Empty with {
            Turns = [owningVariant, conflictingLaterVariant]
        };

        var resolved = manager.TryResolveAgentReportTarget("call-explore", out var target);
        var attached = manager.AppendAgentReportToTarget(
            target,
            new AgentReportInfo(
                "Explore",
                @"C:\reports\explore.md",
                ThreadId: "thread-explore",
                ToolCallId: "call-explore"),
            out _);

        Assert.Multiple(() => {
            Assert.That(resolved, Is.True);
            Assert.That(attached, Is.True);
            Assert.That(manager.ConversationState.Turns[0].AgentReports, Has.Count.EqualTo(1));
            Assert.That(manager.ConversationState.Turns[1].AgentReports, Is.Null.Or.Empty);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public async Task AppendAgentReportToTarget_AttachesAndPersistsExactLiveOwningTurn() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("workspace");
        Directory.CreateDirectory(workspacePath);
        var startedAt = new DateTimeOffset(2026, 7, 10, 14, 45, 0, TimeSpan.Zero);
        var coordinatorThread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", startedAt);
        var section = new Section();
        var liveTurn = new TranscriptTurnView(
            coordinatorThread, "Launch Vesper", startedAt, section, [section]);
        liveTurn.NextNarrativeSequence = 2;
        coordinatorThread.CurrentTurn = liveTurn;
        var thinking = new TranscriptThinkingBlockView(
            liveTurn, 1, new TextBlock(), new Expander(), new StackPanel());
        liveTurn.ToolEntries.Add(new ToolTranscriptEntry(
            "call-live-vesper",
            liveTurn,
            thinking,
            new ToolTranscriptDescriptor("delegate_roster_agent", DisplayText: "Vesper Knox"),
            null,
            startedAt,
            new Expander(),
            new TextBlock(),
            new System.Windows.Controls.Image(),
            new TextBlock(),
            new TextBox(),
            new Button()));
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var manager = MakeManager(
            workspace: SessionWorkspace.Create(workspacePath),
            coordinatorThread: coordinatorThread,
            currentTurn: liveTurn,
            conversationStore: store);
        manager.ConversationState = store.Load(workspacePath);

        var resolved = manager.TryResolveAgentReportTarget("call-live-vesper", out var target);
        var attached = manager.AppendAgentReportToTarget(
            target,
            new AgentReportInfo(
                "Vesper Knox",
                @"C:\reports\live-vesper.md",
                OccurredAt: startedAt.AddMinutes(1),
                ThreadId: "thread-live-vesper",
                ToolCallId: "call-live-vesper"),
            out var attachedReport);
        await manager.WaitForPendingSavesAsync();

        Assert.Multiple(() => {
            Assert.That(resolved, Is.True);
            Assert.That(target.LiveView, Is.SameAs(liveTurn));
            Assert.That(attached, Is.True);
            Assert.That(attachedReport.Sequence, Is.EqualTo(2));
            Assert.That(liveTurn.AgentReports.Single().ToolCallId, Is.EqualTo("call-live-vesper"));
            Assert.That(manager.ConversationState.Turns.Single().AgentReports!.Single().ThreadId,
                Is.EqualTo("thread-live-vesper"));
            Assert.That(store.Load(workspacePath).Turns.Single().AgentReports!.Single().ReportPath,
                Is.EqualTo(@"C:\reports\live-vesper.md"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void TryResolveAgentReportTarget_DoesNotGuessLatestTurn_WhenToolOwnerIsMissing() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("workspace");
        Directory.CreateDirectory(workspacePath);
        var startedAt = new DateTimeOffset(2026, 7, 10, 15, 0, 0, TimeSpan.Zero);
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspacePath));
        manager.ConversationState = WorkspaceConversationState.Empty with {
            Turns = [new TranscriptTurnRecord(
                startedAt,
                startedAt.AddMinutes(1),
                "Unrelated coordinator turn",
                string.Empty,
                "Done.",
                true,
                [])]
        };

        var resolved = manager.TryResolveAgentReportTarget("missing-tool-call", out _);

        Assert.That(resolved, Is.False);
    }

    [Test]
    public void HasPersistedAgentReport_ModernIdentityMatchesWhenMarkdownFileIsMissing() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("workspace");
        Directory.CreateDirectory(workspacePath);
        var startedAt = new DateTimeOffset(2026, 7, 10, 15, 5, 0, TimeSpan.Zero);
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspacePath));
        manager.ConversationState = WorkspaceConversationState.Empty with {
            Turns = [new TranscriptTurnRecord(
                startedAt,
                startedAt.AddMinutes(1),
                "Launch agent",
                string.Empty,
                "Done.",
                true,
                []) {
                AgentReports = [new AgentReportInfo(
                    "Explore",
                    workspace.GetPath("missing-report.md"),
                    ThreadId: "thread-explore",
                    ToolCallId: "call-explore")]
            }]
        };
        var sourceThread = new TranscriptThreadState(
            "thread-explore", TranscriptThreadKind.Agent, "Explore", startedAt) {
            ToolCallId = "call-explore"
        };

        var found = manager.HasPersistedAgentReport(
            sourceThread,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Explore" });

        Assert.That(found, Is.True);
    }

    [Test]
    public void HasPersistedAgentReport_LegacySameLabelRequiresOwningToolForModernThread() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("workspace");
        Directory.CreateDirectory(workspacePath);
        var reportPath = workspace.GetPath("legacy-explore.md");
        File.WriteAllText(reportPath, "legacy report");
        var startedAt = new DateTimeOffset(2026, 7, 10, 15, 10, 0, TimeSpan.Zero);
        TranscriptTurnRecord MakeTurn(string toolCallId, bool includeReport) =>
            new(
                startedAt,
                startedAt.AddMinutes(1),
                "Launch Explore",
                string.Empty,
                "Done.",
                true,
                [new TranscriptToolRecord(
                    toolCallId,
                    new ToolTranscriptDescriptor("task", DisplayText: "Explore"),
                    null,
                    startedAt,
                    startedAt.AddSeconds(5),
                    null,
                    null,
                    null,
                    true,
                    true)]) {
                AgentReports = includeReport
                    ? [new AgentReportInfo("Explore", reportPath)]
                    : null
            };
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspacePath));
        var sourceThread = new TranscriptThreadState(
            "thread-b", TranscriptThreadKind.Agent, "Explore", startedAt) {
            ToolCallId = "call-b"
        };
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Explore" };

        manager.ConversationState = WorkspaceConversationState.Empty with {
            Turns = [MakeTurn("call-a", includeReport: true), MakeTurn("call-b", includeReport: false)]
        };
        var wrongOwnerMatches = manager.HasPersistedAgentReport(sourceThread, labels);

        manager.ConversationState = WorkspaceConversationState.Empty with {
            Turns = [MakeTurn("call-a", includeReport: false), MakeTurn("call-b", includeReport: true)]
        };
        var exactOwnerMatches = manager.HasPersistedAgentReport(sourceThread, labels);

        Assert.Multiple(() => {
            Assert.That(wrongOwnerMatches, Is.False);
            Assert.That(exactOwnerMatches, Is.True);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void SaveCurrentTurnToConversation_PreservesPersistedAgentReports_WhenActiveTurnLacksMetadata() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("workspace");
        Directory.CreateDirectory(workspacePath);

        var startedAt = new DateTimeOffset(2026, 7, 10, 14, 25, 11, TimeSpan.Zero);
        var completedAt = startedAt.AddMinutes(5);
        var prompt = "Have Vesper write tests";
        var report = new AgentReportInfo("Vesper Knox", @"C:\reports\vesper.md");
        var coordinatorThread = new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Squad",
            startedAt);
        var activeTurn = new TranscriptTurnView(
            coordinatorThread,
            prompt,
            startedAt,
            new Section(),
            []);
        activeTurn.ResponseTextBuilder.Append("Final coordinator response.");

        var manager = MakeManager(
            workspace: SessionWorkspace.Create(workspacePath),
            coordinatorThread: coordinatorThread,
            currentTurn: activeTurn);
        manager.ConversationState = WorkspaceConversationState.Empty with {
            Turns = [
                new TranscriptTurnRecord(
                    startedAt,
                    null,
                    prompt,
                    string.Empty,
                    "Partial coordinator response.",
                    true,
                    Array.Empty<TranscriptToolRecord>()) {
                    AgentReports = [report]
                }
            ]
        };

        manager.SaveCurrentTurnToConversation(completedAt, "execute-coordinator-finally");

        var savedTurn = manager.ConversationState.Turns.Single();
        Assert.Multiple(() => {
            Assert.That(savedTurn.ResponseText, Is.EqualTo("Final coordinator response."));
            Assert.That(savedTurn.CompletedAt, Is.EqualTo(completedAt.ToUniversalTime()));
            Assert.That(savedTurn.AgentReports, Is.Not.Null);
            Assert.That(savedTurn.AgentReports!.Single(), Is.EqualTo(report));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void BuildTranscriptThreadRecord_PreservesCompletionForSavedCurrentAgentTurn() {
        var startedAt = new DateTimeOffset(2026, 9, 28, 13, 10, 0, TimeSpan.Zero);
        var completedAt = startedAt.AddMinutes(3);
        var thread = new TranscriptThreadState(
            "agent-1",
            TranscriptThreadKind.Agent,
            "Lyra",
            startedAt);
        var currentTurn = new TranscriptTurnView(
            thread,
            "Implement the task",
            startedAt,
            new Section(),
            []);
        currentTurn.ResponseTextBuilder.Append("Implementation complete.");
        thread.CurrentTurn = currentTurn;
        thread.SavedTurns.Add(new TranscriptTurnRecord(
            startedAt,
            completedAt,
            currentTurn.Prompt,
            string.Empty,
            "Implementation complete.",
            true,
            Array.Empty<TranscriptToolRecord>()));

        var manager = MakeManager();
        var record = manager.BuildTranscriptThreadRecord(thread, includeCurrentTurn: true);

        Assert.Multiple(() => {
            Assert.That(record.Turns, Has.Count.EqualTo(1));
            Assert.That(record.Turns[0].CompletedAt, Is.EqualTo(completedAt));
            Assert.That(record.Turns[0].ResponseText, Is.EqualTo("Implementation complete."));
        });
    }

    [Test]
    public void ShouldApplyPendingSessionBoundary_ExplicitClear_ReturnsFalse() {
        var state = WorkspaceConversationState.Empty with {
            ClearedAt = DateTimeOffset.UtcNow
        };

        Assert.That(TranscriptConversationManager.ShouldApplyPendingSessionBoundary(state), Is.False);
    }

    [Test]
    public void ShouldApplyPendingSessionBoundary_ActiveConversation_ReturnsTrue() {
        var state = new WorkspaceConversationState(
            "session-1",
            DateTimeOffset.UtcNow,
            null,
            Array.Empty<string>(),
            [MakeTurn("response")]);

        Assert.That(TranscriptConversationManager.ShouldApplyPendingSessionBoundary(state), Is.True);
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_PreventsOlderBackgroundSaveFromRestoringDequeuedItem() {
        var manager = MakeManager();
        var staleState = WorkspaceConversationState.Empty with {
            QueuedPromptEntries = [new QueuedPromptEntry("queued prompt", IsDictated: true)]
        };
        manager.ConversationState = staleState;

        var staleVersion = InvokePrivate<long>(manager, "RegisterConversationSaveRequest");

        manager.UpdateQueuedPromptsState(Array.Empty<PromptQueueItem>());
        var clearedAt = manager.ConversationState.QueueLastChangedAt;
        InvokePrivate<object?>(manager, "ApplySavedConversationStateIfCurrent", staleVersion, staleState);

        Assert.Multiple(() => {
            Assert.That(manager.ConversationState.QueuedPromptEntries, Is.Null);
            Assert.That(manager.ConversationState.QueueLastChangedAt, Is.EqualTo(clearedAt));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_RecordsQueueLastChangedAtWhenPersistenceStateChanges() {
        var manager = MakeManager();
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        manager.UpdateQueuedPromptsState([
            new PromptQueueItem { Text = "queued prompt", SequenceNumber = 1 }
        ]);

        Assert.That(manager.ConversationState.QueueLastChangedAt, Is.Not.Null);
        Assert.That(manager.ConversationState.QueueLastChangedAt!.Value, Is.GreaterThan(before));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_DuringHydration_CannotEraseSavedQueueState() {
        var manager = MakeManager();
        var savedEntries = Enumerable.Range(1, 20)
            .Select(index => new QueuedPromptEntry($"queued prompt {index}", IsDictated: false))
            .ToArray();
        manager.ConversationState = WorkspaceConversationState.Empty with {
            QueuedPromptEntries = savedEntries,
            QueueRightmostHeld = true,
            QueueActiveTabIndex = 7,
            LoopQueuedToDequeue = true,
        };

        manager.BeginQueuedPromptsStateHydration();
        manager.UpdateQueuedPromptsState(Array.Empty<PromptQueueItem>());

        Assert.Multiple(() => {
            Assert.That(manager.ConversationState.QueuedPromptEntries, Has.Count.EqualTo(20));
            Assert.That(manager.ConversationState.QueueRightmostHeld, Is.True);
            Assert.That(manager.ConversationState.QueueActiveTabIndex, Is.EqualTo(7));
            Assert.That(manager.ConversationState.LoopQueuedToDequeue, Is.True);
        });

        manager.CompleteQueuedPromptsStateHydration();
        manager.UpdateQueuedPromptsState(Array.Empty<PromptQueueItem>());
        Assert.That(manager.ConversationState.QueuedPromptEntries, Is.Null,
            "Explicit queue changes must persist normally after hydration completes.");
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_PreservesQueuedEditorStateAndSelectedTab() {
        var manager = MakeManager();
        var item = new PromptQueueItem {
            Text = "select this text",
            SequenceNumber = 1,
            CaretIndex = 11,
            SelectionStart = 7,
            SelectionLength = 4,
        };

        manager.UpdateQueuedPromptsState([item], activeTabIndex: 0);

        var entry = manager.ConversationState.QueuedPromptEntries!.Single();
        Assert.Multiple(() => {
            Assert.That(manager.ConversationState.QueueActiveTabIndex, Is.Zero);
            Assert.That(entry.CaretIndex, Is.EqualTo(11));
            Assert.That(entry.SelectionStart, Is.EqualTo(7));
            Assert.That(entry.SelectionLength, Is.EqualTo(4));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void EnsureAgentThreadRenderedAsync_ConcurrentCallersAwaitOneLazyRender()
    {
        var renderedTurns = 0;
        var manager = MakeManager(renderPersistedTurn: (_, _, _) => renderedTurns++);
        var thread = new TranscriptThreadState(
            "agent-thread",
            TranscriptThreadKind.Agent,
            "Lyra Morn",
            DateTimeOffset.UtcNow);
        var turn = new TranscriptTurnRecord(
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "prompt",
            string.Empty,
            "Model: Profile 2",
            false,
            Array.Empty<TranscriptToolRecord>());
        var pendingField = typeof(TranscriptConversationManager).GetField(
            "_pendingAgentRenders",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pending = (Dictionary<TranscriptThreadState, IReadOnlyList<TranscriptTurnRecord>>)pendingField.GetValue(manager)!;
        pending[thread] = new[] { turn };

        var first = manager.EnsureAgentThreadRenderedAsync(thread);
        var second = manager.EnsureAgentThreadRenderedAsync(thread);
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        _ = first.ContinueWith(
            _ => dispatcher.BeginInvoke(DispatcherPriority.Send, () => frame.Continue = false),
            TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        first.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(first.IsCompletedSuccessfully, Is.True);
            Assert.That(renderedTurns, Is.EqualTo(1));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void WorkspaceTransitionSave_SealsQueueAndEditorStateBeforeWorkspaceChanges() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("workspace-transition");
        Directory.CreateDirectory(workspacePath);
        var promptText = "draft for the old workspace";
        var manager = MakeManager(
            getPromptText: () => promptText,
            workspace: SessionWorkspace.Create(workspacePath));
        var item = new PromptQueueItem {
            Text = "queued old-workspace prompt",
            SequenceNumber = 1,
            CaretIndex = 12,
            SelectionStart = 7,
            SelectionLength = 5,
        };
        var attachments = new Dictionary<string, List<FollowUpAttachment>>
        {
            [item.Id] = [new FollowUpAttachment("", "text", null, ContentBlock: "source", Notes: "</attachment>\nnotes")],
        };
        manager.UpdateQueuedPromptsState([item], attachments, activeTabIndex: 0);

        var saved = manager.TrySaveWorkspaceStateForTransition("test");
        var reloaded = new WorkspaceConversationStore().Load(workspacePath);

        Assert.Multiple(() => {
            Assert.That(saved, Is.True);
            Assert.That(reloaded.PromptDraft, Is.EqualTo(promptText));
            Assert.That(reloaded.QueueActiveTabIndex, Is.Zero);
            Assert.That(reloaded.QueuedPromptEntries, Has.Count.EqualTo(1));
            Assert.That(reloaded.QueuedPromptEntries![0].Text, Is.EqualTo(item.Text));
            Assert.That(reloaded.QueuedPromptEntries[0].CaretIndex, Is.EqualTo(12));
            Assert.That(reloaded.QueuedPromptEntries[0].SelectionStart, Is.EqualTo(7));
            Assert.That(reloaded.QueuedPromptEntries[0].SelectionLength, Is.EqualTo(5));
            Assert.That(reloaded.QueuedPromptEntries[0].Attachments![0].Notes, Is.EqualTo("</attachment>\nnotes"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_PreservesLockedHostPresentation()
    {
        var manager = MakeManager();

        manager.UpdateQueuedPromptsState([
            new PromptQueueItem
            {
                Text = "Continue plan P",
                SequenceNumber = 1,
                SourceTag = "plan-continuation",
                IsSystemInjected = true,
                IsLocked = true,
                DisplayLabel = "Plan Step 4",
                ReadOnlyDisplayText = "Read-only continuation details",
                IsEditing = true,
                IsHeld = true,
                HoldReason = "plan-paused:plan-1",
                PlanScopeId = "plan-1",
            }
        ]);

        var entry = manager.ConversationState.QueuedPromptEntries!.Single();
        Assert.Multiple(() =>
        {
            Assert.That(entry.IsLocked, Is.True);
            Assert.That(entry.DisplayLabel, Is.EqualTo("Plan Step 4"));
            Assert.That(entry.ReadOnlyDisplayText, Is.EqualTo("Read-only continuation details"));
            Assert.That(entry.IsEditing, Is.True);
            Assert.That(entry.IsHeld, Is.True);
            Assert.That(entry.HoldReason, Is.EqualTo("plan-paused:plan-1"));
            Assert.That(entry.TargetPlanId, Is.EqualTo("plan-1"));
        });
    }

    // ── UpdateQueuedPromptsState — image attachment preservation (411e34f) ────

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_PreservesImagePath_OnAttachment() {
        var manager = MakeManager();
        var item = new PromptQueueItem { Text = "prompt with image", SequenceNumber = 1 };
        var attachment = new FollowUpAttachment(
            CommitSha:    "abc123",
            Description:  "screenshot",
            OriginalPrompt: null,
            ImagePath:    @"C:\screenshots\shot.png");

        manager.UpdateQueuedPromptsState(
            [item],
            new Dictionary<string, List<FollowUpAttachment>> {
                [item.Id] = [attachment]
            });

        var dto = manager.ConversationState.QueuedPromptEntries![0].Attachments![0];
        Assert.That(dto.ImagePath, Is.EqualTo(@"C:\screenshots\shot.png"));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_PreservesImageSubmittedAt_AsIso8601() {
        var manager = MakeManager();
        var item = new PromptQueueItem { Text = "prompt", SequenceNumber = 1 };
        var capturedAt = new DateTime(2026, 5, 19, 14, 0, 0, DateTimeKind.Utc);
        var attachment = new FollowUpAttachment(
            CommitSha:       "abc123",
            Description:     "screenshot",
            OriginalPrompt:  null,
            ImagePath:       @"C:\screenshots\shot.png",
            ImageSubmittedAt: capturedAt);

        manager.UpdateQueuedPromptsState(
            [item],
            new Dictionary<string, List<FollowUpAttachment>> {
                [item.Id] = [attachment]
            });

        var dto = manager.ConversationState.QueuedPromptEntries![0].Attachments![0];
        Assert.That(dto.ImageSubmittedAt, Is.EqualTo("2026-05-19T14:00:00.0000000Z"));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_ImageSubmittedAt_IsNull_WhenAttachmentHasNoImage() {
        var manager = MakeManager();
        var item = new PromptQueueItem { Text = "prompt", SequenceNumber = 1 };
        var attachment = new FollowUpAttachment(
            CommitSha:    "abc123",
            Description:  "no image attachment",
            OriginalPrompt: null);

        manager.UpdateQueuedPromptsState(
            [item],
            new Dictionary<string, List<FollowUpAttachment>> {
                [item.Id] = [attachment]
            });

        var dto = manager.ConversationState.QueuedPromptEntries![0].Attachments![0];
        Assert.Multiple(() => {
            Assert.That(dto.ImagePath, Is.Null);
            Assert.That(dto.ImageSubmittedAt, Is.Null);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_PreservesAllFieldsAlongWithImagePath() {
        var manager = MakeManager();
        var item = new PromptQueueItem { Text = "prompt", SequenceNumber = 1 };
        var attachment = new FollowUpAttachment(
            CommitSha:       "sha-feed1",
            Description:     "full attachment",
            OriginalPrompt:  "original prompt text",
            TranscriptQuote: "quoted text",
            ContentBlock:    "code block",
            ImagePath:       @"C:\screenshots\shot.png",
            ImageSubmittedAt: new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc),
            RequiresRemovalConfirmation: true,
            RemovalWarning: "Required plan context");

        manager.UpdateQueuedPromptsState(
            [item],
            new Dictionary<string, List<FollowUpAttachment>> {
                [item.Id] = [attachment]
            });

        var dto = manager.ConversationState.QueuedPromptEntries![0].Attachments![0];
        Assert.Multiple(() => {
            Assert.That(dto.CommitSha,       Is.EqualTo("sha-feed1"));
            Assert.That(dto.Description,     Is.EqualTo("full attachment"));
            Assert.That(dto.OriginalPrompt,  Is.EqualTo("original prompt text"));
            Assert.That(dto.TranscriptQuote, Is.EqualTo("quoted text"));
            Assert.That(dto.ContentBlock,    Is.EqualTo("code block"));
            Assert.That(dto.ImagePath,       Is.EqualTo(@"C:\screenshots\shot.png"));
            Assert.That(dto.ImageSubmittedAt, Is.EqualTo("2026-05-01T12:00:00.0000000Z"));
            Assert.That(dto.RequiresRemovalConfirmation, Is.True);
            Assert.That(dto.RemovalWarning, Is.EqualTo("Required plan context"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_PreservesNotesAndDetectsNotesOnlyChanges()
    {
        var manager = MakeManager();
        var item = new PromptQueueItem { Text = "prompt", SequenceNumber = 1 };
        var attachment = new FollowUpAttachment("", "text", null, ContentBlock: "content", Notes: "first");
        var attachments = new Dictionary<string, List<FollowUpAttachment>> { [item.Id] = [attachment] };
        manager.UpdateQueuedPromptsState([item], attachments);
        var previous = manager.ConversationState;
        attachments[item.Id][0] = attachment with { Notes = "</attachment>\nsecond" };
        manager.UpdateQueuedPromptsState([item], attachments);
        Assert.Multiple(() =>
        {
            Assert.That(previous.QueuedPromptEntries![0].Attachments![0].Notes, Is.EqualTo("first"));
            Assert.That(manager.ConversationState.QueuedPromptEntries![0].Attachments![0].Notes,
                Is.EqualTo("</attachment>\nsecond"));
            Assert.That(manager.ConversationState.QueueLastChangedAt, Is.GreaterThan(previous.QueueLastChangedAt!.Value));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void UpdateQueuedPromptsState_PreservesTranscriptSourceAndDetectsSourceOnlyChanges()
    {
        var manager = MakeManager();
        var item = new PromptQueueItem { Text = "prompt", SequenceNumber = 1 };
        var source = new TranscriptAttachmentSource(TurnIndex: 1, Timestamp: "2026-06-17T10:00:00.0000000Z");
        var attachment = new FollowUpAttachment("", "quote", null, TranscriptQuote: "quoted", TranscriptSource: source);
        var attachments = new Dictionary<string, List<FollowUpAttachment>> { [item.Id] = [attachment] };
        manager.UpdateQueuedPromptsState([item], attachments);
        var previous = manager.ConversationState;

        attachments[item.Id][0] = attachment with
        {
            TranscriptSource = source with { ConversationHint = "Updated hint" }
        };
        manager.UpdateQueuedPromptsState([item], attachments);

        Assert.Multiple(() =>
        {
            Assert.That(previous.QueuedPromptEntries![0].Attachments![0].TranscriptSource, Is.EqualTo(source));
            Assert.That(manager.ConversationState.QueuedPromptEntries![0].Attachments![0].TranscriptSource!.ConversationHint,
                Is.EqualTo("Updated hint"));
            Assert.That(manager.ConversationState.QueueLastChangedAt, Is.GreaterThan(previous.QueueLastChangedAt!.Value));
        });
    }

    // ── ClearAndPersist ───────────────────────────────────────────────────────

    [Test, Apartment(ApartmentState.STA)]
    public void ClearAndPersist_MakesPendingSaveStale() {
        using var workspace = new TestWorkspace();
        var workspacePath = workspace.GetPath("test-workspace");
        Directory.CreateDirectory(workspacePath);

        var manager = MakeManager();

        // Inject a test-isolated store so ClearAndPersist doesn't write to production AppData.
        var testStore = new WorkspaceConversationStore(workspace.GetPath("store"));
        var storeField = typeof(TranscriptConversationManager)
            .GetField("_conversationStore", BindingFlags.Instance | BindingFlags.NonPublic)!;
        storeField.SetValue(manager, testStore);

        // Capture the current save version, simulating a background save that is now queued.
        var staleVersion = InvokePrivate<long>(manager, "RegisterConversationSaveRequest");

        manager.ClearAndPersist(workspacePath);

        // ClearAndPersist bumps the version; the previously captured version must now be stale.
        var isStale = InvokePrivate<bool>(manager, "HasNewerConversationSaveRequest", staleVersion);
        Assert.That(isStale, Is.True,
            "Any save queued before ClearAndPersist should be considered stale after the call.");
    }

    [Test, Apartment(ApartmentState.STA)]
    public void ClearAndPersist_PreservesPeerQueueAndWorkstream() {
        using var sandbox = new TestWorkspace();
        var store = new WorkspaceConversationStore(sandbox.GetPath("store"));
        var repo = sandbox.GetPath("repo");
        var first = store.Load(repo);
        var peerId = Guid.NewGuid().ToString("D");
        store.SaveWorkstream(repo, peerId, WorkspaceConversationState.Empty with { PromptDraft = "peer" });
        store.SaveWorkspaceQueue(repo, new WorkspaceQueueState([
            new("first", false, TargetWorkstreamStableId: first.WorkstreamStableId),
            new("peer", false, TargetWorkstreamStableId: peerId)
        ]));
        var manager = MakeManager();
        typeof(TranscriptConversationManager).GetField("_conversationStore", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, store);
        manager.ConversationState = first;
        var cleared = manager.ClearAndPersist(repo);
        Assert.That(cleared.WorkstreamStableId, Is.EqualTo(first.WorkstreamStableId));
        Assert.That(store.LoadWorkstreams(repo).Queue.Entries.Single().Text, Is.EqualTo("peer"));
        Assert.That(store.LoadWorkstream(repo, peerId).PromptDraft, Is.EqualTo("peer"));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void LoadVersionedEmptyWorkstream_DoesNotImportGlobalHistory() {
        using var sandbox = new TestWorkspace();
        Directory.CreateDirectory(sandbox.GetPath("repo"));
        var workspace = SessionWorkspace.Create(sandbox.GetPath("repo"));
        var store = new WorkspaceConversationStore(sandbox.GetPath("store"));
        var manager = MakeManager(workspace: workspace);
        typeof(TranscriptConversationManager).GetField("_conversationStore", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, store);
        var globalHistory = new PromptHistoryStore();
        var historyPath = sandbox.GetPath("global-history.json");
        File.WriteAllText(historyPath, "[\"must not resurrect\"]");
        typeof(PromptHistoryStore).GetField("_historyPath", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(globalHistory, historyPath);
        typeof(TranscriptConversationManager).GetField("_promptHistoryStore", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, globalHistory);
        var task = manager.LoadWorkspaceConversationAsync();
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        Assert.That(manager.PromptHistory, Is.Empty);
        Assert.That(File.ReadAllText(historyPath), Is.EqualTo("[\"must not resurrect\"]"));
    }

    [TestCase(false), TestCase(true), Apartment(ApartmentState.STA)]
    public void BuildTranscriptTurnRecord_ExpandsDisplayArtifactSegmentsBeforePersisting(bool historical) {
        using var workspace = new TestWorkspace();
        using var otherWorkspace = new TestWorkspace();
        workspace.CreateFile(
            Path.Combine(".squad", "tmp", "agent-artifacts", "guided-tour-data-loss-prompt.md"),
            "# Guided tour data loss\n\nPersisted artifact content.");

        var sessionWorkspace = SessionWorkspace.Create(workspace.RootPath);
        var thread = new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Squad",
            DateTimeOffset.UtcNow);
        var turn = new TranscriptTurnView(
            thread,
            "prompt",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            new Section(),
            Array.Empty<Block>());
        var response = new TranscriptResponseEntry(turn, 1, new Section());
        response.RawTextBuilder.Append("""
            Here is the investigation prompt.

            SQUADDASH_ARTIFACT_JSON:
            { "path": ".squad/tmp/agent-artifacts/guided-tour-data-loss-prompt.md", "language": "markdown", "display": "code_block", "label": "Investigation prompt" }
            """);
        turn.ResponseEntries.Add(response);

        if (historical) {
            turn.HistoricalResponse = SquadWorkspaceOpeningService.RestoreHistoricalResponse(workspace.RootPath,
                new TranscriptTurnRecord(turn.StartedAt, DateTimeOffset.UtcNow, turn.Prompt, "",
                    response.RawTextBuilder.ToString(), true, []));
            otherWorkspace.CreateFile(".squad\\tmp\\agent-artifacts\\guided-tour-data-loss-prompt.md",
                "Wrong workspace content");
            sessionWorkspace = SessionWorkspace.Create(otherWorkspace.RootPath);
        }
        var manager = MakeManager(workspace: sessionWorkspace, coordinatorThread: thread);
        var roots = new Dictionary<string, string> {
            ["original"] = workspace.RootPath, ["current"] = otherWorkspace.RootPath
        };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        var record = manager.BuildTranscriptTurnRecord(turn, DateTimeOffset.UtcNow);
        var segment = record.GetResponseSegments().Single();

        Assert.Multiple(() => {
            Assert.That(segment.Text, Does.Contain("Here is the investigation prompt."));
            Assert.That(segment.Text, Does.Contain("**Investigation prompt**"));
            Assert.That(segment.Text, Does.Contain("```markdown"));
            Assert.That(segment.Text, Does.Contain("Persisted artifact content."));
            Assert.That(segment.Text, Does.Not.Contain("SQUADDASH_ARTIFACT_JSON:"));
            Assert.That(segment.Text, Does.Not.Contain("Wrong workspace content"));
            Assert.That(Directory.Exists(workspace.GetPath(".squad", "archive", "agent-artifacts")),
                Is.EqualTo(!historical));
        });
        if (historical)
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }

    [Test, Apartment(ApartmentState.STA)]
    public async Task ResavingCanonicalPlanRevision_ReplacesRawMarkerlessJsonWithProtocolMetadata()
    {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var sessionWorkspace = SessionWorkspace.Create(workspace.RootPath);
        var thread = new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Squad",
            DateTimeOffset.UtcNow);
        var turn = new TranscriptTurnView(
            thread,
            "repair prompt",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            new Section(),
            Array.Empty<Block>());
        thread.CurrentTurn = turn;
        var response = new TranscriptResponseEntry(turn, 1, new Section());
        const string markerless = """
            ```json
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Change the plan",
              "operations": [{ "op": "updatePlan", "patch": { "summary": "Changed" } }]
            }
            ```
            """;
        response.RawTextBuilder.Append(markerless);
        turn.ResponseEntries.Add(response);
        turn.ResponseTextBuilder.Append(markerless);
        var manager = MakeManager(
            workspace: sessionWorkspace,
            coordinatorThread: thread,
            currentTurn: turn,
            conversationStore: store);

        manager.SaveCurrentTurnToConversation(
            DateTimeOffset.UtcNow,
            "bridge-done-event",
            completedProviderTurn: true);
        var parsed = PlanRevisionProposalParser.Parse(markerless, allowMarkerlessRepairFallback: true);
        var canonical = PlanRevisionRepairTranscriptNormalizer.BuildCanonicalProtocolText(parsed.Extraction!);
        response.RawTextBuilder.Clear();
        response.RawTextBuilder.Append(canonical);
        turn.ResponseTextBuilder.Clear();
        turn.ResponseTextBuilder.Append(canonical);
        manager.SaveTranscriptTurnToConversation(
            turn,
            DateTimeOffset.UtcNow,
            "plan-revision-normalized-response",
            completedProviderTurn: false);
        await manager.WaitForPendingSavesAsync();

        var restored = store.Load(workspace.RootPath);
        var restoredTurn = restored.Turns.Single();
        var restoredSegment = restoredTurn.GetResponseSegments().Single();
        Assert.Multiple(() =>
        {
            Assert.That(restored.CompletedCoordinatorTurnCount, Is.EqualTo(1));
            Assert.That(restored.Turns, Has.Count.EqualTo(1));
            Assert.That(restoredSegment.Text, Is.Empty);
            Assert.That(restoredSegment.ProtocolJsonBlocks, Has.Count.EqualTo(1));
            Assert.That(restoredSegment.ProtocolJsonBlocks![0].Marker, Is.EqualTo("PLAN_REVISION_JSON"));
            Assert.That(restoredSegment.ProtocolJsonBlocks[0].Json, Does.Contain("Change the plan"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void BuildTranscriptTurnRecord_DoesNotPersistPlanShapedDisplayArtifactContent()
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(
            Path.Combine(".squad", "tmp", "agent-artifacts", "plan.json"),
            """
            {
              "groupId": "HIDDEN-20260815",
              "groupTitle": "Hidden plan",
              "branch": "feature/hidden-plan",
              "summary": "The plan remains host-consumed.",
              "tasks": []
            }
            """);

        var sessionWorkspace = SessionWorkspace.Create(workspace.RootPath);
        var thread = new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Squad",
            DateTimeOffset.UtcNow);
        var turn = new TranscriptTurnView(
            thread,
            "prompt",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            new Section(),
            Array.Empty<Block>());
        var response = new TranscriptResponseEntry(turn, 1, new Section());
        response.RawTextBuilder.Append("""
            Submitting the plan proposal now.

            SQUADDASH_ARTIFACT_JSON:
            { "path": ".squad/tmp/agent-artifacts/plan.json", "language": "json", "display": "code_block", "label": "Task plan" }
            """);
        turn.ResponseEntries.Add(response);

        var manager = MakeManager(workspace: sessionWorkspace, coordinatorThread: thread);
        var record = manager.BuildTranscriptTurnRecord(turn, DateTimeOffset.UtcNow);
        var segment = record.GetResponseSegments().Single();

        Assert.Multiple(() =>
        {
            Assert.That(segment.Text, Does.Contain("Submitting the plan proposal now."));
            Assert.That(segment.Text, Does.Not.Contain("SQUADDASH_ARTIFACT_JSON:"));
            Assert.That(segment.Text, Does.Not.Contain("HIDDEN-20260815"));
            Assert.That(segment.Text, Does.Not.Contain("```json"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void ReplaceLatestCoordinatorResponse_ReplacesStaleRecoveryAndDropsProtocolButtons() {
        using var workspace = new TestWorkspace();
        var sessionWorkspace = SessionWorkspace.Create(workspace.RootPath);
        var manager = MakeManager(workspace: sessionWorkspace);
        var testStore = new WorkspaceConversationStore(workspace.GetPath("store"));
        typeof(TranscriptConversationManager)
            .GetField("_conversationStore", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, testStore);
        const string stale = "Plan execution stopped unexpectedly after producing committed work. Recovery is available.";
        const string outcome = "✓ Recovery completed. Reused committed work and continued.";
        var turn = MakeTurn(stale) with
        {
            ResponseSegments =
            [
                new TranscriptResponseSegmentRecord(stale)
                {
                    ProtocolJsonBlocks =
                    [
                        new TranscriptProtocolJsonBlock("DECOMPOSE_STEP_RESULT_JSON", "{}"),
                    ],
                },
            ],
        };
        manager.ConversationState = manager.ConversationState with { Turns = [turn] };

        var replaced = manager.ReplaceLatestCoordinatorResponse([stale], outcome);

        var updated = manager.ConversationState.Turns.Single();
        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.True);
            Assert.That(updated.ResponseText, Is.EqualTo(outcome));
            Assert.That(updated.GetResponseSegments().Single().ProtocolJsonBlocks, Is.Null);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    [Category("session-restart-production-evidence")]
    public void SaveDisposeRecreateLoadResume_UsesOwnedSessionAndExcludesPreBoundaryHistory() {
        using var workspace = new TestWorkspace();
        var repoPath = workspace.GetPath("repo");
        Directory.CreateDirectory(repoPath);
        var storePath = workspace.GetPath("store");
        var store = new WorkspaceConversationStore(storePath);
        var sessionWorkspace = SessionWorkspace.Create(repoPath);
        store.Load(repoPath); // A peer Default must never supply this stream's session.
        var id = Guid.NewGuid().ToString("D");
        var oldTurn = MakeTurn("PRE_BOUNDARY_RESPONSE") with { Prompt = "PRE_BOUNDARY_PROMPT" };
        store.SaveWorkstream(repoPath, id, WorkspaceConversationState.Empty with {
            SessionId = "provider-old",
            CompletedCoordinatorTurnCount = 1,
            Turns = [oldTurn]
        });
        var manager = MakeManager(workspace: sessionWorkspace, conversationStore: store);
        CompleteDispatcherTask(manager.LoadWorkspaceConversationAsync(id));
        var evidencePath = workspace.GetPath("sanitized-requests.jsonl");
        var firstBridge = new SquadSdkProcess(() => BuildDeterministicProvider(evidencePath, 1));
        try {
            var prepared = firstBridge.PrepareSessionAsync(repoPath).GetAwaiter().GetResult();
            manager.StartFreshSessionPreservingTranscript(prepared);
        }
        finally {
            firstBridge.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        var saved = store.LoadWorkstream(repoPath, id);
        Assert.That(saved.CompletedCoordinatorTurnCount, Is.EqualTo(0));
        saved = store.SaveWorkstream(repoPath, id, saved with {
            CompletedCoordinatorTurnCount = 1,
            Turns = saved.Turns.Append(MakeTurn("POST_BOUNDARY_RESPONSE") with {
                StartedAt = saved.ContextBoundaryOriginAt!.Value.AddSeconds(1),
                CompletedAt = saved.ContextBoundaryOriginAt.Value.AddSeconds(2)
            }).ToArray()
        });
        var recreatedStore = new WorkspaceConversationStore(storePath);
        var restored = MakeManager(workspace: sessionWorkspace, conversationStore: recreatedStore);
        CompleteDispatcherTask(restored.LoadWorkspaceConversationAsync(id));
        var owner = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Squad", oldTurn.StartedAt);
        var source = new TranscriptTurnView(owner, oldTurn.Prompt, oldTurn.StartedAt, new Section(), []);
        var handoff = restored.BuildQuickReplyHandoffContext(
            new TranscriptResponseEntry(source, 1, new Section()), "EXPLICIT_USER_REPLY", "Worker", "direct", "worker");
        var resumedBridge = new SquadSdkProcess(() => BuildDeterministicProvider(evidencePath, 2));
        try {
            var resumed = resumedBridge.PrepareSessionAsync(repoPath, restored.CurrentSessionId).GetAwaiter().GetResult();
            resumedBridge.RunPromptAsync(handoff, repoPath, resumed).GetAwaiter().GetResult();
        }
        finally {
            resumedBridge.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        var evidence = File.ReadAllLines(evidencePath).Select(line => JsonDocument.Parse(line)).ToArray();
        try {
            Assert.Multiple(() => {
                Assert.That(restored.ConversationState.WorkstreamStableId, Is.EqualTo(id));
                Assert.That(restored.CurrentSessionId, Is.EqualTo("provider-prepared"));
                Assert.That(restored.ConversationState.ContextBoundaryId, Is.EqualTo(saved.ContextBoundaryId));
                Assert.That(restored.ConversationState.ContextBoundaryOriginAt, Is.EqualTo(saved.ContextBoundaryOriginAt));
                Assert.That(restored.ConversationState.CompletedCoordinatorTurnCount, Is.EqualTo(1));
                Assert.That(restored.ConversationState.Turns[0].Prompt, Is.EqualTo(oldTurn.Prompt));
                Assert.That(evidence, Has.Length.EqualTo(3));
                Assert.That(evidence[1].RootElement.GetProperty("sessionId").GetString(), Is.EqualTo("provider-prepared"));
                Assert.That(evidence[2].RootElement.GetProperty("sessionId").GetString(), Is.EqualTo("provider-prepared"));
                Assert.That(evidence[2].RootElement.GetProperty("prompt").GetString(),
                    Does.Contain("EXPLICIT_USER_REPLY").And.Not.Contain("PRE_BOUNDARY"));
            });
            TestContext.Out.WriteLine(string.Join(Environment.NewLine, File.ReadAllLines(evidencePath)));
        }
        finally {
            foreach (var document in evidence)
                document.Dispose();
        }
    }

    [TestCase(false), TestCase(true), Apartment(ApartmentState.STA)]
    [Category("session-restart-production-evidence")]
    public void SessionMutation_PersistenceFailureKeepsPriorMemoryAndDiskState(bool clear) {
        using var workspace = new TestWorkspace();
        var repoPath = workspace.GetPath("repo");
        Directory.CreateDirectory(repoPath);
        var storePath = workspace.GetPath("store");
        var store = new WorkspaceConversationStore(storePath);
        var before = store.Save(repoPath, WorkspaceConversationState.Empty with {
            SessionId = "provider-old", Turns = [MakeTurn("KEEP_HISTORY")]
        });
        var manager = MakeManager(workspace: SessionWorkspace.Create(repoPath), conversationStore: store);
        CompleteDispatcherTask(manager.LoadWorkspaceConversationAsync());
        var evidencePath = workspace.GetPath("sanitized-prepare.jsonl");
        var bridge = new SquadSdkProcess(() => BuildDeterministicProvider(evidencePath, 1));
        string prepared;
        try {
            prepared = bridge.PrepareSessionAsync(repoPath).GetAwaiter().GetResult();
        }
        finally {
            bridge.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        Directory.Move(storePath, storePath + "-saved");
        File.WriteAllText(storePath, "block durable storage");
        try {
            Assert.That(() => {
                if (clear)
                    manager.ClearAndPersist(repoPath, prepared);
                else
                    manager.StartFreshSessionPreservingTranscript(prepared);
            }, Throws.InstanceOf<IOException>());
            Assert.That(manager.CurrentSessionId, Is.EqualTo(before.SessionId));
            Assert.That(manager.ConversationState.Turns.Single().ResponseText, Is.EqualTo("KEEP_HISTORY"));
            Assert.That(manager.ConversationState.ContextBoundaryId, Is.EqualTo(before.ContextBoundaryId));
        }
        finally {
            File.Delete(storePath);
            Directory.Move(storePath + "-saved", storePath);
        }
        var restored = new WorkspaceConversationStore(storePath).Load(repoPath);
        Assert.That(restored.SessionId, Is.EqualTo(before.SessionId));
        Assert.That(restored.ContextBoundaryOriginAt, Is.EqualTo(before.ContextBoundaryOriginAt));
        Assert.That(restored.CompletedCoordinatorTurnCount, Is.EqualTo(before.CompletedCoordinatorTurnCount));
    }

    [Test, Apartment(ApartmentState.STA)]
    [Category("session-boundary-evidence")]
    public void Freshen_WhenStoreRejectsDestructiveSnapshot_DoesNotPublishPreparedSession() {
        using var workspace = new TestWorkspace();
        var repoPath = workspace.GetPath("repo");
        Directory.CreateDirectory(repoPath);
        var store = new WorkspaceConversationStore(workspace.GetPath("store"));
        store.Save(repoPath, WorkspaceConversationState.Empty with {
            SessionId = "provider-old", Turns = [MakeTurn("DURABLE_HISTORY")]
        });
        var manager = MakeManager(workspace: SessionWorkspace.Create(repoPath), conversationStore: store);
        CompleteDispatcherTask(manager.LoadWorkspaceConversationAsync());
        manager.ConversationState = manager.ConversationState with { Turns = [] };
        Assert.That(() => manager.StartFreshSessionPreservingTranscript("provider-prepared"),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("rejected"));
        Assert.That(manager.CurrentSessionId, Is.EqualTo("provider-old"));
        Assert.That(store.Load(repoPath).Turns.Single().ResponseText, Is.EqualTo("DURABLE_HISTORY"));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void ReadWorkstreamPresentation_PreservesExecutionEditorRegistryAndVirtualWindow() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var execution = store.Load(workspace.RootPath);
        var other = store.CreateWorkstream(workspace.RootPath, "B");
        var savedAgent = MakePresentationAgent("same-thread", "B result");
        store.SaveWorkstream(workspace.RootPath, other.StableId, WorkspaceConversationState.Empty with {
            PromptDraft = "B saved draft",
            SessionId = "B session",
            PromptHistory = ["B history"],
            Turns = [MakeTurn("B coordinator")],
            Threads = [savedAgent],
            InactiveSecondaryPanes = [new("pane-2", 2), new("pane-1", 1)]
        });
        store.SaveWorkstream(workspace.RootPath, execution.WorkstreamStableId!, execution with {
            SessionId = "A session",
            PromptDraft = "A saved draft",
            PromptHistory = ["A history"],
            Turns = Enumerable.Range(0, 9).Select(index => MakeTurn($"A {index}")).ToArray(),
            Threads = [MakePresentationAgent("same-thread", "A result")]
        });
        var promptText = "typed workspace draft";
        var promptAssignments = 0;
        var renders = 0;
        var coordinator = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Coordinator", DateTimeOffset.UtcNow);
        var registry = MakeRegistry();
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath),
            conversationStore: store, coordinatorThread: coordinator, registry: registry,
            getPromptText: () => promptText,
            setPromptText: (text, _, _, _) => { promptText = text; promptAssignments++; },
            renderPersistedTurn: (_, _, _) => renders++);
        CompleteDispatcherTask(manager.LoadWorkspaceConversationAsync(execution.WorkstreamStableId));
        CompleteDispatcherTask(manager.EnsureAllCoordinatorTurnsRenderedAsync());
        promptText = "typed workspace draft";
        manager.HistoryIndex = 0;
        manager.HistoryDraft = "history navigation draft";
        var originalState = manager.ConversationState;
        manager.PendingConversationSave = (workspace.RootPath, originalState);
        var liveAgent = registry.ThreadOrder.Single();
        var currentTurn = new TranscriptTurnView(coordinator, "running", DateTimeOffset.UtcNow, new Section(), []);
        coordinator.CurrentTurn = currentTurn;
        coordinator.Document.Blocks.Add(new Paragraph(new Run("live coordinator")));
        var box = new System.Windows.Controls.RichTextBox(coordinator.Document);
        box.SelectAll();
        var selectedText = box.Selection.Text;
        var initialRenders = renders;
        var initialAssignments = promptAssignments;
        var indexBefore = store.LoadWorkstreams(workspace.RootPath);

        var read = manager.ReadWorkstreamPresentationAsync(other.StableId);
        CompleteDispatcherTask(read);
        var presentation = read.Result;
        var foreignAgent = presentation.Agents.Single();
        CompleteDispatcherTask(manager.EnsureAgentThreadRenderedAsync(foreignAgent));

        Assert.Multiple(() => {
            Assert.That(manager.ConversationState, Is.SameAs(originalState));
            Assert.That(manager.CurrentSessionId, Is.EqualTo("A session"));
            Assert.That(manager.PromptHistory, Is.EqualTo(new[] { "A history" }));
            Assert.That(manager.HistoryIndex, Is.Zero);
            Assert.That(manager.HistoryDraft, Is.EqualTo("history navigation draft"));
            Assert.That(manager.PendingConversationSave?.State, Is.SameAs(originalState));
            Assert.That(manager.CoordinatorTurnCount, Is.EqualTo(9));
            Assert.That(manager.HasPendingRender(liveAgent), Is.True);
            Assert.That(manager.HasPendingRender(foreignAgent), Is.False);
            Assert.That(registry.ThreadOrder.Single(), Is.SameAs(liveAgent));
            Assert.That(coordinator.CurrentTurn, Is.SameAs(currentTurn));
            Assert.That(box.Selection.Text, Is.EqualTo(selectedText));
            Assert.That(promptText, Is.EqualTo("typed workspace draft"));
            Assert.That(promptAssignments, Is.EqualTo(initialAssignments));
            Assert.That(renders, Is.EqualTo(initialRenders));
            Assert.That(presentation.IsExecutionOwned, Is.False);
            Assert.That(presentation.WorkstreamStableId, Is.EqualTo(other.StableId));
            Assert.That(presentation.DisplayName, Is.EqualTo("B"));
            Assert.That(presentation.Coordinator.Title, Is.EqualTo("B"));
            Assert.That(presentation.Coordinator.Document, Is.Not.SameAs(coordinator.Document));
            Assert.That(presentation.Coordinator.Document.Dispatcher, Is.SameAs(Dispatcher.CurrentDispatcher));
            Assert.That(presentation.Coordinator.SavedTurns.Single().ResponseText, Is.EqualTo("B coordinator"));
            Assert.That(foreignAgent.ThreadId, Is.EqualTo(liveAgent.ThreadId));
            Assert.That(foreignAgent.Document, Is.Not.SameAs(liveAgent.Document));
            Assert.That(foreignAgent.SavedTurns.Single().ResponseText, Is.EqualTo("B result"));
            Assert.That(foreignAgent.AgentDisplayName, Is.EqualTo(savedAgent.AgentDisplayName));
            Assert.That(foreignAgent.PlanId, Is.EqualTo(savedAgent.PlanId));
            Assert.That(presentation.InactiveSecondaryPanes.Select(pane => pane.PaneId),
                Is.EqualTo(new[] { "pane-1", "pane-2" }));
            Assert.That(JsonSerializer.Serialize(store.LoadWorkstreams(workspace.RootPath)),
                Is.EqualTo(JsonSerializer.Serialize(indexBefore)));
        });
        CompleteDispatcherTask(manager.EnsureAgentThreadRenderedAsync(liveAgent));
        Assert.That(renders, Is.EqualTo(initialRenders + 1));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_PrependsSavedTurnsNewestToOldestAndRefreshesGeometry() {
        var origin = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 5)
            .Select(index => MakeTurn($"response-{index}") with {
                StartedAt = origin.AddMinutes(index),
                CompletedAt = origin.AddMinutes(index).AddSeconds(30)
            })
            .ToArray();
        var rendered = new List<string>();
        var geometryRefreshes = 0;
        var manager = MakeManager(
            renderPersistedTurn: (_, turn, _) => rendered.Add(turn.ResponseText),
            onVirtualWindowChanged: _ => geometryRefreshes++);
        manager.ConversationState = manager.ConversationState with { Turns = turns };

        manager.ResetCoordinatorWindowAroundAnchor(turns[^1].StartedAt);
        while (manager.HasMoreTurnsAbove)
            CompleteDispatcherTask(manager.PrependOlderTurnsAsync(maxTurns: 1));

        Assert.Multiple(() => {
            Assert.That(rendered,
                Is.EqualTo(new[] { "response-4", "response-3", "response-2", "response-1", "response-0" }));
            Assert.That(geometryRefreshes, Is.EqualTo(5));
            Assert.That(manager.IsCoordinatorFullyRendered, Is.True);
            Assert.That(manager.CoordinatorTurnCount, Is.EqualTo(5));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_MiddleAnchorExpandsForwardBeforeBackfillingOlderTurns() {
        var origin = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 6)
            .Select(index => MakeTurn($"response-{index}") with { StartedAt = origin.AddMinutes(index) })
            .ToArray();
        var rendered = new List<string>();
        var manager = MakeManager(
            renderPersistedTurn: (_, turn, _) => rendered.Add(turn.ResponseText));
        manager.ConversationState = manager.ConversationState with { Turns = turns };

        manager.ResetCoordinatorWindowAroundAnchor(turns[2].StartedAt);
        Assert.Multiple(() => {
            Assert.That(manager.IsTurnRendered(2), Is.True);
            Assert.That(manager.IsTurnRendered(1), Is.False);
            Assert.That(manager.IsTurnRendered(3), Is.False);
        });

        CompleteDispatcherTask(manager.EnsureAllCoordinatorTurnsRenderedAsync());

        Assert.Multiple(() => {
            Assert.That(rendered,
                Is.EqualTo(new[] { "response-5", "response-2", "response-4", "response-3", "response-1", "response-0" }));
            Assert.That(manager.IsCoordinatorFullyRendered, Is.True);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_TailAnchorBackfillsVisiblePredecessorsNearestFirst()
    {
        var origin = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 7)
            .Select(index => MakeTurn(index == 6 ? "boundary-6" : $"response-{index}") with
            {
                StartedAt = origin.AddMinutes(index),
                IsSessionBoundary = index == 6,
            })
            .ToArray();
        var rendered = new List<string>();
        var manager = MakeManager(
            renderPersistedTurn: (_, turn, _) => rendered.Add(turn.ResponseText),
            getViewportHeight: () => 190);
        manager.ConversationState = manager.ConversationState with { Turns = turns };

        manager.ResetCoordinatorWindowAroundAnchor(turns[5].StartedAt);
        CompleteDispatcherTask(manager.StartCoordinatorIdleBackfillAsync());

        Assert.Multiple(() =>
        {
            Assert.That(rendered, Is.EqualTo(new[]
            {
                "response-5", "boundary-6", "response-4", "response-3", "response-2", "response-1",
            }));
            Assert.That(manager.IsTurnRendered(4), Is.True);
            Assert.That(manager.IsTurnRendered(1), Is.True);
            Assert.That(manager.IsTurnRendered(0), Is.False,
                "The tail fill must stop after covering the viewport estimate.");
            Assert.That(manager.IsCoordinatorFullyRendered, Is.False);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_TailFillRechecksViewportAfterActualHeightChanges()
    {
        var origin = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 7)
            .Select(index => MakeTurn(index == 6 ? "boundary-6" : $"response-{index}") with
            {
                StartedAt = origin.AddMinutes(index),
                IsSessionBoundary = index == 6,
            })
            .ToArray();
        var rendered = new List<string>();
        var reportedViewportTop = 0;
        TranscriptConversationManager? manager = null;
        manager = MakeManager(
            renderPersistedTurn: (_, turn, _) => rendered.Add(turn.ResponseText),
            getViewportHeight: () => 60,
            getCoordinatorViewportTopPointer: () =>
                manager!.GetCoordinatorTurnPointer(turns[reportedViewportTop].StartedAt));
        manager.ConversationState = manager.ConversationState with { Turns = turns };

        manager.ResetCoordinatorWindowAroundAnchor(turns[5].StartedAt);
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            () => reportedViewportTop = 3);
        CompleteDispatcherTask(manager.StartCoordinatorIdleBackfillAsync());

        Assert.Multiple(() =>
        {
            Assert.That(rendered, Is.EqualTo(new[]
            {
                "response-5", "boundary-6", "response-4", "response-3",
            }));
            Assert.That(manager.IsTurnRendered(3), Is.True,
                "A predecessor revealed by actual layout must be materialized without user scroll.");
            Assert.That(manager.IsTurnRendered(2), Is.False,
                "The actual viewport recheck must remain bounded at its reported top turn.");
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_IdlePreparationLeavesOffscreenHistoryVirtualized()
    {
        var origin = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 20)
            .Select(index => MakeTurn(index % 4 == 3 ? $"boundary-{index}" : $"response-{index}") with
            {
                StartedAt = origin.AddMinutes(index),
                IsSessionBoundary = index % 4 == 3,
            })
            .ToArray();
        var rendered = new List<string>();
        var manager = MakeManager(renderPersistedTurn: (_, turn, _) => rendered.Add(turn.ResponseText));
        manager.ConversationState = manager.ConversationState with { Turns = turns };

        manager.ResetCoordinatorWindowAroundAnchor(turns[10].StartedAt);
        manager.StartCoordinatorIdleBackfill();
        // Drain all current Background/ContextIdle work. Even after genuine idle time,
        // only the viewport fill may materialize; distant restart boundaries must not
        // expand the FlowDocument behind the user's back.
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

        Assert.Multiple(() =>
        {
            Assert.That(manager.IsCoordinatorFullyRendered, Is.False);
            Assert.That(rendered, Does.Not.Contain("boundary-3"));
            Assert.That(rendered, Does.Not.Contain("boundary-7"));
            Assert.That(rendered, Does.Not.Contain("boundary-15"));
            Assert.That(rendered, Does.Contain("boundary-19"),
                "Only the trailing restart boundary is part of the immediately pinned tail.");
            Assert.That(rendered.Count, Is.LessThan(turns.Length));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_PromptNavigationMaterializesOnlyRequestedLogicalTurn()
    {
        var origin = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 8)
            .Select(index => MakeTurn(index == 4 ? "question?" : $"response-{index}") with
            {
                StartedAt = origin.AddMinutes(index),
                Prompt = index == 4 ? "question?" : $"prompt-{index}",
            })
            .ToArray();
        var rendered = new List<string>();
        var manager = MakeManager(renderPersistedTurn: (_, turn, _) => rendered.Add(turn.ResponseText));
        manager.ConversationState = manager.ConversationState with { Turns = turns };
        manager.ResetCoordinatorWindowAroundAnchor(turns[^1].StartedAt);
        rendered.Clear();

        CompleteDispatcherTask(manager.EnsureCoordinatorNavigationTargetRenderedAsync(
            direction: -1,
            questionOnly: true));

        Assert.Multiple(() =>
        {
            Assert.That(rendered, Is.EqualTo(new[] { "question?" }));
            Assert.That(manager.IsTurnRendered(4), Is.True);
            Assert.That(manager.IsTurnRendered(3), Is.False);
            Assert.That(manager.IsCoordinatorFullyRendered, Is.False);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_NewerPanelLayoutStopsObsoleteAdjacentMaterialization()
    {
        var origin = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 8)
            .Select(index => MakeTurn($"response-{index}") with { StartedAt = origin.AddMinutes(index) })
            .ToArray();
        var rendered = new List<string>();
        var manager = MakeManager(renderPersistedTurn: (_, turn, _) => rendered.Add(turn.ResponseText));
        manager.ConversationState = manager.ConversationState with { Turns = turns };
        manager.ResetCoordinatorWindowAroundAnchor(turns[^1].StartedAt);
        rendered.Clear();

        var stalePointer = manager.GetCoordinatorTurnPointer(turns[2].StartedAt);
        var staleDemand = manager.MaterializeCoordinatorViewportAsync(stalePointer, verticalChange: 1);
        manager.SupersedeCoordinatorViewportDemand();
        CompleteDispatcherTask(staleDemand);

        Assert.Multiple(() =>
        {
            Assert.That(rendered, Is.EqualTo(new[] { "response-2" }),
                "The already-started target may finish, but its old-width neighbors must be abandoned.");
            Assert.That(manager.IsTurnRendered(2), Is.True);
            Assert.That(manager.IsTurnRendered(3), Is.False);
            Assert.That(manager.IsTurnRendered(4), Is.False);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_AbsoluteTopFillsForwardFromRenderedFirstTurn()
    {
        var origin = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 12)
            .Select(index => MakeTurn($"response-{index}") with { StartedAt = origin.AddMinutes(index) })
            .ToArray();
        var rendered = new List<string>();
        var manager = MakeManager(
            renderPersistedTurn: (_, turn, _) => rendered.Add(turn.ResponseText),
            getViewportHeight: () => 220);
        manager.ConversationState = manager.ConversationState with { Turns = turns };
        manager.ResetCoordinatorWindowAroundAnchor(turns[0].StartedAt);
        rendered.Clear();

        var firstTurnPointer = manager.GetCoordinatorTurnPointer(turns[0].StartedAt);
        CompleteDispatcherTask(manager.MaterializeCoordinatorViewportAsync(
            firstTurnPointer,
            verticalChange: -100,
            fillForwardAtTop: true));

        Assert.Multiple(() =>
        {
            Assert.That(rendered, Is.EqualTo(new[]
            {
                "response-1", "response-2", "response-3", "response-4",
            }));
            Assert.That(manager.IsTurnRendered(1), Is.True);
            Assert.That(manager.IsTurnRendered(4), Is.True);
            Assert.That(manager.IsTurnRendered(5), Is.False,
                "Top demand should fill the viewport, not expand the whole transcript.");
            Assert.That(manager.IsCoordinatorFullyRendered, Is.False);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_UpwardDemandStillFillsNewerVisiblePlaceholders()
    {
        var origin = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 12)
            .Select(index => MakeTurn(index == 9 ? "boundary-9" : $"response-{index}") with
            {
                StartedAt = origin.AddMinutes(index),
                IsSessionBoundary = index == 9,
            })
            .ToArray();
        var rendered = new List<string>();
        var manager = MakeManager(
            renderPersistedTurn: (thread, turn, _) =>
            {
                rendered.Add(turn.ResponseText);
                thread.Document.Blocks.Add(new Paragraph(new Run(turn.ResponseText)));
            },
            getViewportHeight: () => 120);
        manager.ConversationState = manager.ConversationState with { Turns = turns };
        manager.ResetCoordinatorWindowAroundAnchor(turns[8].StartedAt);
        rendered.Clear();

        var viewportTop = manager.GetCoordinatorTurnPointer(turns[8].StartedAt);
        CompleteDispatcherTask(manager.MaterializeCoordinatorViewportAsync(
            viewportTop,
            verticalChange: -100));

        Assert.Multiple(() =>
        {
            Assert.That(manager.IsTurnRendered(9), Is.True,
                "The session boundary below the viewport top must render even during upward input.");
            Assert.That(manager.IsTurnRendered(10), Is.True,
                "A newer visible turn must not remain a static placeholder when upward input stops.");
            Assert.That(manager.IsTurnRendered(5), Is.False,
                "Directional prefetch must remain bounded instead of expanding distant history.");
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_BottomFollowPinsEveryPlaceholderReplacementToCurrentTail()
    {
        var origin = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 4)
            .Select(index => MakeTurn($"response-{index}") with { StartedAt = origin.AddMinutes(index) })
            .ToArray();
        var scrollableHeight = 1_000d;
        var verticalOffset = scrollableHeight;
        var restoredOffsets = new List<double>();
        var preservationStarts = 0;
        var preservationEnds = 0;
        var manager = MakeManager(
            renderPersistedTurn: (_, _, _) => scrollableHeight += 175,
            getScrollableHeight: () => scrollableHeight,
            getVerticalOffset: () => verticalOffset,
            scrollToAbsoluteOffset: offset =>
            {
                restoredOffsets.Add(offset);
                verticalOffset = offset;
            },
            isCoordinatorScrolledAway: () => false,
            beginMaterializationViewportPreservation: () => ++preservationStarts,
            endMaterializationViewportPreservation: (_, settle) =>
            {
                preservationEnds++;
                settle?.Invoke();
            });
        manager.ConversationState = manager.ConversationState with { Turns = turns };
        manager.ResetCoordinatorWindowAroundAnchor(turns[^1].StartedAt);
        restoredOffsets.Clear();

        CompleteDispatcherTask(manager.PrependOlderTurnsAsync(maxTurns: 1));

        Assert.Multiple(() =>
        {
            Assert.That(restoredOffsets, Has.Count.EqualTo(2),
                "The viewport is restored immediately and once more after deferred layout settles.");
            Assert.That(restoredOffsets, Is.All.EqualTo(scrollableHeight),
                "Tail-follow mode must use the newly measured bottom, not an estimated extent delta.");
            Assert.That(preservationStarts, Is.EqualTo(1));
            Assert.That(preservationEnds, Is.EqualTo(1));
        });
    }

    [Test, Apartment(ApartmentState.STA), NonParallelizable]
    public void VirtualWindow_RealFlowDocumentKeepsReadingTurnAtSameViewportPosition()
    {
        var origin = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 6)
            .Select(index => MakeTurn(index switch
            {
                2 => string.Join(' ', Enumerable.Repeat("expanded history", 500)),
                5 => string.Join(' ', Enumerable.Repeat("newer tail", 300)),
                _ => $"response-{index}",
            }) with { StartedAt = origin.AddMinutes(index) })
            .ToArray();
        var coordinator = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", origin);
        var box = new System.Windows.Controls.RichTextBox(coordinator.Document)
        {
            Width = 640,
            Height = 320,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
        };
        box.ApplyTemplate();
        LayoutTranscriptBox(box);
        var controller = new TranscriptScrollController(box, Dispatcher.CurrentDispatcher);
        var manager = MakeManager(
            coordinatorThread: coordinator,
            renderPersistedTurn: (thread, turn, _) =>
            {
                var section = new Section(new Paragraph(new Run(turn.ResponseText)));
                thread.Document.Blocks.Add(section);
                thread.PromptParagraphs.Add(new PromptEntry(
                    section.Blocks.FirstBlock!.ContentStart.Paragraph!, turn.StartedAt));
            },
            getScrollableHeight: controller.GetScrollableHeight,
            getVerticalOffset: controller.GetVerticalOffset,
            scrollToAbsoluteOffset: controller.ScrollToAbsoluteOffset,
            updateScrollLayout: () => LayoutTranscriptBox(box),
            isCoordinatorScrolledAway: () => true,
            getCoordinatorViewportTopPointer: controller.GetViewportTopPointer,
            beginMaterializationViewportPreservation: controller.BeginMaterializationViewportPreservation,
            endMaterializationViewportPreservation: controller.EndMaterializationViewportPreservation);
        manager.ConversationState = manager.ConversationState with { Turns = turns };
        manager.ResetCoordinatorWindowAroundAnchor(turns[3].StartedAt);
        LayoutTranscriptBox(box);

        var anchor = manager.GetCoordinatorTurnPointer(turns[3].StartedAt)!;
        var initialRect = anchor.GetCharacterRect(LogicalDirection.Forward);
        controller.RestoreViewportAnchorOffset(
            controller.GetVerticalOffset() + initialRect.Top - 8);
        LayoutTranscriptBox(box);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        var beforeY = anchor.GetCharacterRect(LogicalDirection.Forward).Top;

        CompleteDispatcherTask(manager.PrependOlderTurnsAsync(maxTurns: 1));
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        LayoutTranscriptBox(box);
        var afterY = manager.GetCoordinatorTurnPointer(turns[3].StartedAt)!
            .GetCharacterRect(LogicalDirection.Forward).Top;

        Assert.That(afterY, Is.EqualTo(beforeY).Within(2.0),
            "Replacing a differently sized placeholder above the viewport must not move the turn being read.");
    }

    [Test, Apartment(ApartmentState.STA)]
    public void LoadWorkstreamForExecution_EmptyReplacementClearsPreviousDocumentAndLiveTail()
    {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var execution = store.Load(workspace.RootPath);
        store.SaveWorkstream(workspace.RootPath, execution.WorkstreamStableId!, execution with
        {
            Turns = [MakeTurn("old execution content")]
        });
        var empty = store.CreateWorkstream(workspace.RootPath, "Empty");
        var coordinator = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", DateTimeOffset.UtcNow);
        var manager = MakeManager(
            workspace: SessionWorkspace.Create(workspace.RootPath),
            conversationStore: store,
            coordinatorThread: coordinator,
            renderPersistedTurn: (thread, turn, _) =>
            {
                var paragraph = new Paragraph(new Run(turn.ResponseText));
                thread.Document.Blocks.Add(paragraph);
                thread.PromptParagraphs.Add(new PromptEntry(paragraph, turn.StartedAt));
            });

        CompleteDispatcherTask(manager.LoadWorkspaceConversationAsync(execution.WorkstreamStableId));
        Assert.That(coordinator.Document.Blocks.Count, Is.GreaterThan(0));
        var liveSection = new Section(new Paragraph(new Run("stale live tail")));
        coordinator.Document.Blocks.Add(liveSection);
        coordinator.CurrentTurn = new TranscriptTurnView(
            coordinator, "stale", DateTimeOffset.UtcNow, liveSection, [liveSection]);

        CompleteDispatcherTask(manager.LoadWorkstreamForExecutionAsync(empty.StableId));

        Assert.Multiple(() =>
        {
            Assert.That(manager.CoordinatorTurnCount, Is.Zero);
            Assert.That(coordinator.Document.Blocks, Is.Empty);
            Assert.That(coordinator.PromptParagraphs, Is.Empty);
            Assert.That(coordinator.CurrentTurn, Is.Null);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_LiveUnsavedTailStillBackfillsEverySavedTurn() {
        var origin = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 3)
            .Select(index => MakeTurn($"saved-{index}") with { StartedAt = origin.AddMinutes(index) })
            .ToArray();
        var materialized = new List<string>();
        var coordinator = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Squad", origin);
        var liveSection = new Section(new Paragraph(new Run("live")));
        coordinator.Document.Blocks.Add(liveSection);
        var liveTurn = new TranscriptTurnView(coordinator, "live", origin.AddHours(1), liveSection, [liveSection]);
        coordinator.CurrentTurn = liveTurn;
        var manager = MakeManager(
            coordinatorThread: coordinator,
            currentTurn: liveTurn,
            renderPersistedTurn: (_, turn, _) => materialized.Add(turn.ResponseText));
        manager.ConversationState = manager.ConversationState with { Turns = turns };

        manager.ResetCoordinatorWindowAroundAnchor(origin.AddHours(1));
        CompleteDispatcherTask(manager.EnsureAllCoordinatorTurnsRenderedAsync());

        Assert.Multiple(() => {
            Assert.That(materialized, Is.EqualTo(new[] { "saved-2", "saved-1", "saved-0" }));
            Assert.That(coordinator.Document.Blocks.LastBlock, Is.SameAs(liveSection));
            Assert.That(manager.IsCoordinatorFullyRendered, Is.True);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void VirtualWindow_QueuedBatchIsDiscardedAfterStateReset() {
        var origin = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(0, 3)
            .Select(index => MakeTurn($"stale-{index}") with { StartedAt = origin.AddMinutes(index) })
            .ToArray();
        var materialized = new List<string>();
        var manager = MakeManager(renderPersistedTurn: (_, turn, _) => materialized.Add(turn.ResponseText));
        manager.ConversationState = manager.ConversationState with { Turns = turns };
        manager.ResetCoordinatorWindowAroundAnchor(turns[^1].StartedAt);
        var materializedBeforeQueuedWork = materialized.ToArray();

        var queued = manager.PrependOlderTurnsAsync(maxTurns: 1, priority: DispatcherPriority.ContextIdle);
        manager.ResetVirtualWindow();
        CompleteDispatcherTask(queued);

        Assert.Multiple(() => {
            Assert.That(queued.Result, Is.False);
            Assert.That(materialized, Is.EqualTo(materializedBeforeQueuedWork));
            Assert.That(manager.CoordinatorTurnCount, Is.Zero);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void ReadWorkstreamPresentation_ExecutionOwnerReusesLiveDocumentsWithoutCallbacks() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var state = store.Load(workspace.RootPath);
        var coordinator = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Coordinator", DateTimeOffset.UtcNow);
        var registry = MakeRegistry();
        registry.RestorePersistedAgentThreads([MakePresentationAgent("agent", "result")]);
        var agent = registry.ThreadOrder.Single();
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath),
            conversationStore: store, coordinatorThread: coordinator, registry: registry,
            setPromptText: (_, _, _, _) => Assert.Fail("Viewing must not apply a draft."),
            renderPersistedTurn: (_, _, _) => Assert.Fail("Viewing must not render into execution documents."));
        manager.ConversationState = state;
        var task = manager.ReadWorkstreamPresentationAsync(state.WorkstreamStableId!);
        CompleteDispatcherTask(task);
        Assert.Multiple(() => {
            Assert.That(task.Result.IsExecutionOwned, Is.True);
            Assert.That(task.Result.Coordinator, Is.SameAs(coordinator));
            Assert.That(task.Result.Agents.Single(), Is.SameAs(agent));
        });
        registry.ClearAll();
        Assert.That(task.Result.Agents.Single(), Is.SameAs(agent), "An ownership handoff must not erase the old presentation's document references.");
    }

    [TestCase(true)]
    [TestCase(false)]
    [Apartment(ApartmentState.STA)]
    public void ReadWorkstreamPresentation_CancellationDoesNotReplaceExecution(bool cancelBeforeRead) {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath), conversationStore: store);
        manager.ConversationState = store.Load(workspace.RootPath);
        var original = manager.ConversationState;
        var other = store.CreateWorkstream(workspace.RootPath, "B");
        using var cancellation = new CancellationTokenSource();
        if (cancelBeforeRead)
            cancellation.Cancel();
        var read = manager.ReadWorkstreamPresentationAsync(other.StableId, cancellation.Token);
        cancellation.Cancel();
        Assert.Catch<OperationCanceledException>(() => CompleteDispatcherTask(read));
        Assert.That(manager.ConversationState, Is.SameAs(original));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void ReadWorkstreamPresentation_RejectsWorkspaceChangedDuringRead() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        SessionWorkspace? active = SessionWorkspace.Create(workspace.RootPath);
        var manager = MakeManager(workspaceSource: () => active, conversationStore: store);
        manager.ConversationState = store.Load(workspace.RootPath);
        var original = manager.ConversationState;
        var other = store.CreateWorkstream(workspace.RootPath, "B");
        var read = manager.ReadWorkstreamPresentationAsync(other.StableId);
        active = null;
        Assert.Catch<OperationCanceledException>(() => CompleteDispatcherTask(read));
        Assert.That(manager.ConversationState, Is.SameAs(original));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void LoadWorkstreamForExecution_PreservesEditorAndFinishesOutgoingPersistence() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var state = store.Load(workspace.RootPath);
        var other = store.CreateWorkstream(workspace.RootPath, "B");
        store.SaveWorkstream(workspace.RootPath, other.StableId, WorkspaceConversationState.Empty with {
            SessionId = "B session", PromptDraft = "obsolete B draft",
            PromptDraftCaretIndex = 1, PromptDraftSelectionStart = 0, PromptDraftSelectionLength = 1
        });
        var promptText = "live workspace editor";
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath), conversationStore: store,
            getPromptText: () => promptText,
            setPromptText: (_, _, _, _) => Assert.Fail("Dispatch must not replace text, caret or selection."));
        manager.ConversationState = state;
        manager.PersistConversationState(state with { Turns = [MakeTurn("last A response")] });

        CompleteDispatcherTask(manager.LoadWorkstreamForExecutionAsync(other.StableId));

        Assert.Multiple(() => {
            Assert.That(promptText, Is.EqualTo("live workspace editor"));
            Assert.That(manager.CurrentSessionId, Is.EqualTo("B session"));
            Assert.That(manager.ConversationState.WorkstreamStableId, Is.EqualTo(other.StableId));
            Assert.That(store.LoadWorkstream(workspace.RootPath, state.WorkstreamStableId!, markViewed: false)
                .Turns.Single().ResponseText, Is.EqualTo("last A response"));
            Assert.That(store.LoadWorkstreams(workspace.RootPath).ActiveWorkstreamId, Is.EqualTo(state.WorkstreamStableId));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void LoadWorkstreamForExecution_FlushesDebouncedAgentSnapshotBeforeSwitching() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var registry = MakeRegistry();
        var state = store.Load(workspace.RootPath);
        var other = store.CreateWorkstream(workspace.RootPath, "B");
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath), conversationStore: store, registry: registry);
        manager.ConversationState = state;
        registry.RestorePersistedAgentThreads([MakePresentationAgent("agent", "unsaved child result")]);
        manager.SchedulePersistAgentThreadSnapshot(registry.ThreadOrder.Single());

        CompleteDispatcherTask(manager.LoadWorkstreamForExecutionAsync(other.StableId));

        Assert.That(store.LoadWorkstream(workspace.RootPath, state.WorkstreamStableId!, markViewed: false)
            .GetThreads().Single().Turns.Single().ResponseText, Is.EqualTo("unsaved child result"));
    }

    [Test, Apartment(ApartmentState.STA)]
    public void LoadWorkstreamForExecution_PersistenceFailureLeavesOriginalStateOwned() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath), conversationStore: store);
        manager.ConversationState = store.Load(workspace.RootPath);
        var original = manager.ConversationState;
        var other = store.CreateWorkstream(workspace.RootPath, "B");
        typeof(TranscriptConversationManager).GetField("_backgroundSaveFailure",
            BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(manager, new IOException("test save failure"));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CompleteDispatcherTask(manager.LoadWorkstreamForExecutionAsync(other.StableId)));

        Assert.Multiple(() => {
            Assert.That(exception!.Message, Does.Contain("persistence failed"));
            Assert.That(manager.ConversationState, Is.SameAs(original));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void FailedConversationLoad_PreservesPendingExecutionRenders() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        var registry = MakeRegistry();
        var state = store.Load(workspace.RootPath);
        store.SaveWorkstream(workspace.RootPath, state.WorkstreamStableId!, state with {
            Threads = [MakePresentationAgent("agent", "pending result")]
        });
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath),
            conversationStore: store, registry: registry);
        CompleteDispatcherTask(manager.LoadWorkspaceConversationAsync(state.WorkstreamStableId));
        var original = manager.ConversationState;
        var thread = registry.ThreadOrder.Single();

        Assert.Throws<InvalidOperationException>(() =>
            CompleteDispatcherTask(manager.LoadWorkspaceConversationAsync(Guid.NewGuid().ToString("D"))));

        Assert.Multiple(() => {
            Assert.That(manager.ConversationState, Is.SameAs(original));
            Assert.That(manager.HasPendingRender(thread), Is.True);
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void ReadWorkstreamPresentation_ValidatesLiveIdentityAndRefreshesOnlyPresentationName() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("private"));
        store.Load(workspace.RootPath);
        var other = store.CreateWorkstream(workspace.RootPath, "B");
        var manager = MakeManager(workspace: SessionWorkspace.Create(workspace.RootPath), conversationStore: store);
        manager.ConversationState = store.LoadWorkstream(workspace.RootPath, other.StableId, markViewed: false);
        var original = manager.ConversationState;
        store.RenameWorkstream(workspace.RootPath, other.StableId, "Renamed");
        var read = manager.ReadWorkstreamPresentationAsync(other.StableId);
        CompleteDispatcherTask(read);
        Assert.Multiple(() => {
            Assert.That(read.Result.DisplayName, Is.EqualTo("Renamed"));
            Assert.That(manager.ConversationState, Is.SameAs(original));
        });

        store.DeleteWorkstream(workspace.RootPath, other.StableId);
        Assert.Throws<InvalidOperationException>(() =>
            CompleteDispatcherTask(manager.ReadWorkstreamPresentationAsync(other.StableId)));
        Assert.That(manager.ConversationState, Is.SameAs(original));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static TranscriptThreadRecord MakePresentationAgent(string id, string response) =>
        new(id, "Worker", "agent-id", "tool-id", "worker", "Worker Display", "Description", "task", "card",
            "agent prompt", response, null, "completed intent", [], null, "Completed", "Done",
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow, [MakeTurn(response)],
            PlanId: "plan-id", PlanWorkItemKind: "implementation", PlanWorkItemId: "task-id");

    private static void CompleteDispatcherTask(Task task) {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static ProcessStartInfo BuildDeterministicProvider(string evidencePath, int requestCount) {
        var script = $$"""
            for ($i = 0; $i -lt {{requestCount}}; $i++) {
                $request = [Console]::In.ReadLine() | ConvertFrom-Json
                @{ type = $request.type; sessionId = $request.sessionId; prompt = $request.prompt } |
                    ConvertTo-Json -Compress | Add-Content -LiteralPath '{{evidencePath.Replace("'", "''")}}' -Encoding UTF8
                $session = if ($request.sessionId) { $request.sessionId } else { 'provider-prepared' }
                @{ type = 'session_ready'; sessionId = $session; requestId = $request.requestId } | ConvertTo-Json -Compress
                @{ type = 'done'; requestId = $request.requestId } | ConvertTo-Json -Compress
            }
            """;
        return new ProcessStartInfo {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
    }

    private static T InvokePrivate<T>(TranscriptConversationManager manager, string methodName, params object?[] args) {
        var method = typeof(TranscriptConversationManager).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null, $"Expected private method {methodName} to exist.");
        return (T)method!.Invoke(manager, args)!;
    }

    private static TranscriptTurnRecord MakeTurn(string response) =>
        new(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow,
            "prompt",
            string.Empty,
            response,
            true,
            Array.Empty<TranscriptToolRecord>());

    private static TranscriptTurnRecord MakeBoundary(
        DateTimeOffset shutdownTime,
        TimeSpan offlineDuration,
        DateTimeOffset startupTime) =>
        new(
            shutdownTime,
            null,
            string.Empty,
            string.Empty,
            string.Empty,
            false,
            Array.Empty<TranscriptToolRecord>()) {
            IsSessionBoundary              = true,
            SessionBoundaryShutdownTime    = shutdownTime,
            SessionBoundaryOfflineDuration = offlineDuration,
            SessionBoundaryStartupTime     = startupTime,
            SessionBoundaryAppVersion      = "test"
        };

    private static WorkspaceConversationState BuildPendingToolState(DateTimeOffset startedAt) =>
        new(
            "session-pending",
            DateTimeOffset.UtcNow,
            null,
            Array.Empty<string>(),
            [
                new TranscriptTurnRecord(
                    startedAt,
                    null,
                    "Executing plan",
                    string.Empty,
                    string.Empty,
                    true,
                    [
                        new TranscriptToolRecord(
                            "delegate-1",
                            new ToolTranscriptDescriptor("delegate_temporary_agent", DisplayText: "Worker"),
                            null,
                            startedAt,
                            FinishedAt: null,
                            ProgressText: "Running",
                            OutputText: null,
                            DetailContent: null,
                            IsCompleted: false,
                            Success: false)
                    ])
            ]);

    private static TranscriptThreadRecord BuildWorkerThread(
        DateTimeOffset startedAt,
        string status,
        DateTimeOffset? completedAt,
        string? agentId = "worker-1") =>
        new(
            "worker-thread",
            "Worker",
            agentId,
            "delegate-1",
            "worker",
            "Worker",
            null,
            "worker",
            null,
            "Execute delegated work",
            "Persisted worker result.",
            null,
            null,
            Array.Empty<string>(),
            null,
            status,
            string.Empty,
            startedAt,
            completedAt,
            Array.Empty<TranscriptTurnRecord>());

    private static AgentThreadRegistry MakeRegistry() =>
        new AgentThreadRegistry(
            beginTranscriptTurn:              (_, _) => { },
            finalizeCurrentTurnResponse:      _ => { },
            collapseCurrentTurnThinking:      _ => { },
            renderToolEntry:                  _ => { },
            updateToolSpinnerState:           () => { },
            syncActiveToolName:               () => { },
            syncThreadChip:                   _ => { },
            syncTaskToolTranscriptLink:       _ => { },
            appendText:                       (_, _) => { },
            syncAgentCards:                   () => { },
            syncAgentCardsWithThreads:        () => { },
            getKnownTeamAgentDescriptors:     () => Array.Empty<TeamAgentDescriptor>(),
            updateTranscriptThreadBadge:      () => { },
            isThreadActiveForDisplay:         _ => false,
            observeBackgroundAgentActivity:   (_, _) => { },
            renderConversationHistory:        (_, _) => Task.CompletedTask,
            resolveBackgroundAgentDisplayLabel: _ => string.Empty,
            buildAgentLabel:                  _ => string.Empty);

    private static TranscriptConversationManager MakeManager(
        Func<string>? getPromptText = null,
        Action<string, int, int, int>? setPromptText = null,
        SessionWorkspace? workspace = null,
        TranscriptThreadState? coordinatorThread = null,
        TranscriptTurnView? currentTurn = null,
        Action<TranscriptThreadState, TranscriptTurnRecord, bool>? renderPersistedTurn = null,
        WorkspaceConversationStore? conversationStore = null,
        AgentThreadRegistry? registry = null,
        Func<SessionWorkspace?>? workspaceSource = null,
        Action<TranscriptThreadState>? onVirtualWindowChanged = null,
        Func<double>? getScrollableHeight = null,
        Func<double>? getViewportHeight = null,
        Func<double>? getVerticalOffset = null,
        Action<double>? scrollToAbsoluteOffset = null,
        Action? updateScrollLayout = null,
        Func<bool>? isCoordinatorViewportOwned = null,
        Func<bool>? isCoordinatorScrolledAway = null,
        Func<TextPointer?>? getCoordinatorViewportTopPointer = null,
        Func<long>? beginMaterializationViewportPreservation = null,
        Action<long, Action?>? endMaterializationViewportPreservation = null) {
        var promptText = string.Empty;
        getPromptText ??= () => promptText;
        setPromptText ??= (t, _, _, _) => promptText = t;
        coordinatorThread ??= new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Squad",
            DateTimeOffset.UtcNow);

        return new TranscriptConversationManager(
            getWorkspace:             workspaceSource ?? (() => workspace),
            getPromptText:            getPromptText,
            setPromptText:            setPromptText,
            getPromptCaretState:      () => (0, 0, 0),
            isClosing:                () => false,
            renderPersistedTurn:      renderPersistedTurn ?? ((_, _, _) => { }),
            coordinatorThread:        () => coordinatorThread,
            selectedThread:           () => null,
            maybePublishRoutingIssue: _ => { },
            syncAgentCardsWithThreads: () => { },
            dispatcher:               Dispatcher.CurrentDispatcher,
            scrollOutputToEnd:        _ => { },
            agentThreadRegistry:      registry ?? MakeRegistry(),
            getToolEntries:           () => new Dictionary<string, ToolTranscriptEntry>(),
            getCurrentTurn:           () => currentTurn,
            setCurrentTurnNull:       () => { },
            beginBulkDocumentLoad:    _ => { },
            endBulkDocumentLoad:      _ => { },
            getScrollableHeight:      getScrollableHeight ?? (() => 0.0),
            getViewportHeight:        getViewportHeight,
            getVerticalOffset:        getVerticalOffset ?? (() => 0.0),
            scrollToAbsoluteOffset:   scrollToAbsoluteOffset ?? (_ => { }),
            updateScrollLayout:       updateScrollLayout ?? (() => { }),
            onVirtualWindowChanged:   onVirtualWindowChanged,
            isCoordinatorViewportOwned: isCoordinatorViewportOwned,
            isCoordinatorScrolledAway: isCoordinatorScrolledAway,
            getCoordinatorViewportTopPointer: getCoordinatorViewportTopPointer,
            beginMaterializationViewportPreservation: beginMaterializationViewportPreservation,
            endMaterializationViewportPreservation: endMaterializationViewportPreservation,
            conversationStore:        conversationStore);
    }

    private static void LayoutTranscriptBox(System.Windows.Controls.RichTextBox box)
    {
        box.Measure(new System.Windows.Size(box.Width, box.Height));
        box.Arrange(new System.Windows.Rect(0, 0, box.Width, box.Height));
        box.UpdateLayout();
    }
}

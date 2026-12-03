using System;
using System.Text.Json;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PendingRepairResultTests
{
    private static DecomposeStepResult CreateValidResult(
        string groupId = "group-1",
        string taskId = "task-1",
        string revision = "rev-abc",
        string? attemptId = null) =>
        new(groupId, taskId, revision, "complete", "abc1234", "did the work",
            Array.Empty<string>(),
            new DecomposeStepVerification("passed", "dotnet test", "all pass"),
            null, attemptId);

    private static ActiveLoopExecutionState CreateExecution(
        string groupId = "group-1",
        string revision = "rev-abc",
        string? recoveryTaskId = "task-1",
        string? attemptId = "attempt-1",
        PendingRepairResult? pendingResult = null,
        string? taskContractFingerprint = null,
        string? pendingRevision = null) =>
        new("loop.md", "*.cs",
            DecomposeGroupId: groupId,
            DecomposeRevision: revision,
            PlanExecutionAttempt: new PlanExecutionAttemptState(
                attemptId ?? "attempt-1", groupId, "task-1", revision, @"C:\ws",
                DateTimeOffset.UtcNow, Array.Empty<PlanExecutionAssignmentAttempt>(),
                TaskContractFingerprint: taskContractFingerprint),
            RecoveryTaskId: recoveryTaskId,
            RecoveryAttemptId: attemptId,
            PendingRepairResult: pendingResult,
            PendingDecomposeRevision: pendingRevision);

    private static DecomposedSubTask CreateTask(string description = "Do the work") =>
        new("task-1", description, [], "high", Title: "Step one");

    private static PendingRepairResult CreatePending(
        string groupId = "group-1",
        string revision = "rev-abc",
        string taskId = "task-1",
        string? attemptId = "attempt-1",
        DecomposeStepResult? result = null,
        string? errorText = null)
    {
        var json = result is not null ? JsonSerializer.Serialize(result) : null;
        return new PendingRepairResult(groupId, revision, taskId, attemptId, json, errorText);
    }

    [Test]
    public void OrdinaryQueuedPrompt_NeverOverwritesPendingPlanRepair()
    {
        var execution = CreateExecution(pendingResult: CreatePending(
            result: CreateValidResult(attemptId: "attempt-1")));

        Assert.That(PlanRepairReplayPolicy.ShouldCaptureTurnResponse(
            execution,
            activePlanRuntime: true,
            hasDispatchedQueueItem: true,
            dispatchedItemIsSystemInjected: false,
            dispatchedItemSourceTag: null), Is.False);
    }

    [Test]
    public void TypedRepairQueueItem_CanRestoreResultAfterRestart()
    {
        var execution = CreateExecution();

        Assert.That(PlanRepairReplayPolicy.ShouldCaptureTurnResponse(
            execution,
            activePlanRuntime: false,
            hasDispatchedQueueItem: true,
            dispatchedItemIsSystemInjected: true,
            dispatchedItemSourceTag: PlanRepairReplayPolicy.TaskResultRepairSourceTag), Is.True);
    }

    [Test]
    public void UntaggedSystemPrompt_CannotMasqueradeAsTaskResultRepair()
    {
        var execution = CreateExecution();

        Assert.That(PlanRepairReplayPolicy.ShouldCaptureTurnResponse(
            execution,
            activePlanRuntime: false,
            hasDispatchedQueueItem: true,
            dispatchedItemIsSystemInjected: true,
            dispatchedItemSourceTag: null), Is.False);
    }

    [Test]
    public void MultipleCommitRepair_ExplainsThatImplementationIsFinished()
    {
        var description = PlanRepairReplayPolicy.BuildQueueDescription(
            "Validation error: The step created 2 commits; each implementation step must produce exactly one atomic commit.");

        Assert.That(description, Is.EqualTo(
            "The current step's implementation is finished. SquadDash found multiple commits and is confirming which commit belongs to this step. No implementation work will be repeated."));
    }

    [Test]
    public void OtherEnvelopeRepair_UsesAccurateGenericCompletionWording()
    {
        var description = PlanRepairReplayPolicy.BuildQueueDescription(
            "The response omitted DECOMPOSE_STEP_RESULT_JSON.");

        Assert.That(description, Is.EqualTo(
            "The current step's implementation is finished. SquadDash is correcting its completion record. No implementation work will be repeated."));
    }

    [Test]
    public void PausedPlanRepair_HasPlanScopedDurableHoldIdentity()
    {
        var item = new PromptQueueItem
        {
            IsHeld = true,
            SourceTag = PlanRepairReplayPolicy.TaskResultRepairSourceTag,
            HoldReason = PlanRepairReplayPolicy.BuildPausedPlanHoldReason("plan-1"),
            PlanScopeId = "plan-1",
        };

        Assert.Multiple(() =>
        {
            Assert.That(PlanRepairReplayPolicy.IsPausedPlanRepair(item, "plan-1"), Is.True);
            Assert.That(PlanRepairReplayPolicy.IsPausedPlanRepair(item, "plan-2"), Is.False);
            Assert.That(PlanRepairReplayPolicy.IsRepairForPlan(item, "plan-1"), Is.True);
        });
    }

    [Test]
    public void RestartWithPersistedTerminalResult_RemovesStaleHeldRepairWithoutRemovingClaimedTurn()
    {
        var result = CreateValidResult(attemptId: "attempt-1");
        var execution = CreateExecution(pendingResult: CreatePending(result: result));
        var reloaded = JsonSerializer.Deserialize<ActiveLoopExecutionState>(
            JsonSerializer.Serialize(execution));
        var staleHeldRepair = new PromptQueueItem
        {
            Text = "old repair",
            IsSystemInjected = true,
            IsLocked = true,
            IsHeld = true,
            HoldReason = PlanRepairReplayPolicy.BuildPausedPlanHoldReason("group-1"),
            SourceTag = PlanRepairReplayPolicy.TaskResultRepairSourceTag,
            PlanScopeId = "group-1",
        };
        var claimedCurrentRepair = new PromptQueueItem
        {
            Text = "current repair",
            IsSystemInjected = true,
            IsLocked = true,
            IsClaimed = true,
            SourceTag = PlanRepairReplayPolicy.TaskResultRepairSourceTag,
            PlanScopeId = "group-1",
        };
        var unrelatedRepair = new PromptQueueItem
        {
            Text = "other plan repair",
            IsSystemInjected = true,
            IsLocked = true,
            SourceTag = PlanRepairReplayPolicy.TaskResultRepairSourceTag,
            PlanScopeId = "group-2",
        };

        var obsolete = PlanRepairReplayPolicy.FindObsoleteRepairQueueItemIds(
            reloaded,
            [staleHeldRepair, claimedCurrentRepair, unrelatedRepair]);

        Assert.That(obsolete, Is.EqualTo(new[] { staleHeldRepair.Id }));
    }

    [Test]
    public void RestartWithOnlyStaleHeldRepair_ReconciliationDrainsQueueAndResumesLoopImmediately()
    {
        var result = CreateValidResult(attemptId: "attempt-1");
        var reloaded = JsonSerializer.Deserialize<ActiveLoopExecutionState>(
            JsonSerializer.Serialize(CreateExecution(
                pendingResult: CreatePending(result: result))));
        var queue = new PromptQueue();
        queue.EnqueueItem(new PromptQueueItem
        {
            Text = "repair from an earlier step",
            IsSystemInjected = true,
            IsLocked = true,
            IsHeld = true,
            HoldReason = PlanRepairReplayPolicy.BuildPausedPlanHoldReason("group-1"),
            SourceTag = PlanRepairReplayPolicy.TaskResultRepairSourceTag,
            PlanScopeId = "group-1",
        });

        var obsolete = PlanRepairReplayPolicy.FindObsoleteRepairQueueItemIds(
            reloaded,
            queue.Items);
        foreach (var id in obsolete)
            queue.Remove(id);
        var startupAction = LoopStartupResumePolicy.Resolve(
            reloaded,
            loopAlreadyQueued: false,
            queueHasReadyItems: queue.HasReadyItems,
            startupShiftHeld: false,
            hasPendingQuickReplies: false);

        Assert.Multiple(() =>
        {
            Assert.That(queue.IsDrained, Is.True);
            Assert.That(startupAction, Is.EqualTo(LoopStartupResumeAction.StartImmediately));
        });
    }

    [Test]
    public void RestartWithMalformedPendingResult_PreservesRepairQueueForAnotherCorrection()
    {
        var execution = CreateExecution(pendingResult: CreatePending(
            result: null,
            errorText: "result envelope is malformed"));
        var heldRepair = new PromptQueueItem
        {
            Text = "repair again",
            IsHeld = true,
            SourceTag = PlanRepairReplayPolicy.TaskResultRepairSourceTag,
            PlanScopeId = "group-1",
        };

        var obsolete = PlanRepairReplayPolicy.FindObsoleteRepairQueueItemIds(
            execution,
            [heldRepair]);

        Assert.That(obsolete, Is.Empty);
    }

    // ── 1. Normal consumption ──────────────────────────────────────────────────

    [Test]
    public void MatchingPendingResult_FinalizesWithoutDispatchingTaskAgain()
    {
        var execution = CreateExecution(pendingResult: CreatePending(
            result: CreateValidResult(attemptId: "attempt-1")));

        Assert.That(PlanRepairReplayPolicy.ShouldFinalizeWithoutDispatch(
            execution, "group-1", "rev-abc", "task-1"), Is.True);
    }

    [Test]
    public void StopAfterMatchingCapturedResult_StillFinalizesCurrentIteration()
    {
        var execution = CreateExecution();
        var result = CreateValidResult(attemptId: "attempt-1");

        Assert.That(PlanRepairReplayPolicy.HasMatchingTerminalResult(
            execution, "group-1", "rev-abc", "task-1", result), Is.True);
    }

    [Test]
    public void RestartAfterDurablyCapturedResult_StillFinalizesWithoutRedispatch()
    {
        var result = CreateValidResult(attemptId: "attempt-1");
        var execution = CreateExecution(pendingResult: CreatePending(result: result));
        var reloaded = JsonSerializer.Deserialize<ActiveLoopExecutionState>(
            JsonSerializer.Serialize(execution));

        Assert.That(PlanRepairReplayPolicy.HasMatchingTerminalResult(
            reloaded, "group-1", "rev-abc", "task-1", capturedResult: null), Is.True);
    }

    [Test]
    public void TwoRestarts_CompletedRepairResult_ReplaysBeforeDirtyWorktreePreflight()
    {
        // First restart: the original coordinator handoff is awaiting its required generic
        // primary. The repair turn then launches that worker and captures a valid result.
        var awaitingRepair = CreateExecution();
        var afterFirstRestart = JsonSerializer.Deserialize<ActiveLoopExecutionState>(
            JsonSerializer.Serialize(awaitingRepair))!;
        var completedAttempt = afterFirstRestart.PlanExecutionAttempt! with
        {
            AllowsGenericPrimary = true,
            GenericPrimaryToolCallId = "tool-amd-001-verify",
            GenericCompletedAt = DateTimeOffset.UtcNow,
            GenericSucceeded = true,
        };
        var repairedResult = CreateValidResult(attemptId: completedAttempt.AttemptId);
        var captured = afterFirstRestart with
        {
            PlanExecutionAttempt = completedAttempt,
            PendingRepairResult = CreatePending(
                attemptId: completedAttempt.AttemptId,
                result: repairedResult),
        };

        // Second restart: startup must consume the completed result before asking whether the
        // worktree is clean enough to begin new mutating work.
        var afterSecondRestart = JsonSerializer.Deserialize<ActiveLoopExecutionState>(
            JsonSerializer.Serialize(captured));

        Assert.Multiple(() =>
        {
            Assert.That(PlanRepairReplayPolicy.ShouldReplayBeforeMutationPreflight(
                afterSecondRestart, "group-1", "rev-abc"), Is.True);
            Assert.That(PlanRepairReplayPolicy.ShouldFinalizeWithoutDispatch(
                afterSecondRestart, "group-1", "rev-abc", "task-1"), Is.True);
        });
    }

    [TestCase("other-group", "rev-abc")]
    [TestCase("group-1", "other-revision")]
    public void RestartReplay_DoesNotBypassPreflightForStaleScope(
        string planId,
        string expectedRevision)
    {
        var execution = CreateExecution(pendingResult: CreatePending(
            result: CreateValidResult(attemptId: "attempt-1")));

        Assert.That(PlanRepairReplayPolicy.ShouldReplayBeforeMutationPreflight(
            execution, planId, expectedRevision), Is.False);
    }

    [Test]
    public void RestartReplay_DoesNotBypassPreflightForMalformedResult()
    {
        var execution = CreateExecution(pendingResult: new PendingRepairResult(
            "group-1", "rev-abc", "task-1", "attempt-1", "{ malformed", null));

        Assert.That(PlanRepairReplayPolicy.ShouldReplayBeforeMutationPreflight(
            execution, "group-1", "rev-abc"), Is.False);
    }

    [Test]
    public void LaterPlanEdit_ReplaysCompletedUnchangedTaskAcrossRevisionBoundary()
    {
        var task = CreateTask();
        var execution = CreateExecution(
            pendingResult: CreatePending(result: CreateValidResult(attemptId: "attempt-1")),
            taskContractFingerprint: PlanTaskContractFingerprint.Compute(task));

        var action = PlanRevisionDriftPolicy.Evaluate(
            execution, "group-1", "rev-new", task);
        var reconciled = execution with { PendingDecomposeRevision = "rev-new" };

        Assert.Multiple(() =>
        {
            Assert.That(action, Is.EqualTo(PlanRevisionDriftAction.ReplayCompletedTask));
            Assert.That(PlanRepairReplayPolicy.ShouldReplayBeforeMutationPreflight(
                reconciled, "group-1", "rev-new"), Is.True);
            Assert.That(PlanRepairReplayPolicy.ShouldFinalizeWithoutDispatch(
                reconciled, "group-1", "rev-new", "task-1"), Is.True);
            Assert.That(PlanRepairReplayPolicy.ResolveResultRevision(
                reconciled, "group-1", "rev-new", "task-1"), Is.EqualTo("rev-abc"));
        });
    }

    [Test]
    public void ActiveTaskEdit_RebasesToLatestContractInsteadOfHalting()
    {
        var original = CreateTask();
        var edited = CreateTask("Do the updated work");
        var execution = CreateExecution(
            pendingResult: CreatePending(result: CreateValidResult(attemptId: "attempt-1")),
            taskContractFingerprint: PlanTaskContractFingerprint.Compute(original));

        Assert.That(PlanRevisionDriftPolicy.Evaluate(
            execution, "group-1", "rev-new", edited),
            Is.EqualTo(PlanRevisionDriftAction.RebaseToLatest));
    }

    [Test]
    public void MissingTaskContractEvidence_RebasesToLatestInsteadOfBlindlyAcceptingOldWork()
    {
        var task = CreateTask();
        var execution = CreateExecution(
            pendingResult: CreatePending(result: CreateValidResult(attemptId: null)),
            attemptId: null) with
        {
            PlanExecutionAttempt = null,
            RecoveryAttemptId = null,
        };

        Assert.That(PlanRevisionDriftPolicy.Evaluate(
            execution, "group-1", "rev-new", task),
            Is.EqualTo(PlanRevisionDriftAction.RebaseToLatest));
    }

    [Test]
    public void RevisionDriftWithoutCompletedResult_RebasesToLatestInsteadOfHalting()
    {
        var task = CreateTask();
        var execution = CreateExecution(
            taskContractFingerprint: PlanTaskContractFingerprint.Compute(task));

        Assert.That(PlanRevisionDriftPolicy.Evaluate(
            execution, "group-1", "rev-new", task),
            Is.EqualTo(PlanRevisionDriftAction.RebaseToLatest));
    }

    [Test]
    public void RevisionDriftDuringVerification_PreservesInFlightReview()
    {
        var task = CreateTask();
        var execution = CreateExecution(
            taskContractFingerprint: PlanTaskContractFingerprint.Compute(task)) with
        {
            ActiveVerificationTaskId = "task-1",
            PendingTaskVerification = new PendingTaskVerification(
                "group-1", "task-1", "rev-abc", "{}", "abc0000", [], DateTimeOffset.UtcNow),
        };

        Assert.That(PlanRevisionDriftPolicy.Evaluate(
            execution, "group-1", "rev-new", task),
            Is.EqualTo(PlanRevisionDriftAction.ContinueInFlightReview));
    }

    [TestCase("other-group", "rev-abc", "task-1", "attempt-1")]
    [TestCase("group-1", "other-revision", "task-1", "attempt-1")]
    [TestCase("group-1", "rev-abc", "other-task", "attempt-1")]
    [TestCase("group-1", "rev-abc", "task-1", "other-attempt")]
    public void StopWithMismatchedResult_DoesNotFinalize(
        string groupId,
        string revision,
        string taskId,
        string attemptId)
    {
        var execution = CreateExecution();
        var result = CreateValidResult(
            groupId: groupId,
            taskId: taskId,
            revision: revision,
            attemptId: attemptId);

        Assert.That(PlanRepairReplayPolicy.HasMatchingTerminalResult(
            execution, "group-1", "rev-abc", "task-1", result), Is.False);
    }

    [Test]
    public void StopWithMalformedPersistedResult_DoesNotFinalize()
    {
        var execution = CreateExecution(pendingResult: new PendingRepairResult(
            "group-1", "rev-abc", "task-1", "attempt-1", "{ malformed", null));

        Assert.That(PlanRepairReplayPolicy.HasMatchingTerminalResult(
            execution, "group-1", "rev-abc", "task-1", capturedResult: null), Is.False);
    }

    [Test]
    public void StopWithoutDurableExecutionOwnership_DoesNotFinalize()
    {
        Assert.That(PlanRepairReplayPolicy.HasMatchingTerminalResult(
            null,
            "group-1",
            "rev-abc",
            "task-1",
            CreateValidResult(attemptId: "attempt-1")), Is.False);
    }

    [Test]
    public void RestartRepairBeforeRuntimeLoopReclaim_UsesDurableEnvelopeForCapture()
    {
        var execution = CreateExecution();
        var result = CreateValidResult(attemptId: "attempt-1");

        var captured = PlanRepairReplayPolicy.TryCreatePendingResult(
            execution, result, null, out var pending, out var rejection);

        Assert.Multiple(() =>
        {
            Assert.That(captured, Is.True, rejection);
            Assert.That(pending, Is.Not.Null);
            Assert.That(pending!.GroupId, Is.EqualTo("group-1"));
            Assert.That(pending.TaskId, Is.EqualTo("task-1"));
            Assert.That(pending.AttemptId, Is.EqualTo("attempt-1"));
            Assert.That(PlanRepairReplayPolicy.ShouldFinalizeWithoutDispatch(
                execution with { PendingRepairResult = pending },
                "group-1", "rev-abc", "task-1"), Is.True);
        });
    }

    [Test]
    public void RestartRepairForDifferentTask_IsRejectedBeforePersistence()
    {
        var execution = CreateExecution();
        var result = CreateValidResult(taskId: "task-2", attemptId: "attempt-1");

        var captured = PlanRepairReplayPolicy.TryCreatePendingResult(
            execution, result, null, out var pending, out var rejection);

        Assert.Multiple(() =>
        {
            Assert.That(captured, Is.False);
            Assert.That(pending, Is.Null);
            Assert.That(rejection, Does.Contain("plan, task, and revision"));
        });
    }

    [Test]
    public void CrossAttemptPendingResult_NeverSuppressesTaskDispatch()
    {
        var execution = CreateExecution(pendingResult: CreatePending(
            attemptId: "old-attempt",
            result: CreateValidResult(attemptId: "old-attempt")));

        Assert.That(PlanRepairReplayPolicy.ShouldFinalizeWithoutDispatch(
            execution, "group-1", "rev-abc", "task-1"), Is.False);
    }

    [Test]
    public void VerificationEnvelopeRepair_IsNeverConsumedAsTaskResultReplay()
    {
        var execution = CreateExecution(pendingResult: CreatePending(
            result: CreateValidResult(attemptId: "attempt-1"))) with
        {
            ActiveVerificationTaskId = "task-1",
            PendingTaskVerification = new PendingTaskVerification(
                "group-1", "task-1", "rev-abc", "{}", "abc0000", [], DateTimeOffset.UtcNow),
            VerificationEnvelopeRepairCount = 1,
        };

        Assert.Multiple(() =>
        {
            Assert.That(PlanRepairReplayPolicy.ShouldFinalizeWithoutDispatch(
                execution, "group-1", "rev-abc", "task-1"), Is.False);
            Assert.That(PlanRepairReplayPolicy.ShouldPersistTaskRepairResponse(execution), Is.False);
        });
    }

    [Test]
    public void ValidationResponse_IsNeverPersistedAsTaskRepairResult()
    {
        var execution = CreateExecution() with { ActiveValidationId = "validation-1" };

        Assert.That(PlanRepairReplayPolicy.ShouldPersistTaskRepairResponse(execution), Is.False);
    }

    [Test]
    public void NormalConsumption_PersistThenConsume_ClearsAfter()
    {
        var result = CreateValidResult(attemptId: "attempt-1");
        var pending = CreatePending(result: result);
        var execution = CreateExecution(pendingResult: pending);

        // Verify the pending result is present
        Assert.That(execution.PendingRepairResult, Is.Not.Null);
        Assert.That(execution.PendingRepairResult!.ResultJson, Is.Not.Null);

        // Simulate finalization consuming it
        var deserialized = JsonSerializer.Deserialize<DecomposeStepResult>(
            execution.PendingRepairResult.ResultJson!);
        Assert.That(deserialized, Is.Not.Null);
        Assert.That(deserialized!.GroupId, Is.EqualTo("group-1"));
        Assert.That(deserialized.TaskId, Is.EqualTo("task-1"));

        // Clear after consumption
        var cleared = execution with { PendingRepairResult = null };
        Assert.That(cleared.PendingRepairResult, Is.Null);
    }

    // ── 2. Restart replay ──────────────────────────────────────────────────────

    [Test]
    public void RestartReplay_PersistAndReload_ResultAvailable()
    {
        var result = CreateValidResult(attemptId: "attempt-1");
        var pending = CreatePending(result: result);
        var execution = CreateExecution(pendingResult: pending);

        // Simulate persist via JSON round-trip (as the store would do)
        var json = JsonSerializer.Serialize(execution);
        var reloaded = JsonSerializer.Deserialize<ActiveLoopExecutionState>(json);

        Assert.That(reloaded, Is.Not.Null);
        Assert.That(reloaded!.PendingRepairResult, Is.Not.Null);
        Assert.That(reloaded.PendingRepairResult!.ResultJson, Is.Not.Null);

        var deserializedResult = JsonSerializer.Deserialize<DecomposeStepResult>(
            reloaded.PendingRepairResult.ResultJson!);
        Assert.That(deserializedResult!.GroupId, Is.EqualTo("group-1"));
        Assert.That(deserializedResult.TaskId, Is.EqualTo("task-1"));
        Assert.That(deserializedResult.Status, Is.EqualTo("complete"));
    }

    // ── 3. Duplicate results (idempotent) ──────────────────────────────────────

    [Test]
    public void DuplicateResults_SameData_Idempotent()
    {
        var result = CreateValidResult(attemptId: "attempt-1");
        var pending1 = CreatePending(result: result);
        var pending2 = CreatePending(result: result);
        var execution = CreateExecution(pendingResult: pending1);

        // Persisting same result again produces equivalent state
        var updated = execution with { PendingRepairResult = pending2 };
        Assert.That(updated.PendingRepairResult!.ResultJson,
            Is.EqualTo(execution.PendingRepairResult!.ResultJson));
        Assert.That(updated.PendingRepairResult.GroupId,
            Is.EqualTo(execution.PendingRepairResult.GroupId));
    }

    // ── 4. Malformed results ───────────────────────────────────────────────────

    [Test]
    public void MalformedResults_NullResultJson_StoresErrorOnly()
    {
        var pending = CreatePending(
            result: null,
            errorText: "The response did not contain a valid payload.");
        var execution = CreateExecution(pendingResult: pending);

        Assert.That(execution.PendingRepairResult!.ResultJson, Is.Null);
        Assert.That(execution.PendingRepairResult.ErrorText, Is.Not.Null);
    }

    [Test]
    public void MalformedResults_CorruptJson_DeserializeFails()
    {
        var pending = new PendingRepairResult(
            "group-1", "rev-abc", "task-1", "attempt-1",
            "{ this is not valid json }", null);
        var execution = CreateExecution(pendingResult: pending);

        Assert.That(execution.PendingRepairResult!.ResultJson, Is.Not.Null);
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<DecomposeStepResult>(
                execution.PendingRepairResult.ResultJson!));
    }

    // ── 5. Stale attempt ───────────────────────────────────────────────────────

    [Test]
    public void StaleAttempt_MismatchedAttemptId_MatchReturnsFalse()
    {
        var pending = CreatePending(attemptId: "old-attempt");
        Assert.That(pending.Matches("group-1", "rev-abc", "new-attempt"), Is.False);
    }

    [Test]
    public void StaleAttempt_NullAttemptId_MatchesAny()
    {
        // If the pending result has no attempt ID, it matches any current attempt
        var pending = CreatePending(attemptId: null);
        Assert.That(pending.Matches("group-1", "rev-abc", "any-attempt"), Is.True);
    }

    // ── 6. Fresh retry clears pending result ───────────────────────────────────

    [Test]
    public void FreshRetry_NewAttemptCreation_ClearsPendingResult()
    {
        var pending = CreatePending(attemptId: "attempt-1");
        var execution = CreateExecution(pendingResult: pending);

        // Simulate fresh attempt creation (host clears pending result)
        var freshExecution = execution with {
            PlanExecutionAttempt = new PlanExecutionAttemptState(
                "attempt-2", "group-1", "task-1", "rev-abc", @"C:\ws",
                DateTimeOffset.UtcNow, Array.Empty<PlanExecutionAssignmentAttempt>()),
            RecoveryAttemptId = "attempt-2",
            FreshAttemptCount = 1,
            RepairRequestCount = 0,
            PendingRepairResult = null
        };

        Assert.That(freshExecution.PendingRepairResult, Is.Null);
        // Old execution still has it
        Assert.That(execution.PendingRepairResult, Is.Not.Null);
    }

    // ── 7. Two workspaces ──────────────────────────────────────────────────────

    [Test]
    public void TwoWorkspaces_NoCrossContamination()
    {
        var resultA = CreateValidResult(groupId: "group-A");
        var pendingA = CreatePending(groupId: "group-A", result: resultA);
        var executionA = CreateExecution(groupId: "group-A", pendingResult: pendingA);

        var executionB = CreateExecution(groupId: "group-B", pendingResult: null);

        Assert.That(executionA.PendingRepairResult, Is.Not.Null);
        Assert.That(executionB.PendingRepairResult, Is.Null);

        // Even if someone incorrectly tries to match A's result against B's context
        Assert.That(pendingA.Matches("group-B", "rev-abc", "attempt-1"), Is.False);
    }

    // ── 8. Group/revision mismatch ─────────────────────────────────────────────

    [Test]
    public void GroupRevisionMismatch_ConsumeRejects()
    {
        var pending = CreatePending(groupId: "group-1", revision: "rev-1");

        // Different group
        Assert.That(pending.Matches("group-2", "rev-1", "attempt-1"), Is.False);
        // Different revision
        Assert.That(pending.Matches("group-1", "rev-2", "attempt-1"), Is.False);
        // Both different
        Assert.That(pending.Matches("group-2", "rev-2", "attempt-1"), Is.False);
    }

    [Test]
    public void GroupRevisionMismatch_NormalizeDiscardsStalePending()
    {
        var pending = CreatePending(groupId: "group-old", revision: "rev-old");
        var execution = new ActiveLoopExecutionState(
            "loop.md", "*.cs",
            DecomposeGroupId: "group-new",
            DecomposeRevision: "rev-new",
            PendingRepairResult: pending);

        var normalized = ActiveLoopExecutionState.Normalize(execution);

        // Normalize should discard the pending result because group/revision don't match
        Assert.That(normalized, Is.Not.Null);
        Assert.That(normalized!.PendingRepairResult, Is.Null);
    }

    // ── Backward compatibility ─────────────────────────────────────────────────

    [Test]
    public void BackwardCompatibility_OldSerializedData_DeserializesWithNullPending()
    {
        // Simulate old JSON that doesn't have PendingRepairResult
        var oldJson = """
            {
                "LoopPath": "loop.md",
                "FilterText": "*.cs",
                "DecomposeGroupId": "group-1",
                "DecomposeRevision": "rev-abc",
                "LastCompletedIteration": 3,
                "RepairRequestCount": 1,
                "FreshAttemptCount": 0
            }
            """;

        var deserialized = JsonSerializer.Deserialize<ActiveLoopExecutionState>(oldJson);
        Assert.That(deserialized, Is.Not.Null);
        Assert.That(deserialized!.PendingRepairResult, Is.Null);
        Assert.That(deserialized.DecomposeGroupId, Is.EqualTo("group-1"));
        Assert.That(deserialized.LastCompletedIteration, Is.EqualTo(3));
    }

    [Test]
    public void Normalize_NullPendingResult_PassesThrough()
    {
        var execution = CreateExecution(pendingResult: null);
        var normalized = ActiveLoopExecutionState.Normalize(execution);
        Assert.That(normalized, Is.Not.Null);
        Assert.That(normalized!.PendingRepairResult, Is.Null);
    }

    [Test]
    public void Normalize_MatchingPendingResult_Preserved()
    {
        var pending = CreatePending(groupId: "group-1", revision: "rev-abc");
        var execution = CreateExecution(pendingResult: pending);
        var normalized = ActiveLoopExecutionState.Normalize(execution);
        Assert.That(normalized, Is.Not.Null);
        Assert.That(normalized!.PendingRepairResult, Is.Not.Null);
        Assert.That(normalized.PendingRepairResult!.GroupId, Is.EqualTo("group-1"));
    }
}

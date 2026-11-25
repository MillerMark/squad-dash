using System;
using System.IO;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRuntimeCoordinatorTests
{
    private TestWorkspace _workspace = null!;
    private PlanStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _workspace = new TestWorkspace();
        var squadFolder = _workspace.GetPath(".squad");
        Directory.CreateDirectory(squadFolder);
        _store = new PlanStore(squadFolder);
    }

    [TearDown]
    public void TearDown() => _workspace.Dispose();

    [Test]
    public async Task HandleAsync_LegacyPlan_PersistsRuntimeInCanonicalPlanRecord()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var command = new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, DateTimeOffset.UtcNow);

        var decision = await coordinator.HandleAsync(command);
        var reloaded = new PlanStore(_workspace.GetPath(".squad")).Load(plan.PlanId);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True);
            Assert.That(reloaded!.RuntimeState, Is.Not.Null);
            Assert.That(reloaded.RuntimeState!.Version, Is.EqualTo(1));
            Assert.That(reloaded.RuntimeState.CurrentOperation!.OperationId, Is.EqualTo("operation-1"));
            Assert.That(reloaded.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
        });
    }

    [Test]
    public async Task HandleAsync_DuplicateCommand_DoesNotAdvanceDurableVersion()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var command = new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, DateTimeOffset.UtcNow);

        await coordinator.HandleAsync(command);
        var duplicate = await coordinator.HandleAsync(command);

        Assert.Multiple(() =>
        {
            Assert.That(duplicate.IsDuplicate, Is.True);
            Assert.That(_store.Load(plan.PlanId)!.RuntimeState!.Version, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task HandleAsync_AcceptStepAtomicallyReplacesPriorSendAndPassesDurableInvariants()
    {
        var now = DateTimeOffset.UtcNow;
        var legacy = MakePlan() with
        {
            InterruptionData = new PlanInterruptionData(
                "Automatic work exhausted.",
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: "PLAN-001-001"),
        };
        var oldOperation = new PlanRuntimeOperation(
            "old-operation",
            PlanRuntimeOperationKind.Resume,
            PlanRuntimeOperationStatus.Failed,
            now.AddMinutes(-2),
            "PLAN-001-001",
            now.AddMinutes(-1));
        var source = legacy with
        {
            RuntimeState = PlanRuntimeState.FromLegacy(legacy) with
            {
                Phase = PlanRuntimePhase.Interrupted,
                CurrentOperation = oldOperation,
                CurrentSend = new PlanRuntimeSend(
                    "old-send",
                    oldOperation.OperationId,
                    1,
                    PlanRuntimeSendStatus.Succeeded,
                    now.AddMinutes(-2),
                    now.AddMinutes(-1)),
            },
        };
        _store.Save(source);
        var candidate = new DecomposeStepResult(
            source.PlanId,
            "PLAN-001-001",
            source.Revision,
            "complete",
            "abcdef1234567890",
            "Human accepted reviewed work.",
            [],
            new DecomposeStepVerification("passed", "human review", "Accepted."));
        var coordinator = new PlanRuntimeCoordinator(_store);

        var decision = await coordinator.HandleAsync(new AcceptStepAndContinueCommand(
            "accept-1",
            "accept-operation",
            source.PlanId,
            source.Revision,
            now,
            "PLAN-001-001",
            JsonSerializer.Serialize(candidate),
            [],
            ["Feature.cs"],
            "abcdef1"));
        var reloaded = _store.Load(source.PlanId)!;

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(reloaded.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Complete));
            Assert.That(reloaded.RuntimeState!.CurrentOperation!.OperationId,
                Is.EqualTo("accept-operation"));
            Assert.That(reloaded.RuntimeState.CurrentOperation.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Completed));
            Assert.That(reloaded.RuntimeState.CurrentSend, Is.Null);
            Assert.That(reloaded.RuntimeState.PendingEffects!.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.ContinueAfterAcceptedStep));
            Assert.That(PlanAggregateInvariantValidator.Validate(reloaded), Is.Empty);
        });
    }

    [Test]
    public async Task HandleAndExecuteAsync_PauseAwaitingApprovalWithCompletedSend_PersistsPause()
    {
        var now = DateTimeOffset.UtcNow;
        var source = MakePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            InterruptionData = null,
        };
        source = source with
        {
            RuntimeState = new PlanRuntimeState(
                17,
                PlanRuntimePhase.AwaitingApproval,
                new PlanRuntimeOperation(
                    "execute-operation",
                    PlanRuntimeOperationKind.ExecuteStep,
                    PlanRuntimeOperationStatus.Completed,
                    now.AddMinutes(-2),
                    source.Tasks[0].TaskId,
                    now.AddMinutes(-1)),
                new PlanRuntimeSend(
                    "send-1",
                    "execute-operation",
                    1,
                    PlanRuntimeSendStatus.Succeeded,
                    now.AddMinutes(-2),
                    now.AddMinutes(-1)),
                PendingEffects: []),
        };
        _store.Save(source);
        var coordinator = new PlanRuntimeCoordinator(_store);
        const string pauseOperationId = "pause-operation";

        var decision = await coordinator.HandleAndExecuteAsync(
            new PausePlanCommand(
                "pause-command",
                pauseOperationId,
                source.PlanId,
                source.Revision,
                now),
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RetractQueuedPlanTurns,
                    (current, _) => coordinator.HandleAsync(new PlanPauseAppliedEvent(
                        "pause-applied",
                        pauseOperationId,
                        current.PlanId,
                        current.Revision,
                        now.AddSeconds(1)))),
            ]);
        var reloaded = _store.Load(source.PlanId)!;

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(reloaded.IsPaused, Is.True);
            Assert.That(reloaded.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Paused));
            Assert.That(reloaded.RuntimeState.Pause!.Status, Is.EqualTo(PlanRuntimePauseStatus.Paused));
            Assert.That(reloaded.RuntimeState.CurrentOperation!.OperationId,
                Is.EqualTo("execute-operation"));
            Assert.That(reloaded.RuntimeState.CurrentSend!.OperationId,
                Is.EqualTo("execute-operation"));
            Assert.That(reloaded.RuntimeState.PendingEffects, Is.Empty);
            Assert.That(PlanAggregateInvariantValidator.Validate(reloaded), Is.Empty);
        });
    }

    [Test]
    public async Task EffectExecutor_FeedsHandlerEventBackThroughCoordinator()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var operationId = "operation-1";
        var completed = await coordinator.HandleAndExecuteAsync(
            new ResumePlanCommand(
                "command-1", operationId, plan.PlanId, plan.Revision, DateTimeOffset.UtcNow),
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    (current, _) => coordinator.HandleAsync(new WorkspacePreflightPassedEvent(
                        "preflight-1",
                        operationId,
                        current.PlanId,
                        current.Revision,
                        DateTimeOffset.UtcNow,
                        "abcdef1"))),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.BeginExecution,
                    (current, _) => Task.FromResult(new PlanRuntimeDecision(current, [], Applied: true))),
            ]);

        Assert.Multiple(() =>
        {
            Assert.That(completed.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(completed.Plan.RuntimeState!.ObservedWorkspaceHead, Is.EqualTo("abcdef1"));
            Assert.That(completed.Plan.RuntimeState.PendingEffects, Is.Empty);
            Assert.That(_store.Load(plan.PlanId)!.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
        });
    }

    [Test]
    public async Task ResumePendingEffectsAsync_ReplaysPersistedEffectAfterRestartExactlyOnce()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var operationId = "operation-1";
        var firstCoordinator = new PlanRuntimeCoordinator(_store);
        var begun = await firstCoordinator.HandleAsync(new ResumePlanCommand(
            "command-1", operationId, plan.PlanId, plan.Revision, DateTimeOffset.UtcNow));
        var persistedEffect = begun.Plan.RuntimeState!.PendingEffects!.Single();
        var executions = 0;
        var restartedCoordinator = new PlanRuntimeCoordinator(
            new PlanStore(_workspace.GetPath(".squad")));

        var resumed = await restartedCoordinator.ResumePendingEffectsAsync(
            plan.PlanId,
            [new DelegatingPlanRuntimeEffectHandler(
                PlanRuntimeEffectKind.RunWorkspacePreflight,
                (current, _) =>
                {
                    executions++;
                    return restartedCoordinator.HandleAsync(new WorkspacePreflightPassedEvent(
                        "preflight-after-restart",
                        operationId,
                        current.PlanId,
                        current.Revision,
                        DateTimeOffset.UtcNow,
                        "abcdef1"));
                }),
             new DelegatingPlanRuntimeEffectHandler(
                PlanRuntimeEffectKind.BeginExecution,
                (current, _) => Task.FromResult(
                    new PlanRuntimeDecision(current, [], Applied: true)))]);
        var noReplay = await restartedCoordinator.ResumePendingEffectsAsync(
            plan.PlanId,
            []);

        Assert.Multiple(() =>
        {
            Assert.That(persistedEffect.EffectId, Is.Not.Empty);
            Assert.That(executions, Is.EqualTo(1));
            Assert.That(resumed.Plan.RuntimeState!.PendingEffects, Is.Empty);
            Assert.That(noReplay.Applied, Is.False);
        });
    }

    [Test]
    public void EffectExecutor_CancellationLeavesDurableRunningClaimForRestartReplay()
    {
        var plan = MakePlan();
        _store.Save(plan);
        const string operationId = "operation-crash";
        var first = new PlanRuntimeCoordinator(_store);
        var begun = first.HandleAsync(new ResumePlanCommand(
            "resume-crash", operationId, plan.PlanId, plan.Revision, DateTimeOffset.UtcNow)).Result;
        string? observedStatus = null;
        using var cancellation = new CancellationTokenSource();
        var executor = new PlanRuntimeEffectExecutor(
            first,
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    (_, effect) =>
                    {
                        observedStatus = _store.Load(plan.PlanId)!.RuntimeState!.PendingEffects!
                            .Single(item => item.EffectId == effect.EffectId).Status;
                        cancellation.Cancel();
                        throw new OperationCanceledException(cancellation.Token);
                    }),
            ]);

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await executor.ExecuteAsync(begun, cancellation.Token));
        var afterCrash = _store.Load(plan.PlanId)!;

        Assert.Multiple(() =>
        {
            Assert.That(observedStatus, Is.EqualTo(PlanRuntimeEffectStatus.Running));
            Assert.That(afterCrash.RuntimeState!.PendingEffects!.Single().Status,
                Is.EqualTo(PlanRuntimeEffectStatus.Running));
            Assert.That(afterCrash.RuntimeState.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Pending));
        });
    }

    [Test]
    public async Task ResumePendingEffectsAsync_RunningClaim_ReplaysWithStableEffectIdentity()
    {
        var plan = MakePlan();
        _store.Save(plan);
        const string operationId = "operation-running";
        var first = new PlanRuntimeCoordinator(_store);
        var begun = await first.HandleAsync(new ResumePlanCommand(
            "resume-running", operationId, plan.PlanId, plan.Revision, DateTimeOffset.UtcNow));
        var effect = begun.Plan.RuntimeState!.PendingEffects!.Single();
        await first.HandleAsync(new PlanRuntimeEffectStartedEvent(
            $"started:{effect.EffectId}",
            operationId,
            plan.PlanId,
            plan.Revision,
            DateTimeOffset.UtcNow,
            effect.EffectId!));

        var restarted = new PlanRuntimeCoordinator(new PlanStore(_workspace.GetPath(".squad")));
        string? replayedEffectId = null;
        var resumed = await restarted.ResumePendingEffectsAsync(
            plan.PlanId,
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    (current, replayed) =>
                    {
                        replayedEffectId = replayed.EffectId;
                        return restarted.HandleAsync(new WorkspacePreflightPassedEvent(
                            "preflight-after-crash",
                            operationId,
                            current.PlanId,
                            current.Revision,
                            DateTimeOffset.UtcNow));
                    }),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.BeginExecution,
                    (current, _) => Task.FromResult(new PlanRuntimeDecision(current, [], Applied: true))),
            ]);

        Assert.Multiple(() =>
        {
            Assert.That(replayedEffectId, Is.EqualTo(effect.EffectId));
            Assert.That(resumed.Plan.RuntimeState!.PendingEffects, Is.Empty);
            Assert.That(resumed.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
        });
    }

    [Test]
    public async Task HandleAndExecuteAsync_ReplaysPendingEffectBeforeDuplicateCommand()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var operationId = "operation-1";
        var command = new ResumePlanCommand(
            "command-1", operationId, plan.PlanId, plan.Revision, DateTimeOffset.UtcNow);
        var firstCoordinator = new PlanRuntimeCoordinator(_store);
        await firstCoordinator.HandleAsync(command);
        var executions = 0;
        var restartedCoordinator = new PlanRuntimeCoordinator(
            new PlanStore(_workspace.GetPath(".squad")));

        var duplicate = await restartedCoordinator.HandleAndExecuteAsync(
            command,
            [new DelegatingPlanRuntimeEffectHandler(
                PlanRuntimeEffectKind.RunWorkspacePreflight,
                (current, _) =>
                {
                    executions++;
                    return restartedCoordinator.HandleAsync(new WorkspacePreflightPassedEvent(
                        "preflight-after-restart",
                        operationId,
                        current.PlanId,
                        current.Revision,
                        DateTimeOffset.UtcNow));
                }),
             new DelegatingPlanRuntimeEffectHandler(
                PlanRuntimeEffectKind.BeginExecution,
                (current, _) => Task.FromResult(
                    new PlanRuntimeDecision(current, [], Applied: true)))]);

        Assert.Multiple(() =>
        {
            Assert.That(executions, Is.EqualTo(1));
            Assert.That(duplicate.IsDuplicate, Is.True);
            Assert.That(_store.Load(plan.PlanId)!.RuntimeState!.PendingEffects, Is.Empty);
        });
    }

    [Test]
    public async Task HandleAndExecuteAsync_UsesRecoveryHandlersForEffectFromEarlierCommand()
    {
        var plan = MakePlan();
        _store.Save(plan);
        const string operationId = "operation-recovery";
        var command = new ResumePlanCommand(
            "command-recovery", operationId, plan.PlanId, plan.Revision, DateTimeOffset.UtcNow);
        await new PlanRuntimeCoordinator(_store).HandleAsync(command);

        PlanRuntimeCoordinator? restarted = null;
        var preflightExecutions = 0;
        restarted = new PlanRuntimeCoordinator(
            new PlanStore(_workspace.GetPath(".squad")),
            recoveryHandlers:
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    (current, _) =>
                    {
                        preflightExecutions++;
                        return restarted!.HandleAsync(new WorkspacePreflightPassedEvent(
                            "preflight-recovered",
                            operationId,
                            current.PlanId,
                            current.Revision,
                            DateTimeOffset.UtcNow));
                    }),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.BeginExecution,
                    (current, _) => Task.FromResult(
                        new PlanRuntimeDecision(current, [], Applied: true))),
            ]);

        var result = await restarted.HandleAndExecuteAsync(command, []);

        Assert.Multiple(() =>
        {
            Assert.That(preflightExecutions, Is.EqualTo(1));
            Assert.That(result.IsDuplicate, Is.True);
            Assert.That(result.Plan.RuntimeState!.PendingEffects, Is.Empty);
            Assert.That(result.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
        });
    }

    [Test]
    public async Task PlanExecutionEngine_DefaultExecutionUsesItsConfiguredEffectRegistry()
    {
        var plan = MakePlan();
        _store.Save(plan);
        const string operationId = "operation-authority";
        PlanExecutionEngine? engine = null;
        var preflightExecutions = 0;
        engine = new PlanExecutionEngine(
            _store,
            recoveryHandlers:
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    (current, _) =>
                    {
                        preflightExecutions++;
                        return engine!.HandleAsync(new WorkspacePreflightPassedEvent(
                            "preflight-authority",
                            operationId,
                            current.PlanId,
                            current.Revision,
                            DateTimeOffset.UtcNow,
                            "abcdef1"));
                    }),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.BeginExecution,
                    (current, _) => Task.FromResult(
                        new PlanRuntimeDecision(current, [], Applied: true))),
            ]);

        var result = await engine.HandleAndExecuteAsync(new ResumePlanCommand(
            "resume-authority",
            operationId,
            plan.PlanId,
            plan.Revision,
            DateTimeOffset.UtcNow));

        Assert.Multiple(() =>
        {
            Assert.That(preflightExecutions, Is.EqualTo(1));
            Assert.That(result.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(result.Plan.RuntimeState!.PendingEffects, Is.Empty);
            Assert.That(_store.Load(plan.PlanId)!.RuntimeState!.ObservedWorkspaceHead,
                Is.EqualTo("abcdef1"));
        });
    }

    [Test]
    public async Task PlanExecutionEngine_WaitingPlanResumeClearsPauseBeforeBeginExecution()
    {
        var now = DateTimeOffset.UtcNow;
        const string blockedOperationId = "blocked-resume";
        var source = MakePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.WaitingForCleanWorktree,
            IsPaused = true,
            InterruptionData = null,
            RuntimeState = new PlanRuntimeState(
                7,
                PlanRuntimePhase.WaitingForCleanWorktree,
                new PlanRuntimeOperation(
                    blockedOperationId,
                    PlanRuntimeOperationKind.Resume,
                    PlanRuntimeOperationStatus.Blocked,
                    now.AddMinutes(-1),
                    CompletedAt: now),
                Recovery: new PlanRuntimeRecoveryState(),
                WorkspaceBlock: new PlanRuntimeWorkspaceBlockState(
                    blockedOperationId,
                    "Uncommitted changes",
                    ["Feature.cs"],
                    now),
                ProcessedCommandIds: [],
                PendingEffects: []),
        };
        _store.Save(source);
        const string resumeOperationId = "resume-after-clean";
        var observed = new List<string>();
        PlanExecutionEngine? engine = null;
        engine = new PlanExecutionEngine(
            _store,
            recoveryHandlers:
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    (current, _) =>
                    {
                        observed.Add($"preflight:paused={current.IsPaused}");
                        return engine!.HandleAsync(new WorkspacePreflightPassedEvent(
                            "preflight-passed-after-clean",
                            resumeOperationId,
                            current.PlanId,
                            current.Revision,
                            now.AddSeconds(1),
                            "abcdef1"));
                    }),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.BeginExecution,
                    (current, _) =>
                    {
                        observed.Add($"begin:paused={current.IsPaused}:lifecycle={current.LifecycleStatus}");
                        return Task.FromResult(new PlanRuntimeDecision(current, [], Applied: true));
                    }),
            ]);

        var result = await engine.HandleAndExecuteAsync(new ResumePlanCommand(
            "resume-waiting-plan",
            resumeOperationId,
            source.PlanId,
            source.Revision,
            now));

        Assert.Multiple(() =>
        {
            Assert.That(observed, Is.EqualTo(new[]
            {
                "preflight:paused=True",
                $"begin:paused=False:lifecycle={PlanLifecycleStatus.Executing}",
            }));
            Assert.That(result.Plan.IsPaused, Is.False);
            Assert.That(result.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(result.Plan.RuntimeState!.WorkspaceBlock, Is.Null);
            Assert.That(_store.Load(source.PlanId)!.IsPaused, Is.False);
        });
    }

    [Test]
    public void PlanExecutionEngine_ProjectionIntentPersistsRuntimePhaseAndCommandIdentity()
    {
        var plan = MakePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            InterruptionData = null,
        };
        _store.Save(plan);
        var engine = new PlanExecutionEngine(_store);

        var completed = engine.ApplyCompleted(plan);
        engine.PersistProjection(completed);
        var reloaded = _store.Load(plan.PlanId)!;

        Assert.Multiple(() =>
        {
            Assert.That(reloaded.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Completed));
            Assert.That(reloaded.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Completed));
            Assert.That(reloaded.RuntimeState.ProcessedCommandIds,
                Has.Some.StartsWith("projection:CompletePlanProjection:"));
        });
    }

    [Test]
    public async Task HandleAndExecuteAsync_AcceptedReviewRecovery_SupersedesStaleTerminalDiagnostic()
    {
        var plan = MakeAcceptedReviewFailurePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var terminalDiagnosticExecutions = 0;
        const string operationId = "completion-operation-2";
        var candidate = new DecomposeStepResult(
            plan.PlanId,
            "PLAN-001-001",
            plan.Revision,
            "complete",
            "abcdef1234567890",
            "Candidate",
            [],
            new DecomposeStepVerification("passed", "dotnet test", "Passed."),
            CompletionKind: DecomposeStepCompletionKind.Changed);

        var recovered = await coordinator.HandleAndExecuteAsync(
            new CompleteAcceptedReviewCommand(
                "complete-review-2",
                operationId,
                plan.PlanId,
                plan.Revision,
                DateTimeOffset.UtcNow,
                "PLAN-001-001"),
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.PublishTerminalDiagnostics,
                    (current, _) =>
                    {
                        terminalDiagnosticExecutions++;
                        return Task.FromResult(new PlanRuntimeDecision(current, [], Applied: true));
                    }),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate,
                    (current, _) => coordinator.HandleAsync(new AcceptedReviewCandidatePreparedEvent(
                        "candidate-ready-2",
                        operationId,
                        current.PlanId,
                        current.Revision,
                        DateTimeOffset.UtcNow,
                        "PLAN-001-001",
                        "abcdef1234567890",
                        "1234567abcdef0",
                        JsonSerializer.Serialize(candidate),
                        ["Feature.cs"],
                        DateTimeOffset.UtcNow.AddMinutes(-1)))),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.CommitAcceptedReview,
                    (current, _) => coordinator.HandleAsync(new AcceptedReviewStepPreparedEvent(
                        "step-ready-2",
                        operationId,
                        current.PlanId,
                        current.Revision,
                        DateTimeOffset.UtcNow,
                        "PLAN-001-001",
                        JsonSerializer.Serialize(candidate),
                        DecomposeGroupExecutionState.Complete,
                        null))),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.ContinueAfterAcceptedStep,
                    (current, _) => Task.FromResult(
                        new PlanRuntimeDecision(current, [], Applied: true))),
            ]);

        Assert.Multiple(() =>
        {
            Assert.That(terminalDiagnosticExecutions, Is.Zero);
            Assert.That(recovered.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Completed));
            Assert.That(recovered.Plan.RuntimeState!.PendingEffects, Is.Empty);
            Assert.That(recovered.Plan.RuntimeState.LastSupersededFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Superseded));
        });
    }

    [Test]
    public void EffectExecutor_HandlerFailureBecomesDurableTerminalRuntimeFailure()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var begin = coordinator.HandleAsync(new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, DateTimeOffset.UtcNow)).Result;
        var executor = new PlanRuntimeEffectExecutor(
            coordinator,
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    (_, _) => throw new IOException("Worktree preflight failed.")),
            ]);

        var exception = Assert.ThrowsAsync<PlanRuntimeEffectExecutionException>(async () =>
            await executor.ExecuteAsync(begin));
        var reloaded = _store.Load(plan.PlanId)!;

        Assert.Multiple(() =>
        {
            Assert.That(exception!.FailedDecision.Plan.RuntimeState!.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Terminal));
            Assert.That(exception.FailedDecision.Plan.RuntimeState.CurrentFailure.Kind,
                Is.EqualTo(PlanRuntimeFailureKind.Host));
            Assert.That(exception.FailedDecision.Plan.RuntimeState.Recovery!.ResultEnvelopeRepairRequests,
                Is.Zero);
            Assert.That(exception.FailedDecision.Plan.RuntimeState.Recovery.VerificationEnvelopeRepairRequests,
                Is.Zero);
            Assert.That(reloaded.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(reloaded.RuntimeState!.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Failed));
        });
    }

    [Test]
    public async Task EffectExecutor_ReadOnlyCandidatePreparation_RetriesOnceBeforeInterrupting()
    {
        var plan = MakeAcceptedReviewFailurePlan();
        _store.Save(plan);
        var coordinator = new PlanRuntimeCoordinator(_store);
        var current = _store.Load(plan.PlanId)!;
        var operationId = Guid.NewGuid().ToString("N");
        var begin = await coordinator.HandleAsync(new CompleteAcceptedReviewCommand(
            "complete-review",
            operationId,
            current.PlanId,
            current.Revision,
            DateTimeOffset.UtcNow,
            current.Tasks[0].TaskId));
        var attempts = 0;
        var candidate = new DecomposeStepResult(
            current.PlanId,
            current.Tasks[0].TaskId,
            current.Revision,
            "complete",
            "abcdef1234567890",
            "Candidate",
            [],
            new DecomposeStepVerification("passed", "dotnet test", "Passed."),
            CompletionKind: DecomposeStepCompletionKind.Changed);
        var executor = new PlanRuntimeEffectExecutor(
            coordinator,
            [
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate,
                    (planAtAttempt, _) =>
                    {
                        attempts++;
                        if (attempts == 1)
                            throw new IOException("Transient Git read failed.");
                        return coordinator.HandleAsync(new AcceptedReviewCandidatePreparedEvent(
                            "candidate-ready-after-retry",
                            operationId,
                            planAtAttempt.PlanId,
                            planAtAttempt.Revision,
                            DateTimeOffset.UtcNow,
                            current.Tasks[0].TaskId,
                            "abcdef1234567890",
                            "1234567abcdef0",
                            JsonSerializer.Serialize(candidate),
                            ["Feature.cs"],
                            DateTimeOffset.UtcNow.AddMinutes(-1)));
                    }),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.CommitAcceptedReview,
                    (planAtCommit, _) => coordinator.HandleAsync(new AcceptedReviewStepPreparedEvent(
                        "step-ready-after-retry",
                        operationId,
                        planAtCommit.PlanId,
                        planAtCommit.Revision,
                        DateTimeOffset.UtcNow,
                        current.Tasks[0].TaskId,
                        JsonSerializer.Serialize(candidate),
                        DecomposeGroupExecutionState.Complete,
                        null))),
                new DelegatingPlanRuntimeEffectHandler(
                    PlanRuntimeEffectKind.ContinueAfterAcceptedStep,
                    (planAtContinuation, _) => Task.FromResult(
                        new PlanRuntimeDecision(planAtContinuation, [], Applied: true))),
            ]);

        var result = await executor.ExecuteAsync(begin);

        Assert.Multiple(() =>
        {
            Assert.That(attempts, Is.EqualTo(2));
            Assert.That(result.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Completed));
            Assert.That(result.Plan.RuntimeState!.CurrentFailure, Is.Null);
        });
    }

    [Test]
    public void SaveRuntimeTransition_RejectsStaleSnapshotWithoutOverwritingNewerPlan()
    {
        var plan = MakePlan();
        _store.Save(plan);
        var machine = new PlanStateMachine();
        var decision = machine.Decide(plan, new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, DateTimeOffset.UtcNow));
        var concurrent = plan with { LifecycleStatus = PlanLifecycleStatus.AwaitingApproval };
        _store.Save(concurrent);

        Assert.Throws<PlanRuntimeConcurrencyException>(() =>
            _store.SaveRuntimeTransition(plan, decision.Plan));
        Assert.That(_store.Load(plan.PlanId)!.LifecycleStatus,
            Is.EqualTo(PlanLifecycleStatus.AwaitingApproval));
    }

    private static Plan MakePlan() => new(
        "PLAN-001",
        "revision-1",
        PlanSource.DecomposeDecision,
        PlanLifecycleStatus.Interrupted,
        "Plan",
        "feature/plan",
        "Summary",
        [new PlanTask("PLAN-001-001", "Step", "Work", [], "high", PlanTaskStatus.Pending)],
        [],
        new PlanProgress(0, 1),
        new PlanTimestamps(DateTimeOffset.UtcNow),
        new PlanInterruptionData("Stopped", PlanRecoveryState.PendingRecovery, 1));

    private static Plan MakeAcceptedReviewFailurePlan()
    {
        var now = DateTimeOffset.UtcNow;
        const string failedOperationId = "completion-operation-1";
        var task = new PlanTask(
            "PLAN-001-001",
            "Step",
            "Work",
            [],
            "high",
            PlanTaskStatus.Executing,
            Handoff: new PlanTaskHandoff(
                "abcdef1234567890",
                "Candidate",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                now.AddMinutes(-2)),
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.Accepted,
                    "Accepted.",
                    [],
                    [],
                    "Focused tests passed.",
                    [],
                    "abcdef1234567890",
                    now.AddMinutes(-1)),
            ]);
        var plan = new Plan(
            "PLAN-001",
            "revision-1",
            PlanSource.DecomposeDecision,
            PlanLifecycleStatus.Interrupted,
            "Plan",
            "feature/plan",
            "Summary",
            [task],
            [],
            new PlanProgress(0, 1),
            new PlanTimestamps(now),
            new PlanInterruptionData(
                "The plan scheduler is unavailable.",
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: task.TaskId));
        return plan with
        {
            RuntimeState = PlanRuntimeState.FromLegacy(plan) with
            {
                CurrentOperation = new PlanRuntimeOperation(
                    failedOperationId,
                    PlanRuntimeOperationKind.CompleteAcceptedReview,
                    PlanRuntimeOperationStatus.Failed,
                    now.AddMinutes(-1),
                    task.TaskId,
                    now),
                CurrentFailure = new PlanRuntimeFailure(
                    failedOperationId,
                    string.Empty,
                    PlanRuntimeFailureDisposition.Terminal,
                    "The plan scheduler is unavailable.",
                    now),
                Verification = new PlanRuntimeVerificationState(
                    failedOperationId,
                    task.TaskId,
                    plan.Revision,
                    PlanRuntimeVerificationStatus.Failed,
                    "abcdef1234567890",
                    1),
                PendingEffects =
                [
                    new PlanRuntimeEffect(
                        PlanRuntimeEffectKind.PublishTerminalDiagnostics,
                        failedOperationId,
                        EffectId: "terminal-diagnostic-1"),
                ],
            },
        };
    }
}

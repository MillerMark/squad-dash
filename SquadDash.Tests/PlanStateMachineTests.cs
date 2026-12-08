using System;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanStateMachineTests
{
    private readonly PlanStateMachine _machine = new();

    [Test]
    public void ProjectionTransition_CompletionIsDurableAndIdempotent()
    {
        var plan = MakePlan(PlanLifecycleStatus.Executing);
        var input = new ApplyPlanProjectionEvent(
            "projection-complete-1",
            "operation-1",
            plan.PlanId,
            plan.Revision,
            Now,
            new CompletePlanProjection());

        var completed = _machine.Decide(plan, input);
        var duplicate = _machine.Decide(completed.Plan, input);

        Assert.Multiple(() =>
        {
            Assert.That(completed.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Completed));
            Assert.That(completed.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Completed));
            Assert.That(completed.Plan.RuntimeState.ProcessedCommandIds,
                Does.Contain("projection-complete-1"));
            Assert.That(duplicate.IsDuplicate, Is.True);
            Assert.That(duplicate.Plan.RuntimeState!.Version,
                Is.EqualTo(completed.Plan.RuntimeState.Version));
        });
    }
    private static readonly DateTimeOffset Now =
        new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public void Resume_LegacyInterruptedPlan_EntersPreflightWithoutClearingPauseOrInterruption()
    {
        var plan = MakePlan(PlanLifecycleStatus.Interrupted) with
        {
            IsPaused = true,
            InterruptionData = new PlanInterruptionData(
                "Provider failed",
                PlanRecoveryState.PendingRecovery,
                4,
                InterruptedTaskId: "PLAN-001-001"),
        };
        var command = new ResumePlanCommand(
            "command-1", "operation-1", plan.PlanId, plan.Revision, Now);

        var decision = _machine.Decide(plan, command);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True);
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(decision.Plan.IsPaused, Is.True);
            Assert.That(decision.Plan.InterruptionData, Is.EqualTo(plan.InterruptionData));
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Preflighting));
            Assert.That(decision.Plan.RuntimeState.CurrentOperation!.OperationId, Is.EqualTo("operation-1"));
            Assert.That(decision.Effects.Select(effect => effect.Kind),
                Is.EqualTo(new[] { PlanRuntimeEffectKind.RunWorkspacePreflight }));
        });
    }

    [Test]
    public void Start_ExplicitTargetBranch_IsPersistedBeforeWorkspacePreflight()
    {
        var plan = MakePlan(PlanLifecycleStatus.Approved);
        var command = new StartPlanCommand(
            "command-1",
            "operation-1",
            plan.PlanId,
            plan.Revision,
            Now,
            "feature/explicit-user-choice");

        var decision = _machine.Decide(plan, command);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(decision.Plan.Branch, Is.EqualTo("feature/explicit-user-choice"));
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Preflighting));
            Assert.That(decision.Plan.RuntimeState.CurrentOperation!.Kind,
                Is.EqualTo(PlanRuntimeOperationKind.Start));
            Assert.That(decision.Effects.Select(effect => effect.Kind),
                Is.EqualTo(new[] { PlanRuntimeEffectKind.RunWorkspacePreflight }));
        });
    }

    [Test]
    public void WorkspacePreflightPassed_MatchingResume_AtomicallyBeginsExecution()
    {
        var plan = BeginResume(MakePlan(PlanLifecycleStatus.Interrupted) with
        {
            IsPaused = true,
            InterruptionData = new PlanInterruptionData(
                "Provider failed", PlanRecoveryState.PendingRecovery, 4),
        });
        var evt = new WorkspacePreflightPassedEvent(
            "command-2", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(1), "abc123");

        var decision = _machine.Decide(plan, evt);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.IsPaused, Is.False);
            Assert.That(decision.Plan.InterruptionData!.RecoveryState, Is.EqualTo(PlanRecoveryState.Recovered));
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Executing));
            Assert.That(decision.Plan.RuntimeState.ObservedWorkspaceHead, Is.EqualTo("abc123"));
        });
    }

    [Test]
    public void WorkspacePreflightPassed_InitialStart_DurablyCapturesExecutionBaseline()
    {
        var approved = MakePlan(PlanLifecycleStatus.Approved) with
        {
            ExecutionBaselineCommit = string.Empty,
        };
        var preflighting = _machine.Decide(approved, new StartPlanCommand(
            "start-command",
            "start-operation",
            approved.PlanId,
            approved.Revision,
            Now)).Plan;

        var decision = _machine.Decide(preflighting, new WorkspacePreflightPassedEvent(
            "preflight-passed",
            "start-operation",
            approved.PlanId,
            approved.Revision,
            Now.AddSeconds(1),
            "baseline123"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(decision.Plan.ExecutionBaselineCommit, Is.EqualTo("baseline123"));
            Assert.That(decision.Plan.Timestamps.StartedAt, Is.EqualTo(Now.AddSeconds(1)));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.BeginExecution));
        });
    }

    [Test]
    public void WorkspacePreflightPassed_AwaitingApproval_RestoresBoundaryWithoutStartingWork()
    {
        var plan = BeginResume(MakePlan(PlanLifecycleStatus.AwaitingApproval) with { IsPaused = true });

        var decision = _machine.Decide(plan, new WorkspacePreflightPassedEvent(
            "command-2", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(1), "abc123"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.AwaitingApproval));
            Assert.That(decision.Plan.IsPaused, Is.False);
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.AwaitingApproval));
            Assert.That(decision.Plan.RuntimeState.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Completed));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.RestoreApprovalSurface));
        });
    }

    [Test]
    public void WorkspacePreflightPassed_AwaitingApprovalWithRunnableAmendment_BeginsExecution()
    {
        var completed = new PlanTask(
            "PLAN-001-001", "Completed step", "Done", [], "high", PlanTaskStatus.Complete);
        var amendment = new PlanTask(
            "PLAN-001-AMD-001", "Approval amendment", "Additional work",
            [completed.TaskId], "high", PlanTaskStatus.Pending,
            AmendmentGateId: "GATE-001");
        var gate = new PlanApprovalGate(
            "GATE-001", "Review completed step", [completed.TaskId], [],
            PlanGateStatus.AwaitingApproval);
        var plan = BeginResume(MakePlan(PlanLifecycleStatus.AwaitingApproval) with
        {
            Tasks = [completed, amendment],
            ApprovalGates = [gate],
            Progress = new PlanProgress(1, 2),
            IsPaused = true,
        });

        var decision = _machine.Decide(plan, new WorkspacePreflightPassedEvent(
            "command-2", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(1), "abc123"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.IsPaused, Is.False);
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Executing));
            Assert.That(decision.Plan.RuntimeState.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Active));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.BeginExecution));
        });
    }

    [Test]
    public void WorkspaceChanged_MatchingResume_RemainsPausedAndPersistsStructuredBlock()
    {
        var plan = BeginResume(MakePlan(PlanLifecycleStatus.Interrupted) with { IsPaused = true });

        var decision = _machine.Decide(plan, new WorkspaceChangedEvent(
            "command-2", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(1),
            "Uncommitted changes", ["Feature.cs"], "feature/plan"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus,
                Is.EqualTo(PlanLifecycleStatus.WaitingForCleanWorktree));
            Assert.That(decision.Plan.IsPaused, Is.True);
            Assert.That(decision.Plan.RuntimeState!.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Blocked));
            Assert.That(decision.Plan.RuntimeState.WorkspaceBlock!.ChangedPaths,
                Is.EqualTo(new[] { "Feature.cs" }));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.PresentWorkspaceBlock));
        });
    }

    [Test]
    public void WorkspacePreflightPassed_SupersededOperation_CannotClearPause()
    {
        var plan = BeginResume(MakePlan(PlanLifecycleStatus.Interrupted) with { IsPaused = true });

        var decision = _machine.Decide(plan, new WorkspacePreflightPassedEvent(
            "command-2", "older-operation", plan.PlanId, plan.Revision, Now.AddSeconds(1), "abc123"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.IsPaused, Is.True);
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(decision.Plan.RuntimeState!.LastSupersededFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Superseded));
            Assert.That(decision.Effects, Is.Empty);
        });
    }

    [Test]
    public void RetryAutomatedReview_CurrentUnexpectedState_PersistsCorrelatedCandidateBeforeEffects()
    {
        var plan = MakeAutomatedReviewFailurePlan() with { IsPaused = true };
        var command = new RetryAutomatedReviewCommand(
            "retry-review-1", "review-operation-1", plan.PlanId, plan.Revision, Now, "PLAN-001-001");

        var decision = _machine.Decide(plan, command);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(decision.Plan.IsPaused, Is.True);
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Preflighting));
            Assert.That(decision.Plan.RuntimeState.CurrentOperation!.Kind,
                Is.EqualTo(PlanRuntimeOperationKind.RetryAutomatedReview));
            Assert.That(decision.Plan.RuntimeState.Verification!.TaskId, Is.EqualTo("PLAN-001-001"));
            Assert.That(decision.Plan.RuntimeState.Verification.Status,
                Is.EqualTo(PlanRuntimeVerificationStatus.Preparing));
            Assert.That(decision.Plan.RuntimeState.Recovery!.AutomatedReviewAttempts,
                Is.EqualTo(1));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate));
        });
    }

    [TestCase(PlanTaskStatus.VerificationPending)]
    [TestCase(PlanTaskStatus.Verifying)]
    public void RetryAutomatedReview_InterruptedReviewBoundary_ResumesThroughStateMachine(
        string taskStatus)
    {
        var source = MakeAutomatedReviewFailurePlan();
        var plan = source with
        {
            Tasks = source.Tasks.Select(task => task with
            {
                Status = taskStatus,
                VerificationHistory = [],
            }).ToArray(),
            InterruptionData = source.InterruptionData! with
            {
                AttentionCategory = PlanAttentionCategory.AutomatedReviewIncomplete,
                AttentionSummary = "Independent verification was interrupted.",
            },
        };

        var decision = _machine.Decide(plan, new RetryAutomatedReviewCommand(
            "resume-review-1",
            "review-operation-1",
            plan.PlanId,
            plan.Revision,
            Now,
            "PLAN-001-001"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(decision.Plan.RuntimeState!.Verification!.Status,
                Is.EqualTo(PlanRuntimeVerificationStatus.Preparing));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate));
        });
    }

    [Test]
    public void AutomatedReviewCandidatePrepared_MatchingOperation_AtomicallyStartsReview()
    {
        var plan = _machine.Decide(
            MakeAutomatedReviewFailurePlan() with { IsPaused = true },
            new RetryAutomatedReviewCommand(
                "retry-review-1", "review-operation-1", "PLAN-001", "revision-1", Now, "PLAN-001-001"))
            .Plan;
        var evt = new AutomatedReviewCandidatePreparedEvent(
            "candidate-ready-1",
            "review-operation-1",
            plan.PlanId,
            plan.Revision,
            Now.AddSeconds(1),
            "PLAN-001-001",
            "abcdef1234567890",
            "1234567abcdef0",
            "{}",
            ["Feature.cs"],
            Now.AddMinutes(-5));

        var decision = _machine.Decide(plan, evt);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.IsPaused, Is.False);
            Assert.That(decision.Plan.InterruptionData!.RecoveryState, Is.EqualTo(PlanRecoveryState.Recovered));
            Assert.That(decision.Plan.RuntimeState!.Verification!.Status,
                Is.EqualTo(PlanRuntimeVerificationStatus.Running));
            Assert.That(decision.Plan.RuntimeState.Verification.BaselineCommit,
                Is.EqualTo("1234567abcdef0"));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.BeginAutomatedReview));
        });
    }

    [Test]
    public void RetryAutomatedReview_ReviewAlreadyInProgress_IsIdempotent()
    {
        var preparing = _machine.Decide(
            MakeAutomatedReviewFailurePlan(),
            new RetryAutomatedReviewCommand(
                "retry-review-1", "review-operation-1", "PLAN-001", "revision-1", Now,
                "PLAN-001-001")).Plan;

        var duplicateIntent = _machine.Decide(preparing, new RetryAutomatedReviewCommand(
            "retry-review-2", "review-operation-2", preparing.PlanId, preparing.Revision,
            Now.AddSeconds(1), "PLAN-001-001"));

        Assert.Multiple(() =>
        {
            Assert.That(duplicateIntent.Applied, Is.True);
            Assert.That(duplicateIntent.Effects, Is.Empty);
            Assert.That(duplicateIntent.Plan.RuntimeState!.CurrentOperation!.OperationId,
                Is.EqualTo("review-operation-1"));
            Assert.That(duplicateIntent.Plan.RuntimeState.Recovery!.AutomatedReviewAttempts,
                Is.EqualTo(1));
            Assert.That(duplicateIntent.Plan.RuntimeState.LastSupersededFailure!.Message,
                Does.Contain("already in progress"));
        });
    }

    [Test]
    public void AcceptedReview_MissingAutomatedTestProof_RecoversRequirementScopedEvidence()
    {
        var plan = MakeAcceptedReviewPlan();

        var recovered = PlanRuntimeVerificationPolicy.TryRecoverAcceptedAutomatedTestProof(
            plan,
            "PLAN-001-001",
            "abcdef1234567890",
            out var evidence,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(recovered, Is.True, error);
            Assert.That(evidence, Has.Count.EqualTo(1));
            Assert.That(evidence[0].RequirementId, Is.EqualTo("focused-tests"));
            Assert.That(evidence[0].ProofType, Is.EqualTo("automated-test"));
            Assert.That(evidence[0].Summary, Does.Contain("Independent automated review accepted candidate"));
            Assert.That(evidence[0].Summary, Does.Contain("Focused tests passed."));
        });
    }

    [Test]
    public void AcceptedReview_MissingNonTestProof_DoesNotInventEvidence()
    {
        var plan = MakeAcceptedReviewPlan();
        var task = plan.Tasks.Single() with
        {
            ProofRequirements =
            [
                new PlanTaskProofRequirement(
                    "manual-assessment", "ai-assessed", "Assess the implementation."),
            ],
        };
        plan = plan with { Tasks = [task] };

        var recovered = PlanRuntimeVerificationPolicy.TryRecoverAcceptedAutomatedTestProof(
            plan,
            task.TaskId,
            "abcdef1234567890",
            out var evidence,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(recovered, Is.False);
            Assert.That(evidence, Is.Empty);
            Assert.That(error, Does.Contain("non-test proof"));
        });
    }

    [Test]
    public void RetryAutomatedReview_OrdinaryHumanReview_IsRejectedWithoutMutation()
    {
        var plan = MakePlan(PlanLifecycleStatus.Interrupted) with
        {
            Tasks =
            [
                new PlanTask(
                    "PLAN-001-001", "Step", "Work", [], "high", PlanTaskStatus.HumanReviewRequired,
                    Handoff: new PlanTaskHandoff(
                        "abcdef1", "Candidate", [],
                        new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                        Now)),
            ],
        };

        var decision = _machine.Decide(plan, new RetryAutomatedReviewCommand(
            "retry-review-1", "review-operation-1", plan.PlanId, plan.Revision, Now, "PLAN-001-001"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.False);
            Assert.That(decision.Plan, Is.SameAs(plan));
            Assert.That(decision.RejectionReason, Does.Contain("reason other than"));
            Assert.That(decision.Effects, Is.Empty);
        });
    }

    [Test]
    public void CompleteAcceptedReview_RestartCheckpoint_DoesNotRunVerificationAgain()
    {
        var plan = MakeAcceptedReviewPlan();
        var decision = _machine.Decide(plan, new CompleteAcceptedReviewCommand(
            "complete-review-1", "completion-operation-1", plan.PlanId, plan.Revision, Now,
            "PLAN-001-001"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(decision.Plan.RuntimeState!.Verification!.Status,
                Is.EqualTo(PlanRuntimeVerificationStatus.PreparingCompletion));
            Assert.That(decision.Effects.Select(effect => effect.Kind),
                Is.EqualTo(new[] { PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate }));
            Assert.That(decision.Effects.Any(effect =>
                effect.Kind == PlanRuntimeEffectKind.BeginAutomatedReview), Is.False);
        });
    }

    [Test]
    public void CompleteAcceptedReview_FailedPriorAttempt_SupersedesOnlyItsTerminalDiagnostic()
    {
        var plan = MakeAcceptedReviewPlan();
        const string failedOperationId = "failed-completion-operation";
        var terminalDiagnostic = new PlanRuntimeEffect(
            PlanRuntimeEffectKind.PublishTerminalDiagnostics,
            failedOperationId,
            EffectId: "terminal-diagnostic-1");
        plan = plan with
        {
            RuntimeState = PlanRuntimeState.FromLegacy(plan) with
            {
                Phase = PlanRuntimePhase.Interrupted,
                CurrentOperation = new PlanRuntimeOperation(
                    failedOperationId,
                    PlanRuntimeOperationKind.CompleteAcceptedReview,
                    PlanRuntimeOperationStatus.Failed,
                    Now.AddMinutes(-1),
                    "PLAN-001-001",
                    Now.AddSeconds(-1)),
                CurrentFailure = new PlanRuntimeFailure(
                    failedOperationId,
                    string.Empty,
                    PlanRuntimeFailureDisposition.Terminal,
                    "The prior completion port was unavailable.",
                    Now.AddSeconds(-1)),
                Verification = new PlanRuntimeVerificationState(
                    failedOperationId,
                    "PLAN-001-001",
                    plan.Revision,
                    PlanRuntimeVerificationStatus.Failed,
                    "abcdef1234567890",
                    1),
                PendingEffects = [terminalDiagnostic],
            },
        };
        var command = new CompleteAcceptedReviewCommand(
            "complete-review-2", "completion-operation-2", plan.PlanId, plan.Revision, Now,
            "PLAN-001-001");

        var canSupersede = PlanStateMachine.CanSupersedePendingEffects(plan, command);
        var decision = _machine.Decide(plan, command);

        Assert.Multiple(() =>
        {
            Assert.That(canSupersede, Is.True);
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(decision.Plan.RuntimeState!.PendingEffects,
                Has.None.Matches<PlanRuntimeEffect>(effect =>
                    effect.Kind == PlanRuntimeEffectKind.PublishTerminalDiagnostics));
            Assert.That(decision.Plan.RuntimeState.LastSupersededFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Superseded));
            Assert.That(decision.Plan.RuntimeState.CurrentFailure, Is.Null);
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate));
        });
    }

    [Test]
    public void CompleteAcceptedReview_CorrelatedCandidate_CommitsStepIdempotently()
    {
        var plan = _machine.Decide(
            MakeAcceptedReviewPlan(),
            new CompleteAcceptedReviewCommand(
                "complete-review-1", "completion-operation-1", "PLAN-001", "revision-1", Now,
                "PLAN-001-001"))
            .Plan;
        var candidate = MakeAcceptedCandidate();
        var prepared = _machine.Decide(plan, new AcceptedReviewCandidatePreparedEvent(
            "candidate-ready-1",
            "completion-operation-1",
            plan.PlanId,
            plan.Revision,
            Now.AddSeconds(1),
            "PLAN-001-001",
            "abcdef1234567890",
            "1234567abcdef0",
            JsonSerializer.Serialize(candidate),
            ["Feature.cs"],
            Now.AddMinutes(-5)));
        var completed = _machine.Decide(prepared.Plan, new AcceptedReviewStepPreparedEvent(
            "step-ready-1",
            "completion-operation-1",
            plan.PlanId,
            plan.Revision,
            Now.AddSeconds(2),
            "PLAN-001-001",
            JsonSerializer.Serialize(candidate),
            DecomposeGroupExecutionState.Complete,
            null));

        Assert.Multiple(() =>
        {
            Assert.That(prepared.Plan.Tasks.Single().Handoff!.ProofEvidence?.Single().RequirementId,
                Is.EqualTo("focused-tests"));
            Assert.That(prepared.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.CommitAcceptedReview));
            Assert.That(completed.Plan.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Complete));
            Assert.That(completed.Plan.Tasks.Single().ProofEvidence?.Single().RequirementId,
                Is.EqualTo("focused-tests"));
            Assert.That(completed.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Completed));
            Assert.That(completed.Plan.RuntimeState!.Verification!.Status,
                Is.EqualTo(PlanRuntimeVerificationStatus.Completed));
            Assert.That(completed.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.ContinueAfterAcceptedStep));
            Assert.That(completed.Effects.Single().Context!.ContinuationKind,
                Is.EqualTo(PlanRuntimeContinuationKind.AcceptedReview));
            Assert.That(completed.Effects.Single().Context!.TaskId,
                Is.EqualTo("PLAN-001-001"));
        });
    }

    [Test]
    public void CompleteAcceptedReview_PostCommitEffectFailure_CannotStopAcceptedPlan()
    {
        var plan = _machine.Decide(
            MakeAcceptedReviewPlan(),
            new CompleteAcceptedReviewCommand(
                "complete-review-1", "completion-operation-1", "PLAN-001", "revision-1", Now,
                "PLAN-001-001"))
            .Plan;
        var candidate = MakeAcceptedCandidate();
        plan = _machine.Decide(plan, new AcceptedReviewCandidatePreparedEvent(
            "candidate-ready-1", "completion-operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(1), "PLAN-001-001", "abcdef1234567890", "1234567abcdef0",
            JsonSerializer.Serialize(candidate), ["Feature.cs"], Now.AddMinutes(-5))).Plan;
        plan = _machine.Decide(plan, new AcceptedReviewStepPreparedEvent(
            "step-ready-1", "completion-operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(2), "PLAN-001-001", JsonSerializer.Serialize(candidate),
            DecomposeGroupExecutionState.Complete, null)).Plan;

        var failed = _machine.Decide(plan, new PlanRuntimeEffectFailedEvent(
            "post-commit-failure-1", "completion-operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(3), PlanRuntimeEffectKind.ContinueAfterAcceptedStep,
            "The plan panel could not refresh."));

        Assert.Multiple(() =>
        {
            Assert.That(failed.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Completed));
            Assert.That(failed.Plan.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Complete));
            Assert.That(failed.Plan.RuntimeState!.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Completed));
            Assert.That(failed.Plan.RuntimeState.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Recovered));
            Assert.That(failed.Effects, Is.Empty);
        });
    }

    [Test]
    public void ProviderFailure_FirstCurrentFailure_IsRetryingAndDoesNotStopPlan()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));

        var decision = _machine.Decide(plan, Failure(plan, "failure-1", "send-1"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Recovering));
            Assert.That(decision.Plan.RuntimeState.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Retrying));
            Assert.That(decision.Effects.Select(effect => effect.Kind),
                Is.EqualTo(new[] { PlanRuntimeEffectKind.RetryProviderSend }));
        });
    }

    [Test]
    public void ProviderSendSuccess_AfterRetryingFailure_RestoresExecutingPhase()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        plan = _machine.Decide(plan, Failure(plan, "failure-1", "send-1")).Plan;

        var recovered = _machine.Decide(plan, new ProviderSendSucceededEvent(
            "success-1", "operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(4), "send-1"));

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Plan.RuntimeState!.Phase,
                Is.EqualTo(PlanRuntimePhase.Executing));
            Assert.That(recovered.Plan.RuntimeState.CurrentSend!.Status,
                Is.EqualTo(PlanRuntimeSendStatus.Succeeded));
            Assert.That(recovered.Plan.RuntimeState.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Recovered));
            Assert.That(PlanAggregateInvariantValidator.Validate(recovered.Plan), Is.Empty);
        });
    }

    [Test]
    public void ProviderFailure_SecondCurrentFailure_StopsBeforePublishingTerminalDiagnostics()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        plan = _machine.Decide(plan, Failure(plan, "failure-1", "send-1")).Plan;
        plan = BeginSend(plan, "send-2", attempt: 2);

        var decision = _machine.Decide(plan, Failure(plan, "failure-2", "send-2"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(decision.Plan.RuntimeState!.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Terminal));
            Assert.That(decision.Effects.Select(effect => effect.Kind), Is.EqualTo(new[]
            {
                PlanRuntimeEffectKind.StopExecution,
                PlanRuntimeEffectKind.PublishTerminalDiagnostics,
            }));
        });
    }

    [Test]
    public void LateFailure_AfterReplacementSendSucceeds_IsSupersededWithoutStoppingPlan()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        plan = _machine.Decide(plan, Failure(plan, "failure-1", "send-1")).Plan;
        plan = BeginSend(plan, "send-2", attempt: 2);
        plan = _machine.Decide(plan, new ProviderSendSucceededEvent(
            "success-2", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(4), "send-2")).Plan;

        var decision = _machine.Decide(plan, new ProviderSendFailedEvent(
            "late-failure", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(5),
            "send-1", "late rejected session"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.RuntimeState!.CurrentSend!.Status,
                Is.EqualTo(PlanRuntimeSendStatus.Succeeded));
            Assert.That(decision.Plan.RuntimeState.LastSupersededFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Superseded));
            Assert.That(decision.Effects, Is.Empty);
        });
    }

    [Test]
    public void DuplicateCommand_IsIdempotent()
    {
        var original = MakePlan(PlanLifecycleStatus.Interrupted);
        var command = new ResumePlanCommand(
            "command-1", "operation-1", original.PlanId, original.Revision, Now);
        var first = _machine.Decide(original, command);

        var duplicate = _machine.Decide(first.Plan, command);

        Assert.Multiple(() =>
        {
            Assert.That(duplicate.Applied, Is.False);
            Assert.That(duplicate.IsDuplicate, Is.True);
            Assert.That(duplicate.Plan.RuntimeState!.Version,
                Is.EqualTo(first.Plan.RuntimeState!.Version));
            Assert.That(duplicate.Effects, Is.Empty);
        });
    }

    [Test]
    public void Pause_DuringPendingSend_RecordsPauseRequestWithoutStoppingQueueOrLifecycle()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        var command = new PausePlanCommand(
            "pause-1", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(2));

        var decision = _machine.Decide(plan, command);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Plan.IsPaused, Is.True);
            Assert.That(decision.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(decision.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.PauseRequested));
            Assert.That(decision.Plan.RuntimeState.Pause!.OperationId, Is.EqualTo("operation-1"));
            Assert.That(decision.Plan.RuntimeState.Pause.Status,
                Is.EqualTo(PlanRuntimePauseStatus.Requested));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.RetractQueuedPlanTurns));
        });
    }

    [Test]
    public void Pause_EffectFailure_DoesNotOverwriteActiveExecutionOperationOrStopPlan()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        var paused = _machine.Decide(plan, new PausePlanCommand(
            "pause-1", "pause-operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(2))).Plan;

        var failed = _machine.Decide(paused, new PlanRuntimeEffectFailedEvent(
            "pause-effect-failed-1", "pause-operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(3), PlanRuntimeEffectKind.RetractQueuedPlanTurns,
            "Queue presentation could not refresh."));

        Assert.Multiple(() =>
        {
            Assert.That(failed.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(failed.Plan.IsPaused, Is.True);
            Assert.That(failed.Plan.RuntimeState!.CurrentOperation!.OperationId,
                Is.EqualTo("operation-1"));
            Assert.That(failed.Plan.RuntimeState.Pause!.Status,
                Is.EqualTo(PlanRuntimePauseStatus.Failed));
            Assert.That(failed.Effects, Is.Empty);
        });
    }

    [Test]
    public void Pause_AppliedWhileSendPending_PreservesExecutionCorrelationUntilBoundary()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        plan = _machine.Decide(plan, new PausePlanCommand(
            "pause-1", "pause-operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(2))).Plan;

        var applied = _machine.Decide(plan, new PlanPauseAppliedEvent(
            "pause-applied-1", "pause-operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(3)));

        Assert.Multiple(() =>
        {
            Assert.That(applied.Plan.RuntimeState!.CurrentOperation!.OperationId,
                Is.EqualTo("operation-1"));
            Assert.That(applied.Plan.RuntimeState.CurrentSend!.Status,
                Is.EqualTo(PlanRuntimeSendStatus.Pending));
            Assert.That(applied.Plan.RuntimeState.Phase,
                Is.EqualTo(PlanRuntimePhase.PauseRequested));
            Assert.That(applied.Plan.RuntimeState.Pause!.Status,
                Is.EqualTo(PlanRuntimePauseStatus.Requested));
        });
    }

    [Test]
    public void ProviderSendSuccess_OnPausedInterruptedPlan_PreservesInterruptionBoundary()
    {
        var executing = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        var interrupted = executing with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            IsPaused = true,
            InterruptionData = new PlanInterruptionData(
                "Execution stopped.", PlanRecoveryState.PendingRecovery, 1,
                InterruptedTaskId: "PLAN-001-001"),
            RuntimeState = executing.RuntimeState! with
            {
                Phase = PlanRuntimePhase.Interrupted,
                CurrentOperation = executing.RuntimeState.CurrentOperation! with
                {
                    Status = PlanRuntimeOperationStatus.Failed,
                    CompletedAt = Now.AddSeconds(2),
                },
            },
        };

        var completed = _machine.Decide(interrupted, new ProviderSendSucceededEvent(
            "success-1", "operation-1", interrupted.PlanId, interrupted.Revision,
            Now.AddSeconds(3), "send-1"));

        Assert.Multiple(() =>
        {
            Assert.That(completed.Plan.IsPaused, Is.True);
            Assert.That(completed.Plan.RuntimeState!.Phase,
                Is.EqualTo(PlanRuntimePhase.Interrupted));
            Assert.That(completed.Plan.RuntimeState.CurrentSend!.Status,
                Is.EqualTo(PlanRuntimeSendStatus.Succeeded));
            Assert.That(PlanAggregateInvariantValidator.Validate(completed.Plan), Is.Empty);
        });
    }

    [Test]
    public void AcceptStepAndContinue_PreparedEvidence_AcceptsExactlyOnce()
    {
        var source = MakePlan(PlanLifecycleStatus.Interrupted) with
        {
            InterruptionData = new PlanInterruptionData(
                "Stopped before acceptance", PlanRecoveryState.PendingRecovery, 2,
                InterruptedTaskId: "PLAN-001-001"),
        };
        var candidate = new DecomposeStepResult(
            source.PlanId, "PLAN-001-001", source.Revision, "complete", "abcdef1",
            "Human accepted reviewed work.", [],
            new DecomposeStepVerification("passed", "human review", "Accepted."));
        var command = new AcceptStepAndContinueCommand(
            "accept-1", "accept-operation-1", source.PlanId, source.Revision,
            Now, "PLAN-001-001", JsonSerializer.Serialize(candidate),
            [], ["Feature.cs"], "abcdef1",
            new PlanRuntimeHumanAcceptanceContext("Step 1", true, true));

        var accepted = _machine.Decide(source, command);
        var duplicate = _machine.Decide(accepted.Plan, command);
        var repeatedAction = _machine.Decide(accepted.Plan, new AcceptStepAndContinueCommand(
            "accept-2", "accept-operation-2", source.PlanId, source.Revision,
            Now.AddSeconds(2), "PLAN-001-001", JsonSerializer.Serialize(candidate),
            [], ["Feature.cs"], "abcdef1"));

        Assert.Multiple(() =>
        {
            Assert.That(accepted.Plan.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Complete));
            Assert.That(accepted.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Completed));
            Assert.That(accepted.Plan.RuntimeState!.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Completed));
            Assert.That(accepted.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.ContinueAfterAcceptedStep));
            Assert.That(accepted.Effects.Single().Context,
                Is.EqualTo(new PlanRuntimeEffectContext(
                    TaskId: "PLAN-001-001",
                    ContinuationKind: PlanRuntimeContinuationKind.HumanAcceptance,
                    StepLabel: "Step 1",
                    RangeLabel: "abcdef1",
                    ApprovedAmendment: true,
                    ApprovedHumanReview: true)));
            Assert.That(duplicate.IsDuplicate, Is.True);
            Assert.That(repeatedAction.Applied, Is.False);
            Assert.That(repeatedAction.RejectionReason, Does.Contain("already been accepted"));
        });
    }

    [Test]
    public void AcceptStepAndContinue_ReplacesPriorSendWithAtomicAcceptedState()
    {
        var executing = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        var source = executing with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = new PlanInterruptionData(
                "Stopped", PlanRecoveryState.PendingRecovery, 1,
                InterruptedTaskId: "PLAN-001-001"),
            RuntimeState = executing.RuntimeState! with
            {
                Phase = PlanRuntimePhase.Interrupted,
                CurrentOperation = executing.RuntimeState!.CurrentOperation! with
                {
                    Status = PlanRuntimeOperationStatus.Failed,
                    CompletedAt = Now.AddSeconds(2),
                },
                CurrentSend = executing.RuntimeState.CurrentSend! with
                {
                    Status = PlanRuntimeSendStatus.Succeeded,
                    CompletedAt = Now.AddSeconds(2),
                },
            },
        };
        var candidate = new DecomposeStepResult(
            source.PlanId, "PLAN-001-001", source.Revision, "complete", "abcdef1",
            "Accepted result", [], new DecomposeStepVerification("passed", "review", "Accepted."));

        var accepted = _machine.Decide(source, new AcceptStepAndContinueCommand(
            "accept-1", "accept-operation-1", source.PlanId, source.Revision,
            Now.AddSeconds(3), "PLAN-001-001", JsonSerializer.Serialize(candidate),
            [], ["Feature.cs"], "abcdef1"));

        Assert.Multiple(() =>
        {
            Assert.That(accepted.Plan.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Complete));
            Assert.That(accepted.Plan.RuntimeState!.CurrentOperation!.OperationId,
                Is.EqualTo("accept-operation-1"));
            Assert.That(accepted.Plan.RuntimeState.CurrentOperation.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Completed));
            Assert.That(accepted.Plan.RuntimeState.CurrentSend, Is.Null);
            Assert.That(PlanAggregateInvariantValidator.Validate(accepted.Plan), Is.Empty);
        });
    }

    [Test]
    public void StepResultRejected_UsesEnvelopeBudgetWithoutConsumingProviderRetry()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));

        var rejected = _machine.Decide(plan, new StepResultRejectedEvent(
            "reject-1", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(2),
            "send-1", "PLAN-001-001", PlanRuntimeRepairKind.StepResultEnvelope,
            "Missing result envelope."));

        Assert.Multiple(() =>
        {
            Assert.That(rejected.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(rejected.Plan.RuntimeState!.Recovery!.ResultEnvelopeRepairRequests,
                Is.EqualTo(1));
            Assert.That(rejected.Plan.RuntimeState.Recovery.ProviderSendFailures, Is.Zero);
            Assert.That(rejected.Plan.RuntimeState.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Retrying));
            Assert.That(rejected.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.RequestResultRepair));
            Assert.That(rejected.Effects.Single().Context,
                Is.EqualTo(new PlanRuntimeEffectContext(
                    TaskId: "PLAN-001-001",
                    RepairKind: PlanRuntimeRepairKind.StepResultEnvelope,
                    Message: "Missing result envelope.")));
        });
    }

    [Test]
    public void StepResultRejected_HistoricalRecoveryProvenanceCannotVetoCurrentRuntimeAttempt()
    {
        var historicalEntries = Enumerable.Range(1, 3)
            .Select(index => new ProofProvenanceEntry(
                "PLAN-001-001",
                "Automated test evidence",
                "Automated",
                Summary: $"Historical repair {index}",
                RecoveryKind: "envelope-repair",
                RecordedAt: Now.AddDays(-index)))
            .ToArray();
        var source = MakePlan(PlanLifecycleStatus.Executing);
        var task = source.Tasks.Single() with
        {
            ProvenanceChain = new ProofProvenanceChain(historicalEntries),
        };
        var plan = BeginSend(source with { Tasks = [task] });

        var rejected = _machine.Decide(plan, new StepResultRejectedEvent(
            "reject-current-attempt", "operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(2), "send-1", task.TaskId,
            PlanRuntimeRepairKind.StepResultEnvelope, "Missing result envelope."));

        Assert.Multiple(() =>
        {
            Assert.That(rejected.Plan.RuntimeState!.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Retrying));
            Assert.That(rejected.Plan.RuntimeState.Recovery!.ResultEnvelopeRepairRequests,
                Is.EqualTo(1));
            Assert.That(rejected.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.RequestResultRepair));
            Assert.That(rejected.Plan.Tasks.Single().ProvenanceChain!.Entries,
                Has.Count.EqualTo(3));
        });
    }

    [Test]
    public void VerificationEnvelopeRepair_ExhaustionSearchesCompletedOutputsBeforeStopping()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        plan = _machine.Decide(plan, new StepResultRejectedEvent(
            "reject-1", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(2),
            "send-1", "PLAN-001-001", PlanRuntimeRepairKind.VerificationEnvelope,
            "Malformed verification result.")).Plan;

        var exhausted = _machine.Decide(plan, new StepResultRejectedEvent(
            "reject-2", "operation-1", plan.PlanId, plan.Revision, Now.AddSeconds(3),
            "send-1", "PLAN-001-001", PlanRuntimeRepairKind.VerificationEnvelope,
            "Verification repair returned no result."));

        Assert.Multiple(() =>
        {
            Assert.That(exhausted.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(exhausted.Plan.RuntimeState!.Recovery!.VerificationEnvelopeRepairRequests,
                Is.EqualTo(2));
            Assert.That(exhausted.Plan.RuntimeState.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Terminal));
            Assert.That(exhausted.Plan.RuntimeState.Phase,
                Is.EqualTo(PlanRuntimePhase.Recovering));
            Assert.That(exhausted.Plan.RuntimeState.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Active));
            Assert.That(exhausted.Plan.RuntimeState.CurrentSend, Is.Null);
            Assert.That(exhausted.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.RecoverCompletedAutomatedReview));
            Assert.That(exhausted.Effects.Single().Context!.RepairKind,
                Is.EqualTo(PlanRuntimeRepairKind.VerificationEnvelope));
            Assert.That(exhausted.Effects.Single().Context!.TaskId,
                Is.EqualTo("PLAN-001-001"));
        });
    }

    [Test]
    public void ImplementationEnvelopeExhaustion_DoesNotInventReviewAttentionMetadata()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            plan = _machine.Decide(plan, new StepResultRejectedEvent(
                $"reject-implementation-{attempt}", "operation-1", plan.PlanId, plan.Revision,
                Now.AddSeconds(attempt + 1), "send-1", "PLAN-001-001",
                PlanRuntimeRepairKind.StepResultEnvelope,
                "Missing implementation result envelope.")).Plan;
        }

        Assert.Multiple(() =>
        {
            Assert.That(plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(plan.InterruptionData?.Reason,
                Is.EqualTo("Missing implementation result envelope."));
            Assert.That(plan.InterruptionData?.AttentionCategory, Is.Null);
            Assert.That(plan.InterruptionData?.AttentionSummary, Is.Null);
        });
    }

    [Test]
    public void RepairFailed_DoesNotMasqueradeAsProviderSendFailure()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));

        var failed = _machine.Decide(plan, new RepairFailedEvent(
            "repair-failed-1", "operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(2), "send-1", "Repair returned an invalid envelope."));

        Assert.Multiple(() =>
        {
            Assert.That(failed.Plan.RuntimeState!.Recovery!.ResultEnvelopeRepairRequests,
                Is.EqualTo(1));
            Assert.That(failed.Plan.RuntimeState.Recovery.ProviderSendFailures, Is.Zero);
            Assert.That(failed.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.RequestResultRepair));
        });
    }

    [Test]
    public void EmptyVerificationResult_UsesBoundedResultRecoveryWithoutSpendingAFullReviewRetry()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));

        var recovering = _machine.Decide(plan, new StepResultRejectedEvent(
            "empty-review-1", "operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(2), "send-1", "PLAN-001-001",
            PlanRuntimeRepairKind.VerificationNoResult,
            "Automated review returned no response."));

        Assert.Multiple(() =>
        {
            Assert.That(recovering.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(recovering.Plan.RuntimeState!.Recovery!.VerificationResultRecoveryRequests,
                Is.EqualTo(1));
            Assert.That(recovering.Plan.RuntimeState.Recovery.AutomatedReviewAttempts, Is.Zero);
            Assert.That(recovering.Plan.RuntimeState.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Retrying));
            Assert.That(recovering.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.RequestResultRepair));
        });
    }

    [Test]
    public void EmptyVerificationResult_SearchesCompletedOutputsAfterTwoCheapRecoveryRequests()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            plan = _machine.Decide(plan, new StepResultRejectedEvent(
                $"empty-review-{attempt}", "operation-1", plan.PlanId, plan.Revision,
                Now.AddSeconds(attempt + 1), "send-1", "PLAN-001-001",
                PlanRuntimeRepairKind.VerificationNoResult,
                "Automated review returned no response.")).Plan;
        }

        var stopped = _machine.Decide(plan, new StepResultRejectedEvent(
            "empty-review-3", "operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(4), "send-1", "PLAN-001-001",
            PlanRuntimeRepairKind.VerificationNoResult,
            "Automated review returned no response."));

        Assert.Multiple(() =>
        {
            Assert.That(stopped.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(stopped.Plan.RuntimeState!.Recovery!.VerificationResultRecoveryRequests,
                Is.EqualTo(3));
            Assert.That(stopped.Plan.RuntimeState.CurrentFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Terminal));
            Assert.That(stopped.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.RecoverCompletedAutomatedReview));
        });
    }

    [Test]
    public void CompletedAutomatedReviewRecovery_ConfirmedMissThenStopsAndPublishesCard()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            plan = _machine.Decide(plan, new StepResultRejectedEvent(
                $"empty-review-miss-{attempt}", "operation-1", plan.PlanId, plan.Revision,
                Now.AddSeconds(attempt + 1), "send-1", "PLAN-001-001",
                PlanRuntimeRepairKind.VerificationNoResult,
                "Automated review returned no response.")).Plan;
        }

        var missed = _machine.Decide(plan, new CompletedAutomatedReviewRecoveryUnavailableEvent(
            "saved-review-missing", "operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(5), "PLAN-001-001", PlanRuntimeRepairKind.VerificationNoResult,
            "Automated review returned no response."));

        Assert.Multiple(() =>
        {
            Assert.That(missed.Plan.RuntimeState!.Phase,
                Is.EqualTo(PlanRuntimePhase.Interrupted));
            Assert.That(missed.Plan.RuntimeState.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Failed));
            Assert.That(missed.Effects.Select(effect => effect.Kind), Is.EqualTo(new[]
            {
                PlanRuntimeEffectKind.StopExecution,
                PlanRuntimeEffectKind.PublishTerminalDiagnostics,
            }));
            Assert.That(missed.Effects.Last().Context!.RepairKind,
                Is.EqualTo(PlanRuntimeRepairKind.VerificationNoResult));
            Assert.That(missed.Plan.InterruptionData!.AttentionSummary,
                Is.EqualTo(
                    PlanAutomatedReviewInterruptionPolicy.NoDecisionAfterCompletedOutputSearchSummary));
        });
    }

    [Test]
    public void CompletedAutomatedReviewRecovery_LateMissCannotOverwriteRecoveredVerdict()
    {
        var source = MakeAutomatedReviewFailurePlan();
        var result = new PlanTaskVerificationResult(
            source.PlanId,
            "PLAN-001-001",
            source.Revision,
            "abcdef1234567890",
            PlanTaskVerificationVerdict.ReworkRequired,
            "A correction is required.",
            [],
            ["One artifact is missing."],
            "Tests passed.",
            ["Add the missing artifact."]);
        var recovered = _machine.Decide(source, new RecoverAutomatedReviewResultCommand(
            "recover-before-late-miss",
            "operation-1",
            source.PlanId,
            source.Revision,
            Now,
            "PLAN-001-001",
            JsonSerializer.Serialize(result)));

        var lateMiss = _machine.Decide(
            recovered.Plan,
            new CompletedAutomatedReviewRecoveryUnavailableEvent(
                "late-saved-review-missing",
                "operation-1",
                source.PlanId,
                source.Revision,
                Now.AddSeconds(1),
                "PLAN-001-001",
                PlanRuntimeRepairKind.VerificationNoResult,
                "No result was returned."));

        Assert.Multiple(() =>
        {
            Assert.That(lateMiss.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(lateMiss.Plan.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Reworking));
            Assert.That(lateMiss.Plan.RuntimeState!.LastSupersededFailure, Is.Not.Null);
            Assert.That(lateMiss.Effects, Is.Empty);
        });
    }

    [Test]
    public void ExhaustedVerificationRecovery_PreservesSpecificCauseAndCandidateEvidence()
    {
        const string baseline = "1111111111111111111111111111111111111111";
        const string commit = "2222222222222222222222222222222222222222";
        var source = MakePlan(PlanLifecycleStatus.Executing) with
        {
            Tasks =
            [
                MakePlan(PlanLifecycleStatus.Executing).Tasks.Single() with
                {
                    Status = PlanTaskStatus.Verifying,
                    Handoff = new PlanTaskHandoff(
                        commit,
                        "Implemented the candidate.",
                        ["Feature.cs"],
                        new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                        Now,
                        BaselineCommit: baseline,
                        CompletionKind: DecomposeStepCompletionKind.Changed),
                },
            ],
        };
        var plan = BeginSend(source);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            plan = _machine.Decide(plan, new StepResultRejectedEvent(
                $"empty-review-evidence-{attempt}", "operation-1", plan.PlanId, plan.Revision,
                Now.AddSeconds(attempt + 1), "send-1", "PLAN-001-001",
                PlanRuntimeRepairKind.VerificationNoResult,
                "No verification result was returned.")).Plan;
        }

        Assert.Multiple(() =>
        {
            Assert.That(plan.InterruptionData?.AttentionCategory,
                Is.EqualTo(PlanAttentionCategory.AutomatedReviewIncomplete));
            Assert.That(plan.InterruptionData?.AttentionSummary,
                Is.EqualTo(PlanAutomatedReviewInterruptionPolicy.NoDecisionOnRetrySummary));
            Assert.That(plan.InterruptionData?.TaskCommitEvidence?.BaselineCommit, Is.EqualTo(baseline));
            Assert.That(plan.InterruptionData?.TaskCommitEvidence?.Commit, Is.EqualTo(commit));
            Assert.That(plan.InterruptionData?.AffectedPaths, Is.EqualTo(new[] { "Feature.cs" }));
        });
    }

    [Test]
    public void ResultRecovery_CannotResetRetryBudgetByStartingANewOperation()
    {
        var plan = BeginSend(MakePlan(PlanLifecycleStatus.Executing));
        var recovering = _machine.Decide(plan, new StepResultRejectedEvent(
            "empty-review-1", "operation-1", plan.PlanId, plan.Revision,
            Now.AddSeconds(2), "send-1", "PLAN-001-001",
            PlanRuntimeRepairKind.VerificationNoResult,
            "Automated review returned no response.")).Plan;

        var rejected = _machine.Decide(recovering, new ProviderSendStartedEvent(
            "provider-send-started:new-send",
            "operation-2",
            plan.PlanId,
            plan.Revision,
            Now.AddSeconds(3),
            "new-send",
            "PLAN-001-001",
            1));

        Assert.Multiple(() =>
        {
            Assert.That(rejected.Applied, Is.False);
            Assert.That(rejected.RejectionReason, Does.Contain("bounded retry budget"));
            Assert.That(rejected.Plan.RuntimeState!.CurrentOperation!.OperationId,
                Is.EqualTo("operation-1"));
            Assert.That(rejected.Plan.RuntimeState.Recovery!.VerificationResultRecoveryRequests,
                Is.EqualTo(1));
        });
    }

    [Test]
    public void RetryAutomatedReview_RejectsAttemptBeyondDurableMaximum()
    {
        var source = MakeAutomatedReviewFailurePlan() with
        {
            IsPaused = true,
            RuntimeState = PlanRuntimeState.FromLegacy(MakeAutomatedReviewFailurePlan()) with
            {
                Recovery = new PlanRuntimeRecoveryState(
                    AutomatedReviewAttempts: 2,
                    MaxAutomatedReviewAttempts: 2),
            },
        };

        var rejected = _machine.Decide(source, new RetryAutomatedReviewCommand(
            "retry-review-3", "review-operation-3", source.PlanId, source.Revision,
            Now, "PLAN-001-001"));

        Assert.Multiple(() =>
        {
            Assert.That(rejected.Applied, Is.False);
            Assert.That(rejected.RejectionReason, Does.Contain("retry limit reached"));
            Assert.That(rejected.Plan.RuntimeState!.Recovery!.AutomatedReviewAttempts,
                Is.EqualTo(2));
        });
    }

    [Test]
    public void RetryAutomatedReview_AcceptedRevisionRechecksStaleHumanReviewWithFreshBudget()
    {
        var reviewedAt = Now.AddMinutes(-2);
        var source = MakePlan(PlanLifecycleStatus.Interrupted);
        var task = source.Tasks[0] with
        {
            Status = PlanTaskStatus.HumanReviewRequired,
            Handoff = new PlanTaskHandoff(
                "abcdef1", "Candidate", ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                reviewedAt,
                BaselineCommit: "1234567"),
            VerificationHistory =
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "The candidate is supported; the old plan left downstream ownership unclear.",
                    [], [], "Focused tests passed.", [], "abcdef1", reviewedAt,
                    new PlanTaskHumanReviewBrief(
                        "Clarify downstream ownership",
                        "A later task did not own the deferred work.",
                        "The current implementation can be accepted.",
                        PlanTaskHumanReviewRecommendedAction.AcceptStep,
                        "Accept the current step and revise the downstream plan.")),
            ],
        };
        var plan = source with
        {
            Revision = "revision-2",
            RevisionNumber = 2,
            RevisedAt = reviewedAt.AddMinutes(1),
            Tasks = [task],
            RuntimeState = PlanRuntimeState.FromLegacy(source) with
            {
                Recovery = new PlanRuntimeRecoveryState(
                    AutomatedReviewAttempts: 2,
                    MaxAutomatedReviewAttempts: 2),
            },
        };

        var decision = _machine.Decide(plan, new RetryAutomatedReviewCommand(
            "recheck-review", "review-operation-2", plan.PlanId, plan.Revision, Now, task.TaskId));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(decision.Plan.RuntimeState!.Verification!.TaskId, Is.EqualTo(task.TaskId));
            Assert.That(decision.Plan.RuntimeState.Recovery!.AutomatedReviewAttempts, Is.EqualTo(1));
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate));
        });
    }

    [Test]
    public void RetryAutomatedReview_FailedRevisionRecheckStillHonorsBoundedRetryLimit()
    {
        var reviewedAt = Now.AddMinutes(-2);
        var source = MakePlan(PlanLifecycleStatus.Interrupted);
        var task = source.Tasks[0] with
        {
            Status = PlanTaskStatus.HumanReviewRequired,
            Handoff = new PlanTaskHandoff(
                "abcdef1", "Candidate", ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                reviewedAt,
                BaselineCommit: "1234567"),
            VerificationHistory =
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "The old plan left downstream ownership unclear.",
                    [], [], "Focused tests passed.", [], "abcdef1", reviewedAt,
                    new PlanTaskHumanReviewBrief(
                        "Clarify downstream ownership",
                        "A later task did not own the deferred work.",
                        "The current implementation can be accepted.",
                        PlanTaskHumanReviewRecommendedAction.AcceptStep,
                        "Accept the current step and revise the downstream plan.")),
            ],
        };
        var plan = source with
        {
            Revision = "revision-2",
            RevisionNumber = 2,
            RevisedAt = reviewedAt.AddMinutes(1),
            Tasks = [task],
            RuntimeState = PlanRuntimeState.FromLegacy(source) with
            {
                Verification = new PlanRuntimeVerificationState(
                    "prior-recheck", task.TaskId, "revision-2",
                    PlanRuntimeVerificationStatus.Failed, "abcdef1", 0),
                Recovery = new PlanRuntimeRecoveryState(
                    AutomatedReviewAttempts: 2,
                    MaxAutomatedReviewAttempts: 2),
            },
        };

        var decision = _machine.Decide(plan, new RetryAutomatedReviewCommand(
            "recheck-review-3", "review-operation-3", plan.PlanId, plan.Revision, Now, task.TaskId));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.False);
            Assert.That(decision.RejectionReason, Does.Contain("retry limit reached"));
            Assert.That(decision.Plan.RuntimeState!.Recovery!.AutomatedReviewAttempts,
                Is.EqualTo(2));
        });
    }

    [Test]
    public void RetryAutomatedReview_HostPreparationFailedBeforeProviderSend_DoesNotConsumeReviewBudget()
    {
        var source = MakeAutomatedReviewFailurePlan();
        var failedOperation = new PlanRuntimeOperation(
            "failed-preparation",
            PlanRuntimeOperationKind.RetryAutomatedReview,
            PlanRuntimeOperationStatus.Failed,
            Now.AddMinutes(-1),
            "PLAN-001-001",
            Now);
        var plan = source with
        {
            RuntimeState = PlanRuntimeState.FromLegacy(source) with
            {
                CurrentOperation = failedOperation,
                CurrentFailure = new PlanRuntimeFailure(
                    failedOperation.OperationId,
                    string.Empty,
                    PlanRuntimeFailureDisposition.Terminal,
                    "Candidate preparation failed before dispatch.",
                    Now,
                    PlanRuntimeFailureKind.Host),
                Verification = new PlanRuntimeVerificationState(
                    failedOperation.OperationId,
                    "PLAN-001-001",
                    source.Revision,
                    PlanRuntimeVerificationStatus.Failed,
                    "abcdef1234567890",
                    0),
                Recovery = new PlanRuntimeRecoveryState(
                    AutomatedReviewAttempts: 2,
                    MaxAutomatedReviewAttempts: 2),
            },
        };

        var decision = _machine.Decide(plan, new RetryAutomatedReviewCommand(
            "retry-after-host-failure", "new-review-operation", plan.PlanId, plan.Revision,
            Now.AddSeconds(1), "PLAN-001-001"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True, decision.RejectionReason);
            Assert.That(decision.Effects.Single().Kind,
                Is.EqualTo(PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate));
            Assert.That(decision.Plan.RuntimeState!.Recovery!.AutomatedReviewAttempts,
                Is.EqualTo(2));
        });
    }

    [Test]
    public void RecoverAutomatedReviewResult_ExactAcceptedVerdictBypassesFullReviewRetryBudget()
    {
        var priorOperation = new PlanRuntimeOperation(
            "prior-review-operation",
            PlanRuntimeOperationKind.RetryAutomatedReview,
            PlanRuntimeOperationStatus.Failed,
            Now.AddMinutes(-2),
            "PLAN-001-001",
            Now.AddMinutes(-1));
        var source = MakeAutomatedReviewFailurePlan() with
        {
            IsPaused = true,
            RuntimeState = PlanRuntimeState.FromLegacy(MakeAutomatedReviewFailurePlan()) with
            {
                CurrentOperation = priorOperation,
                CurrentSend = new PlanRuntimeSend(
                    "prior-review-send",
                    priorOperation.OperationId,
                    1,
                    PlanRuntimeSendStatus.Succeeded,
                    Now.AddMinutes(-2),
                    Now.AddMinutes(-1)),
                Recovery = new PlanRuntimeRecoveryState(
                    AutomatedReviewAttempts: 2,
                    MaxAutomatedReviewAttempts: 2),
            },
        };
        var result = new PlanTaskVerificationResult(
            source.PlanId,
            "PLAN-001-001",
            source.Revision,
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            "Existing verdict recovered.",
            [],
            [],
            "Tests passed.",
            []);
        var resultText = PlanTaskVerificationResultParser.Marker + "\n" +
                         JsonSerializer.Serialize(result);

        var recovered = _machine.Decide(source, new RecoverAutomatedReviewResultCommand(
            "recover-review-1",
            "recover-operation-1",
            source.PlanId,
            source.Revision,
            Now,
            "PLAN-001-001",
            resultText));

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Applied, Is.True, recovered.RejectionReason);
            Assert.That(recovered.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(recovered.Plan.Tasks.Single().VerificationHistory!.Last().Verdict,
                Is.EqualTo(PlanTaskVerificationVerdict.Accepted));
            Assert.That(recovered.Plan.RuntimeState!.CurrentOperation!.Kind,
                Is.EqualTo(PlanRuntimeOperationKind.CompleteAcceptedReview));
            Assert.That(recovered.Plan.RuntimeState.CurrentOperation.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Pending));
            Assert.That(recovered.Plan.RuntimeState.CurrentSend, Is.Null);
            Assert.That(PlanAggregateInvariantValidator.Validate(recovered.Plan), Is.Empty);
            Assert.That(recovered.Plan.RuntimeState.Recovery!.AutomatedReviewAttempts,
                Is.EqualTo(2));
            Assert.That(recovered.Effects.Select(effect => effect.Kind), Is.EqualTo(new[]
            {
                PlanRuntimeEffectKind.RetractRecoveredVerificationRelay,
                PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate,
            }));
        });
    }

    [Test]
    public void RecoverAutomatedReviewResult_ExactReworkVerdictStartsOneBoundedRework()
    {
        var source = MakeAutomatedReviewFailurePlan() with
        {
            Tasks = MakeAutomatedReviewFailurePlan().Tasks.Select(task =>
                task.TaskId == "PLAN-001-001"
                    ? task with { Status = PlanTaskStatus.Verifying }
                    : task).ToArray(),
        };
        var result = new PlanTaskVerificationResult(
            source.PlanId,
            "PLAN-001-001",
            source.Revision,
            "abcdef1234567890",
            PlanTaskVerificationVerdict.ReworkRequired,
            "One bounded artifact is missing.",
            [],
            ["Approval procedure was not delivered."],
            "Tests passed.",
            ["Deliver the approval procedure."]);

        var recovered = _machine.Decide(source, new RecoverAutomatedReviewResultCommand(
            "recover-review-rework",
            "recover-operation-rework",
            source.PlanId,
            source.Revision,
            Now,
            "PLAN-001-001",
            JsonSerializer.Serialize(result)));

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Applied, Is.True, recovered.RejectionReason);
            Assert.That(recovered.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(recovered.Plan.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Reworking));
            Assert.That(recovered.Plan.Tasks.Single().VerificationHistory!.Last().Verdict,
                Is.EqualTo(PlanTaskVerificationVerdict.ReworkRequired));
            Assert.That(recovered.Plan.InterruptionData, Is.Null);
            Assert.That(recovered.Plan.RuntimeState!.CurrentSend, Is.Null);
            Assert.That(PlanAggregateInvariantValidator.Validate(recovered.Plan), Is.Empty);
            Assert.That(recovered.Effects.Select(effect => effect.Kind), Is.EqualTo(new[]
            {
                PlanRuntimeEffectKind.RetractRecoveredVerificationRelay,
                PlanRuntimeEffectKind.BeginRecoveredVerificationRework,
            }));
        });
    }

    [Test]
    public void RecoverAutomatedReviewResult_ActionableReworkWithUnclearApprovalEvidenceStartsRework()
    {
        var source = MakeAutomatedReviewFailurePlan() with
        {
            Tasks = MakeAutomatedReviewFailurePlan().Tasks.Select(task =>
                task.TaskId == "PLAN-001-001"
                    ? task with { Status = PlanTaskStatus.Verifying }
                    : task).ToArray(),
        };
        var result = new PlanTaskVerificationResult(
            source.PlanId,
            "PLAN-001-001",
            source.Revision,
            "abcdef1234567890",
            PlanTaskVerificationVerdict.ReworkRequired,
            "Production navigation is disconnected; rendered appearance still requires observation.",
            [
                new PlanTaskVerificationFinding(
                    "Normal navigation activates the coordinator.",
                    "missing",
                    "Selection bypasses coordinator activation."),
                new PlanTaskVerificationFinding(
                    "Rendered appearance is correct.",
                    "unclear",
                    "A human observation is still required."),
            ],
            ["Normal navigation bypasses coordinator activation."],
            "Tests do not exercise the production entry point.",
            ["Connect normal navigation to coordinator activation."]);

        var recovered = _machine.Decide(source, new RecoverAutomatedReviewResultCommand(
            "recover-review-mixed-evidence",
            "recover-operation-mixed-evidence",
            source.PlanId,
            source.Revision,
            Now,
            "PLAN-001-001",
            JsonSerializer.Serialize(result)));

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Applied, Is.True, recovered.RejectionReason);
            Assert.That(recovered.Plan.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Reworking));
            Assert.That(recovered.Plan.Tasks.Single().VerificationHistory!.Last().ClaimFindings
                .Select(finding => finding.Disposition), Is.EqualTo(new[] { "missing", "unclear" }));
            Assert.That(recovered.Effects.Select(effect => effect.Kind), Is.EqualTo(new[]
            {
                PlanRuntimeEffectKind.RetractRecoveredVerificationRelay,
                PlanRuntimeEffectKind.BeginRecoveredVerificationRework,
            }));
        });
    }

    [Test]
    public void VerificationResultReceived_AtomicallyPersistsVerdictAndCompletesCorrelatedOperation()
    {
        var source = BeginSend(MakeAutomatedReviewFailurePlan());
        var result = new PlanTaskVerificationResult(
            source.PlanId,
            "PLAN-001-001",
            source.Revision,
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            "Accepted by independent verification.",
            [],
            [],
            "Tests passed.",
            []);

        var received = _machine.Decide(source, new VerificationResultReceivedEvent(
            "verification-received-1",
            "operation-1",
            source.PlanId,
            source.Revision,
            Now.AddSeconds(2),
            "send-1",
            "PLAN-001-001",
            JsonSerializer.Serialize(result),
            ReviewerAgentHandle: "fact-checker",
            ReviewerDisplayName: "Verity Cross",
            ReviewerIdentityVerified: true));

        Assert.Multiple(() =>
        {
            Assert.That(received.Applied, Is.True, received.RejectionReason);
            Assert.That(received.Plan.Tasks.Single().VerificationHistory!.Last().Verdict,
                Is.EqualTo(PlanTaskVerificationVerdict.Accepted));
            Assert.That(received.Plan.Tasks.Single().VerificationHistory!.Last().ReviewerAgentHandle,
                Is.EqualTo("fact-checker"));
            Assert.That(received.Plan.Tasks.Single().VerificationHistory!.Last().ReviewerDisplayName,
                Is.EqualTo("Verity Cross"));
            Assert.That(received.Plan.Tasks.Single().VerificationHistory!.Last().ReviewerIdentityVerified,
                Is.True);
            Assert.That(received.Plan.RuntimeState!.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Completed));
            Assert.That(received.Plan.RuntimeState.Recovery!.VerificationResultRecoveryRequests,
                Is.Zero);
        });
    }

    [Test]
    public void VerificationResultReceived_GuardsCandidateIdentityWithoutMutatingHistory()
    {
        var source = BeginSend(MakeAutomatedReviewFailurePlan());
        var initialHistoryCount = source.Tasks.Single().VerificationHistory?.Count ?? 0;
        var staleResult = new PlanTaskVerificationResult(
            source.PlanId,
            "PLAN-001-001",
            source.Revision,
            "1111111111111111",
            PlanTaskVerificationVerdict.Accepted,
            "Accepted an earlier candidate.",
            [],
            [],
            "Earlier checks passed.",
            []);

        var stale = _machine.Decide(source, new VerificationResultReceivedEvent(
            "verification-stale-candidate",
            "operation-1",
            source.PlanId,
            source.Revision,
            Now.AddSeconds(2),
            "send-1",
            "PLAN-001-001",
            JsonSerializer.Serialize(staleResult)));

        var currentResult = staleResult with
        {
            EvaluatedCommit = "abcdef1234567890",
            Summary = "Accepted the current candidate.",
            TestAssessment = "Current-candidate checks passed.",
        };
        var recovered = _machine.Decide(stale.Plan, new VerificationResultReceivedEvent(
            "verification-current-candidate",
            "operation-1",
            source.PlanId,
            source.Revision,
            Now.AddSeconds(3),
            "send-1",
            "PLAN-001-001",
            JsonSerializer.Serialize(currentResult)));

        Assert.Multiple(() =>
        {
            Assert.That(stale.Applied, Is.False);
            Assert.That(stale.RejectionReason, Does.Contain("candidate commit"));
            Assert.That(stale.Plan.Tasks.Single().VerificationHistory, Has.Count.EqualTo(initialHistoryCount));
            Assert.That(recovered.Applied, Is.True, recovered.RejectionReason);
            Assert.That(recovered.Plan.Tasks.Single().VerificationHistory,
                Has.Count.EqualTo(initialHistoryCount + 1));
            Assert.That(recovered.Plan.Tasks.Single().VerificationHistory!.Last().EvaluatedCommit,
                Is.EqualTo("abcdef1234567890"));
            Assert.That(recovered.Plan.Tasks.Single().VerificationHistory!.Last().Summary,
                Is.EqualTo("Accepted the current candidate."));
            Assert.That(recovered.Plan.RuntimeState!.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Completed));
        });
    }

    [Test]
    public void VerificationResultReceived_ActionableReworkWithUnclearEvidenceDoesNotEnterRepairOrStop()
    {
        var activeReview = MakeAutomatedReviewFailurePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            InterruptionData = null,
        };
        var source = BeginSend(activeReview);
        var result = new PlanTaskVerificationResult(
            source.PlanId,
            "PLAN-001-001",
            source.Revision,
            "abcdef1234567890",
            PlanTaskVerificationVerdict.ReworkRequired,
            "Production navigation is disconnected; rendered appearance still requires observation.",
            [
                new PlanTaskVerificationFinding(
                    "Normal navigation activates the coordinator.",
                    "missing",
                    "Selection bypasses coordinator activation."),
                new PlanTaskVerificationFinding(
                    "Rendered appearance is correct.",
                    "unclear",
                    "A human observation is still required."),
            ],
            ["Normal navigation bypasses coordinator activation."],
            "Tests do not exercise the production entry point.",
            ["Connect normal navigation to coordinator activation."]);

        var received = _machine.Decide(source, new VerificationResultReceivedEvent(
            "verification-received-mixed-evidence",
            "operation-1",
            source.PlanId,
            source.Revision,
            Now.AddSeconds(2),
            "send-1",
            "PLAN-001-001",
            JsonSerializer.Serialize(result)));

        Assert.Multiple(() =>
        {
            Assert.That(received.Applied, Is.True, received.RejectionReason);
            Assert.That(received.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(received.Plan.Tasks.Single().Status, Is.EqualTo(PlanTaskStatus.Reworking));
            Assert.That(received.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Executing));
            Assert.That(received.Plan.RuntimeState.CurrentFailure, Is.Null);
            Assert.That(received.Plan.RuntimeState.Recovery!.VerificationEnvelopeRepairRequests, Is.Zero);
            Assert.That(received.Plan.InterruptionData, Is.Null);
            Assert.That(received.Plan.Tasks.Single().VerificationHistory!.Last().AutomaticCorrectionScheduled,
                Is.True);
        });
    }

    [Test]
    public void VerificationResultReceived_AfterTwoCorrectionsUsesDurableHistoryAndRequiresHumanReview()
    {
        var priorReport = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.ReworkRequired,
            "The first review found a bounded defect.",
            [], ["Missing guard"], "Focused tests missed the guard.", ["Add the guard"],
            "abcdef1234567890", Now.AddMinutes(-2),
            AutomaticCorrectionScheduled: true);
        var task = MakeAutomatedReviewFailurePlan().Tasks.Single() with
        {
            Status = PlanTaskStatus.Verifying,
            VerificationHistory =
            [
                priorReport,
                priorReport with
                {
                    Summary = "The second review found another bounded defect.",
                    CompletedAt = Now.AddMinutes(-1),
                },
            ],
        };
        var activeReview = MakeAutomatedReviewFailurePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            InterruptionData = null,
            Tasks = [task],
            Progress = new PlanProgress(0, 1, task.TaskId),
        };
        var source = BeginSend(activeReview);
        var result = new PlanTaskVerificationResult(
            source.PlanId,
            task.TaskId,
            source.Revision,
            "abcdef1234567890",
            PlanTaskVerificationVerdict.ReworkRequired,
            "The corrected candidate still has an integration defect.",
            [],
            ["Normal navigation still bypasses the coordinator."],
            "Focused tests still miss the production entry point.",
            ["Connect normal navigation to coordinator activation."]);

        var received = _machine.Decide(source, new VerificationResultReceivedEvent(
            "verification-received-after-rework",
            "operation-1",
            source.PlanId,
            source.Revision,
            Now.AddSeconds(2),
            "send-1",
            task.TaskId,
            JsonSerializer.Serialize(result)));

        Assert.Multiple(() =>
        {
            Assert.That(received.Applied, Is.True, received.RejectionReason);
            Assert.That(received.Plan.LifecycleStatus,
                Is.EqualTo(PlanLifecycleStatus.AwaitingApproval));
            Assert.That(received.Plan.Tasks.Single().Status,
                Is.EqualTo(PlanTaskStatus.HumanReviewRequired));
            Assert.That(received.Plan.RuntimeState!.Phase,
                Is.EqualTo(PlanRuntimePhase.AwaitingApproval));
            Assert.That(received.Plan.Tasks.Single().VerificationHistory, Has.Count.EqualTo(3));
            Assert.That(received.Plan.Tasks.Single().VerificationHistory!.Last().AutomaticCorrectionScheduled,
                Is.False);
        });
    }

    [Test]
    public void VerificationResultReceived_LateSendCannotOverwriteNewerOperation()
    {
        var source = BeginSend(MakeAutomatedReviewFailurePlan());
        var newer = _machine.Decide(source, new ResumePlanCommand(
            "resume-newer",
            "operation-2",
            source.PlanId,
            source.Revision,
            Now.AddSeconds(2))).Plan;
        var result = new PlanTaskVerificationResult(
            source.PlanId,
            "PLAN-001-001",
            source.Revision,
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            "Late verdict.",
            [],
            [],
            "Tests passed.",
            []);

        var late = _machine.Decide(newer, new VerificationResultReceivedEvent(
            "verification-received-late",
            "operation-1",
            source.PlanId,
            source.Revision,
            Now.AddSeconds(3),
            "send-1",
            "PLAN-001-001",
            JsonSerializer.Serialize(result)));

        Assert.Multiple(() =>
        {
            Assert.That(late.Plan.Tasks.Single().VerificationHistory!.Last().Summary,
                Is.Not.EqualTo("Late verdict."));
            Assert.That(late.Plan.RuntimeState!.CurrentOperation!.OperationId,
                Is.EqualTo("operation-2"));
            Assert.That(late.Plan.RuntimeState.LastSupersededFailure!.Disposition,
                Is.EqualTo(PlanRuntimeFailureDisposition.Superseded));
        });
    }

    private Plan BeginResume(Plan plan) => _machine.Decide(plan, new ResumePlanCommand(
        "command-1", "operation-1", plan.PlanId, plan.Revision, Now)).Plan;

    [Test]
    public void ProviderSendStarted_IsRejectedWhileWorkspacePreflightEffectIsPending()
    {
        var preflighting = BeginResume(MakePlan(PlanLifecycleStatus.Interrupted));

        var decision = _machine.Decide(preflighting, new ProviderSendStartedEvent(
            "send-started-too-early",
            "operation-1",
            preflighting.PlanId,
            preflighting.Revision,
            Now.AddSeconds(1),
            "send-1",
            "PLAN-001-001",
            1));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.False);
            Assert.That(decision.RejectionReason, Does.Contain("readiness check"));
            Assert.That(decision.Plan.RuntimeState!.CurrentSend, Is.Null);
        });
    }

    [Test]
    public void ProviderSendStarted_IsAllowedAfterPreflightEffectCompletes()
    {
        var preflighting = BeginResume(MakePlan(PlanLifecycleStatus.Interrupted));
        var preflightEffect = preflighting.RuntimeState!.PendingEffects!.Single();
        var passed = _machine.Decide(preflighting, new WorkspacePreflightPassedEvent(
            "preflight-passed",
            "operation-1",
            preflighting.PlanId,
            preflighting.Revision,
            Now.AddSeconds(1),
            "abcdef1234567890")).Plan;
        var ready = _machine.Decide(passed, new PlanRuntimeEffectCompletedEvent(
            "preflight-effect-completed",
            "operation-1",
            passed.PlanId,
            passed.Revision,
            Now.AddSeconds(2),
            preflightEffect.EffectId!)).Plan;

        var decision = _machine.Decide(ready, new ProviderSendStartedEvent(
            "send-started",
            "operation-1",
            ready.PlanId,
            ready.Revision,
            Now.AddSeconds(3),
            "send-1",
            "PLAN-001-001",
            1));

        Assert.That(decision.Applied, Is.True);
        Assert.That(decision.Plan.RuntimeState!.CurrentSend!.SendId, Is.EqualTo("send-1"));
    }

    private Plan BeginSend(Plan plan, string sendId = "send-1", int attempt = 1)
    {
        var evt = new ProviderSendStartedEvent(
            $"start-{sendId}",
            "operation-1",
            plan.PlanId,
            plan.Revision,
            Now.AddSeconds(attempt),
            sendId,
            "PLAN-001-001",
            attempt);
        return _machine.Decide(plan, evt).Plan;
    }

    private static ProviderSendFailedEvent Failure(Plan plan, string commandId, string sendId) => new(
        commandId,
        "operation-1",
        plan.PlanId,
        plan.Revision,
        Now.AddSeconds(3),
        sendId,
        "The provider rejected the owned session context.");

    private static Plan MakePlan(string lifecycle) => new(
        "PLAN-001",
        "revision-1",
        PlanSource.DecomposeDecision,
        lifecycle,
        "Plan",
        "feature/plan",
        "Summary",
        [new PlanTask("PLAN-001-001", "Step", "Work", [], "high", PlanTaskStatus.Pending)],
        [],
        new PlanProgress(0, 1),
        new PlanTimestamps(Now));

    private static Plan MakeAutomatedReviewFailurePlan()
    {
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.HumanReviewRequired,
            "Independent verification could not produce a trustworthy structured verdict after one envelope repair.",
            [],
            ["Missing verification result."],
            "Test adequacy could not be independently classified.",
            [],
            "abcdef1234567890",
            Now.AddMinutes(-1));
        var task = new PlanTask(
            "PLAN-001-001",
            "Step",
            "Work",
            [],
            "high",
            PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff(
                "abcdef1234567890",
                "Candidate",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                Now.AddMinutes(-2)),
            VerificationHistory: [report]);
        return MakePlan(PlanLifecycleStatus.Interrupted) with
        {
            Tasks = [task],
            InterruptionData = new PlanInterruptionData(
                "Plan execution stopped before the current task was accepted.",
                PlanRecoveryState.PendingRecovery,
                0,
                InterruptedTaskId: task.TaskId,
                AttentionCategory: PlanAttentionCategory.UnexpectedState,
                AttentionSummary: "Plan execution stopped before the current task was accepted."),
        };
    }

    private static Plan MakeAcceptedReviewPlan()
    {
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.Accepted,
            "Independent verification accepted the candidate.",
            [],
            [],
            "Focused tests passed.",
            [],
            "abcdef1234567890",
            Now.AddMinutes(-1));
        var task = new PlanTask(
            "PLAN-001-001",
            "Step",
            "Work",
            [],
            "high",
            PlanTaskStatus.Executing,
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "focused-tests", "automated-test", "Run focused tests."),
            ],
            Handoff: new PlanTaskHandoff(
                "abcdef1234567890",
                "Candidate",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                Now.AddMinutes(-2)),
            VerificationHistory: [report]);
        return MakePlan(PlanLifecycleStatus.Interrupted) with
        {
            Tasks = [task],
            InterruptionData = new PlanInterruptionData(
                "Accepted result could not be recorded.",
                PlanRecoveryState.PendingRecovery,
                0,
                InterruptedTaskId: task.TaskId),
        };
    }

    private static DecomposeStepResult MakeAcceptedCandidate() => new(
        "PLAN-001",
        "PLAN-001-001",
        "revision-1",
        "complete",
        "abcdef1234567890",
        "Candidate",
        [],
        new DecomposeStepVerification("passed", "dotnet test", "Passed."),
        ProofEvidence:
        [
            new DecomposeStepProofEvidence(
                "focused-tests", "automated-test", "Focused tests passed.", []),
        ],
        CompletionKind: DecomposeStepCompletionKind.Changed);
}

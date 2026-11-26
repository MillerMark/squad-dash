using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanExecutionRecoveryPolicyTests
{
    [Test]
    public void AutomaticContinuation_IsAvailableUntilPersistedLimitIsReached()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PlanExecutionRecoveryPolicy.HasAutomaticContinuationAvailable(0), Is.True);
            Assert.That(PlanExecutionRecoveryPolicy.HasAutomaticContinuationAvailable(2), Is.True);
            Assert.That(PlanExecutionRecoveryPolicy.HasAutomaticContinuationAvailable(3), Is.False);
        });
    }

    private static readonly DecomposedAgentAssignment Assignment =
        new("vesper-knox", "Test verification", false);

    [Test]
    public void AdditionalCoordinatorHelpers_DoNotInvalidateCompletedNamedWork()
    {
        var contaminated = Attempt() with { UnexpectedPrimaryToolCallIds = ["tool-wrong"] };

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanExecutionRecoveryPolicy.Resolve(contaminated, [Assignment], 0, 0),
                Is.EqualTo(PlanExecutionRecoveryAction.RequestRepair));
            Assert.That(
                PlanExecutionRecoveryPolicy.Resolve(contaminated, [Assignment], 0, 1),
                Is.EqualTo(PlanExecutionRecoveryAction.RequestRepair));
        });
    }

    [Test]
    public void OrdinaryEnvelopeRepair_IsBoundedAcrossRounds()
    {
        var clean = Attempt();

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanExecutionRecoveryPolicy.Resolve(clean, [Assignment], 0, 0),
                Is.EqualTo(PlanExecutionRecoveryAction.RequestRepair));
            Assert.That(
                PlanExecutionRecoveryPolicy.Resolve(clean, [Assignment], 1, 0),
                Is.EqualTo(PlanExecutionRecoveryAction.RequestRepair));
            Assert.That(
                PlanExecutionRecoveryPolicy.Resolve(clean, [Assignment], 2, 0),
                Is.EqualTo(PlanExecutionRecoveryAction.RequestRepair));
            Assert.That(
                PlanExecutionRecoveryPolicy.Resolve(clean, [Assignment], 3, 0),
                Is.EqualTo(PlanExecutionRecoveryAction.Block));
        });
    }

    [Test]
    public void PersistedRecoveryCountOverridesStaleWorkspaceCounter()
    {
        var plan = PlanWithRepairCount(
            PlanExecutionRecoveryPolicy.MaxEnvelopeRepairRequestsPerAttempt);

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanExecutionRecoveryPolicy.ResolvePersisted(
                    plan,
                    Attempt(),
                    [Assignment],
                    legacyRepairRequestCount: 0,
                    freshAttemptCount: 0),
                Is.EqualTo(PlanExecutionRecoveryAction.Block));
            Assert.That(
                PlanResultInterruptionPolicy.ResolvePersisted(
                    plan,
                    "The completion record remained invalid.",
                    legacyEnvelopeRepairCount: 0,
                    freshAttemptCount: 0).AttentionCategory,
                Is.EqualTo(PlanAttentionCategory.AutomaticWorkExhausted));
        });
    }

    [Test]
    public void HostEvidenceFailure_DoesNotSpendSchemaRepairBudget()
    {
        Assert.That(
            PlanExecutionRecoveryPolicy.Resolve(
                Attempt(), [Assignment], 0, 0, PlanExecutionFailureKind.HostEvidence),
            Is.EqualTo(PlanExecutionRecoveryAction.Block));
    }

    [Test]
    public void ResultInterruption_DirtyNoOpUsesNeutralReviewStateWithoutClaimingOwnership()
    {
        var decision = PlanResultInterruptionPolicy.Resolve(
            "Verified-no-op Git validation failed: Uncommitted changes.",
            envelopeRepairCount: 0,
            freshAttemptCount: 0,
            dirtyNoOpPaths: ["src/Feature.cs", "tests/FeatureTests.cs"]);

        Assert.Multiple(() =>
        {
            Assert.That(decision.AttentionCategory,
                Is.EqualTo(PlanAttentionCategory.UncommittedChangesNeedReview));
            Assert.That(decision.Reason, Does.Not.Contain("after repair attempt"));
            Assert.That(decision.AttentionSummary, Does.Contain("cannot determine their ownership"));
            Assert.That(decision.AffectedPaths,
                Is.EqualTo(new[] { "src/Feature.cs", "tests/FeatureTests.cs" }));
        });
    }

    [Test]
    public void ResultInterruption_RepositoryTrustFailureTakesPriorityOverDirtyNoOp()
    {
        var decision = PlanResultInterruptionPolicy.Resolve(
            "The active branch no longer matches the plan branch.",
            envelopeRepairCount: 0,
            freshAttemptCount: 0,
            dirtyNoOpPaths: ["src/Feature.cs"],
            repositoryTrustFailure: true);

        Assert.Multiple(() =>
        {
            Assert.That(decision.AttentionCategory,
                Is.EqualTo(PlanAttentionCategory.RepositoryStateNeedsReview));
            Assert.That(decision.AttentionSummary, Does.Contain("trust check failed"));
            Assert.That(decision.AffectedPaths, Is.EqualTo(new[] { "src/Feature.cs" }));
        });
    }

    [Test]
    public void ResultInterruption_ImmediateHostStopDoesNotClaimAutomaticWorkWasExhausted()
    {
        var decision = PlanResultInterruptionPolicy.Resolve(
            "The branch ancestry could not be verified.",
            envelopeRepairCount: 0,
            freshAttemptCount: 0);

        Assert.Multiple(() =>
        {
            Assert.That(decision.AttentionCategory, Is.EqualTo(PlanAttentionCategory.UnexpectedState));
            Assert.That(decision.Reason, Does.Not.Contain("after repair attempt"));
            Assert.That(decision.AttentionSummary, Does.Contain("before spending an automatic correction attempt"));
        });
    }

    [Test]
    public void ResultInterruption_UsesExhaustedCopyOnlyAfterActualRepairLimit()
    {
        var decision = PlanResultInterruptionPolicy.Resolve(
            "The completion record remained invalid.",
            PlanExecutionRecoveryPolicy.MaxEnvelopeRepairRequestsPerAttempt,
            freshAttemptCount: 0);

        Assert.Multiple(() =>
        {
            Assert.That(decision.AttentionCategory,
                Is.EqualTo(PlanAttentionCategory.AutomaticWorkExhausted));
            Assert.That(decision.Reason, Does.Contain("3 completion-record correction attempts"));
        });
    }

    [Test]
    public void NamedAgentChildLaunch_IsAdvisoryNotTerminal()
    {
        var contaminated = Attempt() with
        {
            Assignments = [Attempt().Assignments[0] with { ChildToolCallIds = ["tool-child"] }]
        };

        Assert.That(
            PlanExecutionRecoveryPolicy.HasTerminalEvidenceContamination(contaminated, [Assignment]),
            Is.False);
    }

    [Test]
    public void AllowedChildLaunch_DoesNotContaminateAttempt()
    {
        var allowed = Assignment with { AllowGenericChildren = true };
        var attempt = Attempt() with
        {
            Assignments = [Attempt().Assignments[0] with { ChildToolCallIds = ["tool-child"] }]
        };

        Assert.That(
            PlanExecutionRecoveryPolicy.HasTerminalEvidenceContamination(attempt, [allowed]),
            Is.False);
    }

    [Test]
    public void FailedObservedPrimaryLaunch_StartsOneCleanBoundedAttempt()
    {
        var attempt = Attempt() with
        {
            Assignments = [Attempt().Assignments[0] with
            {
                PrimaryToolCallId = "tool-primary",
                CompletedAt = DateTimeOffset.UtcNow,
                Succeeded = false
            }]
        };

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanExecutionRecoveryPolicy.Resolve(attempt, [Assignment], 0, 0),
                Is.EqualTo(PlanExecutionRecoveryAction.StartFreshAttempt));
            Assert.That(
                PlanExecutionRecoveryPolicy.Resolve(attempt, [Assignment], 0, 1),
                Is.EqualTo(PlanExecutionRecoveryAction.Block));
            Assert.That(PlanExecutionRecoveryPolicy.HasTerminalWorkerFailure(attempt), Is.True);
        });
    }

    [Test]
    public void CompletedPrimaryMissingObservedContext_UsesEnvelopeRepair()
    {
        var evidence = Attempt().Assignments[0] with
        {
            PrimaryToolCallId = "tool-primary",
            CompletedAt = DateTimeOffset.UtcNow,
            Succeeded = true,
            RequiredContextPaths = ["C:\\repo\\history.md"],
            ObservedContextPaths = []
        };
        var attempt = Attempt() with { Assignments = [evidence] };

        Assert.That(
            PlanExecutionRecoveryPolicy.Resolve(attempt, [Assignment], 0, 0),
            Is.EqualTo(PlanExecutionRecoveryAction.RequestRepair));
    }

    [Test]
    public void ArchiveRejectedAttempt_PreservesEvidenceWithoutCopyingItToFreshAttempt()
    {
        var rejected = Attempt() with { UnexpectedPrimaryToolCallIds = ["tool-wrong"] };
        var fresh = Attempt("attempt-fresh");

        var history = PlanExecutionRecoveryPolicy.ArchiveRejectedAttempt([], rejected, fresh);

        Assert.Multiple(() =>
        {
            Assert.That(history, Has.Count.EqualTo(1));
            Assert.That(history[0].AttemptId, Is.EqualTo("attempt-old"));
            Assert.That(history[0].Status, Is.EqualTo("rejected"));
            Assert.That(history[0].UnexpectedPrimaryToolCallIds, Is.EqualTo(new[] { "tool-wrong" }));
            Assert.That(fresh.UnexpectedPrimaryToolCallIds, Is.Null);
        });
    }

    [Test]
    public void ArchiveRejectedAttempt_RejectsSameAttemptId()
    {
        var attempt = Attempt();

        Assert.That(
            () => PlanExecutionRecoveryPolicy.ArchiveRejectedAttempt([], attempt, attempt),
            Throws.ArgumentException);
    }

    [Test]
    public void InterruptedContinuation_ArchivesOldAttemptAndAcceptsFreshPrimaryCompletion()
    {
        var oldLaunch = new BackgroundAgentLaunchInfo(
            ToolCallId: "tool-old",
            TaskName: "delegate_roster_agent",
            Mode: null,
            DisplayName: "Vesper Knox",
            AccentKey: null,
            RoleText: "Test verification",
            Description: null,
            AgentType: null,
            Prompt: null,
            AssignedTaskId: "PLAN-1-007",
            AssignedPlanRevision: "revision-1",
            AssignedAgentHandle: "vesper-knox",
            IsVerifiedRosterAssignment: true,
            AssignedAttemptId: "attempt-old",
            StartedAt: DateTimeOffset.UtcNow);
        var interrupted = Attempt().RecordPrimaryLaunch(oldLaunch);
        var execution = new ActiveLoopExecutionState(
            "loop.md",
            "PLAN-1",
            "PLAN-1",
            "revision-1",
            interrupted,
            RecoveryTaskId: "PLAN-1-007",
            RecoveryAttemptId: interrupted.AttemptId,
            RepairRequestCount: 2,
            TaskBaselineCommit: "abc1234");
        var fresh = Attempt("attempt-fresh");

        var continued = PlanExecutionRecoveryPolicy.ReplaceInterruptedAttempt(execution, fresh);
        var freshLaunch = oldLaunch with
        {
            ToolCallId = "tool-fresh",
            AssignedAttemptId = "attempt-fresh",
        };
        var completed = continued.PlanExecutionAttempt!
            .RecordPrimaryLaunch(freshLaunch)
            .RecordPrimaryCompletion("tool-fresh", DateTimeOffset.UtcNow, succeeded: true);

        Assert.Multiple(() =>
        {
            Assert.That(continued.PlanExecutionAttempt?.AttemptId, Is.EqualTo("attempt-fresh"));
            Assert.That(continued.PreviousPlanExecutionAttempts, Has.Count.EqualTo(1));
            Assert.That(continued.PreviousPlanExecutionAttempts![0].AttemptId, Is.EqualTo("attempt-old"));
            Assert.That(continued.PreviousPlanExecutionAttempts[0].Status, Is.EqualTo("interrupted"));
            Assert.That(continued.PreviousPlanExecutionAttempts[0].Assignments[0].PrimaryToolCallId,
                Is.EqualTo("tool-old"));
            Assert.That(continued.RepairRequestCount, Is.Zero);
            Assert.That(continued.TaskBaselineCommit, Is.EqualTo("abc1234"));
            Assert.That(completed.UnexpectedPrimaryToolCallIds, Is.Null);
            Assert.That(
                PlanAgentAssignmentValidator.Validate(
                    "PLAN-1-007",
                    "revision-1",
                    [Assignment],
                    completed),
                Is.Null);
        });
    }

    [Test]
    public void InterruptedContinuation_RebasesOntoPendingLivePlanRevision()
    {
        var interrupted = Attempt();
        var execution = new ActiveLoopExecutionState(
            "loop.md",
            "PLAN-1",
            "PLAN-1",
            "revision-1",
            interrupted,
            RecoveryTaskId: "PLAN-1-007",
            RecoveryAttemptId: interrupted.AttemptId,
            PendingDecomposeRevision: "revision-2");
        var fresh = Attempt("attempt-fresh") with { Revision = "revision-2" };

        var continued = PlanExecutionRecoveryPolicy.ReplaceInterruptedAttempt(execution, fresh);

        Assert.Multiple(() =>
        {
            Assert.That(continued.DecomposeRevision, Is.EqualTo("revision-2"));
            Assert.That(continued.PendingDecomposeRevision, Is.Null);
            Assert.That(continued.PlanExecutionAttempt?.AttemptId, Is.EqualTo("attempt-fresh"));
            Assert.That(continued.PreviousPlanExecutionAttempts![0].Status, Is.EqualTo("interrupted"));
        });
    }

    private static PlanExecutionAttemptState Attempt(string id = "attempt-old") =>
        new(
            id,
            "PLAN-1",
            "PLAN-1-007",
            "revision-1",
            "C:\\repo",
            DateTimeOffset.UtcNow,
            [new PlanExecutionAssignmentAttempt(
                "vesper-knox",
                "Test verification",
                false,
                "capability",
                "C:\\repo\\.squad\\agents\\vesper-knox\\charter.md",
                "hash",
                [])]);

    private static Plan PlanWithRepairCount(int repairCount)
    {
        var task = new PlanTask(
            "PLAN-1-007", "Task", "Task", [], "high", PlanTaskStatus.Executing);
        var plan = new Plan(
            "PLAN-1",
            "revision-1",
            PlanSource.TasksJson,
            PlanLifecycleStatus.Executing,
            "Plan",
            "feature/plan",
            "Summary",
            [task],
            [],
            new PlanProgress(0, 1, task.TaskId),
            new PlanTimestamps(DateTimeOffset.UtcNow));
        return plan with
        {
            RuntimeState = PlanRuntimeState.FromLegacy(plan) with
            {
                Recovery = new PlanRuntimeRecoveryState(
                    ResultEnvelopeRepairRequests: repairCount),
            },
        };
    }
}

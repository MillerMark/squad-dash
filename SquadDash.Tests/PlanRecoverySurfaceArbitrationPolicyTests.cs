using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRecoverySurfaceArbitrationPolicyTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 11, 5, 18, 0, 0, TimeSpan.Zero);

    [TestCase("I don't want this as a plan revision. Implement it right now.")]
    [TestCase("Do not want a plan revision; do the work directly.")]
    public void ExplicitDirectWorkIntentRetiresRejectedRevision(string prompt)
    {
        Assert.That(
            PlanRecoverySurfaceArbitrationPolicy.HasExplicitDirectWorkIntent(prompt),
            Is.True);
    }

    [TestCase("Please revise the plan.")]
    [TestCase("Resume the plan.")]
    [TestCase("Implement it right now.")]
    public void OtherPlanRequestsDoNotRetireRejectedRevision(string prompt)
    {
        Assert.That(
            PlanRecoverySurfaceArbitrationPolicy.HasExplicitDirectWorkIntent(prompt),
            Is.False);
    }

    [Test]
    public void LaterContinuationSupersedesRejectedRevisionRecovery()
    {
        var rejected = RejectedRecovery(Now);
        var continuation = Continuation(Now.AddMinutes(1));

        Assert.That(
            PlanRecoverySurfaceArbitrationPolicy.ShouldClearRejectedRevision(rejected, continuation),
            Is.True);
        Assert.That(
            PlanRecoverySurfaceArbitrationPolicy.ResolveOwner(
                TestPlan(), false, rejected, continuation),
            Is.EqualTo(PlanRecoverySurfaceOwner.InterruptedPlan));
    }

    [Test]
    public void FailedResumeConsumesContinuationInsteadOfReplayingItAfterRestart()
    {
        var continuation = Continuation(Now);
        var plan = TestPlan() with
        {
            RuntimeState = new PlanRuntimeState(
                4,
                PlanRuntimePhase.Interrupted,
                CurrentOperation: new PlanRuntimeOperation(
                    "resume-1",
                    PlanRuntimeOperationKind.Resume,
                    PlanRuntimeOperationStatus.Failed,
                    Now.AddSeconds(1),
                    "PLAN-001",
                    Now.AddSeconds(2))),
        };

        Assert.That(
            PlanRecoverySurfaceArbitrationPolicy.ShouldClearContinuation(plan, continuation),
            Is.True);
    }

    [Test]
    public void GuidedCorrectionSupersedesContinueWorkingClaim()
    {
        var continuation = Continuation(Now);
        var plan = WithRecoveryCorrection(TestPlan(), Now.AddSeconds(1));

        Assert.That(
            PlanRecoverySurfaceArbitrationPolicy.ShouldClearContinuation(plan, continuation),
            Is.True);
    }

    [Test]
    public void GuidedCorrectionAlsoSupersedesLaterContinueWorkingClaim()
    {
        var continuation = Continuation(Now.AddSeconds(1));
        var plan = WithRecoveryCorrection(TestPlan(), Now);

        Assert.That(
            PlanRecoverySurfaceArbitrationPolicy.ShouldClearContinuation(plan, continuation),
            Is.True);
    }

    [Test]
    public void GuidedCorrectionDoesNotDiscardDifferentContinuationAction()
    {
        var continuation = Continuation(Now) with { Action = "resume-verification" };
        var plan = WithRecoveryCorrection(TestPlan(), Now.AddSeconds(1));

        Assert.That(
            PlanRecoverySurfaceArbitrationPolicy.ShouldClearContinuation(plan, continuation),
            Is.False);
    }

    [Test]
    public void ConflictedRestartSnapshotRepairsToOneInterruptedPlanOwner()
    {
        var rejected = RejectedRecovery(Now);
        var continuation = Continuation(Now.AddMinutes(1));
        var plan = TestPlan() with
        {
            RuntimeState = new PlanRuntimeState(
                4,
                PlanRuntimePhase.Interrupted,
                CurrentOperation: new PlanRuntimeOperation(
                    "resume-1",
                    PlanRuntimeOperationKind.Resume,
                    PlanRuntimeOperationStatus.Failed,
                    Now.AddMinutes(1).AddSeconds(1),
                    "PLAN-001",
                    Now.AddMinutes(22))),
        };

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRecoverySurfaceArbitrationPolicy.ShouldClearRejectedRevision(
                    rejected,
                    continuation),
                Is.True);
            Assert.That(
                PlanRecoverySurfaceArbitrationPolicy.ShouldClearContinuation(plan, continuation),
                Is.True);
            Assert.That(
                PlanRecoverySurfaceArbitrationPolicy.ResolveOwner(
                    plan,
                    false,
                    rejected,
                    continuation),
                Is.EqualTo(PlanRecoverySurfaceOwner.InterruptedPlan));
        });
    }

    [Test]
    public void WaitingLifecycleOwnsSurfaceEvenWhenOlderRevisionRecoveryExists()
    {
        var owner = PlanRecoverySurfaceArbitrationPolicy.ResolveOwner(
            TestPlan() with { LifecycleStatus = PlanLifecycleStatus.WaitingForCleanWorktree },
            hasPendingRevision: false,
            RejectedRecovery(Now),
            continuation: null);

        Assert.That(owner, Is.EqualTo(PlanRecoverySurfaceOwner.WaitingForCleanWorktree));
    }

    [Test]
    public void RequestedWorktreeRecoveryOwnsTransientSurfaceAfterRecoveryClick()
    {
        var owner = PlanRecoverySurfaceArbitrationPolicy.ResolveOwner(
            TestPlan(),
            false,
            RejectedRecovery(Now),
            null,
            true);

        Assert.That(owner, Is.EqualTo(PlanRecoverySurfaceOwner.WaitingForCleanWorktree));
    }

    [Test]
    public void PendingRevisionOwnsSurfaceBeforeEveryRecoveryAlternative()
    {
        var owner = PlanRecoverySurfaceArbitrationPolicy.ResolveOwner(
            TestPlan(),
            hasPendingRevision: true,
            RejectedRecovery(Now),
            Continuation(Now.AddMinutes(-1)));

        Assert.That(owner, Is.EqualTo(PlanRecoverySurfaceOwner.PendingRevision));
    }

    private static PendingPlanContinuationState Continuation(DateTimeOffset recordedAt) =>
        new("PLAN", "revision", "continue-working", recordedAt, true);

    private static RejectedPlanRevisionRecoveryState RejectedRecovery(DateTimeOffset rejectedAt) =>
        new(
            new PlanRevisionProposalPayload("PLAN", "revision", "Change the plan", null),
            "Rejected",
            2,
            rejectedAt);

    private static Plan WithRecoveryCorrection(Plan plan, DateTimeOffset requestedAt) =>
        plan with
        {
            InterruptionData = plan.InterruptionData! with
            {
                RecoveryCorrection = new PlanRecoveryCorrectionContext("abc123", requestedAt),
            },
        };

    private static Plan TestPlan() => new(
        PlanId: "PLAN",
        Revision: "revision",
        Source: PlanSource.DecomposeDecision,
        LifecycleStatus: PlanLifecycleStatus.Interrupted,
        Title: "Plan",
        Branch: "feature/plan",
        Summary: "Summary",
        Tasks: [],
        ApprovalGates: [],
        Progress: new PlanProgress(0, 1, "PLAN-001"),
        Timestamps: new PlanTimestamps(Now),
        InterruptionData: new PlanInterruptionData(
            "No matching workspace execution envelope was available after restart.",
            PlanRecoveryState.PendingRecovery,
            1,
            InterruptedTaskId: "PLAN-001"));
}

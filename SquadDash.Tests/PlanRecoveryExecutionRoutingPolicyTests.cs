namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRecoveryExecutionRoutingPolicyTests
{
    [TestCase(
        PlanRecoveryPrimaryActionKind.ResumeVerification,
        "resume-verification",
        PlanRecoveryExecutionRoute.ResumeAutomatedReview)]
    [TestCase(
        PlanRecoveryPrimaryActionKind.RetryVerification,
        "continue-working",
        PlanRecoveryExecutionRoute.RetryPlanTask)]
    [TestCase(
        null,
        "resume-verification",
        PlanRecoveryExecutionRoute.ResumeAutomatedReview)]
    [TestCase(
        null,
        "continue-working",
        PlanRecoveryExecutionRoute.RetryPlanTask)]
    public void VerificationSurface_PreservesTheSelectedOperation(
        PlanRecoveryPrimaryActionKind? primaryKind,
        string protocolAction,
        PlanRecoveryExecutionRoute expected)
    {
        var action = new PlanRecoverySurfaceActionPresentation(
            PlanRecoverySurfaceActionKind.ResumeVerification,
            "Verification action",
            "hint",
            protocolAction,
            PrimaryKind: primaryKind);

        Assert.That(
            PlanRecoveryExecutionRoutingPolicy.Resolve(action),
            Is.EqualTo(expected));
    }

    [TestCase("resume-verification", PlanRecoveryExecutionRoute.ResumeAutomatedReview)]
    [TestCase("assess-and-continue", PlanRecoveryExecutionRoute.AssessInterruptedWork)]
    [TestCase("continue-working", PlanRecoveryExecutionRoute.RetryPlanTask)]
    [TestCase("retry-as-written", PlanRecoveryExecutionRoute.RetryPlanTask)]
    [TestCase("request-corrections", PlanRecoveryExecutionRoute.RequestCorrections)]
    [TestCase("replan-failed-task", PlanRecoveryExecutionRoute.RepairPlan)]
    [TestCase("accept-step-complete", PlanRecoveryExecutionRoute.OpenEvidence)]
    public void ProtocolAction_MapsToOneExplicitHostOperation(
        string action,
        PlanRecoveryExecutionRoute expected)
    {
        Assert.That(
            PlanRecoveryExecutionRoutingPolicy.ResolveProtocolAction(action),
            Is.EqualTo(expected));
    }

    [TestCase("accept-step-complete")]
    [TestCase("accept-step-follow-up")]
    [TestCase("resume-verification")]
    [TestCase("continue-working")]
    [TestCase("request-corrections")]
    [TestCase("replan-failed-task")]
    [TestCase("assess-and-continue")]
    [TestCase("retry-as-written")]
    [TestCase("review-completed-work")]
    public void EveryParsedRecoveryAction_HasAnExecutionRoute(string action)
    {
        var response = $$"""
            DECOMPOSE_RECOVERY_JSON:
            {"groupId":"PLAN-1","revision":"revision-1","action":"{{action}}"}
            """;

        Assert.Multiple(() =>
        {
            Assert.That(
                DecomposeRecoveryDecisionParser.TryParse(response, out var decision),
                Is.True);
            Assert.That(
                PlanRecoveryExecutionRoutingPolicy.ResolveProtocolAction(decision!.Action),
                Is.Not.EqualTo(PlanRecoveryExecutionRoute.Unknown));
        });
    }

    [Test]
    public void PrimaryActions_DistinguishReviewResumeFromTaskRetry()
    {
        var resume = new PlanRecoveryPrimaryActionPresentation(
            PlanRecoveryPrimaryActionKind.ResumeVerification,
            "Resume review",
            "hint",
            "resume-verification");
        var retry = new PlanRecoveryPrimaryActionPresentation(
            PlanRecoveryPrimaryActionKind.RetryVerification,
            "Retry verification task",
            "hint",
            "continue-working");

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRecoveryExecutionRoutingPolicy.Resolve(resume),
                Is.EqualTo(PlanRecoveryExecutionRoute.ResumeAutomatedReview));
            Assert.That(
                PlanRecoveryExecutionRoutingPolicy.Resolve(retry),
                Is.EqualTo(PlanRecoveryExecutionRoute.RetryPlanTask));
        });
    }

    [Test]
    public void DirectTaskContinuation_DefersToMatchingGuidedCorrection()
    {
        var plan = TestPlan() with
        {
            InterruptionData = TestPlan().InterruptionData! with
            {
                RecoveryCorrection = new PlanRecoveryCorrectionContext(
                    "abc123",
                    DateTimeOffset.UtcNow),
            },
        };

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRecoveryExecutionRoutingPolicy.ResolveDirectTaskContinuation(
                    plan,
                    "PLAN-001"),
                Is.EqualTo(PlanRecoveryExecutionRoute.RequestCorrections));
            Assert.That(
                PlanRecoveryExecutionRoutingPolicy.ResolveDirectTaskContinuation(
                    plan,
                    "PLAN-002"),
                Is.EqualTo(PlanRecoveryExecutionRoute.RetryPlanTask));
            Assert.That(
                PlanRecoveryExecutionRoutingPolicy.ResolveDirectTaskContinuation(
                    TestPlan(),
                    "PLAN-001"),
                Is.EqualTo(PlanRecoveryExecutionRoute.RetryPlanTask));
        });
    }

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
        Timestamps: new PlanTimestamps(DateTimeOffset.UtcNow),
        InterruptionData: new PlanInterruptionData(
            "Interrupted",
            PlanRecoveryState.PendingRecovery,
            1,
            InterruptedTaskId: "PLAN-001"));
}

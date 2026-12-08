using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class DecomposeRecoveryDispatchPolicyTests
{
    [TestCase("All right, let's go upgrade both of these.")]
    [TestCase("Go ahead.")]
    [TestCase("Keep going with those changes.")]
    [TestCase(null)]
    public void UserPausedPlan_GenericConversationalApproval_DoesNotResume(string? prompt)
    {
        Assert.That(
            DecomposeRecoveryDispatchPolicy.AllowsPausedPlanContinuation(
                planIsPaused: true,
                action: "continue-working",
                userPrompt: prompt,
                hasDurableContinuationClaim: false),
            Is.False);
    }

    [Test]
    public void UserPausedPlan_ConversationalRetryRequiresExplicitResumeIntent()
    {
        Assert.That(
            DecomposeRecoveryDispatchPolicy.AllowsPausedPlanContinuation(
                planIsPaused: true,
                action: "retry-as-written",
                userPrompt: "Go ahead.",
                hasDurableContinuationClaim: false),
            Is.False);
    }

    [TestCase("Resume the plan.")]
    [TestCase("Please unpause it.")]
    [TestCase("Continue plan execution.")]
    [TestCase("Restart this task.")]
    [TestCase("Start the next step.")]
    public void UserPausedPlan_ExplicitExecutionRequest_CanResume(string prompt)
    {
        Assert.That(
            DecomposeRecoveryDispatchPolicy.AllowsPausedPlanContinuation(
                planIsPaused: true,
                action: "continue-working",
                userPrompt: prompt,
                hasDurableContinuationClaim: false),
            Is.True);
    }

    [Test]
    public void DeferredContinuation_DurableClaimCanFinishWithoutOriginalPrompt()
    {
        Assert.That(
            DecomposeRecoveryDispatchPolicy.AllowsPausedPlanContinuation(
                planIsPaused: true,
                action: "continue-working",
                userPrompt: null,
                hasDurableContinuationClaim: true),
            Is.True);
    }

    [TestCase("continue-working")]
    [TestCase("resume-verification")]
    [TestCase("retry-as-written")]
    public void EveryAcceptedContinuationAction_CanBeDurablyReplayed(string action)
    {
        var pending = PendingPlanContinuationState.Normalize(
            new PendingPlanContinuationState(
                " PLAN-1 ",
                " revision-1 ",
                action.ToUpperInvariant(),
                DateTimeOffset.Now,
                ExplicitPausedResumeAuthorized: true));

        Assert.Multiple(() =>
        {
            Assert.That(
                DecomposeRecoveryDispatchPolicy.RequiresDurableContinuationClaim(action),
                Is.True);
            Assert.That(pending, Is.Not.Null);
            Assert.That(pending!.Action, Is.EqualTo(action));
        });
    }

    [Test]
    public void LegacyContinuationWithoutAuthorization_DoesNotBypassPausedPlanGuard()
    {
        var legacy = new PendingPlanContinuationState(
            "PLAN-1",
            "revision-1",
            "continue-working",
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(legacy.ExplicitPausedResumeAuthorized, Is.False);
            Assert.That(
                DecomposeRecoveryDispatchPolicy.AllowsPausedPlanContinuation(
                    planIsPaused: true,
                    action: legacy.Action,
                    userPrompt: null,
                    hasDurableContinuationClaim: legacy.ExplicitPausedResumeAuthorized),
                Is.False);
        });
    }

    [Test]
    public void NonPausedPlan_PreservesExistingRecoveryBehavior()
    {
        Assert.That(
            DecomposeRecoveryDispatchPolicy.AllowsPausedPlanContinuation(
                planIsPaused: false,
                action: "continue-working",
                userPrompt: null,
                hasDurableContinuationClaim: false),
            Is.True);
    }
}

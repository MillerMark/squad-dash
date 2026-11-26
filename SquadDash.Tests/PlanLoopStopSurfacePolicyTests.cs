using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanLoopStopSurfacePolicyTests
{
    [Test]
    public void EveryPlanStopReasonNamesExactlyOneSurfaceOwner()
    {
        foreach (var reason in Enum.GetValues<PlanLoopStopReason>())
        {
            var decision = PlanLoopStopSurfacePolicy.Resolve(reason);
            Assert.Multiple(() =>
            {
                Assert.That(decision.SuppressionReason, Is.Not.Empty, reason.ToString());
                Assert.That(Enum.IsDefined(decision.SurfaceOwner), Is.True, reason.ToString());
            });
        }
    }

    [Test]
    public void OnlyRequestedPauseUsesExplicitStopSuppression()
    {
        var explicitReasons = Enum.GetValues<PlanLoopStopReason>()
            .Where(reason => PlanLoopStopSurfacePolicy.Resolve(reason).IsExplicitUserPause)
            .ToArray();

        Assert.That(explicitReasons, Is.EqualTo(new[] { PlanLoopStopReason.PauseAfterStep }));
    }

    [TestCase(PlanBoundarySurfaceOwner.Approval, PlanLoopStopReason.GateApproval)]
    [TestCase(PlanBoundarySurfaceOwner.Completion, PlanLoopStopReason.Completed)]
    [TestCase(PlanBoundarySurfaceOwner.FailedValidation, PlanLoopStopReason.FailedValidation)]
    [TestCase(PlanBoundarySurfaceOwner.InterruptedPlan,
        PlanLoopStopReason.AuthoritativeRuntimeInterruption)]
    [TestCase(PlanBoundarySurfaceOwner.Recovery, PlanLoopStopReason.Recovery)]
    [TestCase(PlanBoundarySurfaceOwner.HostDiagnostics,
        PlanLoopStopReason.MissingPlanDiagnostics)]
    [TestCase(PlanBoundarySurfaceOwner.ExistingPlanBoundary, PlanLoopStopReason.OwnedBoundary)]
    [TestCase(PlanBoundarySurfaceOwner.Pause, PlanLoopStopReason.PausedPlan)]
    [TestCase(PlanBoundarySurfaceOwner.WorkspaceBlock, PlanLoopStopReason.WorkspaceBlock)]
    public void BoundaryOwnerMapsToMatchingStopReason(
        PlanBoundarySurfaceOwner owner,
        PlanLoopStopReason expected)
    {
        Assert.That(PlanLoopStopSurfacePolicy.ResolveBoundaryReason(owner), Is.EqualTo(expected));
    }
}

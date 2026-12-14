namespace SquadDash;

/// <summary>
/// Chooses whether a displayed pending-plan execution surface must be rebound to another
/// revision before its action can run.
/// </summary>
internal static class PendingDecomposeExecutionRevisionPolicy
{
    internal static PendingDecomposePlan? ResolveRefreshCandidate(
        PendingDecomposePlan displayedPlan,
        PendingDecomposePlan? pendingPlan,
        Plan? durablePlan)
    {
        // A pending definition is the editable, not-yet-executed source of truth. A durable
        // approved plan can legitimately contain its preceding revision while a correction is
        // pending. Consulting both in that state makes consecutive clicks alternate revisions
        // forever instead of executing the pending correction.
        if (pendingPlan is not null)
        {
            return string.Equals(
                    pendingPlan.Revision,
                    displayedPlan.Revision,
                    StringComparison.Ordinal)
                ? null
                : pendingPlan;
        }

        if (durablePlan is null ||
            durablePlan.LifecycleStatus != PlanLifecycleStatus.Approved ||
            string.Equals(
                durablePlan.Revision,
                displayedPlan.Revision,
                StringComparison.Ordinal))
        {
            return null;
        }

        return PendingDecomposePlanAdapter.FromPlan(durablePlan);
    }
}

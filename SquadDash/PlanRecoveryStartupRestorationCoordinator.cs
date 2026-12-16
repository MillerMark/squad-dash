namespace SquadDash;

/// <summary>
/// Restores interrupted-plan presentation only after queue-owned correction state is available.
/// Keeping this ordering explicit prevents startup from briefly exposing a stale direct action.
/// </summary>
internal static class PlanRecoveryStartupRestorationCoordinator
{
    internal static void RestoreAfterQueueHydration(
        Action reconcileCorrectionDraft,
        Action restoreInterruptedPlanSurface)
    {
        ArgumentNullException.ThrowIfNull(reconcileCorrectionDraft);
        ArgumentNullException.ThrowIfNull(restoreInterruptedPlanSurface);

        reconcileCorrectionDraft();
        restoreInterruptedPlanSurface();
    }
}

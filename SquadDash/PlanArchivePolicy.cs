namespace SquadDash;

internal static class PlanArchivePolicy
{
    internal static bool IsAvailable(Plan plan) =>
        plan.LifecycleStatus switch
        {
            PlanLifecycleStatus.Archived => false,
            PlanLifecycleStatus.Executing or PlanLifecycleStatus.AwaitingApproval => IsQuiescentlyPaused(plan),
            _ => true,
        };

    // A user-paused plan keeps its Executing/AwaitingApproval lifecycle; it is archivable only
    // once the pause has fully applied and no provider send is in flight. A stale active
    // operation from the paused boundary is closed by the archive transition itself.
    private static bool IsQuiescentlyPaused(Plan plan) =>
        plan.IsPaused &&
        plan.RuntimeState?.Phase != PlanRuntimePhase.PauseRequested &&
        plan.RuntimeState?.CurrentSend?.Status != PlanRuntimeSendStatus.Pending;

    internal static bool RequiresConfirmation(Plan plan) =>
        plan.LifecycleStatus != PlanLifecycleStatus.Completed;

    internal static bool ConfirmArchive(Plan plan, Func<bool> confirmIncompletePlan) =>
        IsAvailable(plan) && (!RequiresConfirmation(plan) || confirmIncompletePlan());
}

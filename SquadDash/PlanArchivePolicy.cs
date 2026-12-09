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
    // once the pause has fully applied and no runtime operation or provider send is in flight.
    private static bool IsQuiescentlyPaused(Plan plan) =>
        plan.IsPaused &&
        plan.RuntimeState?.Phase != PlanRuntimePhase.PauseRequested &&
        plan.RuntimeState?.CurrentOperation?.Status is not (PlanRuntimeOperationStatus.Pending or
            PlanRuntimeOperationStatus.Active) &&
        plan.RuntimeState?.CurrentSend?.Status != PlanRuntimeSendStatus.Pending;

    internal static bool RequiresConfirmation(Plan plan) =>
        plan.LifecycleStatus != PlanLifecycleStatus.Completed;

    internal static bool ConfirmArchive(Plan plan, Func<bool> confirmIncompletePlan) =>
        IsAvailable(plan) && (!RequiresConfirmation(plan) || confirmIncompletePlan());
}

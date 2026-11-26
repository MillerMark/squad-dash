namespace SquadDash;

internal enum PlanLoopStopReason
{
    FailedValidation,
    AuthoritativeRuntimeInterruption,
    RevisionApproval,
    PauseAfterStep,
    Completed,
    HumanReview,
    Recovery,
    GateApproval,
    OwnedBoundary,
    ProviderWait,
    RecoveryPersistenceFailure,
    PausedPlan,
    MissingPlanDiagnostics,
    WorkspaceBlock,
}

internal enum PlanLoopStopSurfaceOwner
{
    ValidationRecovery,
    InterruptedPlanRecovery,
    RevisionApproval,
    PauseStatus,
    CompletionSummary,
    HumanReview,
    RecoveryCard,
    ApprovalCard,
    ExistingPlanBoundary,
    HostDiagnostics,
    WorkspaceBlock,
}

internal sealed record PlanLoopStopDecision(
    string SuppressionReason,
    PlanLoopStopSurfaceOwner SurfaceOwner,
    bool IsExplicitUserPause = false);

/// <summary>
/// Catalogues every intentional plan-loop stop and the durable or visible surface that owns it.
/// Adding a new stop reason therefore requires naming its owner instead of silently halting the
/// loop from presentation code.
/// </summary>
internal static class PlanLoopStopSurfacePolicy
{
    internal static PlanLoopStopDecision Resolve(PlanLoopStopReason reason) => reason switch
    {
        PlanLoopStopReason.FailedValidation =>
            new("plan-validation-failed", PlanLoopStopSurfaceOwner.ValidationRecovery),
        PlanLoopStopReason.AuthoritativeRuntimeInterruption =>
            new("authoritative-plan-runtime-stop", PlanLoopStopSurfaceOwner.InterruptedPlanRecovery),
        PlanLoopStopReason.RevisionApproval =>
            new("plan-revision-awaiting-approval", PlanLoopStopSurfaceOwner.RevisionApproval),
        PlanLoopStopReason.PauseAfterStep =>
            new("pause-plan-after-step", PlanLoopStopSurfaceOwner.PauseStatus, IsExplicitUserPause: true),
        PlanLoopStopReason.Completed =>
            new("plan-complete", PlanLoopStopSurfaceOwner.CompletionSummary),
        PlanLoopStopReason.HumanReview =>
            new("human-review-required", PlanLoopStopSurfaceOwner.HumanReview),
        PlanLoopStopReason.Recovery =>
            new("plan-blocked", PlanLoopStopSurfaceOwner.RecoveryCard),
        PlanLoopStopReason.GateApproval =>
            new("gate-approval-required", PlanLoopStopSurfaceOwner.ApprovalCard),
        PlanLoopStopReason.OwnedBoundary =>
            new("plan-owned-boundary", PlanLoopStopSurfaceOwner.ExistingPlanBoundary),
        PlanLoopStopReason.ProviderWait =>
            new("required-plan-agent-provider-wait", PlanLoopStopSurfaceOwner.InterruptedPlanRecovery),
        PlanLoopStopReason.RecoveryPersistenceFailure =>
            new("plan-recovery-persistence-failed", PlanLoopStopSurfaceOwner.HostDiagnostics),
        PlanLoopStopReason.PausedPlan =>
            new("plan-paused", PlanLoopStopSurfaceOwner.PauseStatus),
        PlanLoopStopReason.MissingPlanDiagnostics =>
            new("plan-contract-unavailable", PlanLoopStopSurfaceOwner.HostDiagnostics),
        PlanLoopStopReason.WorkspaceBlock =>
            new("plan-worktree-blocked", PlanLoopStopSurfaceOwner.WorkspaceBlock),
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    internal static PlanLoopStopReason ResolveBoundaryReason(PlanBoundarySurfaceOwner owner) =>
        owner switch
        {
            PlanBoundarySurfaceOwner.Approval => PlanLoopStopReason.GateApproval,
            PlanBoundarySurfaceOwner.Completion => PlanLoopStopReason.Completed,
            PlanBoundarySurfaceOwner.FailedValidation => PlanLoopStopReason.FailedValidation,
            PlanBoundarySurfaceOwner.InterruptedPlan =>
                PlanLoopStopReason.AuthoritativeRuntimeInterruption,
            PlanBoundarySurfaceOwner.Recovery => PlanLoopStopReason.Recovery,
            PlanBoundarySurfaceOwner.HostDiagnostics => PlanLoopStopReason.MissingPlanDiagnostics,
            PlanBoundarySurfaceOwner.ExistingPlanBoundary => PlanLoopStopReason.OwnedBoundary,
            PlanBoundarySurfaceOwner.Pause => PlanLoopStopReason.PausedPlan,
            PlanBoundarySurfaceOwner.WorkspaceBlock => PlanLoopStopReason.WorkspaceBlock,
            _ => throw new ArgumentOutOfRangeException(nameof(owner), owner, null),
        };
}

namespace SquadDash;

internal enum PlanRuntimeTerminalDiagnosticsKind
{
    SuppressStale,
    UsePlanRecoverySurface,
    ShowProviderDiagnostics,
}

/// <summary>
/// Selects the owner of terminal plan-runtime presentation. Host failures are already represented
/// by the durable interrupted-plan recovery surface; only correlated provider failures belong in
/// provider diagnostics. Keeping this decision outside MainWindow prevents internal transition
/// faults from being mislabeled as model or agent-launch failures.
/// </summary>
internal static class PlanRuntimeTerminalDiagnosticsPolicy
{
    internal static PlanRuntimeTerminalDiagnosticsKind Evaluate(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        var failure = plan.RuntimeState?.CurrentFailure;
        if (failure is null ||
            !string.Equals(
                failure.Disposition,
                PlanRuntimeFailureDisposition.Terminal,
                StringComparison.Ordinal) ||
            !string.Equals(failure.OperationId, effect.OperationId, StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(effect.SendId) &&
             !string.Equals(failure.SendId, effect.SendId, StringComparison.Ordinal)))
        {
            return PlanRuntimeTerminalDiagnosticsKind.SuppressStale;
        }

        return string.Equals(
            failure.Kind,
            PlanRuntimeFailureKind.Provider,
            StringComparison.Ordinal)
            ? PlanRuntimeTerminalDiagnosticsKind.ShowProviderDiagnostics
            : PlanRuntimeTerminalDiagnosticsKind.UsePlanRecoverySurface;
    }
}

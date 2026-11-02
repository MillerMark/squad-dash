namespace SquadDash;

internal sealed record PlanRuntimeDispatchIdentity(
    string OperationId,
    int Attempt,
    bool ContinuesOperation);

/// <summary>
/// Keeps every provider send that belongs to one durable recovery attempt on the same runtime
/// operation. A successful transport followed by an invalid result is still the same operation;
/// changing its ID would discard the bounded result-repair counters.
/// </summary>
internal static class PlanRuntimeDispatchPolicy
{
    internal static PlanRuntimeDispatchIdentity Resolve(
        PlanRuntimeState state,
        string newOperationId)
    {
        var operation = state.CurrentOperation;
        var operationActive = operation is not null &&
            operation.Status is PlanRuntimeOperationStatus.Pending or PlanRuntimeOperationStatus.Active;
        var retryingCurrentOperation = operationActive &&
            state.CurrentFailure?.Disposition == PlanRuntimeFailureDisposition.Retrying &&
            string.Equals(
                state.CurrentFailure.OperationId,
                operation!.OperationId,
                StringComparison.Ordinal);
        var transportStillPending = operationActive &&
            state.CurrentSend?.Status != PlanRuntimeSendStatus.Succeeded;
        var continuesOperation = retryingCurrentOperation || transportStillPending;

        return new PlanRuntimeDispatchIdentity(
            continuesOperation ? operation!.OperationId : newOperationId,
            continuesOperation
                ? Math.Max(1, (state.Recovery?.ProviderSendFailures ?? 0) + 1)
                : 1,
            continuesOperation);
    }
}

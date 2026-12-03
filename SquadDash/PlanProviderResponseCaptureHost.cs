namespace SquadDash;

internal sealed record PlanProviderDispatchContext(
    bool IsPresent,
    bool IsSystemInjected,
    string? SourceTag);

internal sealed record PlanProviderResponseCaptureSnapshot(
    string? InboxOpenPathError,
    string? VerificationRawResponse,
    PlanTaskVerificationResult? VerificationResult,
    string? VerificationError,
    PlanValidationResultPayload? ValidationResult,
    string? ValidationError,
    DecomposeStepResult? StepResult,
    string? StepResultError,
    IReadOnlyList<DecomposeStepResultViolation> StepResultViolations);

internal sealed record PlanProviderResponseCapturePorts(
    Func<ActiveLoopExecutionState?> GetActiveExecution,
    Action<ActiveLoopExecutionState> SetActiveExecution,
    Func<PlanProviderDispatchContext> GetDispatchContext,
    Func<string?> GetActivePlanId,
    Func<string?> GetCurrentTaskId,
    Func<string?> GetCurrentRevision,
    Func<string?, (bool HasInboxDelivery, string? Error)> ValidateInboxDelivery,
    Func<PlanTaskVerificationResponseCaptureState> GetVerificationCapture,
    Action<PlanProviderResponseCaptureSnapshot> ApplySnapshot,
    Action<PendingRepairResult>? PendingRepairPersisted = null);

/// <summary>
/// Captures one provider completion into the plan protocol projections. This host boundary owns
/// correlation, parsing, latching, and durable repair staging; MainWindow only supplies the live
/// desktop dependencies and applies the resulting presentation snapshot.
/// </summary>
internal sealed class PlanProviderResponseCaptureHost
{
    private readonly PlanProviderResponseCapturePorts _ports;

    internal PlanProviderResponseCaptureHost(PlanProviderResponseCapturePorts ports) =>
        _ports = ports;

    internal bool IsPlanProtocolTurn()
    {
        var dispatch = _ports.GetDispatchContext();
        return PlanRepairReplayPolicy.ShouldCaptureTurnResponse(
            _ports.GetActiveExecution(),
            activePlanRuntime: _ports.GetActivePlanId() is not null,
            hasDispatchedQueueItem: dispatch.IsPresent,
            dispatchedItemIsSystemInjected: dispatch.IsSystemInjected,
            dispatchedItemSourceTag: dispatch.SourceTag);
    }

    internal bool Capture(string? rawResponse)
    {
        var activeExecution = _ports.GetActiveExecution();
        var activePlanId = _ports.GetActivePlanId();
        if (!IsPlanProtocolTurn())
            return false;
        if (activePlanId is not null &&
            activeExecution?.DecomposeGroupId is not null &&
            !string.Equals(activeExecution.DecomposeGroupId, activePlanId, StringComparison.Ordinal))
            return false;

        var inboxDelivery = _ports.ValidateInboxDelivery(rawResponse);
        var inboxDecision = PlanInboxLinkRepairPolicy.Evaluate(
            activeExecution?.PendingInboxLinkRepairError,
            inboxDelivery.HasInboxDelivery,
            inboxDelivery.Error);
        var stagedInboxResponse = inboxDelivery.HasInboxDelivery
            ? rawResponse
            : activeExecution?.PendingInboxDeliveryRawResponse;
        if (activeExecution is not null &&
            (!string.Equals(
                 activeExecution.PendingInboxLinkRepairError,
                 inboxDecision.PendingRepairError,
                 StringComparison.Ordinal) ||
             !string.Equals(
                 activeExecution.PendingInboxDeliveryRawResponse,
                 stagedInboxResponse,
                 StringComparison.Ordinal)))
        {
            _ports.SetActiveExecution(activeExecution with
            {
                PendingInboxLinkRepairError = inboxDecision.PendingRepairError,
                PendingInboxDeliveryRawResponse = stagedInboxResponse,
            });
            activeExecution = _ports.GetActiveExecution();
        }

        var verification = PlanTaskVerificationResponseCapture.Capture(
            rawResponse,
            _ports.GetVerificationCapture());
        PlanValidationResultParser.TryParse(
            rawResponse,
            out var validationResult,
            out var validationError);
        var stepOutcome = DecomposeStepResultParser.ParseDetailed(
            rawResponse,
            activeExecution?.DecomposeGroupId ?? activePlanId,
            activeExecution?.RecoveryTaskId ?? _ports.GetCurrentTaskId(),
            activeExecution?.DecomposeRevision ?? _ports.GetCurrentRevision(),
            activeExecution?.PlanExecutionAttempt?.AttemptId);

        _ports.ApplySnapshot(new PlanProviderResponseCaptureSnapshot(
            inboxDecision.ResultError,
            verification.RawResponse,
            verification.Result,
            verification.Error,
            validationResult,
            validationError,
            stepOutcome.Candidate,
            stepOutcome.Error,
            stepOutcome.Violations));
        foreach (var canonicalization in stepOutcome.Canonicalizations)
            SquadDashTrace.Write(
                "PlanContract",
                $"Canonicalized result envelope: {canonicalization}.");

        PersistPendingRepair(activeExecution, stepOutcome);
        return true;
    }

    private void PersistPendingRepair(
        ActiveLoopExecutionState? activeExecution,
        DecomposeStepResultParseOutcome outcome)
    {
        try
        {
            if (activeExecution is null || !activeExecution.IsExecutingPlan ||
                !PlanRepairReplayPolicy.ShouldPersistTaskRepairResponse(activeExecution))
                return;

            if (!PlanRepairReplayPolicy.TryCreatePendingResult(
                    activeExecution,
                    outcome.Candidate,
                    outcome.Error,
                    out var pending,
                    out var rejection,
                    outcome.Violations))
            {
                SquadDashTrace.Write(
                    "PlanRepair",
                    $"Repair response was not persisted: {rejection}.");
                return;
            }

            _ports.SetActiveExecution(activeExecution with { PendingRepairResult = pending });
            _ports.PendingRepairPersisted?.Invoke(pending!);
            SquadDashTrace.Write(
                "PlanRepair",
                $"Persisted repaired task result plan={pending!.GroupId} task={pending.TaskId} " +
                $"attempt={pending.AttemptId ?? "(legacy)"} before loop reclaim={_ports.GetActivePlanId() is null}.");
        }
        catch (Exception ex)
        {
            SquadDashTrace.Write(
                "PlanRepair",
                $"Failed to persist pending repair result: {ex.Message}");
        }
    }
}

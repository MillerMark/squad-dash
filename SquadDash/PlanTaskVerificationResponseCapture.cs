using System.Text.Json;

namespace SquadDash;

internal sealed record PlanTaskVerificationResponseCaptureState(
    string? RawResponse,
    PlanTaskVerificationResult? Result,
    string? Error);

/// <summary>
/// Owns the provider-response latch for independent plan verification. Provider completion can
/// be reported more than once while delegated output is folded into the coordinator turn; once
/// a valid verdict is present, later prose or an empty completion cannot erase it.
/// </summary>
internal static class PlanTaskVerificationResponseCapture
{
    internal static PlanTaskVerificationResponseCaptureState Capture(
        string? rawResponse,
        PlanTaskVerificationResponseCaptureState current)
    {
        if (PlanTaskVerificationResultParser.TryParse(
                rawResponse,
                out var result,
                out var error))
            return new PlanTaskVerificationResponseCaptureState(rawResponse, result, null);

        return current.Result is not null
            ? current
            : new PlanTaskVerificationResponseCaptureState(rawResponse, null, error);
    }

    internal static bool TryCaptureDelegatedResult(
        string? rawResponse,
        string? threadPlanId,
        string? threadWorkItemKind,
        string? threadWorkItemId,
        ActiveLoopExecutionState? activeExecution,
        PlanTaskVerificationResponseCaptureState current,
        out PlanTaskVerificationResponseCaptureState captured)
    {
        captured = current;
        var pending = activeExecution?.PendingTaskVerification;
        if (pending is null ||
            !string.Equals(threadPlanId, pending.PlanId, StringComparison.Ordinal) ||
            !string.Equals(threadWorkItemKind, PlanWorkItemKinds.Verification, StringComparison.Ordinal) ||
            !string.Equals(threadWorkItemId, pending.TaskId, StringComparison.Ordinal))
            return false;

        DecomposeStepResult? candidate;
        try
        {
            candidate = JsonSerializer.Deserialize<DecomposeStepResult>(pending.CandidateResultJson);
        }
        catch (JsonException)
        {
            return false;
        }

        if (candidate is null ||
            string.IsNullOrWhiteSpace(candidate.VerificationTargetCommit) ||
            !PlanTurnResultResolver.TryMatchVerification(
                rawResponse,
                pending.PlanId,
                pending.TaskId,
                pending.Revision,
                candidate.VerificationTargetCommit,
                out _))
            return false;

        captured = Capture(rawResponse, current);
        return captured.Result is not null;
    }
}

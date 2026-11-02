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
}

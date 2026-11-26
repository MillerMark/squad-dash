namespace SquadDash;

internal enum PlanValidationTurnAction
{
    AcceptResult,
    RetryProvider,
    RequestResultRepair,
    Fail,
}

internal enum PlanValidationPromptKind
{
    Initial,
    ResultRepair,
}

internal sealed record PlanValidationTurnDecision(
    PlanValidationTurnAction Action,
    string? Reason = null,
    string? StatusMessage = null,
    int NextRepairCount = 0);

internal enum PlanValidationProviderFailureAction
{
    Ignore,
    AlreadyRecorded,
    Record,
}

internal sealed record PlanValidationProviderFailureDecision(
    PlanValidationProviderFailureAction Action,
    int RetryCount = 0,
    bool WillRetry = false);

/// <summary>
/// Owns bounded validation-turn recovery decisions. The application host supplies captured
/// transport and contract facts and performs the returned action; it must not independently
/// compare retry counters or reinterpret validation state.
/// </summary>
internal static class PlanValidationTurnRecoveryPolicy
{
    internal const int MaxProviderRetries = 1;
    internal const int MaxResultRepairRequests = 1;

    internal static PlanValidationPromptKind SelectPrompt(
        int repairCount,
        string? repairReason) =>
        repairCount > 0 && !string.IsNullOrWhiteSpace(repairReason)
            ? PlanValidationPromptKind.ResultRepair
            : PlanValidationPromptKind.Initial;

    internal static PlanValidationProviderFailureDecision ResolveProviderFailure(
        bool confirmedProviderEvent,
        ProviderFailureCategory category,
        string? existingFailureReason,
        int existingRetryCount)
    {
        if (!confirmedProviderEvent && category == ProviderFailureCategory.Unknown)
        {
            return new PlanValidationProviderFailureDecision(
                PlanValidationProviderFailureAction.Ignore);
        }

        if (!string.IsNullOrWhiteSpace(existingFailureReason))
        {
            return new PlanValidationProviderFailureDecision(
                PlanValidationProviderFailureAction.AlreadyRecorded);
        }

        var retryCount = existingRetryCount + 1;
        return new PlanValidationProviderFailureDecision(
            PlanValidationProviderFailureAction.Record,
            retryCount,
            retryCount <= MaxProviderRetries);
    }

    internal static PlanValidationTurnDecision Resolve(
        int providerRetryCount,
        string? providerFailureReason,
        int resultRepairCount,
        bool hasResult,
        string? resultError,
        string? contractError)
    {
        if (!string.IsNullOrWhiteSpace(providerFailureReason))
        {
            return providerRetryCount <= MaxProviderRetries
                ? new PlanValidationTurnDecision(PlanValidationTurnAction.RetryProvider)
                : new PlanValidationTurnDecision(
                    PlanValidationTurnAction.Fail,
                    providerFailureReason);
        }

        if (hasResult && string.IsNullOrWhiteSpace(contractError))
            return new PlanValidationTurnDecision(PlanValidationTurnAction.AcceptResult);

        var missingEnvelope = !hasResult;
        var reason = !string.IsNullOrWhiteSpace(contractError)
            ? contractError
            : !string.IsNullOrWhiteSpace(resultError)
                ? resultError
                : "No validation result was returned.";
        if (resultRepairCount < MaxResultRepairRequests)
        {
            return new PlanValidationTurnDecision(
                PlanValidationTurnAction.RequestResultRepair,
                reason,
                missingEnvelope
                    ? "Requesting missing validation result envelope"
                    : "Requesting corrected validation evidence",
                resultRepairCount + 1);
        }

        if (!string.IsNullOrWhiteSpace(contractError))
        {
            return new PlanValidationTurnDecision(
                PlanValidationTurnAction.Fail,
                "The corrected validation result still did not match the approved evidence contract. " +
                contractError);
        }

        if (!string.IsNullOrWhiteSpace(resultError))
        {
            return new PlanValidationTurnDecision(
                PlanValidationTurnAction.Fail,
                "The validation response was still missing its required result after one repair. " +
                resultError);
        }

        return new PlanValidationTurnDecision(
            PlanValidationTurnAction.Fail,
            "No validation result was returned after one bounded repair.");
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;

namespace SquadDash;

internal sealed record DecomposeRecoveryDecision(
    [property: JsonPropertyName("groupId")] string GroupId,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("action")] string Action);

internal static class DecomposeRecoveryDecisionParser
{
    internal const string Marker = "DECOMPOSE_RECOVERY_JSON:";

    internal static bool TryParse(string? text, out DecomposeRecoveryDecision? decision)
    {
        decision = null;
        if (!StructuredJsonBlockParser.TryExtractObject<DecomposeRecoveryDecision>(text, Marker, out var extraction) ||
            extraction is null)
            return false;
        decision = extraction.Payload with
        {
            GroupId = PlanProtocolIdentity.Normalize(extraction.Payload.GroupId),
            Revision = PlanProtocolIdentity.Normalize(extraction.Payload.Revision),
            Action = extraction.Payload.Action?.Trim().ToLowerInvariant() ?? string.Empty,
        };

        return decision is not null &&
               !string.IsNullOrWhiteSpace(decision.GroupId) &&
               !string.IsNullOrWhiteSpace(decision.Revision) &&
               decision.Action is "accept-step-complete" or "accept-step-follow-up" or "resume-verification" or
                   "continue-working" or "request-corrections" or "replan-failed-task" or
                   // Read old persisted Inbox actions without creating this obsolete UI again.
                   "assess-and-continue" or "retry-as-written" or "review-completed-work";
    }
}

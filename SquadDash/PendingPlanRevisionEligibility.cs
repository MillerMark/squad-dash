using System.Diagnostics.CodeAnalysis;

namespace SquadDash;

/// <summary>Validates a saved revision decision without changing the plan or its proposal.</summary>
internal static class PendingPlanRevisionEligibility
{
    internal static bool IsEligible(Plan? current, PendingPlanRevisionProposal? pending) =>
        TryGetPreview(current, pending, out _);

    internal static bool TryGetPreview(
        Plan? current,
        PendingPlanRevisionProposal? pending,
        [NotNullWhen(true)] out PlanRevisionApplyResult? preview)
    {
        preview = null;
        if (current is null || pending?.Payload is not { } payload ||
            !string.Equals(current.PlanId, payload.PlanId, StringComparison.Ordinal) ||
            !string.Equals(current.Revision, payload.BaseRevision, StringComparison.Ordinal))
            return false;

        if (!PlanRevisionDeltaApplier.TryPrepare(current, pending, out var prepared, out _) ||
            prepared is null)
            return false;

        var candidate = PlanRevisionApplier.Apply(
            current, prepared, pending.CreatedAt, pending.ApprovalOrigin);
        if (candidate.Outcome != PlanRevisionApplyOutcome.Applied)
            return false;

        preview = candidate;
        return true;
    }
}

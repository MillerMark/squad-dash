using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadDash;

internal sealed record PlanReviewNavigationTarget(
    string GateId,
    string? MessageId = null,
    TranscriptApprovalCardTag? Card = null);

internal static class PlanReviewNavigationResolver
{
    internal static PlanReviewNavigationTarget? Resolve(
        Plan plan,
        InboxMessage? approvalMessage,
        IEnumerable<TranscriptApprovalCardTag> cards)
    {
        var awaitingGates = plan.ApprovalGates
            .Where(gate => gate.Status == PlanGateStatus.AwaitingApproval)
            .ToArray();
        if (awaitingGates.Length == 0)
            return null;

        if (approvalMessage is not null &&
            string.Equals(approvalMessage.Id,
                DurableApprovalRequestManager.BuildMessageId(plan.PlanId), StringComparison.Ordinal) &&
            DurableApprovalRequestManager.ReadState(approvalMessage) is
                { Archived: false, ActiveGateIds: not null } state &&
            string.Equals(state.PlanId, plan.PlanId, StringComparison.Ordinal))
        {
            foreach (var gate in awaitingGates)
            {
                if (state.ActiveGateIds.Contains(gate.GateId, StringComparer.Ordinal))
                    return new PlanReviewNavigationTarget(gate.GateId, approvalMessage.Id);
            }
        }

        var cardsByGate = cards
            .Where(card => string.Equals(card.PlanId, plan.PlanId, StringComparison.Ordinal))
            .ToLookup(card => card.GateId, StringComparer.Ordinal);
        foreach (var gate in awaitingGates)
        {
            var card = cardsByGate[gate.GateId]
                .OrderByDescending(candidate => candidate.Version)
                .FirstOrDefault();
            if (card is not null)
                return new PlanReviewNavigationTarget(gate.GateId, Card: card);
        }

        return null;
    }
}

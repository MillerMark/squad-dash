using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadDash;

/// <summary>Formats a review gate's stable ordinal within the current durable plan.</summary>
internal static class ApprovalGatePositionPresentation
{
    internal static string? Build(Plan plan, IEnumerable<string> representedGateIds)
    {
        var gateIds = representedGateIds
            .Where(gateId => !string.IsNullOrWhiteSpace(gateId))
            .ToHashSet(StringComparer.Ordinal);
        if (gateIds.Count == 0 || plan.ApprovalGates.Count == 0)
            return null;

        var orderedGates = OrderByExecution(plan);
        var positions = orderedGates
            .Select((gate, index) => new { gate.GateId, Position = index + 1 })
            .Where(item => gateIds.Contains(item.GateId))
            .Select(item => item.Position)
            .Distinct()
            .OrderBy(position => position)
            .ToArray();
        if (positions.Length == 0)
            return null;

        var total = plan.ApprovalGates.Count;
        return positions.Length == 1
            ? $"Gate {positions[0]} of {total}"
            : $"Gates {FormatPositions(positions)} of {total}";
    }

    private static string FormatPositions(IReadOnlyList<int> positions) => positions.Count switch
    {
        0 => string.Empty,
        1 => positions[0].ToString(),
        2 => $"{positions[0]} and {positions[1]}",
        _ => string.Join(", ", positions.Take(positions.Count - 1)) +
             $", and {positions[^1]}",
    };

    private static IReadOnlyList<PlanApprovalGate> OrderByExecution(Plan plan)
    {
        var declaredOrder = plan.ApprovalGates
            .Select((gate, index) => new GateOrderCandidate(
                gate,
                index,
                ResolveBoundaryOrder(plan, gate)))
            .ToArray();
        var remaining = declaredOrder.ToDictionary(
            candidate => candidate.Gate.GateId,
            StringComparer.Ordinal);
        var ordered = new List<PlanApprovalGate>(declaredOrder.Length);

        while (remaining.Count > 0)
        {
            var next = remaining.Values
                .Where(candidate => (candidate.Gate.DependsOnGateIds ?? [])
                    .All(dependencyId => !remaining.ContainsKey(dependencyId)))
                .OrderBy(candidate => candidate.BoundaryOrder)
                .ThenBy(candidate => candidate.DeclaredOrder)
                .FirstOrDefault();

            // Invalid cyclic dependencies are rejected before execution. Retain deterministic
            // presentation if a legacy/corrupt plan nevertheless reaches this formatter.
            next ??= remaining.Values
                .OrderBy(candidate => candidate.BoundaryOrder)
                .ThenBy(candidate => candidate.DeclaredOrder)
                .First();
            remaining.Remove(next.Gate.GateId);
            ordered.Add(next.Gate);
        }

        return ordered;
    }

    private static int ResolveBoundaryOrder(Plan plan, PlanApprovalGate gate)
    {
        var afterOrders = gate.AfterTaskIds
            .Select(taskId => GetTaskOrder(plan, taskId))
            .Where(order => order != int.MaxValue)
            .ToArray();
        if (afterOrders.Length > 0)
            return checked(afterOrders.Max() * 2 + 1);

        var beforeOrders = gate.BeforeTaskIds
            .Select(taskId => GetTaskOrder(plan, taskId))
            .Where(order => order != int.MaxValue)
            .ToArray();
        return beforeOrders.Length > 0
            ? checked(beforeOrders.Min() * 2 - 1)
            : int.MaxValue;
    }

    private static int GetTaskOrder(Plan plan, string taskId)
    {
        for (var index = 0; index < plan.Tasks.Count; index++)
            if (string.Equals(plan.Tasks[index].TaskId, taskId, StringComparison.Ordinal))
                return index;
        return int.MaxValue;
    }

    private sealed record GateOrderCandidate(
        PlanApprovalGate Gate,
        int DeclaredOrder,
        int BoundaryOrder);
}

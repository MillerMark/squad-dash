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

        var positions = plan.ApprovalGates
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
}

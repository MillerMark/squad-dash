namespace SquadDash;

/// <summary>
/// Language-neutral plan preflight based only on structured human-proof counts. Semantic questions
/// about whether one proof combines independent outcomes belong to the planning review, not here.
/// </summary>
internal static class PlanHumanReviewCountPolicy
{
    internal const int RecommendedMaximumChecksPerCheckpoint = 25;

    internal static IReadOnlyList<string> CollectDiagnostics(DecomposedTaskGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);

        var diagnostics = new List<string>();
        foreach (var task in group.Tasks)
        {
            CollectForTarget(
                task.Id,
                task.ProofRequirements ?? [],
                "task",
                diagnostics);
        }

        foreach (var gate in group.ApprovalGates ?? [])
        {
            CollectForTarget(
                gate.GateId,
                gate.ProofRequirements ?? [],
                "approval gate",
                diagnostics);
        }

        return diagnostics;
    }

    private static void CollectForTarget(
        string targetId,
        IReadOnlyList<DecomposedTaskProofRequirement> requirements,
        string targetKind,
        List<string> diagnostics)
    {
        var humanCheckCount = requirements.Count(requirement =>
            PlanProofCapabilityPolicy.IsHumanOnly(requirement.ProofType));
        if (humanCheckCount <= RecommendedMaximumChecksPerCheckpoint)
            return;

        diagnostics.Add(
            $"oversized-human-review-checkpoint: {targetKind} '{targetId}' contains " +
            $"{humanCheckCount} structured human checks; review guidance permits up to " +
            $"{RecommendedMaximumChecksPerCheckpoint} in one checkpoint. Split the producing step into smaller " +
            "independently executable tasks with coherent dependent checkpoints; do not merge " +
            "proof items merely to reduce the count.");
    }
}

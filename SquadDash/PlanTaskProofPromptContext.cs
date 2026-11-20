using System.Text;
using System.Text.Json;

namespace SquadDash;

/// <summary>
/// Builds the plan-only proof contract supplied to a task executor. Keeping the result schema
/// beside the approved requirements prevents the coordinator from having to infer or paraphrase
/// the shape of <c>proofEvidence</c>.
/// </summary>
internal static class PlanTaskProofPromptContext
{
    internal static string? Build(
        IReadOnlyList<DecomposedTaskProofRequirement>? currentRequirements,
        IReadOnlyList<PlanTaskProofRequirement>? durableRequirements = null)
    {
        var requirements = currentRequirements is { Count: > 0 }
            ? currentRequirements
            : durableRequirements?.Select(ToDecomposed).ToArray();
        if (requirements is not { Count: > 0 })
            return null;

        var resultRequirements = PlanProofCapabilityPolicy.ResultEnvelopeRequirements(requirements);
        var hostRequirements = requirements
            .Where(requirement =>
                PlanProofCapabilityPolicy.Classify(requirement.ProofType) == PlanProofExecutorKind.Host)
            .ToArray();

        var builder = new StringBuilder("## Required Task Proofs (approved plan contract)\n\n");
        if (resultRequirements.Count > 0)
        {
            builder.AppendLine(
                "A complete DECOMPOSE_STEP_RESULT_JSON must include `proofEvidence`, with one exact " +
                "requirementId/proofType match for every worker-owned item below.");
            builder.AppendLine(
                "Every item must use the exact fields `requirementId`, `proofType`, and `summary`; " +
                "`artifacts` is optional unless the proof type requires a durable artifact. " +
                "Do not substitute `observation`, `description`, `detail`, `result`, or `passed` for `summary`.");
            builder.AppendLine("Required result fragment:");
            builder.AppendLine("\"proofEvidence\": " + BuildEvidenceArrayJson(resultRequirements));
            builder.AppendLine();
            builder.AppendLine("Approved worker-owned proof contracts:");
            builder.Append(JsonSerializer.Serialize(resultRequirements));
        }
        else
        {
            builder.Append("No worker-owned proof evidence is required in the result envelope.");
        }

        if (hostRequirements.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine();
            builder.AppendLine(
                "SquadDash records these host-owned proofs from validated execution evidence; " +
                "do not claim or fabricate them:");
            builder.Append(JsonSerializer.Serialize(hostRequirements));
        }

        return builder.ToString();
    }

    internal static string BuildEvidenceArrayJson(
        IReadOnlyList<DecomposedTaskProofRequirement> requirements)
    {
        var evidenceTemplate = requirements.Select(requirement => new
        {
            requirementId = requirement.RequirementId,
            proofType = requirement.ProofType,
            summary = $"<what was actually observed for: {requirement.Description}>",
            artifacts = Array.Empty<string>(),
        });
        return JsonSerializer.Serialize(evidenceTemplate);
    }

    private static DecomposedTaskProofRequirement ToDecomposed(PlanTaskProofRequirement requirement) =>
        new(
            requirement.RequirementId,
            requirement.ProofType,
            requirement.Description,
            requirement.Question,
            requirement.AccessMode,
            requirement.VerificationRecipe,
            requirement.FixtureTaskId,
            requirement.FixtureOutputId,
            requirement.Title);
}

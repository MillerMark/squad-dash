namespace SquadDash;

/// <summary>
/// Builds a bounded repair prompt for a validation turn that completed but did not return
/// the required <see cref="PlanValidationResultParser.Marker"/> envelope. This is a single
/// repair attempt — if it fails, the validation is marked failed.
/// </summary>
internal static class PlanValidationRepairPrompt
{
    internal static string Build(
        Plan plan,
        PlanValidationNode validation,
        string reason,
        string? observedHead)
    {
        var evidence = string.Join(",\n", validation.Assertions.Select(assertion =>
            "    { \"assertion\": \"" + PlanValidationPromptBuilder.EscapeJson(assertion) +
            "\", \"passed\": true, \"evidence\": \"what was observed for this exact assertion\" }"));
        return $$"""
            SquadDash detected that your previous response completed normally but its required PLAN_VALIDATION_RESULT_JSON envelope was missing or did not match the approved validation contract.
            Reason: {{reason}}

            Please provide ONLY the validation result envelope now, based on the assessment you just performed. Do not re-run tools, re-examine files, or repeat previous work.
            Do NOT create any commits — validation is non-mutating.
            Return exactly {{validation.Assertions.Count}} assertionEvidence item(s), in the order shown below. Copy every assertion string verbatim. Do not split, merge, summarize, or rewrite an assertion.

            Required format (this example shows a passed result; apply the outcome-specific rules below when the result is not passed):
            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": "{{validation.ValidationId}}",
              "planId": "{{plan.PlanId}}",
              "passed": true,
              "outcome": "passed",
              "summary": "concise description of validation outcome",
              "assertionEvidence": [
            {{evidence}}
              ],
              "humanProofRequirements": [],
              "validatedCommit": "{{observedHead ?? "<HEAD commit SHA observed during validation>"}}"
            }

            If all automated and repository evidence passed but direct human observation is the only
            missing proof, use outcome needs-human-proof, set passed to false, and return one to seven
            atomic humanProofRequirements using the access and recipe contract from the original
            assignment. Every item must contain requirementId, proofType, title, description, question,
            and accessMode. The requirementId must be lowercase and hyphenated. Title must be a short
            scenario noun phrase, not a question or a copy of the checkbox question. Use verificationRecipe
            when accessMode is recipe. Use failed only for a genuine implementation, automated-proof,
            safety, or contract defect. For needs-human-proof, also set each assertionEvidence item whose
            human observation is still missing to passed false; at least one assertionEvidence item must
            be false. For failed, set each assertion that actually failed to false; at least one assertionEvidence
            item must be false. Only the passed outcome may have every assertionEvidence item set to true.
            For passed or failed, humanProofRequirements must be empty.
            """;
    }
}

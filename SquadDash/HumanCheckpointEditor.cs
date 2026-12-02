using System.Globalization;

namespace SquadDash;

internal static class HumanCheckpointEditor
{
    internal const int MaxChecks = TasksJsonParser.MaxHumanProofRequirementsPerCheckpoint;
    internal const string DefaultTitle = "Human checkpoint";

    internal static string ResolveTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? DefaultTitle : title.Trim();

    internal static string NewRequirementId(IEnumerable<string> existingIds)
    {
        var usedIds = existingIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = 1; ; index++)
        {
            var id = "human-check-" + index.ToString(CultureInfo.InvariantCulture);
            if (!usedIds.Contains(id))
                return id;
        }
    }

    internal static string? ValidateQuestion(string? question)
    {
        if (string.IsNullOrWhiteSpace(question))
            return "Enter a question the reviewer can answer Yes or No.";
        if (PlanHumanReviewChecklist.SplitLegacyQuestions(question).Count != 1)
            return "Ask one Yes/No question at a time. Put additional questions in separate checks.";
        return null;
    }

    internal static DecomposedTaskProofRequirement BuildRequirement(
        string requirementId,
        string question,
        string? description,
        DecomposedTaskProofRequirement? original = null)
    {
        var normalizedQuestion = question.Trim();
        var normalizedDescription = string.IsNullOrWhiteSpace(description)
            ? normalizedQuestion
            : description.Trim();
        return original is not null
            ? original with { Question = normalizedQuestion, Description = normalizedDescription }
            : new DecomposedTaskProofRequirement(
                requirementId.Trim(),
                "human-observation",
                normalizedDescription,
                Question: normalizedQuestion,
                AccessMode: HumanVerificationAccessMode.DirectlyReachable,
                Title: normalizedQuestion);
    }

    internal static string? Validate(
        string? title,
        string? question,
        IReadOnlyList<DecomposedTaskProofRequirement> checks)
    {
        if (string.IsNullOrWhiteSpace(title))
            return "Enter a short title for this human checkpoint.";
        if (ValidateQuestion(question) is { } questionError)
            return questionError;
        if (checks.Count > MaxChecks)
            return $"A human checkpoint can have at most {MaxChecks} checks.";
        for (var index = 0; index < checks.Count; index++)
        {
            if (ValidateQuestion(checks[index].Question) is { } checkError)
                return $"Check {index + 1}: {checkError}";
        }
        return null;
    }
}

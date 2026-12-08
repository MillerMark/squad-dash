namespace SquadDash;

internal static class DecomposeRecoveryDispatchPolicy
{
    internal static bool ShouldDefer(bool promptRunning, bool loopRunning) =>
        promptRunning || loopRunning;

    internal static bool RequiresDurableContinuationClaim(string? action) =>
        action is "continue-working" or "resume-verification" or "retry-as-written";

    internal static bool AllowsPausedPlanContinuation(
        bool planIsPaused,
        string? action,
        string? userPrompt,
        bool hasDurableContinuationClaim)
    {
        if (!planIsPaused || !RequiresDurableContinuationClaim(action))
            return true;

        // Once an explicitly-authorized continuation has been durably claimed, deferred
        // dispatch and restart restoration must be able to finish without the original
        // conversational prompt still being in memory.
        if (hasDurableContinuationClaim)
            return true;

        return HasExplicitPlanResumeIntent(userPrompt);
    }

    internal static bool HasExplicitPlanResumeIntent(string? userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
            return false;

        var words = userPrompt
            .ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(word => word.Trim('"', '\'', '.', ',', '!', '?', ':', ';', '(', ')', '[', ']'))
            .ToHashSet(StringComparer.Ordinal);

        // "Resume" and "unpause" are intrinsically plan-lifecycle verbs in this protocol.
        if (words.Contains("resume") || words.Contains("unpause"))
            return true;

        var namesExecutionTarget = words.Overlaps([
            "plan", "execution", "task", "step", "workflow",
        ]);
        return namesExecutionTarget &&
               (words.Contains("continue") || words.Contains("restart") || words.Contains("start"));
    }
}

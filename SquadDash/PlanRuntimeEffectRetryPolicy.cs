namespace SquadDash;

/// <summary>
/// Identifies runtime effects that are safe to repeat after a transient host failure. Only
/// preparation effects are admitted: they inspect durable plan/Git state and publish a correlated
/// state-machine event, but do not commit work, launch an agent, or advance the plan themselves.
/// </summary>
internal static class PlanRuntimeEffectRetryPolicy
{
    internal const int MaxAutomaticRetries = 1;

    internal static bool IsSafeToRetry(string effectKind) =>
        string.Equals(
            effectKind,
            PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate,
            StringComparison.Ordinal) ||
        string.Equals(
            effectKind,
            PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate,
            StringComparison.Ordinal);
}

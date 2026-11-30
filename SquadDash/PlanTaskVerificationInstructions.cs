namespace SquadDash;

internal static class PlanTaskVerificationInstructions
{
    internal const string EnhancedIndependentReview =
        "Perform an enhanced independent review. Identify the highest-risk claims and failure modes from the approved step, " +
        "actual diff, production paths, and tests. Test plausible alternative explanations and negative cases; inspect " +
        "integration boundaries and whether the tests would fail when the behavior is broken; and identify behavior that " +
        "could remain broken while the reported tests still pass. Keep adversarial exploration inside the finite approved " +
        "verification boundary. Do not expand a representative input into an unlimited syntax or indirection search; retain " +
        "useful discoveries outside that boundary as deferred observations rather than new rework requirements.";
}

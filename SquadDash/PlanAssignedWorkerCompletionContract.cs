namespace SquadDash;

/// <summary>
/// Compact plan-execution-only contract copied into every authorized assigned-worker prompt.
/// This is deliberately host-authored rather than left to coordinator paraphrase.
/// </summary>
internal static class PlanAssignedWorkerCompletionContract
{
    internal const int Version = 1;

    internal const string ChangedWork =
        "At completion, run git status. If task-owned files changed during this execution attempt, " +
        "verify and commit those changes, then report completionKind changed. Do not leave task-owned files uncommitted.";

    internal const string VerifiedNoOp =
        "Report completionKind verified-no-op only when the task's starting HEAD already satisfied every requirement " +
        "and there are no task-owned worktree changes. Uncommitted changes that satisfy the task are changed work " +
        "to validate and commit, not evidence of a no-op.";
}

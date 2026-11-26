namespace SquadDash;

internal sealed class SquadRuntimeChangedException(string? message = null)
    : InvalidOperationException(message ?? SquadRuntimeBinding.StaleMessage);

internal sealed record SquadRuntimeBinding(
    string WorkspaceDirectory,
    long Generation,
    ResolvedCliCandidate Candidate,
    SquadRuntimeAssessment Assessment,
    SquadWorkspaceMutationSafety WorkspaceSafety,
    Func<bool> IsCurrent,
    Func<bool>? InvalidateIfCurrent = null) {
    public const string StaleMessage = "The selected Squad CLI or workspace changed. Refresh and retry; the previous runtime will not be substituted.";
    public bool ProtectCasting => Assessment.RequiresManagedCasting || WorkspaceSafety.ProtectCasting;

    public void EnsureCurrent() {
        if (!IsCurrent())
            throw new SquadRuntimeChangedException();
    }

    public void EnsureMatches(ResolvedCliCandidate candidate, string workspaceDirectory) {
        EnsureCurrent();
        if (!string.Equals(WorkspaceDirectory, workspaceDirectory, StringComparison.OrdinalIgnoreCase) ||
            Assessment != SquadRuntimeCompatibility.Assess(candidate))
            throw new SquadRuntimeChangedException();
    }

    public string CastingInstruction => ProtectCasting
        ? "Squad casting safety: Do not directly edit team.md, routing.md, casting policy/history/registry, or agent membership files. " +
          "Do not follow legacy direct-edit hiring or casting instructions. Managed or uncertain state requires a qualified managed CLI operation; " +
          "if that operation is unavailable, explain that casting is blocked rather than writing files. " +
          Assessment.Diagnostic + " " + WorkspaceSafety.Diagnostic
        : string.Empty;
}

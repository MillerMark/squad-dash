using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SquadDash;

internal interface IWorkspaceUpgradeService
{
    Task<WorkspaceUpgradeDryRunResult> DryRunAsync(ResolvedCliCandidate candidate, string workspaceDir);
    Task<WorkspaceUpgradeResult> UpgradeAsync(ResolvedCliCandidate candidate, string workspaceDir);
    Task<WorkspaceUpgradeRecoveryState?> GetRecoveryStateAsync(string workspaceDir) =>
        Task.FromResult<WorkspaceUpgradeRecoveryState?>(null);
    Task<WorkspaceUpgradeResult> RecoverAsync(string workspaceDir, string expectedOperationId) =>
        Task.FromResult(new WorkspaceUpgradeResult(false, false,
            "Recovery is unavailable for this upgrade service.", [], [], []));
    Task<WorkspaceUpgradeFilePreview> GetFilePreviewAsync(
        ResolvedCliCandidate candidate, string workspaceDir, string path, WorkspaceUpgradeFileCategory category) =>
        Task.FromResult(WorkspaceUpgradeFilePreviewService.Unavailable(
            path, workspaceDir, category, "This service has no approved rehearsal bytes for this file."));
}

internal sealed record WorkspaceUpgradeRecoveryState(
    string Stage, string Message, bool CanRecover, string JournalPath, string OperationId)
{
    public string CandidateIdentity { get; init; } = "";
    public string StandardOutput { get; init; } = "";
    public string StandardError { get; init; } = "";
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

internal static class WorkspaceUpgradeVersionPolicy
{
    internal static string? ResolveDisplayVersion(
        bool isPending,
        string? recordedPendingVersion,
        string? activeCliVersion,
        string? latestAvailableVersion)
    {
        if (isPending && !string.IsNullOrWhiteSpace(recordedPendingVersion))
            return recordedPendingVersion.Trim();
        return string.IsNullOrWhiteSpace(activeCliVersion) ? null : activeCliVersion.Trim();
    }

    internal static string ResolveSimulationVersion(
        string? latestAvailableVersion,
        string? activeCliVersion) =>
        !string.IsNullOrWhiteSpace(latestAvailableVersion)
            ? latestAvailableVersion.Trim()
            : !string.IsNullOrWhiteSpace(activeCliVersion)
                ? activeCliVersion.Trim()
                : "simulated-v1.0";

    internal static bool MatchesActiveCandidate(string? targetVersion, string? candidateVersion)
    {
        if (string.IsNullOrWhiteSpace(targetVersion) || string.IsNullOrWhiteSpace(candidateVersion))
            return false;
        return string.Equals(
            targetVersion.Trim().TrimStart('v', 'V'),
            candidateVersion.Trim().TrimStart('v', 'V'),
            StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasWorkspaceUpgradeNeed(bool isPending, bool hasRecoveryState) =>
        isPending || hasRecoveryState;
}

internal sealed record WorkspaceUpgradeDryRunResult(
    IReadOnlyList<string> SafeAdditionsOrRefreshes,
    IReadOnlyList<string> TrackedLocalChangesAtRisk,
    IReadOnlyList<string> GeneratedFilesAtRisk)
{
    public static WorkspaceUpgradeDryRunResult Empty { get; } = new(
        [],
        [],
        []);

    public bool Success { get; init; } = true;
    public bool IsComplete { get; init; }
    public string StandardOutput { get; init; } = string.Empty;
    public string StandardError { get; init; } = string.Empty;
    public string RehearsalStandardOutput { get; init; } = string.Empty;
    public string RehearsalStandardError { get; init; } = string.Empty;
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public string? ErrorMessage { get; init; }

    public static WorkspaceUpgradeDryRunResult Failed(string? errorMessage) =>
        new([], [], []) {
            Success = false,
            ErrorMessage = errorMessage?.Trim()
        };
}

internal sealed record WorkspaceUpgradeResult(
    bool Success,
    bool IsPartial,
    string? ErrorMessage,
    IReadOnlyList<string> SafeAdditionsOrRefreshes,
    IReadOnlyList<string> TrackedLocalChangesAtRisk,
    IReadOnlyList<string> GeneratedFilesAtRisk)
{
    public string StandardOutput { get; init; } = string.Empty;
    public string StandardError { get; init; } = string.Empty;
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public WorkspaceUpgradeRecoveryState? RecoveryState { get; init; }
    public bool RecoverySucceeded => RecoveryState?.Stage == "Recovered";
}


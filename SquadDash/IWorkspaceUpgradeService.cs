using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SquadDash;

internal interface IWorkspaceUpgradeService
{
    Task<WorkspaceUpgradeDryRunResult> DryRunAsync(ResolvedCliCandidate candidate, string workspaceDir);
    Task<WorkspaceUpgradeResult> UpgradeAsync(ResolvedCliCandidate candidate, string workspaceDir);
}

internal static class WorkspaceUpgradePolicy
{
    internal const string AutomaticApplyUnavailableMessage =
        "Automatic Apply is temporarily disabled while later Squad CLI upgrade contracts are being qualified. " +
        "Commit or back up the workspace, open a terminal there, and run `squad upgrade` with the same Squad CLI " +
        "installation selected in SquadDash, without " +
        "directory or backend migration flags, then review the resulting Git changes before committing them. " +
        "SquadDash will not run or recover that command for you.";

    internal const string ReferencePreviewNotice =
        "This is a non-executing reference preview for the qualified Squad CLI 0.12 file contract. " +
        "Existing files are treated as at risk. No upgrade command was run.";
}

internal static class WorkspaceUpgradeVersionPolicy
{
    internal static string? ResolveDisplayVersion(
        bool isPending,
        string? recordedPendingVersion,
        string? activeCliVersion)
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

}

internal enum WorkspaceUpgradePreviewStatus
{
    Incomplete,
    Complete,
    Unavailable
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

    public bool IsAvailable { get; init; } = true;

    public WorkspaceUpgradePreviewStatus Status => !IsAvailable
        ? WorkspaceUpgradePreviewStatus.Unavailable
        : Success && IsComplete ? WorkspaceUpgradePreviewStatus.Complete : WorkspaceUpgradePreviewStatus.Incomplete;

    public bool HasNoChanges => Status == WorkspaceUpgradePreviewStatus.Complete &&
        SafeAdditionsOrRefreshes.Count == 0 && TrackedLocalChangesAtRisk.Count == 0 && GeneratedFilesAtRisk.Count == 0;

    public string StandardOutput { get; init; } = string.Empty;

    public string StandardError { get; init; } = string.Empty;

    public IReadOnlyList<string> Warnings { get; init; } = [];

    public string PreviewNotice { get; init; } = string.Empty;

    public string? ErrorMessage { get; init; }

    public WorkspaceUpgradePreviewApproval? Approval { get; init; }

    public static WorkspaceUpgradeDryRunResult Failed(string? errorMessage) =>
        new([], [], []) {
            Success = false,
            IsAvailable = false,
            ErrorMessage = errorMessage?.Trim()
        };
}

internal sealed record WorkspaceUpgradeResult(
    bool Success,
    bool IsPartial,
    string? ErrorMessage,
    IReadOnlyList<string> SafeAdditionsOrRefreshes,
    IReadOnlyList<string> TrackedLocalChangesAtRisk,
    IReadOnlyList<string> GeneratedFilesAtRisk);


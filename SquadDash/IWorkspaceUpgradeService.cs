using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SquadDash;

internal interface IWorkspaceUpgradeService
{
    Task<WorkspaceUpgradeDryRunResult> DryRunAsync(ResolvedCliCandidate candidate, string workspaceDir);
    Task<WorkspaceUpgradeRecoveryPreparation> PrepareAsync(
        ResolvedCliCandidate candidate, string workspaceDir, CancellationToken cancellationToken = default);
    Task<WorkspaceUpgradeResult> UpgradeAsync(
        ResolvedCliCandidate candidate, string workspaceDir, CancellationToken cancellationToken = default);
    WorkspaceUpgradeRecoveryJournal? GetRecovery(string workspaceDir);
    Task<WorkspaceUpgradeRestoreResult> RestoreAsync(string workspaceDir, CancellationToken cancellationToken = default);
}

internal static class WorkspaceUpgradePolicy
{
    internal const string AutomaticApplyUnavailableMessage =
        "Approve a fresh, complete workspace preview and prepare verified backups before applying. " +
        "Only the qualified Squad CLI 0.12.0 local layout supports explicit Apply.";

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

internal enum WorkspaceUpgradeOutcome
{
    Blocked,
    Cancelled,
    NonzeroExit,
    PartialWrites,
    DoctorFailure,
    SuccessButUnverified,
    VerifiedSuccess,
    Interrupted
}

internal sealed record WorkspaceUpgradeResult(
    bool Success,
    bool IsPartial,
    string? ErrorMessage,
    IReadOnlyList<string> SafeAdditionsOrRefreshes,
    IReadOnlyList<string> TrackedLocalChangesAtRisk,
    IReadOnlyList<string> GeneratedFilesAtRisk)
{
    public WorkspaceUpgradeOutcome Outcome { get; init; } =
        Success ? WorkspaceUpgradeOutcome.VerifiedSuccess : WorkspaceUpgradeOutcome.Blocked;
    public WorkspaceUpgradeOutcome? FailureCause { get; init; }
    public int? ExitCode { get; init; }
    public bool DoctorSucceeded { get; init; }
    public IReadOnlyList<WorkspaceUpgradeFileChange> Changes { get; init; } = [];
    public string Summary =>
        $"{Outcome}" + (FailureCause is { } cause ? $" ({cause})" : "") +
        $". Apply exit: {ExitCode?.ToString() ?? "not completed"}; doctor: {(DoctorSucceeded ? "passed" : "not verified")}." +
        (string.IsNullOrWhiteSpace(ErrorMessage) ? "" : " " + ErrorMessage) +
        Environment.NewLine + string.Join(Environment.NewLine,
            System.Linq.Enumerable.Select(Changes, change => $"{change.Kind}: {change.AbsolutePath}"));
}


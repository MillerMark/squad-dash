using System.Security.Cryptography;
using System.Text;

namespace SquadDash;

internal sealed record PlanRecoveryRepositorySnapshot(
    string HeadCommit,
    string Fingerprint,
    string StatusSnapshot = "",
    string? WorktreeFingerprint = null,
    IReadOnlyList<PlanRecoveryWorktreeEntry>? WorktreeEntries = null);

internal sealed record PlanRecoveryWorktreeEntry(
    string Path,
    string Fingerprint);

/// <summary>
/// Signals an intentional safety pause when task-owned source changed after a recovery
/// snapshot was accepted. This is not an application or loop crash.
/// </summary>
internal sealed class PlanRecoverySourceChangedException(string message)
    : InvalidOperationException(message);

internal enum PlanRecoveryContinuationDisposition
{
    Ready,
    WrongScope,
    SourceChanged,
}

/// <summary>
/// Pure transition policy for the assessment-to-dispatch recovery lease. Keeping this logic
/// outside WPF makes every state transition independently testable.
/// </summary>
internal static class PlanRecoveryContinuationPolicy
{
    internal static bool IsConfirmedRequest(
        string? taskId,
        IReadOnlyList<string>? preservedPaths,
        PlanRecoveryRepositorySnapshot? repositorySnapshot) =>
        !string.IsNullOrWhiteSpace(taskId) &&
        preservedPaths is not null &&
        repositorySnapshot is not null;

    internal static PlanRecoveryContinuationDisposition Evaluate(
        PlanRecoveryContinuationState continuation,
        string planId,
        string revision,
        string taskId,
        PlanRecoveryRepositorySnapshot currentSnapshot)
    {
        if (!string.Equals(continuation.PlanId, planId, StringComparison.Ordinal) ||
            !string.Equals(continuation.Revision, revision, StringComparison.Ordinal) ||
            !string.Equals(continuation.TaskId, taskId, StringComparison.Ordinal))
            return PlanRecoveryContinuationDisposition.WrongScope;

        return PlanRecoveryAssessmentSnapshotPolicy.Matches(
            continuation.RepositorySnapshot,
            currentSnapshot)
            ? PlanRecoveryContinuationDisposition.Ready
            : PlanRecoveryContinuationDisposition.SourceChanged;
    }

    internal static bool ShouldClearAfterPromptCompletion(
        PlanRecoveryContinuationState? continuation,
        string planId,
        string taskId,
        bool promptCompleted) =>
        continuation is not null &&
        promptCompleted &&
        string.Equals(continuation.PlanId, planId, StringComparison.Ordinal) &&
        string.Equals(continuation.TaskId, taskId, StringComparison.Ordinal);
}

/// <summary>
/// Gives a recovery assessment a durable identity tied to repository content. Merely reopening
/// or restoring a recovery card never invalidates an assessment; a different commit, tracked
/// diff, or untracked-file content does.
/// </summary>
internal static class PlanRecoveryAssessmentSnapshotPolicy
{
    internal static string BuildGitPathspec(IEnumerable<string> hostOwnedPaths)
    {
        var exclusions = hostOwnedPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim().Replace('\\', '/'))
            .Select(path => path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path)
            .Select(path => path.TrimStart('/'))
            .Where(path => path.Length > 0)
            .Select(path => path.EndsWith("/", StringComparison.Ordinal)
                ? path + "**"
                : path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => $"\":(exclude){path.Replace("\"", "\\\"", StringComparison.Ordinal)}\"");
        return "-- . " + string.Join(" ", exclusions);
    }

    internal static string CreateFingerprint(
        string headCommit,
        string trackedDiff,
        IEnumerable<(string Path, string ContentHash)> untrackedFiles)
    {
        var payload = new StringBuilder();
        payload.AppendLine(headCommit.Trim());
        AppendWorktreePayload(payload, trackedDiff, untrackedFiles);

        return Hash(payload);
    }

    /// <summary>
    /// Creates a repository-content identity that deliberately excludes HEAD. Recovery corrections
    /// use it to prove that pre-existing local files are unchanged even when the correction itself
    /// creates one or more commits.
    /// </summary>
    internal static string CreateWorktreeFingerprint(
        string trackedDiff,
        IEnumerable<(string Path, string ContentHash)> untrackedFiles)
    {
        var payload = new StringBuilder();
        AppendWorktreePayload(payload, trackedDiff, untrackedFiles);
        return Hash(payload);
    }

    internal static string CreateWorktreeEntryFingerprint(
        string statusCode,
        string contentIdentity)
    {
        var payload = new StringBuilder();
        payload.Append(statusCode).Append('\0').Append(contentIdentity);
        return Hash(payload);
    }

    internal static bool MatchesWorktree(
        PlanRecoveryRepositorySnapshot expected,
        PlanRecoveryRepositorySnapshot actual)
    {
        if (!string.IsNullOrWhiteSpace(expected.WorktreeFingerprint) &&
            !string.IsNullOrWhiteSpace(actual.WorktreeFingerprint))
        {
            return string.Equals(
                       expected.WorktreeFingerprint,
                       actual.WorktreeFingerprint,
                       StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(expected.StatusSnapshot, actual.StatusSnapshot, StringComparison.Ordinal);
        }

        // Older durable snapshots predate the HEAD-independent fingerprint. They can establish an
        // unchanged worktree only while HEAD also remains at the exact captured repository state.
        return Matches(expected, actual);
    }

    private static void AppendWorktreePayload(
        StringBuilder payload,
        string trackedDiff,
        IEnumerable<(string Path, string ContentHash)> untrackedFiles)
    {
        payload.AppendLine(trackedDiff.Replace("\r\n", "\n", StringComparison.Ordinal));
        foreach (var file in untrackedFiles
                     .OrderBy(item => item.Path, StringComparer.Ordinal))
        {
            payload.Append(file.Path.Replace('\\', '/'))
                .Append('\0')
                .AppendLine(file.ContentHash);
        }
    }

    private static string Hash(StringBuilder payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload.ToString())))
            .ToLowerInvariant();

    internal static bool IsCurrent(
        PlanRecoveryDecisionEvidence? assessment,
        PlanRecoveryRepositorySnapshot snapshot) =>
        assessment is not null &&
        !string.IsNullOrWhiteSpace(assessment.HeadCommit) &&
        !string.IsNullOrWhiteSpace(assessment.RepositoryFingerprint) &&
        string.Equals(assessment.HeadCommit, snapshot.HeadCommit, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(
            assessment.RepositoryFingerprint,
            snapshot.Fingerprint,
            StringComparison.OrdinalIgnoreCase);

    internal static bool Matches(
        PlanRecoveryRepositorySnapshot expected,
        PlanRecoveryRepositorySnapshot actual) =>
        string.Equals(expected.HeadCommit, actual.HeadCommit, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(expected.Fingerprint, actual.Fingerprint, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(expected.StatusSnapshot, actual.StatusSnapshot, StringComparison.Ordinal);
}

internal enum PlanRecoveryCorrectionCompletionKind
{
    Invalid,
    NoRepositoryChanges,
    CommittedChanges,
}

internal sealed record PlanRecoveryCorrectionCompletionAssessment(
    PlanRecoveryCorrectionCompletionKind Kind,
    string? Error = null)
{
    internal bool CanRecord => Kind is
        PlanRecoveryCorrectionCompletionKind.NoRepositoryChanges or
        PlanRecoveryCorrectionCompletionKind.CommittedChanges;
}

/// <summary>
/// Classifies the repository outcome of a bounded correction. A correction can be meaningful
/// without changing the checkout (for example, deployment or read-only validation), but any local
/// files present before the correction must still match their captured content exactly.
/// </summary>
internal static class PlanRecoveryCorrectionCompletionPolicy
{
    internal static PlanRecoveryCorrectionCompletionAssessment Assess(
        PlanRecoveryRepositorySnapshot? baseline,
        PlanRecoveryRepositorySnapshot current,
        int correctionCommitCount,
        bool hasCommittedContentChanges = true)
    {
        if (correctionCommitCount < 0)
            return new(PlanRecoveryCorrectionCompletionKind.Invalid,
                "Git did not return a valid correction commit count.");

        if (correctionCommitCount > 0 && !hasCommittedContentChanges)
        {
            return new(PlanRecoveryCorrectionCompletionKind.Invalid,
                "The correction advanced HEAD without changing repository content. Do not create an empty or unrelated commit to satisfy recovery.");
        }

        if (baseline is null)
        {
            return correctionCommitCount > 0
                ? new(PlanRecoveryCorrectionCompletionKind.CommittedChanges)
                : new(PlanRecoveryCorrectionCompletionKind.Invalid,
                    "This legacy correction has no captured workspace baseline, so a no-change result cannot be verified safely.");
        }

        if (!PlanRecoveryAssessmentSnapshotPolicy.MatchesWorktree(baseline, current))
        {
            return new(PlanRecoveryCorrectionCompletionKind.Invalid,
                "The workspace changed relative to the correction baseline. Review only the new or modified task files before continuing.");
        }

        return correctionCommitCount == 0
            ? new(PlanRecoveryCorrectionCompletionKind.NoRepositoryChanges)
            : new(PlanRecoveryCorrectionCompletionKind.CommittedChanges);
    }
}

internal static class PlanRecoveryWorktreeBaselinePolicy
{
    internal static IReadOnlyList<string> SelectTaskRelativeDirtyPaths(
        PlanRecoveryRepositorySnapshot? baseline,
        PlanRecoveryRepositorySnapshot current,
        IReadOnlyList<string> currentDirtyPaths)
    {
        if (baseline is not null &&
            PlanRecoveryAssessmentSnapshotPolicy.MatchesWorktree(baseline, current))
            return [];

        if (baseline?.WorktreeEntries is null || current.WorktreeEntries is null)
            return currentDirtyPaths;

        var baselineEntries = baseline.WorktreeEntries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Path))
            .GroupBy(entry => Normalize(entry.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Last().Fingerprint,
                StringComparer.OrdinalIgnoreCase);
        var currentEntries = current.WorktreeEntries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Path))
            .GroupBy(entry => Normalize(entry.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Last().Fingerprint,
                StringComparer.OrdinalIgnoreCase);

        return currentDirtyPaths
            .Where(path =>
            {
                var normalized = Normalize(path);
                return !baselineEntries.TryGetValue(normalized, out var baselineFingerprint) ||
                       !currentEntries.TryGetValue(normalized, out var currentFingerprint) ||
                       !string.Equals(
                           baselineFingerprint,
                           currentFingerprint,
                           StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();
    }

    private static string Normalize(string path) =>
        path.Trim().Replace('\\', '/').TrimStart('.', '/');
}

using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SquadDash;

internal sealed record WorkspaceUpgradeBackupTarget(string Name, string RootPath);

internal sealed record WorkspaceUpgradeBackupEntry(
    string AbsolutePath,
    string Target,
    string RelativePath,
    bool Exists,
    bool IsDirectory,
    long? Size,
    string? Sha256,
    string? BackupRelativePath);

internal sealed record WorkspaceUpgradeRecoveryJournal(
    int SchemaVersion,
    string AttemptId,
    WorkspaceUpgradePreviewBinding Binding,
    string State,
    DateTimeOffset RecordedAt,
    IReadOnlyList<WorkspaceUpgradeBackupTarget> Targets,
    IReadOnlyList<WorkspaceUpgradeBackupEntry> Manifest,
    string? ErrorMessage)
{
    public IReadOnlyList<WorkspaceUpgradeFileChange> Changes { get; init; } = [];
    public WorkspaceUpgradeDryRunResult? Preview { get; init; }
    public bool HasPostSnapshot { get; init; }
    public IReadOnlyList<string> RestoredPaths { get; init; } = [];
    public WorkspaceUpgradeOutcome? Outcome { get; init; }
    public WorkspaceUpgradeOutcome? FailureCause { get; init; }
    public int? ApplyExitCode { get; init; }
    public bool DoctorSucceeded { get; init; }
    public bool IsInterrupted => State is "applying" or "interrupted" or "restoring";
    public bool CanRestore => Manifest.Count != 0 && State is not ("preparing" or "blocked");
}

internal enum WorkspaceUpgradeFileChangeKind { Unchanged, Changed, Added, Removed }

internal sealed record WorkspaceUpgradeFileChange(
    string AbsolutePath, WorkspaceUpgradeFileChangeKind Kind,
    WorkspaceUpgradeBackupEntry Before, WorkspaceUpgradeBackupEntry After);

internal sealed record WorkspaceUpgradeRestoreResult(
    bool Success, IReadOnlyList<string> Restored, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Errors)
{
    public string Summary => (Success ? "Workspace restore completed." :
        $"Workspace restore incomplete: {Conflicts.Count} conflicts, {Errors.Count} errors.") +
        " CLI package downgrade is not workspace rollback.";
}

internal sealed record WorkspaceUpgradeRecoveryPreparation(bool Prepared, string? ErrorMessage);

internal sealed class WorkspaceUpgradeRecoveryStore
{
    private readonly string _root;
    private readonly Action<string, string> _copyFile;

    internal WorkspaceUpgradeRecoveryStore(string? root = null, Action<string, string>? copyFile = null)
    {
        _root = Normalize(root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SquadDash", "WorkspaceUpgradeRecovery"));
        _copyFile = copyFile ?? CopyDurably;
    }

    internal WorkspaceUpgradeRecoveryJournal? Load(string workspaceDirectory)
    {
        var directory = WorkspaceStoreDirectory(workspaceDirectory);
        using var lease = Acquire(directory);
        return Read(directory, workspaceDirectory);
    }

    private static WorkspaceUpgradeRecoveryJournal? Read(string directory, string workspaceDirectory)
    {
        var path = Path.Combine(directory, "journal.json");
        try
        {
            CheckPath(path);
            using var stream = File.OpenRead(path);
            var journal = JsonSerializer.Deserialize<WorkspaceUpgradeRecoveryJournal>(stream)
                ?? throw new InvalidDataException("The upgrade recovery journal is empty.");
            if (journal.SchemaVersion != 1 || journal.Binding is null ||
                journal.Targets is null || journal.Manifest is null || journal.Changes is null ||
                !string.Equals(journal.Binding.WorkspaceDirectory, Normalize(workspaceDirectory),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The upgrade recovery journal has an unsupported schema or workspace.");
            return journal;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal IDisposable AcquireOperation(string workspace)
    {
        EnsureStoreOutsideTargets(ResolveTargets(Normalize(workspace)));
        var directory = WorkspaceStoreDirectory(workspace);
        var path = Path.Combine(directory, "operation.lock");
        CheckPath(path);
        Directory.CreateDirectory(directory);
        // File sharing, unlike a named mutex, has no thread affinity across await.
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal WorkspaceUpgradeRecoveryPreparation Prepare(
        ResolvedCliCandidate candidate,
        string workspaceDirectory,
        WorkspaceUpgradePreviewApproval approval)
    {
        var directory = WorkspaceStoreDirectory(workspaceDirectory);
        using var lease = Acquire(directory);
        WorkspaceUpgradeRecoveryJournal? journal = null;
        var mayWriteJournal = false;
        try
        {
            var validationError = approval.ValidateForApply(candidate, workspaceDirectory);
            if (validationError is not null)
                return new(false, validationError);

            var (targets, paths) = EstablishScope(approval);
            EnsureStoreOutsideTargets(targets);
            CheckPath(Path.Combine(directory, "journal.json"));
            var previous = Read(directory, workspaceDirectory);
            if (previous is not null && previous.State is not ("prepared" or "blocked" or "restored" or "verified"))
                return new(false, "An unresolved upgrade recovery journal must be restored or reviewed before another preparation.");
            if (previous?.State == "prepared")
            {
                var error = ValidatePreparedUnderLease(directory, candidate, workspaceDirectory, approval);
                return new(error is null, error);
            }
            if (previous?.State == "blocked" && previous.Manifest.Count != 0)
            {
                ValidateJournal(directory, previous);
                VerifyBackups(directory, previous);
                var (_, previousPaths) = EstablishScope(previous.Binding, previous.Preview, previous.Targets);
                if (previous.HasPostSnapshot ||
                    !previousPaths.SequenceEqual(previous.Manifest.Select(entry => entry.AbsolutePath)
                        .Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase) ||
                    previous.Manifest.Any(entry => Describe(entry.AbsolutePath, previous.Targets) != Bare(entry)))
                    return new(false, "The blocked attempt has unresolved workspace changes; its recovery evidence was retained.");
            }
            mayWriteJournal = true;
            journal = new(1, Guid.NewGuid().ToString("N"), approval.Binding, "preparing",
                DateTimeOffset.UtcNow, targets, [], null)
            {
                Preview = approval.Preview with { Approval = null }
            };
            Directory.CreateDirectory(directory);
            Save(directory, journal);

            var entries = new List<WorkspaceUpgradeBackupEntry>();
            var backupDirectory = Path.Combine(directory, journal.AttemptId);
            CheckPath(backupDirectory);
            Directory.CreateDirectory(backupDirectory);
            foreach (var path in paths)
            {
                var entry = Describe(path, targets);
                if (entry.Exists && !entry.IsDirectory)
                {
                    var relativeBackup = Path.Combine(journal.AttemptId, $"{entries.Count:D6}.bin");
                    var backupPath = Path.Combine(directory, relativeBackup);
                    _copyFile(path, backupPath);
                    using var copy = File.Open(backupPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    copy.Flush(flushToDisk: true);
                    if (copy.Length != entry.Size || Hash(copy) != entry.Sha256)
                        throw new IOException($"Backup verification failed for '{path}'.");
                    entry = entry with { BackupRelativePath = relativeBackup };
                }
                entries.Add(entry);
            }

            // Recheck both identity and the entire scoped snapshot before publishing readiness.
            validationError = approval.ValidateForApply(candidate, workspaceDirectory);
            if (validationError is not null)
                throw new InvalidDataException(validationError);
            var (currentTargets, currentPaths) = EstablishScope(approval);
            if (!targets.SequenceEqual(currentTargets) || !paths.SequenceEqual(currentPaths) ||
                entries.Any(entry => Describe(entry.AbsolutePath, targets) !=
                    entry with { BackupRelativePath = null }))
                throw new IOException("The backup scope changed during preparation. Generate a fresh preview.");

            Save(directory, journal with { State = "prepared", Manifest = entries });
            return new(true, null);
        }
        catch (Exception ex) when (IsPreparationFailure(ex))
        {
            var message = "Upgrade backup preparation is blocked: " + ex.Message +
                " Resolve the scope or backup storage problem, then generate and approve a fresh preview. " +
                "No upgrade command was run.";
            if (mayWriteJournal && journal is not null)
            {
                try
                {
                    Save(directory, journal with { State = "blocked", Manifest = [], ErrorMessage = message });
                }
                catch (Exception journalError) when (IsPreparationFailure(journalError))
                {
                    message += " The blocked journal could not be persisted: " + journalError.Message;
                }
            }
            approval.Invalidate(message);
            return new(false, message);
        }
    }

    private static (WorkspaceUpgradeBackupTarget[] Targets, string[] Paths) EstablishScope(
        WorkspaceUpgradePreviewApproval approval) => EstablishScope(approval.Binding, approval.Preview);

    private static (WorkspaceUpgradeBackupTarget[] Targets, string[] Paths) EstablishScope(
        WorkspaceUpgradePreviewBinding binding, WorkspaceUpgradeDryRunResult? preview,
        IReadOnlyList<WorkspaceUpgradeBackupTarget>? expectedTargets = null)
    {
        if (preview is not null && preview.Status != WorkspaceUpgradePreviewStatus.Complete)
            throw new InvalidDataException("A complete, available preview is required to establish mutation scope.");
        var targets = ResolveTargets(binding.WorkspaceDirectory);
        if (expectedTargets is not null && !targets.SequenceEqual(expectedTargets))
            throw new InvalidDataException("The resolved project/team targets changed; recovery cannot follow redirected state.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in ScopeRoots(binding, preview, targets))
            AddTree(root, paths);
        return (targets, paths.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static WorkspaceUpgradeBackupTarget[] ResolveTargets(string workspace)
    {
        workspace = Normalize(workspace);
        CheckPath(Path.Combine(workspace, ".squad", "config.json"));
        CheckPath(Path.Combine(workspace, ".ai-team", "config.json"));
        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace);
        if (layout is null || layout.RequiresReadOnly || !layout.IsTeamStateResolved)
            throw new InvalidDataException("The project/team target cannot be resolved safely. " + layout?.ResolutionReason);
        if (!IsWithin(layout.ProjectSquadFolderPath, workspace))
            throw new InvalidDataException("The project state is outside this checkout; its mutation scope is not qualified.");

        WorkspaceUpgradeBackupTarget[] targets =
        [
            new("workspace", workspace),
            new("project-state", Normalize(layout.ProjectSquadFolderPath)),
            new("team-state", Normalize(layout.TeamSquadFolderPath))
        ];
        foreach (var target in targets)
            CheckPath(target.RootPath);
        return targets;
    }

    private static IEnumerable<string> ScopeRoots(WorkspaceUpgradePreviewBinding binding,
        WorkspaceUpgradeDryRunResult? preview, IReadOnlyList<WorkspaceUpgradeBackupTarget> targets)
    {
        var workspace = binding.WorkspaceDirectory;
        var project = targets.Single(target => target.Name == "project-state").RootPath;
        yield return project;
        yield return targets.Single(target => target.Name == "team-state").RootPath;
        foreach (var reportedPath in (preview?.SafeAdditionsOrRefreshes ?? [])
                     .Concat(preview?.TrackedLocalChangesAtRisk ?? [])
                     .Concat(preview?.GeneratedFilesAtRisk ?? [])
                     .Concat(WorkspaceUpgradeReferencePreview.Load().Paths))
        {
            if (string.IsNullOrWhiteSpace(reportedPath) || Path.IsPathRooted(reportedPath) ||
                reportedPath.Contains(':'))
                throw new InvalidDataException($"The preview path is not a bounded relative path: '{reportedPath}'.");
            var path = WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(workspace, reportedPath);
            if (path is null ||
                !(IsWithin(path, project) ||
                  IsWithin(path, Path.Combine(workspace, ".github"))) ||
                path.Split(Path.DirectorySeparatorChar).Any(segment =>
                    segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"The preview path escapes the allowed managed roots: '{reportedPath}'.");
            yield return path;
        }
        // The qualified coordinator contract can create this sidecar when preserving local edits.
        yield return Path.Combine(workspace, ".github", "agents", "squad.agent.md.local-backup");
    }

    internal string? ValidatePrepared(ResolvedCliCandidate candidate, string workspace,
        WorkspaceUpgradePreviewApproval approval, bool applyingMarkerWritten = false)
    {
        var directory = WorkspaceStoreDirectory(workspace);
        using var lease = Acquire(directory);
        return ValidatePreparedUnderLease(directory, candidate, workspace, approval, applyingMarkerWritten);
    }

    private string? ValidatePreparedUnderLease(string directory, ResolvedCliCandidate candidate, string workspace,
        WorkspaceUpgradePreviewApproval approval, bool applyingMarkerWritten = false)
    {
        try
        {
            var journal = Require(directory, workspace);
            if (journal.State != (applyingMarkerWritten ? "applying" : "prepared") ||
                journal.HasPostSnapshot || journal.Binding != approval.Binding)
                return "The recovery journal is not prepared for this approval. Generate a fresh preview.";
            var error = approval.ValidateForApply(candidate, workspace);
            if (error is not null)
                return error;
            var (_, paths) = EstablishScope(approval.Binding, approval.Preview, journal.Targets);
            ValidateJournal(directory, journal);
            if (!paths.SequenceEqual(journal.Manifest.Select(entry => entry.AbsolutePath)
                    .Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase) ||
                journal.Manifest.Any(entry => Describe(entry.AbsolutePath, journal.Targets) != Bare(entry)))
                return "The complete prepared snapshot changed. Generate a fresh preview.";
            VerifyBackups(directory, journal);
            return null;
        }
        catch (Exception ex) when (IsPreparationFailure(ex))
        {
            return "Prepared recovery validation failed: " + ex.Message;
        }
    }

    internal WorkspaceUpgradeRecoveryJournal SetState(string workspace, string state, string? error = null,
        WorkspaceUpgradeResult? result = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        var directory = WorkspaceStoreDirectory(workspace);
        using var lease = Acquire(directory);
        var journal = Require(directory, workspace);
        journal = journal with
        {
            State = state, ErrorMessage = error ?? journal.ErrorMessage,
            RecordedAt = DateTimeOffset.UtcNow,
            Outcome = result?.Outcome ?? journal.Outcome,
            FailureCause = result is null ? journal.FailureCause : result.FailureCause,
            ApplyExitCode = result is null ? journal.ApplyExitCode : result.ExitCode,
            DoctorSucceeded = result?.DoctorSucceeded ?? journal.DoctorSucceeded
        };
        Save(directory, journal);
        return journal;
    }

    internal WorkspaceUpgradeRecoveryJournal CapturePostState(string workspace, string state, string? error = null)
    {
        var directory = WorkspaceStoreDirectory(workspace);
        using var lease = Acquire(directory);
        var journal = Require(directory, workspace);
        if (journal.State is "restoring" or "restored" or "restore-conflicts")
            throw new InvalidOperationException("Post-apply evidence cannot be replaced after restore.");
        ValidateJournal(directory, journal);
        var (targets, paths) = EstablishScope(journal.Binding, journal.Preview, journal.Targets);
        var originals = journal.Manifest.ToDictionary(entry => entry.AbsolutePath, StringComparer.OrdinalIgnoreCase);
        var changes = paths.Concat(originals.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).Select(path =>
            {
                var after = Describe(path, targets);
                var before = originals.GetValueOrDefault(path) ?? Absent(after);
                return new WorkspaceUpgradeFileChange(path, ChangeKind(before, after), before, after);
            }).ToArray();
        if (!ResolveTargets(workspace).SequenceEqual(targets))
            throw new InvalidDataException("Recovery targets changed during post-state capture.");
        if (journal.HasPostSnapshot && !journal.Changes.SequenceEqual(changes))
            throw new InvalidDataException("The captured post-state changed. Original recovery evidence has been retained.");
        journal = journal with
        {
            State = state, ErrorMessage = error ?? journal.ErrorMessage, Changes = changes,
            HasPostSnapshot = true, RecordedAt = DateTimeOffset.UtcNow
        };
        Save(directory, journal);
        return journal;
    }

    internal WorkspaceUpgradeRestoreResult Restore(string workspace, CancellationToken cancellationToken = default)
    {
        var restored = new List<string>();
        var conflicts = new List<string>();
        var errors = new List<string>();
        var directory = WorkspaceStoreDirectory(workspace);
        using var lease = Acquire(directory);
        WorkspaceUpgradeRecoveryJournal? journal = null;
        try
        {
            journal = Require(directory, workspace);
            if (!journal.CanRestore)
                throw new InvalidOperationException("This recovery journal has no restorable manifest.");
            ValidateJournal(directory, journal);
            VerifyBackups(directory, journal);
            cancellationToken.ThrowIfCancellationRequested();
            journal = journal with { State = "restoring", RecordedAt = DateTimeOffset.UtcNow };
            Save(directory, journal);
            var changes = journal.HasPostSnapshot ? journal.Changes : WithoutPostEvidence(journal);
            // Recreate original directories first; delete newly added empty directories last.
            foreach (var change in changes.OrderBy(change =>
                         change.Before.IsDirectory ? 0 : change.After.IsDirectory ? 2 : 1)
                         .ThenBy(change => change.After.IsDirectory && !change.Before.Exists
                             ? -change.AbsolutePath.Length : change.AbsolutePath.Length))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!ResolveTargets(workspace).SequenceEqual(journal.Targets))
                        throw new InvalidDataException("Recovery targets changed; restore stopped.");
                    if (RestoreEntry(directory, journal, change))
                        restored.Add(change.AbsolutePath);
                    else
                        conflicts.Add(change.AbsolutePath);
                }
                catch (Exception ex) when (IsPreparationFailure(ex))
                {
                    errors.Add(change.AbsolutePath + ": " + ex.Message);
                }
                journal = journal with
                {
                    RestoredPaths = journal.RestoredPaths.Concat(restored)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    ErrorMessage = JoinErrors(journal.ErrorMessage, errors),
                    RecordedAt = DateTimeOffset.UtcNow
                };
                Save(directory, journal);
            }
            journal = journal with
            {
                State = conflicts.Count == 0 && errors.Count == 0 ? "restored" : "restore-conflicts",
                ErrorMessage = JoinErrors(journal.ErrorMessage, errors.Concat(
                    conflicts.Select(path => "Restore conflict: " + path)))
            };
            Save(directory, journal);
        }
        catch (Exception ex) when (IsPreparationFailure(ex))
        {
            errors.Add(ex.Message);
            // Validation failure must not rewrite a potentially tampered journal.
        }
        return new(conflicts.Count == 0 && errors.Count == 0, restored, conflicts, errors);
    }

    private static IReadOnlyList<WorkspaceUpgradeFileChange> WithoutPostEvidence(
        WorkspaceUpgradeRecoveryJournal journal)
    {
        var (_, paths) = EstablishScope(journal.Binding, journal.Preview, journal.Targets);
        var originals = journal.Manifest.ToDictionary(entry => entry.AbsolutePath, StringComparer.OrdinalIgnoreCase);
        return paths.Concat(originals.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Select(path =>
        {
            var before = originals.GetValueOrDefault(path) ?? Absent(Describe(path, journal.Targets));
            return new WorkspaceUpgradeFileChange(path, WorkspaceUpgradeFileChangeKind.Unchanged, before, Bare(before));
        }).ToArray();
    }

    private static string? JoinErrors(string? original, IEnumerable<string> errors)
    {
        var messages = errors.Prepend(original).Where(message => !string.IsNullOrWhiteSpace(message)).Distinct();
        var result = string.Join(Environment.NewLine, messages);
        return result.Length == 0 ? null : result;
    }

    private static WorkspaceUpgradeRecoveryJournal Require(string directory, string workspace) =>
        Read(directory, workspace) ?? throw new InvalidDataException("No upgrade recovery journal exists.");

    private static WorkspaceUpgradeBackupEntry Bare(WorkspaceUpgradeBackupEntry entry) =>
        entry with { BackupRelativePath = null };

    private static WorkspaceUpgradeBackupEntry Absent(WorkspaceUpgradeBackupEntry entry) =>
        entry with { Exists = false, IsDirectory = false, Size = null, Sha256 = null, BackupRelativePath = null };

    private static WorkspaceUpgradeFileChangeKind ChangeKind(
        WorkspaceUpgradeBackupEntry before, WorkspaceUpgradeBackupEntry after) =>
        Bare(before) == Bare(after) ? WorkspaceUpgradeFileChangeKind.Unchanged :
        !before.Exists ? WorkspaceUpgradeFileChangeKind.Added :
        !after.Exists ? WorkspaceUpgradeFileChangeKind.Removed : WorkspaceUpgradeFileChangeKind.Changed;

    private void ValidateJournal(string directory, WorkspaceUpgradeRecoveryJournal journal)
    {
        if (!Guid.TryParseExact(journal.AttemptId, "N", out _) || journal.RestoredPaths is null)
            throw new InvalidDataException("Invalid recovery attempt.");
        var targets = ResolveTargets(journal.Binding.WorkspaceDirectory);
        if (!targets.SequenceEqual(journal.Targets))
            throw new InvalidDataException("The resolved project/team targets changed; recovery cannot follow redirected state.");
        EnsureStoreOutsideTargets(targets);
        var roots = ScopeRoots(journal.Binding, journal.Preview, targets).ToArray();
        void ValidateEntry(WorkspaceUpgradeBackupEntry entry)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.AbsolutePath) ||
                !Path.IsPathFullyQualified(entry.AbsolutePath) ||
                !string.Equals(Normalize(entry.AbsolutePath), entry.AbsolutePath, StringComparison.OrdinalIgnoreCase) ||
                !roots.Any(root => IsWithin(entry.AbsolutePath, root)) ||
                entry.AbsolutePath.Split(Path.DirectorySeparatorChar).Any(segment =>
                    segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("A journal entry escapes the bounded recovery scope.");
            var target = targets.LastOrDefault(target => IsWithin(entry.AbsolutePath, target.RootPath));
            if (target is null || entry.Target != target.Name ||
                entry.RelativePath != Path.GetRelativePath(target.RootPath, entry.AbsolutePath) ||
                entry.RelativePath.Contains(':') ||
                (entry.Exists && !entry.IsDirectory
                    ? entry.Size is null or < 0 || entry.Sha256 is null ||
                      entry.Sha256.Length != 64 || !entry.Sha256.All(Uri.IsHexDigit)
                    : entry.Size is not null || entry.Sha256 is not null || (!entry.Exists && entry.IsDirectory)))
                throw new InvalidDataException("Invalid recovery entry metadata.");
            CheckPath(entry.AbsolutePath);
            if (entry.BackupRelativePath is not null)
                _ = BackupPath(directory, journal, entry);
        }
        var originals = new Dictionary<string, WorkspaceUpgradeBackupEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in journal.Manifest)
        {
            ValidateEntry(entry);
            if (!originals.TryAdd(entry.AbsolutePath, entry))
                throw new InvalidDataException("Duplicate recovery manifest path.");
            if (entry.Exists && !entry.IsDirectory && entry.BackupRelativePath is null)
                throw new InvalidDataException("A recovery file is missing its backup reference.");
        }
        if (!journal.HasPostSnapshot && journal.Changes.Count != 0)
            throw new InvalidDataException("Incomplete post-state evidence.");
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in journal.Changes)
        {
            if (change is null || !changed.Add(change.AbsolutePath))
                throw new InvalidDataException("Duplicate or invalid recovery change.");
            ValidateEntry(change.Before);
            ValidateEntry(change.After);
            if (change.AbsolutePath != change.Before.AbsolutePath || change.AbsolutePath != change.After.AbsolutePath ||
                change.After.BackupRelativePath is not null || change.Kind != ChangeKind(change.Before, change.After) ||
                (originals.TryGetValue(change.AbsolutePath, out var original)
                    ? change.Before != original : change.Before != Absent(change.Before)))
                throw new InvalidDataException("Post-state evidence does not match the original manifest.");
        }
        if (journal.HasPostSnapshot && originals.Keys.Any(path => !changed.Contains(path)))
            throw new InvalidDataException("Post-state evidence omits original paths.");
    }

    private static string BackupPath(string directory, WorkspaceUpgradeRecoveryJournal journal,
        WorkspaceUpgradeBackupEntry entry)
    {
        var relative = entry.BackupRelativePath;
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':') ||
            relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "." or ".."))
            throw new InvalidDataException("Invalid recovery backup path.");
        var path = Normalize(Path.Combine(directory, relative));
        if (!IsWithin(path, Path.Combine(directory, journal.AttemptId)) ||
            Path.GetDirectoryName(path) != Path.Combine(directory, journal.AttemptId) ||
            Path.GetExtension(path) != ".bin")
            throw new InvalidDataException("A recovery backup escapes its attempt directory.");
        CheckPath(path);
        return path;
    }

    private static FileStream OpenBackup(string directory, WorkspaceUpgradeRecoveryJournal journal,
        WorkspaceUpgradeBackupEntry entry)
    {
        var path = BackupPath(directory, journal, entry);
        using var parents = PinParents(path);
        if (!parents.Complete)
            throw new IOException("A recovery backup parent directory is missing.");
        var stream = new FileStream(OpenNative(path, 0x80000000, 1), FileAccess.Read);
        try
        {
            if (!Matches(stream, entry))
                throw new InvalidDataException("Backup verification failed for '" + entry.AbsolutePath + "'.");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static void VerifyBackups(string directory, WorkspaceUpgradeRecoveryJournal journal)
    {
        foreach (var entry in journal.Manifest.Where(entry => entry.Exists && !entry.IsDirectory))
        {
            using var backup = OpenBackup(directory, journal, entry);
        }
    }

    private static bool Matches(Stream stream, WorkspaceUpgradeBackupEntry entry)
    {
        stream.Position = 0;
        return entry.Exists && !entry.IsDirectory && stream.Length == entry.Size && Hash(stream) == entry.Sha256;
    }

    private static bool RestoreEntry(string directory, WorkspaceUpgradeRecoveryJournal journal,
        WorkspaceUpgradeFileChange change)
    {
        var before = change.Before;
        var after = change.After;
        using var parents = PinParents(change.AbsolutePath);
        var current = Describe(change.AbsolutePath, journal.Targets);
        if (current == Bare(before))
            return true;
        if (!journal.HasPostSnapshot || current != after)
            return false;
        if (!parents.Complete)
            return false;
        if (before.Exists && after.Exists && before.IsDirectory != after.IsDirectory)
            return false;
        if (!before.Exists)
        {
            if (!OperatingSystem.IsWindows())
                return false;
            using var handle = OpenNative(change.AbsolutePath, 0x80000000 | 0x00010000, 0,
                expectedDirectory: after.IsDirectory);
            if (after.IsDirectory)
            {
                // The kernel's empty-directory check and disposition are one operation.
                return DeleteHandle(handle, nonEmptyIsConflict: true);
            }
            else
            {
                using var stream = new FileStream(handle, FileAccess.Read);
                if (!Matches(stream, after))
                    return false;
                DeleteHandle(handle);
            }
            return true;
        }
        if (before.IsDirectory)
        {
            if (!Directory.Exists(Path.GetDirectoryName(before.AbsolutePath)))
                return false;
            Directory.CreateDirectory(before.AbsolutePath);
            CheckPath(before.AbsolutePath);
            return true;
        }
        using var backup = OpenBackup(directory, journal, before);
        using var output = after.Exists
            ? new FileStream(OpenNative(before.AbsolutePath, 0xC0000000, 0), FileAccess.ReadWrite)
            : new FileStream(before.AbsolutePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        // Existing-file comparison and mutation share a single non-shareable handle.
        if (after.Exists && !Matches(output, after))
            return Matches(output, before);
        CheckPath(before.AbsolutePath);
        output.Position = 0;
        backup.CopyTo(output);
        output.SetLength(backup.Length);
        output.Flush(flushToDisk: true);
        return true;
    }

    // Keep every existing parent unrenamable while operating on its child.
    private static HandlePins PinParents(string path)
    {
        var pins = new HandlePins();
        try
        {
            var parents = new Stack<string>();
            for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                parents.Push(parent);
            foreach (var parent in parents)
            {
                CheckPath(parent);
                if (!Directory.Exists(parent))
                {
                    pins.Complete = false;
                    break;
                }
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("Race-safe workspace restore requires Windows directory handles.");
                pins.Handles.Add(OpenNative(parent, 0x80, 1));
            }
            return pins;
        }
        catch { pins.Dispose(); throw; }
    }

    private sealed class HandlePins : IDisposable
    {
        internal List<SafeFileHandle> Handles { get; } = [];
        internal bool Complete { get; set; } = true;
        public void Dispose()
        {
            for (var i = Handles.Count - 1; i >= 0; i--)
                Handles[i].Dispose();
        }
    }

    private static SafeFileHandle OpenNative(string path, uint access, uint share, bool? expectedDirectory = null)
    {
        var handle = CreateFileW(path, access, share, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Cannot lock recovery path '{path}'.", new Win32Exception(error));
        }
        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw new IOException("Cannot inspect locked recovery path.", new Win32Exception(Marshal.GetLastWin32Error()));
            if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 || info.Links > 1)
                throw new IOException("Recovery cannot mutate linked filesystem objects.");
            if (access == 0x80 && (info.Attributes & (uint)FileAttributes.Directory) == 0)
                throw new IOException("A recovery parent is no longer a directory.");
            if (expectedDirectory is { } directory &&
                ((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory)
                throw new IOException("The recovery path changed type before it could be locked.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static bool DeleteHandle(SafeFileHandle handle, bool nonEmptyIsConflict = false)
    {
        var disposition = 1;
        if (!SetFileInformationByHandle(handle, 4, ref disposition, sizeof(int)))
        {
            var error = Marshal.GetLastWin32Error();
            if (nonEmptyIsConflict && error == 145)
                return false;
            throw new IOException("Cannot safely remove the added recovery path.",
                new Win32Exception(error));
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref int information, int size);

    private void EnsureStoreOutsideTargets(IEnumerable<WorkspaceUpgradeBackupTarget> targets)
    {
        CheckPath(_root);
        foreach (var target in targets)
            if (IsWithin(_root, target.RootPath) || IsWithin(target.RootPath, _root))
                throw new InvalidDataException("Backup storage must be separate from the workspace and all resolved targets.");
    }

    private static void AddTree(string path, HashSet<string> paths)
    {
        path = Normalize(path);
        CheckPath(path);
        if (!paths.Add(path))
            return;
        if (Attributes(path) is { } attributes && (attributes & FileAttributes.Directory) != 0)
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
                AddTree(child, paths);
    }

    private static WorkspaceUpgradeBackupEntry Describe(
        string path, IReadOnlyList<WorkspaceUpgradeBackupTarget> targets)
    {
        CheckPath(path);
        var target = targets.LastOrDefault(target => IsWithin(path, target.RootPath))
            ?? throw new InvalidDataException($"No resolved backup target contains '{path}'.");
        var attributes = Attributes(path);
        var directory = attributes.HasValue && (attributes.Value & FileAttributes.Directory) != 0;
        long? size = null;
        string? hash = null;
        if (attributes.HasValue && !directory)
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            size = stream.Length;
            hash = Hash(stream);
        }
        return new(path, target.Name, Path.GetRelativePath(target.RootPath, path),
            attributes.HasValue, directory, size, hash, null);
    }

    private static void CheckPath(string path)
    {
        var current = Normalize(path);
        if (current.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.EndsWith(' ') || segment.EndsWith('.')))
            throw new InvalidDataException("Recovery paths cannot contain ambiguous Windows path components.");
        var isLeaf = true;
        while (true)
        {
            var attributes = Attributes(current);
            if (attributes is not null &&
                ((attributes & FileAttributes.ReparsePoint) != 0 ||
                 (!isLeaf && (attributes & FileAttributes.Directory) == 0)))
                throw new IOException($"Backup scope cannot follow a reparse point or non-directory parent: '{current}'.");
            var parent = Path.GetDirectoryName(current);
            if (parent is null)
                return;
            current = parent;
            isLeaf = false;
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void CopyDurably(string source, string destination)
    {
        using var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }

    private static void Save(string directory, WorkspaceUpgradeRecoveryJournal journal)
    {
        CheckPath(Path.Combine(directory, "journal.json"));
        JsonFileStorage.AtomicWritePreservingPrevious(Path.Combine(directory, "journal.json"), journal);
    }

    private string WorkspaceStoreDirectory(string workspaceDirectory) =>
        Path.Combine(_root, Key(Normalize(workspaceDirectory)));

    private static MutexLease Acquire(string directory) =>
        MutexLease.Acquire(@"Local\SquadDash.WorkspaceUpgradeRecovery." + Key(directory));

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static string Key(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));
    private static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));
    private static bool IsWithin(string path, string root)
    {
        path = Normalize(path);
        root = Normalize(root);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
    private static bool IsPreparationFailure(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or NotSupportedException or JsonException or System.Security.SecurityException;
}

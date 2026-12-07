using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
    string? ErrorMessage);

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
        var path = Path.Combine(directory, "journal.json");
        try
        {
            CheckPath(path);
            using var stream = File.OpenRead(path);
            var journal = JsonSerializer.Deserialize<WorkspaceUpgradeRecoveryJournal>(stream)
                ?? throw new InvalidDataException("The upgrade recovery journal is empty.");
            if (journal.SchemaVersion != 1 ||
                !string.Equals(journal.Binding.WorkspaceDirectory, Normalize(workspaceDirectory),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The upgrade recovery journal has an unsupported schema or workspace.");
            return journal;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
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
            mayWriteJournal = true;
            journal = new(1, Guid.NewGuid().ToString("N"), approval.Binding, "preparing",
                DateTimeOffset.UtcNow, targets, [], null);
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
        WorkspaceUpgradePreviewApproval approval)
    {
        if (approval.Preview.Status != WorkspaceUpgradePreviewStatus.Complete)
            throw new InvalidDataException("A complete, available preview is required to establish mutation scope.");
        var workspace = approval.Binding.WorkspaceDirectory;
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
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddTree(layout.ProjectSquadFolderPath, paths);
        AddTree(layout.TeamSquadFolderPath, paths);
        foreach (var reportedPath in approval.Preview.SafeAdditionsOrRefreshes
                     .Concat(approval.Preview.TrackedLocalChangesAtRisk)
                     .Concat(approval.Preview.GeneratedFilesAtRisk)
                     .Concat(WorkspaceUpgradeReferencePreview.Load().Paths))
        {
            if (string.IsNullOrWhiteSpace(reportedPath) || Path.IsPathRooted(reportedPath) ||
                reportedPath.Contains(':'))
                throw new InvalidDataException($"The preview path is not a bounded relative path: '{reportedPath}'.");
            var path = WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(workspace, reportedPath);
            if (path is null ||
                !(IsWithin(path, layout.ProjectSquadFolderPath) ||
                  IsWithin(path, Path.Combine(workspace, ".github"))) ||
                path.Split(Path.DirectorySeparatorChar).Any(segment =>
                    segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"The preview path escapes the allowed managed roots: '{reportedPath}'.");
            AddTree(path, paths);
        }
        // The qualified coordinator contract can create this sidecar when preserving local edits.
        AddTree(Path.Combine(workspace, ".github", "agents", "squad.agent.md.local-backup"), paths);
        return (targets, paths.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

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
            ArgumentException or NotSupportedException or System.Security.SecurityException;
}

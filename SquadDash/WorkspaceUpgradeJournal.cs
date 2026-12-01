using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SquadDash;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class WorkspaceUpgradeJournal
{
    [JsonRequired]
    public int SchemaVersion { get; set; } = 1;
    [JsonRequired]
    public string Workspace { get; set; } = "";
    [JsonRequired]
    public string Stage { get; set; } = "BackupReady";
    [JsonRequired]
    public string Message { get; set; } = "";
    [JsonRequired]
    public string CandidateIdentity { get; set; } = "";
    [JsonRequired]
    public string SourceFingerprint { get; set; } = "";
    [JsonRequired]
    public string BackupDirectory { get; set; } = "";
    [JsonRequired]
    public WorkspaceUpgradeSnapshot Before { get; set; } = null!;
    [JsonRequired]
    public WorkspaceUpgradeSnapshot Expected { get; set; } = null!;
    [JsonRequired]
    public string BeforeFingerprint { get; set; } = "";
    [JsonRequired]
    public string ExpectedFingerprint { get; set; } = "";
    [JsonRequired]
    public string StandardOutput { get; set; } = "";
    [JsonRequired]
    public string StandardError { get; set; } = "";
    [JsonRequired]
    public List<string> Warnings { get; set; } = [];

    internal bool Terminal => Stage is "Succeeded" or "Recovered";
    internal string CommandDirectory => BackupDirectory + "-commands";
    internal string OperationId => Path.GetFileName(BackupDirectory)["backup-".Length..];
    internal WorkspaceUpgradeRecoveryState State(string path) =>
        new(Stage, Message, !Terminal, path, OperationId)
        {
            CandidateIdentity = CandidateIdentity,
            StandardOutput = ReadDiagnostics(CommandDirectory, ".stdout.log", StandardOutput),
            StandardError = ReadDiagnostics(CommandDirectory, ".stderr.log", StandardError),
            Warnings = Warnings.ToArray()
        };

    private static string ReadDiagnostics(string directory, string suffix, string fallback)
    {
        WorkspaceUpgradeSnapshot.AssertSafePath(directory);
        if (!Directory.Exists(directory))
            return fallback;
        var files = Directory.EnumerateFiles(directory, "command-*" + suffix).Order(StringComparer.Ordinal).ToArray();
        if (files.Length == 0)
            return fallback;
        return string.Join(Environment.NewLine, files.Select(path =>
            Path.GetFileName(path) + Environment.NewLine +
            Encoding.UTF8.GetString(WorkspaceUpgradeSnapshot.ReadFileBytes(path))));
    }

    internal static string DirectoryFor(string storageRoot, string workspace) =>
        Path.Combine(storageRoot, WorkspaceUpgradeSnapshot.Hash(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)).ToUpperInvariant())));

    internal static WorkspaceUpgradeJournal? Read(string directory, string workspace)
    {
        var path = Path.Combine(directory, "journal.json");
        byte[] bytes;
        try { bytes = WorkspaceUpgradeSnapshot.ReadFileBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using var document = JsonDocument.Parse(bytes);
        RejectDuplicateProperties(document.RootElement);
        var journal = document.RootElement.Deserialize<WorkspaceUpgradeJournal>()
            ?? throw new InvalidOperationException("Upgrade journal is empty; manual recovery is required.");
        journal.Validate(directory, workspace);
        journal.ValidateRecoveryPathsAndBackup();
        return journal;
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidOperationException($"Duplicate property in upgrade journal: {property.Name}");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                RejectDuplicateProperties(item);
    }

    private void Validate(string directory, string workspace)
    {
        if (SchemaVersion != 1 || Stage is not ("BackupReady" or "Applying" or "Applied" or "Validating" or
            "Succeeded" or "Recovered" or "Recovering" or "ApplyFailed" or "ApplyDrift" or "DoctorFailed" or
            "ValidationDrift" or "BlockedBeforeApply" or "Cancelled" or "Interrupted"))
            throw new InvalidOperationException("Upgrade journal schema or stage is unsupported; manual recovery is required.");
        if (string.IsNullOrWhiteSpace(Workspace) || !Path.IsPathFullyQualified(Workspace) ||
            !string.Equals(Workspace, Path.GetFullPath(Workspace), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Workspace, Path.GetFullPath(workspace), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Upgrade journal workspace does not match.");
        if (Message is null || string.IsNullOrWhiteSpace(CandidateIdentity) || string.IsNullOrWhiteSpace(SourceFingerprint) ||
            StandardOutput is null || StandardError is null || Warnings is null || Warnings.Any(w => w is null))
            throw new InvalidOperationException("Upgrade journal metadata is incomplete.");
        var ownedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.IsNullOrWhiteSpace(BackupDirectory) || !Path.IsPathFullyQualified(BackupDirectory))
            throw new InvalidOperationException("Upgrade backup path is not owned by this journal.");
        var name = Path.GetFileName(BackupDirectory);
        if (!name.StartsWith("backup-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name["backup-".Length..], "N", out var id) ||
            name != "backup-" + id.ToString("N") ||
            !string.Equals(BackupDirectory, Path.GetFullPath(BackupDirectory), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(BackupDirectory, Path.Combine(ownedDirectory, name), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Upgrade backup path is not owned by this journal.");
        ValidateSnapshots();
        if (BeforeFingerprint != Before.Fingerprint || ExpectedFingerprint != Expected.Fingerprint)
            throw new InvalidOperationException("Upgrade journal snapshot fingerprint mismatch; manual recovery is required.");
    }

    private void ValidateSnapshots()
    {
        if (Before is null || Expected is null)
            throw new InvalidOperationException("Upgrade journal requires complete Before and Expected snapshots.");
        foreach (var snapshot in new[] { Before, Expected })
        {
            snapshot.ValidateEntries();
            foreach (var path in snapshot.Entries.Keys)
            {
                if (!WorkspaceUpgradeSnapshot.IsWorkspacePath(path))
                    throw new InvalidOperationException($"Upgrade journal path is outside snapshot scope: {path}");
                for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                    if (WorkspaceUpgradeSnapshot.IsWorkspacePath(parent) &&
                        snapshot.Entries.GetValueOrDefault(parent) != "directory")
                        throw new InvalidOperationException($"Upgrade snapshot is missing its parent directory: {parent}");
            }
        }
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Before.Entries.Keys.Union(Expected.Entries.Keys))
        {
            if (paths.TryGetValue(path, out var existing) && existing != path)
                throw new InvalidOperationException($"Aliased paths across upgrade snapshots: {path}");
            paths[path] = path;
        }
    }

    private void ValidateRecoveryPathsAndBackup()
    {
        WorkspaceUpgradeSnapshot.AssertSafePath(Workspace);
        WorkspaceUpgradeSnapshot.AssertSafePath(BackupDirectory);
        foreach (var path in Before.Entries.Keys.Union(Expected.Entries.Keys))
        {
            WorkspaceUpgradeSnapshot.Resolve(Workspace, path);
            WorkspaceUpgradeSnapshot.Resolve(BackupDirectory, path);
        }
        // Capture independently: iterating Before alone cannot detect omitted originals.
        if (WorkspaceUpgradeSnapshot.Capture(BackupDirectory).Fingerprint != Before.Fingerprint)
            throw new InvalidOperationException("Recovery backup snapshot does not exactly match Before. Backup retained.");
        var physical = new SortedDictionary<string, string>(Before.Entries, StringComparer.Ordinal);
        foreach (var path in Before.Entries.Keys)
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                physical.TryAdd(parent, "directory");
        // CopyTo creates these empty directories so git recognizes the preview repository.
        if (Before.Entries.TryGetValue(@".git\HEAD", out var head) && head != "directory")
        {
            physical.TryAdd(@".git\objects", "directory");
            physical.TryAdd(@".git\refs", "directory");
        }
        if (!WorkspaceUpgradeSnapshot.CaptureTree(BackupDirectory).Entries.SequenceEqual(physical))
            throw new InvalidOperationException("Recovery backup contains missing, altered, or unexpected entries. Backup retained.");
    }

    internal void Save(string directory)
    {
        ValidateSnapshots();
        if (BeforeFingerprint == "") BeforeFingerprint = Before.Fingerprint;
        if (ExpectedFingerprint == "") ExpectedFingerprint = Expected.Fingerprint;
        Validate(directory, Workspace);
        WorkspaceUpgradeSnapshot.AssertSafePath(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "journal.json");
        WorkspaceUpgradeSnapshot.AssertSafePath(path);
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    internal static FileStream Lock(string directory)
    {
        WorkspaceUpgradeSnapshot.AssertSafePath(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "operation.lock");
        WorkspaceUpgradeSnapshot.AssertSafePath(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal void Materialize(string directory, string isolated, Action<string>? beforeWrite = null)
    {
        Validate(directory, Workspace);
        ValidateRecoveryPathsAndBackup();
        if (Stage != "Applying" || WorkspaceUpgradeSnapshot.Capture(isolated).Fingerprint != Expected.Fingerprint)
            throw new InvalidOperationException("Only the verified isolated apply can be materialized.");
        var changes = Expected.ChangesFrom(Before).ToArray();
        // Reject type changes rather than introduce destructive file/directory swaps.
        foreach (var path in changes)
        {
            var original = Before.Entries.GetValueOrDefault(path);
            var proposed = Expected.Entries.GetValueOrDefault(path);
            if (original is not null && proposed is not null &&
                (original == "directory") != (proposed == "directory"))
                throw new InvalidOperationException($"Upgrade requires manual file/directory reconciliation at {path}.");
        }
        foreach (var path in changes.OrderBy(p => Expected.Entries.GetValueOrDefault(p) is null ? 1 : 0)
                     .ThenBy(p => Expected.Entries.GetValueOrDefault(p) is null ? -p.Length : p.Length))
        {
            beforeWrite?.Invoke(path);
            var target = WorkspaceUpgradeSnapshot.Resolve(Workspace, path);
            var original = Before.Entries.GetValueOrDefault(path);
            var proposed = Expected.Entries.GetValueOrDefault(path);
            if (proposed == "directory")
            {
                WorkspaceUpgradeSnapshot.CreateNewDirectory(target);
            }
            else if (proposed is null)
            {
                if (original == "directory")
                    WorkspaceUpgradeSnapshot.DeleteExpectedDirectory(target);
                else
                    WorkspaceUpgradeSnapshot.DeleteExpectedFile(target, original!);
            }
            else
            {
                var bytes = WorkspaceUpgradeSnapshot.ReadFileBytes(WorkspaceUpgradeSnapshot.Resolve(isolated, path));
                if (WorkspaceUpgradeSnapshot.Hash(bytes) != proposed)
                    throw new InvalidOperationException($"Isolated apply changed before materialization: {path}");
                WorkspaceUpgradeSnapshot.WriteExpectedFile(target, original, bytes);
            }
        }
        if (WorkspaceUpgradeSnapshot.Capture(Workspace).Fingerprint != Expected.Fingerprint)
            throw new InvalidOperationException("Workspace changed during materialization. Backup retained; recover explicitly.");
    }

    internal void Recover(string directory)
    {
        Validate(directory, Workspace);
        ValidateRecoveryPathsAndBackup();
        if (Terminal)
            throw new InvalidOperationException("A completed upgrade journal cannot be recovered.");
        // Preflight the WHOLE recovery before changing any workspace file. Only
        // original bytes or the rehearsed bytes are attributable to this operation.
        var current = WorkspaceUpgradeSnapshot.Capture(Workspace);
        foreach (var path in current.Entries.Keys.Union(Before.Entries.Keys).Union(Expected.Entries.Keys))
        {
            var value = current.Entries.GetValueOrDefault(path);
            if (value != Before.Entries.GetValueOrDefault(path) && value != Expected.Entries.GetValueOrDefault(path))
                throw new InvalidOperationException($"Recovery conflict at {path}; concurrent or intermediate content will not be overwritten. Backup retained.");
            var original = Before.Entries.GetValueOrDefault(path);
            if (original is not null && value is not null && (original == "directory") != (value == "directory"))
                throw new InvalidOperationException($"Recovery requires manual file/directory type reconciliation at {path}; no files were restored.");
        }
        Stage = "Recovering";
        Message = "Recovery in progress. Pending workspace upgrade is not resolved.";
        Save(directory);
        // Restore missing parents before children, recording our own changes in
        // the comparison snapshot so they are not mistaken for concurrent edits.
        foreach (var entry in Before.Entries.Where(e => e.Value == "directory").OrderBy(e => e.Key.Length))
        {
            if (current.Entries.ContainsKey(entry.Key))
                continue;
            WorkspaceUpgradeSnapshot.CreateNewDirectory(WorkspaceUpgradeSnapshot.Resolve(Workspace, entry.Key));
            current.Entries.Add(entry.Key, "directory");
        }
        foreach (var path in Expected.ChangesFrom(Before).OrderByDescending(p => p.Length))
        {
            var target = WorkspaceUpgradeSnapshot.Resolve(Workspace, path);
            var original = Before.Entries.GetValueOrDefault(path);
            var now = current.Entries.GetValueOrDefault(path);
            if (original == now)
                continue;
            // Recheck each target as well as the global preflight.
            var live = System.IO.Directory.Exists(target) ? "directory" :
                File.Exists(target) ? WorkspaceUpgradeSnapshot.Hash(WorkspaceUpgradeSnapshot.ReadFileBytes(target)) : null;
            if (live != now)
                throw new InvalidOperationException($"Recovery conflict at {path}; file changed after preflight.");
            if (original is null)
            {
                if (now == "directory")
                    WorkspaceUpgradeSnapshot.DeleteExpectedDirectory(target);
                else if (now is not null)
                    WorkspaceUpgradeSnapshot.DeleteExpectedFile(target, now);
            }
            else if (original != "directory")
            {
                if (now == "directory")
                    throw new InvalidOperationException($"Recovery cannot replace directory with file: {path}");
                var bytes = WorkspaceUpgradeSnapshot.ReadFileBytes(WorkspaceUpgradeSnapshot.Resolve(BackupDirectory, path));
                if (WorkspaceUpgradeSnapshot.Hash(bytes) != original)
                    throw new InvalidOperationException($"Backup changed after recovery preflight: {path}");
                WorkspaceUpgradeSnapshot.WriteExpectedFile(target, now, bytes);
            }
        }
        if (WorkspaceUpgradeSnapshot.Capture(Workspace).Fingerprint != Before.Fingerprint)
            throw new InvalidOperationException("Recovery did not reproduce the original snapshot. Backup retained.");
        Stage = "Recovered";
        Message = "Original workspace restored. A new preview and confirmation are required; pending upgrade remains pending.";
        Save(directory);
    }
}

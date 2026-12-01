using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Text.Json;

namespace SquadDash;

internal sealed class WorkspaceUpgradeService : IWorkspaceUpgradeService
{
    private readonly ISquadCommandRunner _commandRunner;
    private readonly ISquadCliResolutionService _cliResolutionService;
    private readonly bool _dryRunSupported;
    private readonly string _unsupported;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Approval? _approval;
    internal Func<SquadRuntimeBinding?>? RuntimeBindingProvider { get; set; }
    internal Action<string>? BeforeMaterializeFile { get; set; }
    internal string StorageRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SquadDash", "workspace-upgrades");

    private sealed record Approval(ResolvedCliCandidate Candidate, string Workspace, string Source,
        WorkspaceUpgradeSnapshot Before, WorkspaceUpgradeSnapshot Expected, WorkspaceUpgradeDryRunResult Preview,
        string RehearsalOutput, string RehearsalError, SquadRuntimeBinding? Binding,
        IReadOnlyDictionary<string, FileEvidence> Files);
    private sealed record FileEvidence(byte[] Before, byte[] Proposed);

    public WorkspaceUpgradeService() : this(new WorkspaceUpgradeCommandRunner(), new SquadInstallerService(),
        new SquadCliResolutionService(new SystemProcessRunner(), new SystemEnvironmentProvider())) { }

    internal WorkspaceUpgradeService(ISquadCommandRunner commandRunner, SquadInstallerService installerService,
        ISquadCliResolutionService cliResolutionService) : this(commandRunner, installerService, cliResolutionService,
        true, SquadCliCommands.WorkspaceUpgradeDryRunArguments, SquadCliCommands.WorkspaceUpgradeDryRunUnsupportedMessage) { }

    internal WorkspaceUpgradeService(ISquadCommandRunner commandRunner, SquadInstallerService installerService,
        ISquadCliResolutionService cliResolutionService, bool workspaceUpgradeDryRunSupported,
        IReadOnlyList<string> workspaceUpgradeDryRunArguments, string workspaceUpgradeDryRunUnsupportedMessage)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        ArgumentNullException.ThrowIfNull(installerService);
        _cliResolutionService = cliResolutionService ?? throw new ArgumentNullException(nameof(cliResolutionService));
        _dryRunSupported = workspaceUpgradeDryRunSupported &&
            workspaceUpgradeDryRunArguments.SequenceEqual(SquadCliCommands.WorkspaceUpgradeDryRunArguments);
        _unsupported = workspaceUpgradeDryRunUnsupportedMessage;
    }

    public async Task<WorkspaceUpgradeDryRunResult> DryRunAsync(ResolvedCliCandidate candidate, string workspaceDir)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        var stdout = "";
        var stderr = "";
        var rehearsalOutput = "";
        var rehearsalError = "";
        var warnings = new List<string>();
        string? temporary = null;
        try
        {
            _approval = null; // Even a failed newer preview invalidates previous approval.
            if (!_dryRunSupported || !SquadCliCommands.SupportsWorkspaceUpgradeDryRun(candidate.Version))
                return WorkspaceUpgradeDryRunResult.Failed(_unsupported);
            workspaceDir = Path.GetFullPath(workspaceDir);
            var directory = WorkspaceUpgradeJournal.DirectoryFor(StorageRoot, workspaceDir);
            using var operation = WorkspaceUpgradeJournal.Lock(directory);
            if (WorkspaceUpgradeJournal.Read(directory, workspaceDir) is { Terminal: false })
                return WorkspaceUpgradeDryRunResult.Failed("An unfinished upgrade requires explicit recovery before a new preview.");
            var binding = CaptureRuntime(candidate, workspaceDir);
            var source = WorkspaceUpgradeSourceEvidence.Qualify(candidate);
            await ConfirmCandidate(candidate, binding, source.Fingerprint).ConfigureAwait(false);
            WorkspaceUpgradeSourceEvidence.ValidateWorkspace(workspaceDir);
            var before = WorkspaceUpgradeSnapshot.Capture(workspaceDir);
            temporary = Path.Combine(Path.GetTempPath(), "SquadDash-upgrade-" + Guid.NewGuid().ToString("N"));
            before.CopyTo(workspaceDir, temporary);
            if (WorkspaceUpgradeSourceEvidence.Qualify(candidate) != source)
                throw new InvalidOperationException("CLI dependency source changed before preview. Generate a new workspace upgrade preview.");
            var preview = await _commandRunner.RunAsync(candidate, temporary, "Dry Run Workspace Upgrade",
                SquadCliCommands.WorkspaceUpgradeDryRunArguments).ConfigureAwait(false);
            stdout = preview.StandardOutput;
            stderr = preview.StandardError;
            var parsed = ParseDryRunOutput(stdout, stderr);
            warnings.AddRange(parsed.Warnings);
            if (!preview.Success || preview.ExitCode != 0 || !parsed.IsComplete ||
                WorkspaceUpgradeSnapshot.Capture(temporary).Fingerprint != before.Fingerprint)
                return parsed with { Success = false, IsComplete = false,
                    ErrorMessage = "CLI preview was incomplete, failed, or mutated its isolated copy. No apply is authorized." };

            // The pinned CLI's --dry-run omits ensure checks. Rehearse ordinary
            // upgrade in the isolated copy to enumerate and hash the entire result.
            if (WorkspaceUpgradeSourceEvidence.Qualify(candidate) != source)
                throw new InvalidOperationException("CLI dependency source changed before rehearsal. Generate a new workspace upgrade preview.");
            var rehearsal = await _commandRunner.RunAsync(candidate, temporary, "Rehearse Workspace Upgrade",
                SquadCliCommands.WorkspaceUpgradeApplyArguments).ConfigureAwait(false);
            rehearsalOutput = rehearsal.StandardOutput;
            rehearsalError = rehearsal.StandardError;
            stdout += "\n--- isolated ordinary-upgrade rehearsal ---\n" + rehearsal.StandardOutput;
            stderr += rehearsal.StandardError;
            warnings.AddRange(WarningLines(rehearsal.StandardOutput));
            if (!rehearsal.Success || rehearsal.ExitCode != 0 ||
                !WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(rehearsal.StandardOutput, rehearsal.StandardError))
                return new([], [], []) { Success = false, StandardOutput = stdout, StandardError = stderr, Warnings = warnings,
                    RehearsalStandardOutput = rehearsalOutput, RehearsalStandardError = rehearsalError,
                    ErrorMessage = "Isolated ordinary upgrade failed or produced unqualified output. Review raw output; no apply is authorized." };
            var expected = WorkspaceUpgradeSnapshot.Capture(temporary);
            WorkspaceUpgradeSourceEvidence.EnsureCastingPreserved(before, expected);
            WorkspaceUpgradeSourceEvidence.ValidateWorkspace(temporary);
            binding?.EnsureCurrent();
            await ConfirmCandidate(candidate, binding, source.Fingerprint).ConfigureAwait(false);
            if (WorkspaceUpgradeSourceEvidence.Qualify(candidate) != source ||
                WorkspaceUpgradeSnapshot.Capture(workspaceDir).Fingerprint != before.Fingerprint)
                throw new InvalidOperationException("CLI source or workspace changed during preview. Generate a new preview.");
            var changed = expected.ChangesFrom(before).Where(p =>
                expected.Entries.GetValueOrDefault(p) != "directory" && before.Entries.GetValueOrDefault(p) != "directory").ToArray();
            var result = new WorkspaceUpgradeDryRunResult(
                changed.Where(p => !before.Entries.ContainsKey(p)).ToArray(),
                changed.Where(before.Entries.ContainsKey).ToArray(), [])
            {
                IsComplete = true, StandardOutput = stdout, StandardError = stderr, Warnings = warnings.ToArray(),
                RehearsalStandardOutput = rehearsalOutput, RehearsalStandardError = rehearsalError
            };
            var files = new Dictionary<string, FileEvidence>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in changed)
            {
                var original = before.Entries.ContainsKey(path)
                    ? WorkspaceUpgradeSnapshot.ReadFileBytes(WorkspaceUpgradeSnapshot.Resolve(workspaceDir, path)) : [];
                var proposed = expected.Entries.ContainsKey(path)
                    ? WorkspaceUpgradeSnapshot.ReadFileBytes(WorkspaceUpgradeSnapshot.Resolve(temporary, path)) : [];
                if (before.Entries.ContainsKey(path) && WorkspaceUpgradeSnapshot.Hash(original) != before.Entries[path] ||
                    expected.Entries.ContainsKey(path) && WorkspaceUpgradeSnapshot.Hash(proposed) != expected.Entries[path])
                    throw new InvalidOperationException("Workspace changed while capturing approved file previews.");
                files.Add(path, new(original, proposed));
            }
            _approval = new(candidate, workspaceDir, source.Fingerprint, before, expected, result,
                NormalizeRehearsal(rehearsal.StandardOutput, temporary), rehearsal.StandardError, binding, files);
            return result;
        }
        catch (Exception ex) when (IsSafetyException(ex))
        {
            return WorkspaceUpgradeDryRunResult.Failed(ex.Message) with
            {
                StandardOutput = stdout, StandardError = stderr, Warnings = warnings.ToArray(),
                RehearsalStandardOutput = rehearsalOutput, RehearsalStandardError = rehearsalError
            };
        }
        finally
        {
            try
            {
                if (temporary is not null && Directory.Exists(temporary))
                {
                    // Never follow a link introduced by a failing CLI during cleanup.
                    WorkspaceUpgradeSnapshot.CaptureTree(temporary);
                    Directory.Delete(temporary, true);
                }
            }
            catch (Exception ex) when (IsSafetyException(ex))
            {
                _approval = null;
                throw new IOException($"Preview cleanup could not safely remove '{temporary}'. Apply approval was discarded; inspect the disposable directory manually.", ex);
            }
            finally { _gate.Release(); }
        }
    }

    public async Task<WorkspaceUpgradeFilePreview> GetFilePreviewAsync(
        ResolvedCliCandidate candidate, string workspaceDir, string path, WorkspaceUpgradeFileCategory category)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var approval = _approval ?? throw new InvalidOperationException("Generate a complete current preview first.");
            if (!string.Equals(approval.Workspace, Path.GetFullPath(workspaceDir), StringComparison.OrdinalIgnoreCase) ||
                WorkspaceUpgradeSourceEvidence.Identity(candidate) != WorkspaceUpgradeSourceEvidence.Identity(approval.Candidate))
                throw new InvalidOperationException("Selected CLI or workspace changed. Generate a new preview.");
            EnsureApprovalCurrent(approval);
            var normalized = path.Replace('/', '\\');
            if (!approval.Files.TryGetValue(normalized, out var evidence))
                throw new InvalidOperationException("This file is not in the approved ordinary-upgrade scope.");
            return await WorkspaceUpgradeFilePreviewService.CreateApprovedAsync(
                normalized, WorkspaceUpgradeSnapshot.Resolve(workspaceDir, normalized),
                evidence.Before, evidence.Proposed, category).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSafetyException(ex))
        {
            _approval = null;
            return WorkspaceUpgradeFilePreviewService.Unavailable(path, workspaceDir, category, ex.Message);
        }
        finally { _gate.Release(); }
    }

    // Calling UpgradeAsync is the explicit confirmation, consuming only the
    // latest complete preview on THIS service. No RuntimeBindingProvider bypass.
    public async Task<WorkspaceUpgradeResult> UpgradeAsync(ResolvedCliCandidate candidate, string workspaceDir)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        WorkspaceUpgradeJournal? journal = null;
        string? directory = null;
        FileStream? operation = null;
        var mutationStarted = false;
        try
        {
            var approval = _approval;
            _approval = null;
            if (approval is null)
                return Blocked("Generate a complete workspace upgrade preview on this service, then explicitly confirm Apply.");
            workspaceDir = Path.GetFullPath(workspaceDir);
            if (!string.Equals(approval.Workspace, workspaceDir, StringComparison.OrdinalIgnoreCase) ||
                WorkspaceUpgradeSourceEvidence.Identity(candidate) != WorkspaceUpgradeSourceEvidence.Identity(approval.Candidate))
                return Blocked("Selected CLI or workspace changed. Generate a new preview.");
            directory = WorkspaceUpgradeJournal.DirectoryFor(StorageRoot, workspaceDir);
            operation = WorkspaceUpgradeJournal.Lock(directory);
            if (WorkspaceUpgradeJournal.Read(directory, workspaceDir) is { Terminal: false })
                return Blocked("An unfinished upgrade must be recovered explicitly before Apply.");
            var binding = CaptureRuntime(candidate, workspaceDir);
            approval.Binding?.EnsureCurrent();
            if (approval.Binding != binding)
                return Blocked("Runtime binding changed. Generate a new preview.");
            await ConfirmCandidate(approval.Candidate, binding, approval.Source).ConfigureAwait(false);
            EnsureApprovalCurrent(approval);
            var backup = Path.Combine(directory, "backup-" + Guid.NewGuid().ToString("N"));
            approval.Before.CopyTo(workspaceDir, backup);
            if (WorkspaceUpgradeSnapshot.Capture(backup).Fingerprint != approval.Before.Fingerprint)
                return Blocked("Backup verification failed; no workspace command was run.");
            journal = new()
            {
                Workspace = workspaceDir, CandidateIdentity = WorkspaceUpgradeSourceEvidence.Identity(candidate),
                SourceFingerprint = approval.Source, BackupDirectory = backup, Before = approval.Before, Expected = approval.Expected,
                Stage = "BackupReady", Message = "Durable verified backup created; apply has not started."
            };
            journal.Save(directory);
            EnsureApprovalCurrent(approval);
            journal.Stage = "Applying";
            journal.Message = "Isolated apply started; no CLI upgrade command writes to the live workspace.";
            journal.Save(directory);
            var isolated = backup + "-apply";
            approval.Before.CopyTo(backup, isolated);
            var apply = await RunJournaledAsync(approval.Candidate, isolated, "Apply Workspace Upgrade",
                SquadCliCommands.WorkspaceUpgradeApplyArguments, journal.CommandDirectory).ConfigureAwait(false);
            journal.StandardOutput = apply.StandardOutput;
            journal.StandardError = apply.StandardError;
            journal.Warnings.AddRange(WarningLines(apply.StandardOutput));
            journal.Message = "Isolated upgrade command exited; workspace materialization has not started.";
            journal.Save(directory);
            if (!apply.Success || apply.ExitCode != 0)
                return Fail(journal, directory, "ApplyFailed", apply.Message) with { IsPartial = false };
            if (NormalizeRehearsal(apply.StandardOutput, isolated) != approval.RehearsalOutput ||
                apply.StandardError != approval.RehearsalError ||
                WorkspaceUpgradeSnapshot.Capture(isolated).Fingerprint != approval.Expected.Fingerprint)
                return Fail(journal, directory, "ApplyDrift", "Apply differed from the approved isolated rehearsal. Workspace was not materialized; backup retained.") with { IsPartial = false };
            binding?.EnsureCurrent();
            await ConfirmCandidate(approval.Candidate, binding, approval.Source).ConfigureAwait(false);
            journal.Message = "Materializing verified results with per-file comparison and exclusive handles. This is not an atomic multi-file transaction.";
            journal.Save(directory);
            mutationStarted = true;
            journal.Materialize(directory, isolated, BeforeMaterializeFile);
            journal.Stage = "Applied";
            journal.Message = "Approved bytes materialized; post-upgrade validation has not succeeded.";
            journal.Save(directory);
            binding?.EnsureCurrent();
            await ConfirmCandidate(approval.Candidate, binding, approval.Source).ConfigureAwait(false);
            if (WorkspaceUpgradeSourceEvidence.Qualify(approval.Candidate).Fingerprint != approval.Source)
                throw new InvalidOperationException("Selected CLI source changed after apply; doctor was not substituted.");
            journal.Stage = "Validating";
            journal.Message = "Running doctor with the exact approved CLI; no host repair is permitted.";
            if (_commandRunner is WorkspaceUpgradeCommandRunner)
                journal.Warnings.Add("Origin metadata uses the qualified read-only bridge. External helpers remain blocked; doctor reports the optional Copilot CLI probe unavailable.");
            journal.Save(directory);
            var doctor = await RunJournaledAsync(approval.Candidate, workspaceDir, "Run Squad Doctor", ["doctor"], journal.CommandDirectory).ConfigureAwait(false);
            journal.StandardOutput += "\n--- doctor ---\n" + doctor.StandardOutput;
            journal.StandardError += doctor.StandardError;
            journal.Warnings.AddRange(WarningLines(doctor.StandardOutput));
            if (!doctor.Success || doctor.ExitCode != 0 ||
                !WorkspaceUpgradeSourceEvidence.DoctorPassed(doctor.StandardOutput, doctor.StandardError, approval.Expected))
                return Fail(journal, directory, "DoctorFailed", "Doctor failed or returned incomplete/unqualified diagnostics. Exit code zero alone is not a passing doctor.");
            await ConfirmCandidate(approval.Candidate, binding, approval.Source).ConfigureAwait(false);
            if (WorkspaceUpgradeSourceEvidence.Qualify(approval.Candidate).Fingerprint != approval.Source ||
                WorkspaceUpgradeSnapshot.Capture(workspaceDir).Fingerprint != approval.Expected.Fingerprint)
                return Fail(journal, directory, "ValidationDrift", "CLI or workspace changed during doctor.");
            journal.Stage = "Succeeded";
            journal.Message = "Approved upgrade and exact selected CLI validation completed.";
            journal.Save(directory);
            return Result(journal, directory, true);
        }
        catch (Exception ex) when (IsSafetyException(ex))
        {
            if (journal is null || directory is null)
                return Blocked(ex.Message);
            return Fail(journal, directory, journal.Stage == "BackupReady" ? "BlockedBeforeApply" :
                ex is OperationCanceledException ? "Cancelled" : "Interrupted", ex.Message) with { IsPartial = mutationStarted };
        }
        finally
        {
            operation?.Dispose();
            _gate.Release();
        }
    }

    public Task<WorkspaceUpgradeRecoveryState?> GetRecoveryStateAsync(string workspaceDir)
    {
        var directory = WorkspaceUpgradeJournal.DirectoryFor(StorageRoot, workspaceDir);
        try
        {
            var journal = WorkspaceUpgradeJournal.Read(directory, workspaceDir);
            return Task.FromResult(journal is null || journal.Terminal ? null :
                journal.State(Path.Combine(directory, "journal.json")));
        }
        catch (Exception ex) when (IsSafetyException(ex))
        {
            return Task.FromResult<WorkspaceUpgradeRecoveryState?>(new("Unreadable", ex.Message, false, Path.Combine(directory, "journal.json"), ""));
        }
    }

    public async Task<WorkspaceUpgradeResult> RecoverAsync(string workspaceDir, string expectedOperationId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _approval = null;
            var directory = WorkspaceUpgradeJournal.DirectoryFor(StorageRoot, workspaceDir);
            using var operation = WorkspaceUpgradeJournal.Lock(directory);
            var journal = WorkspaceUpgradeJournal.Read(directory, workspaceDir);
            if (journal is null || journal.Terminal)
                return Blocked("No unfinished workspace upgrade is available for recovery.");
            if (string.IsNullOrWhiteSpace(expectedOperationId) ||
                !string.Equals(journal.OperationId, expectedOperationId, StringComparison.Ordinal))
                return Result(journal, directory, false) with
                {
                    IsPartial = false,
                    ErrorMessage = "Recovery operation changed. Review the current operation and confirm recovery again."
                };
            try
            {
                WorkspaceUpgradeCommandRunner.EnsurePreviousCommandStopped(journal.CommandDirectory);
                journal.Recover(directory);
                // Recovery is NOT successful application and must not clear pending.
                return Result(journal, directory, false) with { IsPartial = false, ErrorMessage = journal.Message };
            }
            catch (Exception ex) when (IsSafetyException(ex))
            {
                journal.Message = ex.Message;
                journal.Save(directory);
                return Result(journal, directory, false);
            }
        }
        catch (Exception ex) when (IsSafetyException(ex)) { return Blocked(ex.Message); }
        finally { _gate.Release(); }
    }

    private Task<SquadCommandResult> RunJournaledAsync(ResolvedCliCandidate candidate, string workspace,
        string displayName, IReadOnlyList<string> arguments, string directory) =>
        _commandRunner is IWorkspaceUpgradeJournalCommandRunner durable
            ? durable.RunJournaledAsync(candidate, workspace, displayName, arguments, directory)
            : _commandRunner.RunAsync(candidate, workspace, displayName, arguments);

    private SquadRuntimeBinding? CaptureRuntime(ResolvedCliCandidate candidate, string workspace)
    {
        if (RuntimeBindingProvider is null) return null;
        var binding = RuntimeBindingProvider() ?? throw new SquadRuntimeChangedException();
        binding.EnsureMatches(candidate, workspace);
        return binding;
    }

    private async Task ConfirmCandidate(ResolvedCliCandidate candidate, SquadRuntimeBinding? binding, string expectedSource)
    {
        binding?.EnsureCurrent();
        var source = WorkspaceUpgradeSourceEvidence.Qualify(candidate);
        if (source.Fingerprint != expectedSource)
            throw new InvalidOperationException("CLI executable or dependency source changed before its version probe. Generate a new workspace upgrade preview.");
        var probed = await _cliResolutionService.ProbeVersionAsync(candidate).ConfigureAwait(false);
        binding?.EnsureCurrent();
        if (WorkspaceUpgradeSourceEvidence.Identity(probed) != WorkspaceUpgradeSourceEvidence.Identity(candidate) ||
            !probed.IsAvailable || !string.IsNullOrWhiteSpace(probed.ProbeError))
            throw new SquadRuntimeChangedException(SquadRuntimeBinding.StaleMessage + " Generate a new workspace upgrade preview.");
        if (WorkspaceUpgradeSourceEvidence.Qualify(candidate) != source)
            throw new InvalidOperationException("CLI dependency source changed during its version probe. Generate a new workspace upgrade preview.");
    }

    private static void EnsureApprovalCurrent(Approval approval)
    {
        approval.Binding?.EnsureCurrent();
        if (WorkspaceUpgradeSourceEvidence.Qualify(approval.Candidate).Fingerprint != approval.Source ||
            WorkspaceUpgradeSnapshot.Capture(approval.Workspace).Fingerprint != approval.Before.Fingerprint)
            throw new InvalidOperationException("CLI source or workspace bytes changed since preview. Generate a new preview.");
        WorkspaceUpgradeSourceEvidence.ValidateWorkspace(approval.Workspace);
    }

    private static bool IsSafetyException(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidOperationException or ArgumentException or JsonException or OperationCanceledException or
        System.Security.SecurityException or System.ComponentModel.Win32Exception or NotSupportedException or TimeoutException;
    private static string NormalizeRehearsal(string value, string workspace) =>
        WorkspaceUpgradeSourceEvidence.Clean(value).Replace(workspace, "<workspace>", StringComparison.OrdinalIgnoreCase);
    private static IEnumerable<string> WarningLines(string value) =>
        WorkspaceUpgradeSourceEvidence.Lines(value).Where(l => l.StartsWith("\u26A0", StringComparison.Ordinal));
    private static WorkspaceUpgradeResult Blocked(string message) => new(false, false, message, [], [], []);
    private static WorkspaceUpgradeResult Fail(WorkspaceUpgradeJournal journal, string directory, string stage, string message)
    {
        journal.Stage = stage;
        journal.Message = message;
        journal.Save(directory);
        return Result(journal, directory, false);
    }
    private static WorkspaceUpgradeResult Result(WorkspaceUpgradeJournal journal, string directory, bool success)
    {
        var state = journal.State(Path.Combine(directory, "journal.json"));
        return new(success, !success && !journal.Terminal, success ? null : journal.Message,
            journal.Expected.ChangesFrom(journal.Before).Where(p => !journal.Before.Entries.ContainsKey(p)).ToArray(),
            journal.Expected.ChangesFrom(journal.Before).Where(journal.Before.Entries.ContainsKey).ToArray(), [])
        {
            StandardOutput = state.StandardOutput, StandardError = state.StandardError, Warnings = state.Warnings,
            RecoveryState = state
        };
    }

    internal static WorkspaceUpgradeDryRunResult ParseDryRunOutput(params string?[] outputs)
    {
        var stdout = outputs.FirstOrDefault() ?? "";
        var stderr = outputs.Length > 1 ? string.Join("\n", outputs.Skip(1).Where(s => !string.IsNullOrEmpty(s))) : "";
        var safe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var generated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = WorkspaceUpgradeSourceEvidence.Lines(stdout);
        // Pinned output.js bold() prints and returns undefined; upgrade.js:1020
        // interpolates that return value into the following info() call.
        var headerLines = lines.Length >= 2 && lines[0] == "Dry run" &&
            Regex.IsMatch(lines[1], @"^undefined \u2014 previewing upgrade from \S+ \u2192 0\.12\.0$") ? 2 :
            lines.Length > 0 && Regex.IsMatch(lines[0], @"^Dry run \u2014 previewing upgrade from \S+ \u2192 0\.12\.0$") ? 1 : 0;
        var complete = headerLines > 0 && lines.LastOrDefault() == "Run without --dry-run to apply." && string.IsNullOrWhiteSpace(stderr);
        var count = -1;
        var actions = 0;
        var coordinator = 0;
        var actionPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(headerLines).SkipLast(complete ? 1 : 0))
        {
            var action = Regex.Match(line, @"^(create|overwrite)\s+(.+)$");
            var countLine = Regex.Match(line, @"^Would overwrite (\d+) squad-owned file\(s\):$");
            if (action.Success)
            {
                var knownPath = WorkspaceUpgradeSourceEvidence.TryGetPreviewPath(action.Groups[2].Value, out var path);
                complete &= count >= 0 && coordinator == 1 && knownPath && actionPaths.Add(path);
                if (knownPath)
                    safe.Add(path);
                actions++;
            }
            else if (countLine.Success && count < 0 && coordinator == 1 && actions == 0 &&
                     int.TryParse(countLine.Groups[1].Value, out var parsedCount))
                count = parsedCount;
            else if (line is "squad.agent.md is unmodified \u2014 would refresh with latest template" or
                     "squad.agent.md does not exist \u2014 would create from template")
            {
                complete &= count < 0 && ++coordinator == 1;
                safe.Add(@".github\agents\squad.agent.md");
            }
            else if (line.TrimStart('\u26A0', '\uFE0F', ' ') ==
                     "squad.agent.md has local customizations \u2014 would back up to squad.agent.md.local-backup")
            {
                complete &= count < 0 && ++coordinator == 1;
                tracked.Add(@".github\agents\squad.agent.md");
            }
            else
            {
                complete = false;
                // Retain recognizable legacy risk hints, without treating them as
                // a complete or source-qualified grammar.
                if (line.StartsWith("generated ", StringComparison.Ordinal))
                    generated.Add(line["generated ".Length..].Trim().Replace('/', '\\'));
            }
        }
        complete &= count >= 0 && count == actions && coordinator == 1;
        return new(safe.Order().ToArray(), tracked.Order().ToArray(), generated.Order().ToArray())
        {
            IsComplete = complete, StandardOutput = stdout, StandardError = stderr,
            Warnings = WarningLines(stdout).ToArray(),
            ErrorMessage = complete ? null : "Unknown, mixed or truncated CLI preview; review the raw output."
        };
    }
}

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SquadDash;

internal sealed record WorkspaceUpgradePreviewOutput(string StandardOutput, string StandardError);

internal interface IWorkspaceUpgradePreviewOutputSource
{
    WorkspaceUpgradePreviewOutput? Read(
        ResolvedCliCandidate candidate, string workspaceDirectory, IReadOnlyList<string> arguments);
}

internal sealed class NonExecutingWorkspaceUpgradePreviewOutputSource : IWorkspaceUpgradePreviewOutputSource
{
    public WorkspaceUpgradePreviewOutput? Read(
        ResolvedCliCandidate candidate, string workspaceDirectory, IReadOnlyList<string> arguments)
    {
        // No CLI execution is source-qualified. Null keeps reference evidence, not "no changes".
        return null;
    }
}

internal sealed partial class WorkspaceUpgradeService : IWorkspaceUpgradeService
{
    private readonly IWorkspaceUpgradePreviewOutputSource _previewOutputSource;
    private readonly WorkspaceUpgradeRecoveryStore _recoveryStore;
    private readonly ISquadCommandRunner _commandRunner;
    private readonly IWorkspacePendingUpgradeStore _pendingStore;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly bool _workspaceUpgradeDryRunSupported;
    private readonly IReadOnlyList<string> _workspaceUpgradeDryRunArguments;
    private readonly string _workspaceUpgradeDryRunUnsupportedMessage;
    private readonly object _previewGate = new();
    private WorkspaceUpgradePreviewApproval? _previewApproval;

    internal Func<SquadRuntimeBinding?>? RuntimeBindingProvider { get; set; }

    public WorkspaceUpgradeService()
        : this(
            new SquadInstallerServiceProcessRunner(),
            new SquadInstallerService(),
            new SquadCliResolutionService(new SystemProcessRunner(), new SystemEnvironmentProvider()))
    {
    }

    internal WorkspaceUpgradeService(
        ISquadCommandRunner commandRunner,
        SquadInstallerService installerService,
        ISquadCliResolutionService cliResolutionService)
        : this(
            commandRunner,
            installerService,
            cliResolutionService,
            SquadCliCommands.WorkspaceUpgradeDryRunSupported,
            SquadCliCommands.WorkspaceUpgradeDryRunArguments,
            SquadCliCommands.WorkspaceUpgradeDryRunUnsupportedMessage)
    {
    }

    internal WorkspaceUpgradeService(
        ISquadCommandRunner commandRunner,
        SquadInstallerService installerService,
        ISquadCliResolutionService cliResolutionService,
        bool workspaceUpgradeDryRunSupported,
        IReadOnlyList<string> workspaceUpgradeDryRunArguments,
        string workspaceUpgradeDryRunUnsupportedMessage,
        IWorkspaceUpgradePreviewOutputSource? previewOutputSource = null,
        WorkspaceUpgradeRecoveryStore? recoveryStore = null,
        IWorkspacePendingUpgradeStore? pendingStore = null)
    {
        ArgumentNullException.ThrowIfNull(commandRunner);
        ArgumentNullException.ThrowIfNull(installerService);
        ArgumentNullException.ThrowIfNull(cliResolutionService);
        _commandRunner = commandRunner;
        _pendingStore = pendingStore ?? new WorkspacePendingUpgradeStore(new ApplicationSettingsStore());
        _previewOutputSource = previewOutputSource ?? new NonExecutingWorkspaceUpgradePreviewOutputSource();
        _recoveryStore = recoveryStore ?? new WorkspaceUpgradeRecoveryStore();
        _workspaceUpgradeDryRunSupported = workspaceUpgradeDryRunSupported;
        _workspaceUpgradeDryRunArguments = workspaceUpgradeDryRunArguments?.ToArray() ??
            throw new ArgumentNullException(nameof(workspaceUpgradeDryRunArguments));
        _workspaceUpgradeDryRunUnsupportedMessage = string.IsNullOrWhiteSpace(workspaceUpgradeDryRunUnsupportedMessage)
            ? "Workspace upgrade preview is not supported by the installed Squad CLI version."
            : workspaceUpgradeDryRunUnsupportedMessage.Trim();
    }

    public Task<WorkspaceUpgradeDryRunResult> DryRunAsync(
        ResolvedCliCandidate candidate,
        string workspaceDir)
    {
        lock (_previewGate)
        {
            _previewApproval?.Invalidate();
            _previewApproval = null;
            var result = BuildPreview(candidate, workspaceDir);
            _previewApproval = result.Approval;
            return Task.FromResult(result);
        }
    }

    private WorkspaceUpgradeDryRunResult BuildPreview(
        ResolvedCliCandidate candidate,
        string workspaceDir)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceDir);
        var binding = CaptureRuntime(candidate, workspaceDir);
        var assessment = binding?.Assessment ?? SquadRuntimeCompatibility.Assess(candidate);
        if (!candidate.IsAvailable)
            return WorkspaceUpgradeDryRunResult.Failed(BuildCliUnavailableMessage(candidate));

        if (!_workspaceUpgradeDryRunSupported ||
            _workspaceUpgradeDryRunArguments.Count == 0 ||
            !assessment.WorkspaceUpgradeDryRun)
            return WorkspaceUpgradeDryRunResult.Failed(
                _workspaceUpgradeDryRunUnsupportedMessage + " " + assessment.Diagnostic);

        binding?.EnsureCurrent();
        try
        {
            var arguments = SquadCliCommands.BuildWorkspaceUpgradePreviewArguments(_workspaceUpgradeDryRunArguments);
            var result = WorkspaceUpgradeReferencePreview.Build(candidate, workspaceDir, binding?.IsCurrent);
            if (result.Status != WorkspaceUpgradePreviewStatus.Complete || result.Approval is null)
                return result;

            var output = _previewOutputSource.Read(candidate, workspaceDir, arguments);
            if (output is not null)
            {
                var previewBinding = result.Approval.Binding;
                result = ParseVersionedDryRunOutput(
                    candidate.Version?.Trim().TrimStart('v', 'V'), output.StandardOutput, output.StandardError);
                var scopedBinding = result.Status == WorkspaceUpgradePreviewStatus.Complete
                    ? WorkspaceUpgradePreviewBinding.Capture(candidate, workspaceDir, result)
                    : previewBinding;
                var approval = new WorkspaceUpgradePreviewApproval(scopedBinding, result, binding?.IsCurrent);
                if (scopedBinding with { PreviewStateFingerprint = null } != previewBinding)
                    approval.Invalidate();
                var valid = approval.Validate(candidate, workspaceDir);
                result = result with
                {
                    Approval = approval,
                    Success = result.Success && valid,
                    IsComplete = result.IsComplete && valid,
                    ErrorMessage = result.ErrorMessage ?? (valid ? null : approval.ErrorMessage)
                };
            }
            else if (!result.Approval.Validate(candidate, workspaceDir))
            {
                return WorkspaceUpgradeDryRunResult.Failed(result.Approval.ErrorMessage);
            }
            binding?.EnsureCurrent();
            return result;
        }
        catch (Exception ex) when (ex is not SquadRuntimeChangedException &&
                                   ex is IOException or UnauthorizedAccessException or
                                       JsonException or InvalidDataException or InvalidOperationException or
                                       ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return WorkspaceUpgradeDryRunResult.Failed(
                "The workspace-upgrade preview evidence is unavailable: " + ex.Message);
        }
    }

    public WorkspaceUpgradeRecoveryJournal? GetRecovery(string workspaceDir) => _recoveryStore.Load(workspaceDir);

    public async Task<WorkspaceUpgradeRecoveryPreparation> PrepareAsync(
        ResolvedCliCandidate candidate,
        string workspaceDir,
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_previewGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var error = _previewApproval?.ValidateForApply(candidate, workspaceDir)
                    ?? (_previewApproval is null ? WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage : null);
                if (error is not null)
                    return new(false, error);
                using var lease = _recoveryStore.AcquireOperation(workspaceDir);
                return _recoveryStore.Prepare(candidate, workspaceDir, _previewApproval!);
            }
        }
        catch (Exception ex) when (IsRecoveryFailure(ex))
        {
            return new(false, "Backup preparation blocked: " + ex.Message);
        }
        finally { _operationGate.Release(); }
    }

    public async Task<WorkspaceUpgradeResult> UpgradeAsync(
        ResolvedCliCandidate candidate,
        string workspaceDir,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Result(WorkspaceUpgradeOutcome.Cancelled, "Cancelled before apply; no command was run.");
        try { await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            return Result(WorkspaceUpgradeOutcome.Cancelled, "Cancelled while waiting; no command was run.");
        }
        WorkspaceUpgradePreviewApproval? approval = null;
        WorkspaceUpgradeRecoveryJournal? journal = null;
        SquadCommandResult? apply = null;
        var doctorSucceeded = false;
        var started = false;
        IDisposable? lease = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_previewGate) approval = _previewApproval;
            var error = approval?.ValidateForApply(candidate, workspaceDir)
                ?? (approval is null ? WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage : null);
            if (error is not null)
                return Result(WorkspaceUpgradeOutcome.Blocked, error);

            lease = _recoveryStore.AcquireOperation(workspaceDir);
            journal = _recoveryStore.Load(workspaceDir);
            if (journal?.IsInterrupted == true)
                return Result(WorkspaceUpgradeOutcome.Interrupted,
                    "An interrupted upgrade requires explicit recovery. No retry was run.", journal);
            if (journal is null || journal.State != "prepared" || journal.Binding != approval!.Binding)
            {
                var preparation = _recoveryStore.Prepare(candidate, workspaceDir, approval!);
                if (!preparation.Prepared)
                    return Result(WorkspaceUpgradeOutcome.Blocked, preparation.ErrorMessage);
            }
            var runtime = RuntimeBindingProvider?.Invoke();
            runtime?.EnsureMatches(candidate, workspaceDir);
            await _pendingStore.SavePendingAsync(workspaceDir, candidate.Version!).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            error = _recoveryStore.ValidatePrepared(candidate, workspaceDir, approval!);
            if (error is not null)
                return Result(WorkspaceUpgradeOutcome.Blocked, error);
            journal = _recoveryStore.SetState(workspaceDir, "applying");
            // The durable marker must precede mutation; recheck again after that I/O.
            error = _recoveryStore.ValidatePrepared(candidate, workspaceDir, approval!, applyingMarkerWritten: true);
            if (error is not null)
            {
                journal = _recoveryStore.SetState(workspaceDir, "blocked", error);
                return Result(WorkspaceUpgradeOutcome.Blocked, error, journal);
            }
            cancellationToken.ThrowIfCancellationRequested();
            runtime?.EnsureCurrent();
            var safety = SquadWorkspaceMutationSafety.Observe(workspaceDir);
            if (runtime?.ProtectCasting != false || safety.ProtectCasting)
            {
                var reason = safety.ProtectCasting ? safety.Diagnostic
                    : runtime is null ? "The runtime binding is unavailable; casting authorization is unknown."
                    : "The bound runtime requires casting protection. " + runtime.CastingInstruction;
                error = "Casting protection blocked workspace upgrade. " + reason +
                    " No upgrade command was run. Pending upgrade and recovery evidence are retained. " +
                    "Inspect the protected state and refresh the runtime before generating and approving a fresh preview.";
                var blocked = Result(WorkspaceUpgradeOutcome.Blocked, error, journal);
                journal = _recoveryStore.SetState(workspaceDir, "blocked", error, blocked);
                return blocked;
            }
            approval!.Invalidate("Apply consumed this single-use approval.");
            started = true;
            apply = await _commandRunner.RunAsync(candidate, workspaceDir, "Workspace upgrade",
                ["upgrade"], cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!apply.Success || apply.ExitCode != 0)
                return Finish(WorkspaceUpgradeOutcome.NonzeroExit, apply.Message);

            runtime?.EnsureCurrent();
            var doctor = await _commandRunner.RunAsync(candidate, workspaceDir, "Workspace upgrade doctor",
                ["doctor"], cancellationToken).ConfigureAwait(false);
            doctorSucceeded = doctor.Success && doctor.ExitCode == 0;
            journal = _recoveryStore.CapturePostState(workspaceDir, "applying");
            cancellationToken.ThrowIfCancellationRequested();
            if (!doctorSucceeded)
                return Finish(WorkspaceUpgradeOutcome.DoctorFailure, doctor.Message);
            runtime?.EnsureCurrent();
            var verificationError = VerifyPostState(approval.Preview, journal);
            if (verificationError is not null)
                return Finish(WorkspaceUpgradeOutcome.SuccessButUnverified, verificationError);

            var verified = Result(WorkspaceUpgradeOutcome.VerifiedSuccess,
                "Doctor passed and the scoped post-state is consistent with the approved path preview.", journal,
                apply.ExitCode, doctorSucceeded);
            journal = _recoveryStore.SetState(workspaceDir, "verified", result: verified);
            cancellationToken.ThrowIfCancellationRequested();
            runtime?.EnsureCurrent();
            await _pendingStore.SaveResolvedAsync(workspaceDir).ConfigureAwait(false);
            return verified;
        }
        catch (SquadCommandTerminationUncertainException ex)
        {
            // Without confirmed termination no snapshot can establish ownership for restoration.
            try { journal = _recoveryStore.SetState(workspaceDir, "interrupted", ex.Message,
                Result(WorkspaceUpgradeOutcome.Interrupted, ex.Message, exitCode: apply?.ExitCode)); }
            catch (Exception journalError) when (IsRecoveryFailure(journalError))
            {
                return Result(WorkspaceUpgradeOutcome.Interrupted,
                    ex.Message + " The applying journal remains authoritative: " + journalError.Message);
            }
            return Result(WorkspaceUpgradeOutcome.Interrupted, ex.Message, journal);
        }
        catch (OperationCanceledException)
        {
            return Finish(WorkspaceUpgradeOutcome.Cancelled,
                started ? "Cancelled. Pending upgrade and recovery evidence are retained." : "Cancelled before mutation.");
        }
        catch (Exception ex) when (IsRecoveryFailure(ex))
        {
            return Finish(started ? WorkspaceUpgradeOutcome.SuccessButUnverified : WorkspaceUpgradeOutcome.Blocked,
                started ? "Upgrade could not be verified: " + ex.Message :
                    "Upgrade backup preparation is blocked: " + ex.Message +
                    " No upgrade command was run. Correct the recovery storage or workspace problem, then generate and approve a fresh preview.");
        }
        finally
        {
            approval?.Invalidate("This apply attempt is finished. Generate and approve a fresh preview.");
            lease?.Dispose();
            _operationGate.Release();
        }

        WorkspaceUpgradeResult Finish(WorkspaceUpgradeOutcome cause, string? message)
        {
            if (started)
            {
                try
                {
                    journal = journal?.HasPostSnapshot == true
                        ? _recoveryStore.SetState(workspaceDir, "failed", message)
                        : _recoveryStore.CapturePostState(workspaceDir, "failed", message);
                }
                catch (Exception ex) when (IsRecoveryFailure(ex))
                {
                    message += " Post-state could not be recorded; recovery must treat unknown bytes as conflicts: " + ex.Message;
                    journal = null;
                }
            }
            var partial = journal?.Changes.Any(change => change.Kind != WorkspaceUpgradeFileChangeKind.Unchanged) == true;
            var outcome = partial && cause is WorkspaceUpgradeOutcome.NonzeroExit or WorkspaceUpgradeOutcome.SuccessButUnverified
                ? WorkspaceUpgradeOutcome.PartialWrites : cause;
            var result = Result(outcome, message, journal, apply?.ExitCode, doctorSucceeded) with
            {
                FailureCause = outcome != cause ? cause : null
            };
            if (journal is not null && lease is not null)
            {
                try { _recoveryStore.SetState(workspaceDir, started ? "failed" : journal.State, message, result); }
                catch (Exception ex) when (IsRecoveryFailure(ex))
                {
                    result = result with { ErrorMessage = message + " Outcome persistence failed: " + ex.Message };
                }
            }
            return result;
        }
    }

    public async Task<WorkspaceUpgradeRestoreResult> RestoreAsync(
        string workspaceDir, CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var lease = _recoveryStore.AcquireOperation(workspaceDir);
            var journal = _recoveryStore.Load(workspaceDir);
            if (journal is null)
                return new(false, [], [], ["No recoverable upgrade journal exists."]);
            await _pendingStore.SavePendingAsync(workspaceDir, journal.Binding.CliIdentity.FullVersion!)
                .ConfigureAwait(false);
            return _recoveryStore.Restore(workspaceDir, cancellationToken);
        }
        catch (Exception ex) when (IsRecoveryFailure(ex))
        {
            return new(false, [], [], [ex.Message]);
        }
        finally { _operationGate.Release(); }
    }

    private static string? VerifyPostState(
        WorkspaceUpgradeDryRunResult preview, WorkspaceUpgradeRecoveryJournal journal)
    {
        var expected = preview.SafeAdditionsOrRefreshes.Concat(preview.TrackedLocalChangesAtRisk)
            .Concat(preview.GeneratedFilesAtRisk)
            .Select(path => WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(
                journal.Binding.WorkspaceDirectory, path)!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in expected)
        {
            var entry = journal.Changes.FirstOrDefault(change =>
                string.Equals(change.AbsolutePath, path, StringComparison.OrdinalIgnoreCase))?.After;
            if (entry is null || !entry.Exists || entry.IsDirectory || entry.Size is null or 0)
                return $"The approved output is missing, empty, or not a regular file: {path}.";
        }
        var sidecar = Path.Combine(journal.Binding.WorkspaceDirectory, ".github", "agents", "squad.agent.md.local-backup");
        foreach (var change in journal.Changes.Where(change => change.Kind != WorkspaceUpgradeFileChangeKind.Unchanged))
        {
            if (change.Kind == WorkspaceUpgradeFileChangeKind.Added && change.After.IsDirectory &&
                expected.Any(path => path.StartsWith(change.AbsolutePath + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)))
                continue;
            if (change.Kind == WorkspaceUpgradeFileChangeKind.Removed ||
                (!expected.Contains(change.AbsolutePath) &&
                 !string.Equals(change.AbsolutePath, sidecar, StringComparison.OrdinalIgnoreCase)))
                return $"The post-state contains an unexpected change: {change.AbsolutePath}.";
        }
        return null;
    }

    private static WorkspaceUpgradeResult Result(
        WorkspaceUpgradeOutcome outcome, string? message, WorkspaceUpgradeRecoveryJournal? journal = null,
        int? exitCode = null, bool doctorSucceeded = false) =>
        new(outcome == WorkspaceUpgradeOutcome.VerifiedSuccess,
            outcome != WorkspaceUpgradeOutcome.VerifiedSuccess &&
                journal?.Changes.Any(change => change.Kind != WorkspaceUpgradeFileChangeKind.Unchanged) == true,
            message, [], [], [])
        {
            Outcome = outcome, ExitCode = exitCode, DoctorSucceeded = doctorSucceeded,
            Changes = journal?.Changes ?? []
        };

    private static bool IsRecoveryFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or
            JsonException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    private SquadRuntimeBinding? CaptureRuntime(ResolvedCliCandidate candidate, string workspaceDir)
    {
        if (RuntimeBindingProvider is null)
            return null;
        var binding = RuntimeBindingProvider() ??
                      throw new InvalidOperationException(SquadRuntimeBinding.StaleMessage);
        binding.EnsureMatches(candidate, workspaceDir);
        return binding;
    }

    internal static WorkspaceUpgradeDryRunResult ParseVersionedDryRunOutput(
        string? cliVersion, string? standardOutput, string? standardError)
    {
        var stdout = standardOutput ?? string.Empty;
        var stderr = standardError ?? string.Empty;
        if (cliVersion == "2.0.0")
            return ParseVersion2DryRunOutput(stdout, stderr);

        var safe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var complete = string.IsNullOrWhiteSpace(stderr) && !HasUnexpectedControls(stdout) &&
                       cliVersion is "0.12.0" or "0.13.1" or "1.0.0";
        var sawDryRun = false;
        var sawPreviewHeader = false;
        var sawCoordinator = false;
        var sawCount = false;
        var sawFooter = false;
        var expectedActionCount = -1;
        var actionCount = 0;

        var lines = AnsiEscapeRegex().Replace(stdout, string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (sawFooter)
            {
                complete = false;
                continue;
            }

            if (trimmed == "Dry run")
            {
                complete &= !sawDryRun && !sawPreviewHeader;
                sawDryRun = true;
                continue;
            }

            if (Regex.IsMatch(trimmed,
                    @"^undefined — previewing upgrade from \S+ → " + Regex.Escape(cliVersion ?? "") + "$",
                    RegexOptions.CultureInvariant))
            {
                complete &= sawDryRun && !sawPreviewHeader;
                sawPreviewHeader = true;
                continue;
            }

            if (trimmed == "Run without --dry-run to apply.")
            {
                complete &= sawPreviewHeader && sawCoordinator && sawCount;
                sawFooter = true;
                continue;
            }

            var countMatch = Regex.Match(
                trimmed,
                @"^Would overwrite (\d+) squad-owned file\(s\):$",
                RegexOptions.CultureInvariant);
            if (countMatch.Success &&
                int.TryParse(countMatch.Groups[1].Value, out var parsedCount))
            {
                complete &= sawPreviewHeader && sawCoordinator && !sawCount && actionCount == 0;
                sawCount = true;
                expectedActionCount = parsedCount;
                continue;
            }

            if (trimmed is "squad.agent.md is unmodified — would refresh with latest template" or
                "squad.agent.md does not exist — would create from template")
            {
                complete &= sawPreviewHeader && !sawCoordinator && !sawCount;
                sawCoordinator = true;
                safe.Add(@".github\agents\squad.agent.md");
                continue;
            }

            if (trimmed.TrimStart('⚠', '\uFE0F', ' ') ==
                "squad.agent.md has local customizations — would back up to squad.agent.md.local-backup")
            {
                complete &= sawPreviewHeader && !sawCoordinator && !sawCount;
                sawCoordinator = true;
                tracked.Add(@".github\agents\squad.agent.md");
                continue;
            }

            if (TryParseAction(trimmed, out var path))
            {
                complete &= sawCount;
                actionCount++;
                complete &= safe.Add(path) && !tracked.Contains(path);
                continue;
            }

            complete = false;
        }

        complete &= sawDryRun && sawPreviewHeader && sawCoordinator && sawCount && sawFooter &&
                    expectedActionCount == actionCount;
        return new WorkspaceUpgradeDryRunResult(
            safe.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            tracked.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            [])
        {
            Success = complete,
            IsComplete = complete,
            StandardOutput = stdout,
            StandardError = stderr,
            Warnings = CollectWarnings(stdout, stderr),
            ErrorMessage = complete
                ? null
                : "Unknown, mixed, localized, or truncated CLI preview output."
        };
    }

    private static WorkspaceUpgradeDryRunResult ParseVersion2DryRunOutput(string stdout, string stderr)
    {
        var safe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = AnsiEscapeRegex().Replace(stdout, string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var index = 0;
        var complete = string.IsNullOrWhiteSpace(stderr) && !HasUnexpectedControls(stdout);

        bool Match(string pattern, out Match match)
        {
            match = Regex.Match(index < lines.Length ? lines[index] : "", pattern, RegexOptions.CultureInvariant);
            if (!match.Success) return false;
            index++;
            return true;
        }

        bool Count(Match match, int group, out int count) =>
            int.TryParse(match.Groups[group].Value, out count);

        complete &= Match(@"^Dry run — .+: previewing upgrade from \S+ → 2\.0\.0$", out _);
        const string coordinator = @".github\agents\squad.agent.md";
        if (Match(@"^squad\.agent\.md (?:does not exist — would create from template|is unmodified — would refresh with latest template \(\S+ → 2\.0\.0\))$", out _))
            safe.Add(coordinator);
        else if (Match(@"^(?:⚠\uFE0F? )?squad\.agent\.md has local customizations — would back up to squad\.agent\.md\.local-backup$", out _))
            tracked.Add(coordinator);
        else
            complete &= Match(@"^squad\.agent\.md is up to date \(v2\.0\.0\) — would re-render unchanged$", out _);
        seen.Add(coordinator);

        var writes = 0;
        var overwrites = 0;
        var creates = 0;
        var backups = 0;
        var allUnchanged = false;
        if (Match(@"^Would write (\d+) squad-owned file\(s\) \((\d+) overwrite, (\d+) create, (\d+) backed up to \.local-backup first\):$", out var summary))
        {
            complete &= Count(summary, 1, out writes) && Count(summary, 2, out overwrites) &&
                        Count(summary, 3, out creates) && Count(summary, 4, out backups);
            complete &= writes > 0 && (long)overwrites + creates == writes && backups <= overwrites;
        }
        else if (Match(@"^All (\d+) squad-owned file\(s\) are up to date — nothing to overwrite\.$", out summary))
        {
            complete &= Count(summary, 1, out _);
            allUnchanged = true;
        }
        // A preserve-only plan has no write summary in the upstream formatter.
        else if (index >= lines.Length || !lines[index].StartsWith("Would preserve ", StringComparison.Ordinal))
            complete = false;

        var actualCreates = 0;
        var actualOverwrites = 0;
        var actualBackups = 0;
        while (Match(@"^(create|overwrite)\s+(.+?)(?:  \((customized|prior provenance unavailable) → ([^\\/:]+)\.local-backup\))?$", out var action))
        {
            var rawPath = action.Groups[2].Value;
            if (!TryParseAction(action.Groups[1].Value + " " + rawPath, out var path) ||
                path.StartsWith("..\\", StringComparison.Ordinal) || !seen.Add(path))
            {
                complete = false;
                continue;
            }
            var backedUp = action.Groups[3].Success;
            if (action.Groups[1].Value == "create")
            {
                actualCreates++;
                complete &= !backedUp;
            }
            else actualOverwrites++;
            if (backedUp)
            {
                actualBackups++;
                complete &= action.Groups[4].Value == Path.GetFileName(path);
                tracked.Add(path);
            }
            else safe.Add(path);
        }
        complete &= actualCreates == creates && actualOverwrites == overwrites &&
                    actualBackups == backups && (long)actualCreates + actualOverwrites == writes;

        if (Match(@"^Would preserve (\d+) customized workflow\(s\) as user-owned:$", out var preserve))
        {
            complete &= !allUnchanged && Count(preserve, 1, out _);
            var actualPreserved = 0;
            while (Match(@"^preserve\s+(.+?)  \(customized; left unchanged(?:; prior provenance unavailable)?\)$", out var action))
            {
                actualPreserved++;
                complete &= TryParseAction("overwrite " + action.Groups[1].Value, out var path) &&
                            path.StartsWith(@".github\workflows\", StringComparison.Ordinal) && seen.Add(path);
            }
            complete &= int.TryParse(preserve.Groups[1].Value, out var expected) &&
                        expected > 0 && expected == actualPreserved;
        }
        if (Match(@"^(\d+) squad-owned file\(s\) already up to date\.$", out var unchanged))
            complete &= !allUnchanged && Count(unchanged, 1, out var count) && count > 0;
        complete &= Match(@"^Run without --dry-run to apply\.$", out _) && index == lines.Length;
        return new(safe.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            tracked.Order(StringComparer.OrdinalIgnoreCase).ToArray(), [])
        {
            Success = complete,
            IsComplete = complete,
            StandardOutput = stdout,
            StandardError = stderr,
            Warnings = CollectWarnings(stdout, stderr),
            ErrorMessage = complete ? null : "Unknown, mixed, localized, or truncated CLI preview output."
        };
    }

    private static IReadOnlyList<string> CollectWarnings(string stdout, string stderr) =>
        Regex.Split(stdout, @"\r\n|\r|\n")
            .Where(line => AnsiEscapeRegex().Replace(line, string.Empty).TrimStart().StartsWith('⚠'))
            .Concat(Regex.Split(stderr, @"\r\n|\r|\n").Where(line => !string.IsNullOrWhiteSpace(line))).ToArray();

    private static bool HasUnexpectedControls(string stdout) =>
        AnsiEscapeRegex().Replace(stdout, string.Empty).Any(character =>
            char.IsControl(character) && character is not ('\r' or '\n' or '\t'));

    private static bool TryParseAction(string line, out string path)
    {
        path = string.Empty;
        var match = Regex.Match(
            line,
            @"^(?:create|overwrite)\s+(.+)$",
            RegexOptions.CultureInvariant);
        if (!match.Success)
            return false;
        var normalizedPath = match.Groups[1].Value.Trim().Replace('/', '\\');
        var segments = normalizedPath.Split('\\');
        var isGithubParentPath = segments.Length >= 3 &&
                                 segments[0] == ".." &&
                                 string.Equals(segments[1], ".github", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(normalizedPath) ||
             Path.IsPathRooted(normalizedPath) ||
            normalizedPath.Any(char.IsControl) ||
            normalizedPath.IndexOfAny(['<', '>', '"', '|', '?', '*', '(', ')']) >= 0 ||
            normalizedPath.Contains(':') ||
            (normalizedPath.StartsWith("..\\", StringComparison.Ordinal) && !isGithubParentPath) ||
            segments.Where((segment, index) =>
                segment is "" or "." || (segment == ".." && (!isGithubParentPath || index != 0))).Any())
        {
            path = string.Empty;
            return false;
        }
        path = normalizedPath;
        return true;
    }

    private static string BuildCliUnavailableMessage(ResolvedCliCandidate candidate) =>
        candidate.UpdateInstruction.DisplayMessage ??
        candidate.ProbeError ??
        "Squad CLI is not available for this workspace.";

    [GeneratedRegex(@"\x1B\[[0-9;]*m", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapeRegex();
}

internal static class WorkspaceUpgradeReferencePreview
{
    private const string ResourceName = "SquadDash.Assets.workspace-upgrade-reference-012.v1.json";

    internal static WorkspaceUpgradeDryRunResult Build(
        ResolvedCliCandidate candidate,
        string workspaceDirectory,
        Func<bool>? runtimeIsCurrent = null)
    {
        if (!string.Equals(
                candidate.Version?.Trim().TrimStart('v', 'V'),
                "0.12.0",
                StringComparison.OrdinalIgnoreCase))
            return WorkspaceUpgradeDryRunResult.Failed(
                "A non-executing reference preview is available only for the qualified Squad CLI 0.12.0 " +
                "contract. Non-mutation has not been established for this specimen. No upgrade command was run.");

        var workspaceRoot = Path.GetFullPath(workspaceDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var expectedSquadRoot = Path.Combine(workspaceRoot, ".squad");
        var layout = SquadWorkspaceLayoutResolver.Resolve(workspaceRoot);
        if (layout is null || layout.RequiresReadOnly ||
            !string.Equals(layout.ProjectSquadFolderPath, expectedSquadRoot, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(layout.TeamSquadFolderPath, expectedSquadRoot, StringComparison.OrdinalIgnoreCase))
            return WorkspaceUpgradeDryRunResult.Failed(
                "Reference preview is limited to a resolved project-local .squad layout. Linked, external, " +
                "ambiguous, and read-only layouts remain blocked. No upgrade command was run.");

        var contract = Load();
        var previewBinding = WorkspaceUpgradePreviewBinding.Capture(candidate, workspaceRoot);
        var safe = new List<string>();
        var atRisk = new List<string>();
        foreach (var reportedPath in contract.Paths)
        {
            var currentPath = WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(workspaceRoot, reportedPath);
            if (currentPath is null)
                return WorkspaceUpgradeDryRunResult.Failed(
                    $"Reference path '{reportedPath}' resolves outside the workspace. No upgrade command was run.");
            if (File.Exists(currentPath) || Directory.Exists(currentPath))
                atRisk.Add(reportedPath.Replace('/', '\\'));
            else
                safe.Add(reportedPath.Replace('/', '\\'));
        }

        var result = new WorkspaceUpgradeDryRunResult(
            safe.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            atRisk.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            [])
        {
            Success = true,
            IsComplete = true,
            PreviewNotice = WorkspaceUpgradePolicy.ReferencePreviewNotice
        };
        var approval = new WorkspaceUpgradePreviewApproval(previewBinding, result, runtimeIsCurrent);
        if (!approval.Validate(candidate, workspaceRoot))
            return WorkspaceUpgradeDryRunResult.Failed(approval.ErrorMessage);
        return result with { Approval = approval };
    }

    internal static WorkspaceUpgradeReferenceContract Load()
    {
        using var stream = typeof(WorkspaceUpgradeReferencePreview).Assembly
            .GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                "The embedded Squad 0.12 workspace-upgrade reference is missing.");
        var contract = JsonSerializer.Deserialize<WorkspaceUpgradeReferenceContract>(stream)
            ?? throw new InvalidDataException(
                "The embedded Squad 0.12 workspace-upgrade reference is empty.");
        if (contract.SchemaVersion != 1 || contract.CliVersion != "0.12.0" ||
            contract.Paths is not { Count: > 0 } ||
            contract.Paths.Any(path => string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)) ||
            contract.Paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != contract.Paths.Count)
            throw new InvalidDataException(
                "The embedded Squad 0.12 workspace-upgrade reference is invalid.");
        return contract;
    }
}

internal sealed record WorkspaceUpgradeReferenceContract(
    int SchemaVersion,
    string CliVersion,
    string Provenance,
    IReadOnlyList<string> Paths);

internal sealed record WorkspaceUpgradePreviewBinding(
    SquadRuntimeAssessment CliIdentity,
    string WorkspaceDirectory,
    string StateFingerprint,
    string? PreviewStateFingerprint = null)
{
    internal static WorkspaceUpgradePreviewBinding Capture(
        ResolvedCliCandidate candidate,
        string workspaceDirectory,
        WorkspaceUpgradeDryRunResult? preview = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceDirectory));
        var layout = SquadWorkspaceLayoutResolver.Resolve(root);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(root, ".squad"),
            Path.Combine(root, ".ai-team"),
            Path.Combine(root, ".github", "agents", "squad.agent.md.local-backup")
        };
        if (layout is not null)
        {
            paths.Add(layout.ProjectSquadFolderPath);
            paths.Add(layout.TeamSquadFolderPath);
        }
        foreach (var path in WorkspaceUpgradeReferencePreview.Load().Paths)
            paths.Add(WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(root, path)
                ?? throw new InvalidDataException($"Upgrade reference path is outside the workspace: {path}"));

        var fingerprint = Fingerprint(paths);
        var additionalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (preview is not null)
            foreach (var reportedPath in preview.SafeAdditionsOrRefreshes
                         .Concat(preview.TrackedLocalChangesAtRisk).Concat(preview.GeneratedFilesAtRisk))
            {
                var path = WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(root, reportedPath)
                    ?? throw new InvalidDataException(
                        $"Upgrade preview path is outside the workspace: {reportedPath}. Generate a fresh preview.");
                if (!paths.Contains(path) && !paths.Any(existing =>
                        Directory.Exists(existing) &&
                        path.StartsWith(existing + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    additionalPaths.Add(path);
            }
        return new(SquadRuntimeCompatibility.Assess(candidate), root, fingerprint,
            additionalPaths.Count == 0 ? null : Fingerprint(additionalPaths));
    }

    private static string Fingerprint(IEnumerable<string> paths)
    {
        using var manifest = new MemoryStream();
        using var writer = new BinaryWriter(manifest, Encoding.UTF8, leaveOpen: true);
        foreach (var path in paths.Order(StringComparer.OrdinalIgnoreCase))
        {
            // Do not follow unqualified junctions/symlinks, including a linked parent of a file.
            for (var parent = Directory.GetParent(path); parent is not null; parent = parent.Parent)
                if (ReadAttributes(parent.FullName) is { } parentAttributes &&
                    (parentAttributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Upgrade snapshot cannot follow linked state: {parent.FullName}");
            WriteState(writer, path);
        }
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(manifest.ToArray()));
    }

    private static void WriteState(BinaryWriter writer, string path)
    {
        writer.Write(Path.GetFullPath(path));
        var attributes = ReadAttributes(path);
        if (attributes is null) { writer.Write("missing"); return; }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Upgrade snapshot cannot follow linked state: {path}");
        if ((attributes & FileAttributes.Directory) != 0)
        {
            writer.Write("directory");
            foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.OrdinalIgnoreCase))
                WriteState(writer, child);
        }
        else
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            writer.Write("file");
            writer.Write(stream.Length);
            writer.Write(Convert.ToHexString(SHA256.HashData(stream)));
        }
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}

internal sealed class WorkspaceUpgradePreviewApproval(
    WorkspaceUpgradePreviewBinding binding,
    WorkspaceUpgradeDryRunResult preview,
    Func<bool>? runtimeIsCurrent = null)
{
    internal const string StaleMessage =
        "The selected Squad CLI or workspace state changed. Close this preview and generate a fresh preview before approval.";
    private readonly object _gate = new();
    private bool _invalidated;
    private bool _approved;
    internal WorkspaceUpgradePreviewBinding Binding { get; } = binding;
    internal WorkspaceUpgradeDryRunResult Preview { get; } = preview with
    {
        SafeAdditionsOrRefreshes = preview.SafeAdditionsOrRefreshes.ToArray(),
        TrackedLocalChangesAtRisk = preview.TrackedLocalChangesAtRisk.ToArray(),
        GeneratedFilesAtRisk = preview.GeneratedFilesAtRisk.ToArray()
    };
    internal string? ErrorMessage { get; private set; }
    internal bool IsApproved { get { lock (_gate) return _approved; } }

    internal void Invalidate(string? reason = null)
    {
        lock (_gate)
        {
            _invalidated = true;
            _approved = false;
            ErrorMessage = reason is null ? StaleMessage : StaleMessage + " " + reason;
        }
    }

    internal bool Validate(ResolvedCliCandidate candidate, string workspaceDirectory)
    {
        lock (_gate)
        {
            if (_invalidated)
                return false;
            if (Preview.Status != WorkspaceUpgradePreviewStatus.Complete)
            {
                Invalidate("The preview is incomplete or unavailable and cannot authorize approval or apply.");
                return false;
            }
            try
            {
                if (runtimeIsCurrent?.Invoke() != false &&
                    Binding.CliIdentity == SquadRuntimeCompatibility.Assess(candidate) &&
                    Binding == WorkspaceUpgradePreviewBinding.Capture(candidate, workspaceDirectory, Preview) &&
                    runtimeIsCurrent?.Invoke() != false)
                    return true;
                Invalidate();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                      InvalidOperationException or ArgumentException or NotSupportedException or
                                      System.Security.SecurityException)
            {
                Invalidate(ex.Message);
            }
            return false;
        }
    }

    internal bool TryApprove(ResolvedCliCandidate candidate, string workspaceDirectory)
    {
        lock (_gate)
        {
            _approved = Validate(candidate, workspaceDirectory);
            return _approved;
        }
    }

    internal string? ValidateForApply(ResolvedCliCandidate candidate, string workspaceDirectory)
    {
        lock (_gate)
        {
            if (!Validate(candidate, workspaceDirectory))
                return ErrorMessage;
            return _approved ? null : "Approve a fresh workspace upgrade preview before applying.";
        }
    }
}

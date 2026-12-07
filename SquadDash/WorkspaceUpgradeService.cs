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
        WorkspaceUpgradeRecoveryStore? recoveryStore = null)
    {
        ArgumentNullException.ThrowIfNull(commandRunner);
        ArgumentNullException.ThrowIfNull(installerService);
        ArgumentNullException.ThrowIfNull(cliResolutionService);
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

    public Task<WorkspaceUpgradeResult> UpgradeAsync(
        ResolvedCliCandidate candidate,
        string workspaceDir)
    {
        lock (_previewGate)
        {
            var message = _previewApproval?.ValidateForApply(candidate, workspaceDir);
            if (_previewApproval is not null && message is null)
            {
                message = _recoveryStore.Prepare(candidate, workspaceDir, _previewApproval).ErrorMessage;
                if (message is null)
                    _previewApproval.Invalidate("Recovery preparation consumed this approval. Generate a fresh preview before preparing again.");
            }
            message ??= WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage;
            return Task.FromResult(new WorkspaceUpgradeResult(
                Success: false,
                IsPartial: false,
                ErrorMessage: message,
                SafeAdditionsOrRefreshes: [],
                TrackedLocalChangesAtRisk: [],
                GeneratedFilesAtRisk: []));
        }
    }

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

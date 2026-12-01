using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SquadDash;

internal sealed partial class WorkspaceUpgradeService : IWorkspaceUpgradeService
{
    private readonly bool _workspaceUpgradeDryRunSupported;
    private readonly IReadOnlyList<string> _workspaceUpgradeDryRunArguments;
    private readonly string _workspaceUpgradeDryRunUnsupportedMessage;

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
        string workspaceUpgradeDryRunUnsupportedMessage)
    {
        ArgumentNullException.ThrowIfNull(commandRunner);
        ArgumentNullException.ThrowIfNull(installerService);
        ArgumentNullException.ThrowIfNull(cliResolutionService);
        _workspaceUpgradeDryRunSupported = workspaceUpgradeDryRunSupported;
        _workspaceUpgradeDryRunArguments = workspaceUpgradeDryRunArguments ??
            throw new ArgumentNullException(nameof(workspaceUpgradeDryRunArguments));
        _workspaceUpgradeDryRunUnsupportedMessage = string.IsNullOrWhiteSpace(workspaceUpgradeDryRunUnsupportedMessage)
            ? "Workspace upgrade preview is not supported by the installed Squad CLI version."
            : workspaceUpgradeDryRunUnsupportedMessage.Trim();
    }

    public Task<WorkspaceUpgradeDryRunResult> DryRunAsync(
        ResolvedCliCandidate candidate,
        string workspaceDir)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceDir);
        var binding = CaptureRuntime(candidate, workspaceDir);
        var assessment = binding?.Assessment ?? SquadRuntimeCompatibility.Assess(candidate);
        if (!candidate.IsAvailable)
            return Task.FromResult(WorkspaceUpgradeDryRunResult.Failed(BuildCliUnavailableMessage(candidate)));

        if (!_workspaceUpgradeDryRunSupported ||
            _workspaceUpgradeDryRunArguments.Count == 0 ||
            !assessment.WorkspaceUpgradeDryRun)
            return Task.FromResult(WorkspaceUpgradeDryRunResult.Failed(
                _workspaceUpgradeDryRunUnsupportedMessage + " " + assessment.Diagnostic));

        binding?.EnsureCurrent();
        try
        {
            var result = WorkspaceUpgradeReferencePreview.Build(candidate, workspaceDir);
            binding?.EnsureCurrent();
            return Task.FromResult(result);
        }
        catch (Exception ex) when (ex is not SquadRuntimeChangedException &&
                                   ex is IOException or UnauthorizedAccessException or
                                       JsonException or InvalidDataException or InvalidOperationException or
                                       ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return Task.FromResult(WorkspaceUpgradeDryRunResult.Failed(
                "The non-executing workspace-upgrade reference preview is unavailable: " + ex.Message));
        }
    }

    public Task<WorkspaceUpgradeResult> UpgradeAsync(
        ResolvedCliCandidate candidate,
        string workspaceDir) =>
        Task.FromResult(new WorkspaceUpgradeResult(
            Success: false,
            IsPartial: false,
            ErrorMessage: WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage,
            SafeAdditionsOrRefreshes: [],
            TrackedLocalChangesAtRisk: [],
            GeneratedFilesAtRisk: []));

    private SquadRuntimeBinding? CaptureRuntime(ResolvedCliCandidate candidate, string workspaceDir)
    {
        if (RuntimeBindingProvider is null)
            return null;
        var binding = RuntimeBindingProvider() ??
                      throw new InvalidOperationException(SquadRuntimeBinding.StaleMessage);
        binding.EnsureMatches(candidate, workspaceDir);
        return binding;
    }

    internal static WorkspaceUpgradeDryRunResult ParseDryRunOutput(params string?[] outputs)
    {
        var stdout = outputs.FirstOrDefault() ?? string.Empty;
        var stderr = outputs.Length > 1
            ? string.Join("\n", outputs.Skip(1).Where(output => !string.IsNullOrWhiteSpace(output)))
            : string.Empty;
        var safe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var complete = string.IsNullOrWhiteSpace(stderr);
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
                    @"^undefined — previewing upgrade from \S+ → 0\.12\.0$",
                    RegexOptions.CultureInvariant))
            {
                complete &= sawDryRun && !sawPreviewHeader;
                sawPreviewHeader = true;
                continue;
            }

            if (Regex.IsMatch(trimmed,
                    @"^Dry run — previewing upgrade from \S+ → 0\.12\.0$",
                    RegexOptions.CultureInvariant))
            {
                complete &= !sawDryRun && !sawPreviewHeader;
                sawDryRun = true;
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
                safe.Add(path);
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
            ErrorMessage = complete
                ? null
                : "Unknown, mixed, localized, or truncated CLI preview output."
        };
    }

    private static bool TryParseAction(string line, out string path)
    {
        path = string.Empty;
        var match = Regex.Match(
            line,
            @"^(?:create|overwrite)\s+(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
            return false;
        var normalizedPath = match.Groups[1].Value.Trim().Replace('/', '\\');
        var segments = normalizedPath.Split('\\');
        var isGithubParentPath = segments.Length >= 3 &&
                                 segments[0] == ".." &&
                                 string.Equals(segments[1], ".github", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(normalizedPath) ||
            Path.IsPathRooted(normalizedPath) ||
            normalizedPath.Contains(':') ||
            (normalizedPath.StartsWith("..\\", StringComparison.Ordinal) && !isGithubParentPath) ||
            segments.Where((segment, index) =>
                segment is "" or "." || (segment == ".." && index != 0)).Any())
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

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapeRegex();
}

internal static class WorkspaceUpgradeReferencePreview
{
    private const string ResourceName = "SquadDash.Assets.workspace-upgrade-reference-012.v1.json";

    internal static WorkspaceUpgradeDryRunResult Build(
        ResolvedCliCandidate candidate,
        string workspaceDirectory)
    {
        if (!string.Equals(
                candidate.Version?.Trim().TrimStart('v', 'V'),
                "0.12.0",
                StringComparison.OrdinalIgnoreCase))
            return WorkspaceUpgradeDryRunResult.Failed(
                "A non-executing reference preview is available only for the qualified Squad CLI 0.12.0 " +
                "contract. No upgrade command was run.");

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

        return new WorkspaceUpgradeDryRunResult(
            safe.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            atRisk.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            [])
        {
            Success = true,
            IsComplete = true,
            PreviewNotice = WorkspaceUpgradePolicy.ReferencePreviewNotice
        };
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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SquadDash;

internal sealed class SquadCliResolutionService : ISquadCliResolutionService
{
    private const string SquadPackageName = "@bradygaster/squad-cli";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly ParsedSemVersion AgentCmdMinimumVersion = new(0, 9, 5);
    private static readonly Regex SemVersionRegex = new(
        @"(?<![\w.])(?:[vV])?(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?:-[0-9A-Za-z\.-]+)?(?:\+[0-9A-Za-z\.-]+)?(?![\w.+-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IProcessRunner _processRunner;
    private readonly IEnvironmentProvider _environmentProvider;
    private readonly ISquadCliSelectionStore? _selectionStore;

    public SquadCliResolutionService(
        IProcessRunner processRunner,
        IEnvironmentProvider environmentProvider,
        ISquadCliSelectionStore? selectionStore = null)
    {
        _processRunner = processRunner;
        _environmentProvider = environmentProvider;
        _selectionStore = selectionStore;
    }

    public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir)
    {
        var mode = _selectionStore?.GetSelectionMode(workspaceDir) ?? CliSelectionMode.Auto;
        if (mode != CliSelectionMode.CustomPath)
            return ResolveWithModeAsync(mode, workspaceDir);

        var customPath = _selectionStore?.GetCustomPath(workspaceDir);
        return ResolveWithModeAsync(mode, customPath ?? string.Empty);
    }

    public async Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string workspaceDir)
    {
        var mergedPathEntries = GetMergedPathEntries();
        if (mode == CliSelectionMode.Auto)
            return await ResolveAutoAsync(workspaceDir, mergedPathEntries).ConfigureAwait(false);

        ResolvedCliCandidate candidate = mode switch
        {
            CliSelectionMode.WorkspaceLocal => ResolveWorkspaceLocal(workspaceDir, mergedPathEntries),
            CliSelectionMode.GlobalNpm => await ResolveGlobalNpmAsync(mode, workspaceDir, mergedPathEntries).ConfigureAwait(false),
            CliSelectionMode.NativeSystem => await ResolveNativeSystemAsync(mode, mergedPathEntries).ConfigureAwait(false),
            CliSelectionMode.CustomPath => ResolveCustomPath(workspaceDir, mergedPathEntries),
            _ => CreateUnavailableCandidate(mode, CliInstallSource.Unknown)
        };

        return await ProbeVersionAsync(candidate).ConfigureAwait(false);
    }

    public async Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate candidate)
    {
        string? version = null;
        var capability = CliCapabilityStatus.Unknown;
        string? probeError = candidate.StructuralError;

        if (candidate.IsPresent && candidate.StructuralError is null)
        {
            var probeResult = await RunSafeProbeAsync(() => RunVersionProbeAsync(candidate)).ConfigureAwait(false);
            if (probeResult.TimedOut)
            {
                capability = CliCapabilityStatus.Unknown;
                probeError = "Timed out while probing CLI version.";
            }
            else if (probeResult.ExitCode != 0)
            {
                capability = CliCapabilityStatus.Unknown;
                probeError = BuildProbeError(probeResult);
            }
            else if (TryParseSemVersion(probeResult.Stdout, out var parsedInstalled, out var normalizedInstalled))
            {
                version = normalizedInstalled;
                capability = parsedInstalled >= AgentCmdMinimumVersion
                    ? CliCapabilityStatus.Supported
                    : CliCapabilityStatus.NotSupported;
                probeError = null;
            }
            else
            {
                capability = CliCapabilityStatus.Unknown;
                probeError = "Unable to parse CLI version output.";
            }
        }

        var probedCandidate = candidate with
        {
            Version = version,
            IsAvailable = candidate.IsPresent && version is not null && probeError is null,
            AgentCmdSupport = capability,
            ProbeError = probeError,
            ReleaseChannel = GetReleaseChannel(version)
        };
        if (candidate.IsPresent && candidate.StructuralError is null && candidate.RuntimeType != CliRuntimeType.NativeExecutable)
            probedCandidate = await CheckNodeAsync(probedCandidate).ConfigureAwait(false);
        return probedCandidate with { UpdateInstruction = CreateUpdateInstruction(probedCandidate, version, null) };
    }

    public async Task<ResolvedCliCandidate> DiscoverUpdateAsync(ResolvedCliCandidate candidate)
    {
        // npm's registry is not evidence of a WinGet (or custom) package's publication history.
        var target = candidate.IsAvailable && string.IsNullOrWhiteSpace(candidate.ProbeError) &&
                     GetReleaseChannel(candidate.Version) is not (null or "unknown") &&
                     candidate.DetectedSource is CliInstallSource.WorkspaceNpm or CliInstallSource.GlobalNpm
            ? await ProbeTargetVersionAsync(candidate).ConfigureAwait(false)
            : null;
        var instruction = CreateUpdateInstruction(candidate, candidate.Version, target);
        if (target is null && candidate.IsAvailable &&
            candidate.DetectedSource is CliInstallSource.WorkspaceNpm or CliInstallSource.GlobalNpm)
            instruction = instruction with { DisplayMessage = $"No verified update target for the selected {GetReleaseChannel(candidate.Version) ?? "unknown"} release channel." };
        return candidate with { UpdateInstruction = instruction };
    }

    private static async Task<CliInvocationResult> RunSafeProbeAsync(Func<Task<CliInvocationResult>> probe)
    {
        try { return await probe().ConfigureAwait(false); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new CliInvocationResult(-1, null, ex.Message, false);
        }
    }

    private async Task<ResolvedCliCandidate> ResolveAutoAsync(
        string workspaceDir,
        IReadOnlyList<string> mergedPathEntries)
    {
        var native = await ProbeVersionAsync(await ResolveNativeSystemAsync(CliSelectionMode.Auto, mergedPathEntries).ConfigureAwait(false)).ConfigureAwait(false);
        if (native.IsAvailable)
        {
            return native;
        }

        var workspace = await ProbeVersionAsync(ResolveWorkspaceLocal(workspaceDir, mergedPathEntries) with { SelectionMode = CliSelectionMode.Auto }).ConfigureAwait(false);
        if (workspace.IsAvailable)
        {
            return workspace with { SelectionMode = CliSelectionMode.Auto };
        }

        var global = await ProbeVersionAsync(await ResolveGlobalNpmAsync(CliSelectionMode.Auto, workspaceDir, mergedPathEntries).ConfigureAwait(false)).ConfigureAwait(false);
        if (global.IsAvailable)
        {
            return global;
        }

        return native.IsPresent ? native : workspace.IsPresent ? workspace : global.IsPresent ? global
            : CreateUnavailableCandidate(CliSelectionMode.Auto, CliInstallSource.Unknown);
    }

    private async Task<ResolvedCliCandidate> CheckNodeAsync(ResolvedCliCandidate candidate)
    {
        var nodePath = candidate.RuntimeType == CliRuntimeType.NodeScript ? candidate.ExecutablePath
            : FindNodeForShim(candidate.ExecutablePath, GetProcessPathEntries());
        var packageJsonPath = candidate.PackageJsonPath ?? FindPackageJson(candidate.EntryScriptPath ?? candidate.ExecutablePath);
        var engine = SquadNodePrerequisites.GetCliEngineRequirement(candidate.Version, ReadPackageEngine(packageJsonPath));
        var dependencyEngines = new List<(string Path, string Engine)>();
        var sdk = FindDeclaredDependency(packageJsonPath, "@bradygaster/squad-sdk");
        var copilot = FindDeclaredDependency(sdk, "@github/copilot-sdk");
        foreach (var dependency in new[] { sdk, copilot })
            if (dependency is not null && ReadPackageEngine(dependency) is { } requirement)
                dependencyEngines.Add((dependency, requirement));
        string? error = null;
        string? nodeVersion = null;
        if (string.IsNullOrWhiteSpace(nodePath))
            error = "Node executable was not found for the selected CLI.";
        else
        {
            var probe = await RunSafeProbeAsync(() => _processRunner.RunAsync(nodePath, ["--version"], ProbeTimeout)).ConfigureAwait(false);
            if (probe.TimedOut || probe.ExitCode != 0 || !SquadNodePrerequisites.TryParseVersion(probe.Stdout, out _))
                error = $"Unable to probe Node executable '{nodePath}': {BuildProbeError(probe)}";
            else
            {
                nodeVersion = probe.Stdout!.Trim().TrimStart('v', 'V');
                var isCli2 = SquadRuntimeCompatibility.TryParseVersion(candidate.Version, out var cli) && cli.Major == 2;
                if (engine is not null && !SquadNodePrerequisites.SatisfiesEngine(nodeVersion, engine) ||
                    isCli2 && !SquadNodePrerequisites.SatisfiesEngine(nodeVersion, SquadNodePrerequisites.Cli2NodeEngine))
                    error = $"Node {nodeVersion} at '{nodePath}' does not satisfy the selected CLI's requirement ({engine}" +
                            (isCli2 ? $"; CLI 2.x requires {SquadNodePrerequisites.Cli2NodeEngine}" : "") + ").";
                foreach (var dependency in dependencyEngines)
                    if (error is null && !SquadNodePrerequisites.SatisfiesEngine(nodeVersion, dependency.Engine))
                        error = $"Node {nodeVersion} at '{nodePath}' does not satisfy the selected CLI's bundled dependency " +
                            $"'{dependency.Path}' requirement ({dependency.Engine}).";
            }
        }
        return candidate with
        {
            NodeExecutablePath = nodePath,
            NodeVersion = nodeVersion,
            NodeEngineRequirement = dependencyEngines.Count == 0 ? engine :
                string.Join("; ", new[] { engine }.Concat(dependencyEngines.Select(d => d.Engine))
                    .Where(e => !string.IsNullOrWhiteSpace(e)).Distinct()),
            PackageJsonPath = packageJsonPath,
            IsAvailable = candidate.IsAvailable && error is null,
            AgentCmdSupport = error is null ? candidate.AgentCmdSupport : CliCapabilityStatus.Unknown,
            ProbeError = error is null ? candidate.ProbeError : string.Join(" ", new[] { candidate.ProbeError, error }.Where(s => !string.IsNullOrWhiteSpace(s)))
        };
    }

    private IReadOnlyList<string> GetProcessPathEntries() =>
        (_environmentProvider.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process) ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(NormalizePath).ToArray();

    private string? FindNodeForShim(string shimPath, IReadOnlyList<string> pathEntries)
    {
        var adjacent = Path.Combine(Path.GetDirectoryName(shimPath) ?? "", "node.exe");
        return _environmentProvider.FileExists(adjacent) ? adjacent : FindExecutableOnPath(pathEntries, "node.exe");
    }

    private string? FindPackageJson(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (GetRuntimeTypeFromExtension(path) == CliRuntimeType.NpmShim && directory is not null)
        {
            var packageRoot = Path.GetFileName(directory).Equals(".bin", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(Path.GetDirectoryName(directory)!, "@bradygaster", "squad-cli")
                : Path.Combine(directory, "node_modules", "@bradygaster", "squad-cli");
            var shimPackage = Path.Combine(packageRoot, "package.json");
            if (_environmentProvider.FileExists(shimPackage))
                return shimPackage;
        }
        while (!string.IsNullOrWhiteSpace(directory))
        {
            var packageJson = Path.Combine(directory, "package.json");
            if (_environmentProvider.FileExists(packageJson))
                return packageJson;
            directory = Path.GetDirectoryName(directory);
        }
        return null;
    }

    private string? ReadPackageEngine(string? packageJsonPath)
    {
        if (packageJsonPath is null || !_environmentProvider.FileExists(packageJsonPath)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("engines", out var engines) &&
                   engines.ValueKind == JsonValueKind.Object &&
                   engines.TryGetProperty("node", out var node) && node.ValueKind == JsonValueKind.String
                ? node.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SquadDashTrace.Write("CliResolution", $"Unable to read installed Node engine: {ex.Message}");
            return null;
        }
    }

    private string? FindDeclaredDependency(string? packageJsonPath, string name)
    {
        if (packageJsonPath is null || !_environmentProvider.FileExists(packageJsonPath)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("dependencies", out var dependencies) ||
                dependencies.ValueKind != JsonValueKind.Object || !dependencies.TryGetProperty(name, out _))
                return null;
            for (var directory = Path.GetDirectoryName(packageJsonPath); directory is not null; directory = Path.GetDirectoryName(directory))
            {
                var path = Path.Combine(directory, "node_modules", name.Replace('/', Path.DirectorySeparatorChar), "package.json");
                if (_environmentProvider.FileExists(path)) return path;
            }
            SquadDashTrace.Write("CliResolution", $"Declared runtime dependency '{name}' was not found for '{packageJsonPath}'.");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SquadDashTrace.Write("CliResolution", $"Unable to inspect installed runtime dependencies: {ex.Message}");
            return null;
        }
    }

    private ResolvedCliCandidate ResolveWorkspaceLocal(string workspaceDir, IReadOnlyList<string> mergedPathEntries)
    {
        var shimPath = Path.Combine(workspaceDir, "node_modules", ".bin", "squad.cmd");
        var hasShim = _environmentProvider.FileExists(shimPath);
        var packageRoot = Path.Combine(workspaceDir, "node_modules", "@bradygaster", "squad-cli");
        var entryScriptPath = ResolveEntryScriptPath(packageRoot);
        var nodeExePath = FindNodeForShim(shimPath, mergedPathEntries);

        if (!string.IsNullOrWhiteSpace(entryScriptPath) && !string.IsNullOrWhiteSpace(nodeExePath))
        {
            return CreateResolvedCandidate(
                CliSelectionMode.WorkspaceLocal,
                CliInstallSource.WorkspaceNpm,
                CliRuntimeType.NodeScript,
                nodeExePath,
                entryScriptPath) with { PackageId = SquadPackageName, PackageJsonPath = Path.Combine(packageRoot, "package.json") };
        }

        if (hasShim)
        {
            return CreateResolvedCandidate(
                CliSelectionMode.WorkspaceLocal,
                CliInstallSource.WorkspaceNpm,
                CliRuntimeType.NpmShim,
                shimPath) with { PackageId = SquadPackageName, PackageJsonPath = Path.Combine(packageRoot, "package.json") };
        }

        if (entryScriptPath is not null)
            return CreateResolvedCandidate(CliSelectionMode.WorkspaceLocal, CliInstallSource.WorkspaceNpm,
                CliRuntimeType.NodeScript, string.Empty, entryScriptPath) with
            { PackageId = SquadPackageName, PackageJsonPath = Path.Combine(packageRoot, "package.json") };
        if (_environmentProvider.FileExists(Path.Combine(packageRoot, "package.json")) || Directory.Exists(packageRoot))
            return CreateUnavailableCandidate(CliSelectionMode.WorkspaceLocal, CliInstallSource.WorkspaceNpm,
                $"The existing workspace package at '{packageRoot}' has no usable entry point.") with
            {
                IsPresent = true, PackageJsonPath = Path.Combine(packageRoot, "package.json"), ProvenancePath = packageRoot,
                StructuralError = $"The existing workspace package at '{packageRoot}' has no usable entry point."
            };

        return CreateUnavailableCandidate(
            CliSelectionMode.WorkspaceLocal,
            CliInstallSource.WorkspaceNpm,
            $"Run 'npm install --save-dev --save-exact {SquadAcquisitionPolicy.NpmRegistryArguments} {SquadPackageName}@{SquadAcquisitionPolicy.NpmVersion}' to install Squad CLI in this workspace.");
    }

    private async Task<ResolvedCliCandidate> ResolveGlobalNpmAsync(
        CliSelectionMode selectionMode,
        string workspaceDir,
        IReadOnlyList<string> mergedPathEntries)
    {
        var npmPrefixResult = await ProbeNpmPrefixAsync().ConfigureAwait(false);
        if (npmPrefixResult.Prefix is not { } prefix)
        {
            return CreateUnavailableCandidate(selectionMode, CliInstallSource.GlobalNpm,
                "The npm prefix could not be verified. Existing global installations have not been ruled out.") with
            { PresenceVerified = false };
        }
        var shimPath = Path.Combine(prefix, "squad.cmd");
        var packageRoot = Path.Combine(prefix, "node_modules", "@bradygaster", "squad-cli");
        var packageJson = Path.Combine(packageRoot, "package.json");
        var entryScriptPath = ResolveEntryScriptPath(packageRoot);
        if (entryScriptPath is not null)
            return CreateResolvedCandidate(selectionMode, CliInstallSource.GlobalNpm, CliRuntimeType.NodeScript,
                FindNodeForShim(shimPath, mergedPathEntries) ?? string.Empty, entryScriptPath) with
            { PackageId = SquadPackageName, PackageJsonPath = packageJson };
        if (_environmentProvider.FileExists(shimPath))
            return CreateResolvedCandidate(selectionMode, CliInstallSource.GlobalNpm, CliRuntimeType.NpmShim, shimPath) with
            { PackageId = SquadPackageName, PackageJsonPath = packageJson };
        if (_environmentProvider.FileExists(packageJson) || Directory.Exists(packageRoot))
            return CreateUnavailableCandidate(selectionMode, CliInstallSource.GlobalNpm,
                $"The existing global package at '{packageRoot}' has no usable entry point.") with
            {
                IsPresent = true, PackageJsonPath = packageJson, ProvenancePath = packageRoot,
                StructuralError = $"The existing global package at '{packageRoot}' has no usable entry point."
            };
        return CreateUnavailableCandidate(selectionMode, CliInstallSource.GlobalNpm,
            $"No global Squad CLI is installed in the verified npm prefix '{prefix}'.") with { ProvenancePath = prefix };
    }

    public async Task<string> PrepareNewGlobalInstallAsync()
    {
        var candidate = await ResolveGlobalNpmAsync(CliSelectionMode.GlobalNpm, "", GetMergedPathEntries()).ConfigureAwait(false);
        if (SquadCliCommands.GetNewGlobalInstallVersion(candidate) is null)
            throw new InvalidOperationException("Global acquisition stopped: absence of an existing installation is not verified.");
        var npm = FindNpmNodeInvocation() ??
            throw new InvalidOperationException("Global acquisition requires a verified Node executable and npm-cli.js.");
        var node = await RunSafeProbeAsync(() => _processRunner.RunAsync(npm.Node, ["--version"], ProbeTimeout)).ConfigureAwait(false);
        if (node.TimedOut || node.ExitCode != 0 ||
            !SquadNodePrerequisites.SatisfiesEngine(node.Stdout?.Trim(), SquadNodePrerequisites.BaselineAcquisitionNodeEngine))
            throw new InvalidOperationException($"Global Squad CLI acquisition requires Node {SquadNodePrerequisites.BaselineAcquisitionNodeEngine} for its locked dependency graph; " +
                $"'{npm.Node}' reported '{node.Stdout?.Trim()}': {node.Stderr}");
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        return $"& {Quote(npm.Node)} {Quote(npm.Script)} install --global --prefix {Quote(candidate.ProvenancePath!)} " +
            $"{SquadAcquisitionPolicy.NpmRegistryArguments} {SquadPackageName}@{SquadAcquisitionPolicy.NpmVersion}";
    }

    private async Task<ResolvedCliCandidate> ResolveNativeSystemAsync(
        CliSelectionMode selectionMode,
        IReadOnlyList<string> mergedPathEntries)
    {
        foreach (var pathEntry in mergedPathEntries)
        {
            if (ContainsNodeModules(pathEntry))
            {
                continue;
            }

            var exePath = Path.Combine(pathEntry, "squad.exe");
            if (_environmentProvider.FileExists(exePath))
            {
                var provenancePath = GetExecutableProvenancePath(exePath);
                return CreateResolvedCandidate(
                    selectionMode,
                    GetNativeInstallSource(provenancePath),
                    CliRuntimeType.NativeExecutable,
                    exePath) with { ProvenancePath = provenancePath, PackageId = GetWingetPackageId(provenancePath) };
            }
        }

        var npmPrefixResult = await ProbeNpmPrefixAsync().ConfigureAwait(false);
        foreach (var pathEntry in mergedPathEntries)
        {
            if (ContainsNodeModules(pathEntry))
            {
                continue;
            }

            var cmdPath = Path.Combine(pathEntry, "squad.cmd");
            if (!_environmentProvider.FileExists(cmdPath))
            {
                continue;
            }

            if (npmPrefixResult.Prefix is not null && IsPathWithin(pathEntry, npmPrefixResult.Prefix))
            {
                continue;
            }

            return CreateResolvedCandidate(
                selectionMode,
                CliInstallSource.NativeOther,
                CliRuntimeType.NpmShim,
                cmdPath);
        }

        return CreateUnavailableCandidate(selectionMode, CliInstallSource.NativeOther);
    }

    private ResolvedCliCandidate ResolveCustomPath(string customPath, IReadOnlyList<string> mergedPathEntries)
    {
        if (!_environmentProvider.FileExists(customPath))
        {
            return CreateUnavailableCandidate(
                CliSelectionMode.CustomPath,
                CliInstallSource.Custom,
                "Check your custom installation source for updates.");
        }

        var runtimeType = GetRuntimeTypeFromExtension(customPath);
        var provenancePath = runtimeType == CliRuntimeType.NativeExecutable ? GetExecutableProvenancePath(customPath) : customPath;
        return CreateResolvedCandidate(
            CliSelectionMode.CustomPath,
            CliInstallSource.Custom,
            runtimeType,
            runtimeType == CliRuntimeType.NodeScript ? FindExecutableOnPath(mergedPathEntries, "node.exe") ?? string.Empty : customPath,
            runtimeType == CliRuntimeType.NodeScript ? customPath : null) with
        {
            ProvenancePath = provenancePath,
            PackageId = runtimeType == CliRuntimeType.NativeExecutable ? GetWingetPackageId(provenancePath) : null,
            PackageJsonPath = runtimeType == CliRuntimeType.NativeExecutable ? null : FindPackageJson(customPath)
        };
    }

    private async Task<CliInvocationResult> RunVersionProbeAsync(ResolvedCliCandidate candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate.ExecutablePath))
            return new CliInvocationResult(-1, null, "Node executable was not found for the selected CLI.", false);
        if (candidate.RuntimeType == CliRuntimeType.NpmShim)
        {
            var cmdInvocation = $"{CliCmdEscaping.CmdQuoteToken(candidate.ExecutablePath)} --version";
            return await _processRunner
                .RunAsync("cmd.exe", ["/d", "/s", "/c", cmdInvocation], ProbeTimeout)
                .ConfigureAwait(false);
        }

        if (candidate.RuntimeType == CliRuntimeType.NodeScript && !string.IsNullOrWhiteSpace(candidate.EntryScriptPath))
        {
            return await _processRunner
                .RunAsync(candidate.ExecutablePath, [candidate.EntryScriptPath, "--version"], ProbeTimeout)
                .ConfigureAwait(false);
        }

        return await _processRunner
            .RunAsync(candidate.ExecutablePath, ["--version"], ProbeTimeout)
            .ConfigureAwait(false);
    }

    private async Task<string?> ProbeTargetVersionAsync(ResolvedCliCandidate candidate)
    {
        if (SquadRuntimeCompatibility.Assess(candidate).UpdateCheckJson)
        {
            var updateCheckResult = await RunSafeProbeAsync(() => RunUpdateCheckJsonAsync(candidate)).ConfigureAwait(false);
            if (!updateCheckResult.TimedOut &&
                (updateCheckResult.ExitCode == 0 || updateCheckResult.ExitCode == 1 || updateCheckResult.ExitCode == 2) &&
                TryParseUpdateCheckTargetVersion(updateCheckResult.Stdout, out var targetVersion))
            {
                if (targetVersion is null || GetReleaseChannel(targetVersion) == GetReleaseChannel(candidate.Version))
                    return targetVersion;
                return null;
            }

            SquadDashTrace.Write(
                "CliResolution",
                "Falling back to npm target-version probe after update-check --json returned an unparseable result.");
        }

        var channel = GetReleaseChannel(candidate.Version);
        if (channel is null or "unknown")
            return null;
        var package = channel == "stable" ? SquadPackageName : $"{SquadPackageName}@{channel}";
        var target = await RunSafeProbeAsync(() => RunNpmAsync(["view", package, "version"])).ConfigureAwait(false);

        return target.ExitCode == 0 && !target.TimedOut && TryParseSemVersion(target.Stdout, out _, out var parsed) &&
               GetReleaseChannel(parsed) == channel
            ? parsed
            : null;
    }

    private async Task<CliInvocationResult> RunUpdateCheckJsonAsync(ResolvedCliCandidate candidate)
    {
        if (candidate.RuntimeType == CliRuntimeType.NpmShim)
        {
            var cmdInvocation =
                 $"{CliCmdEscaping.CmdQuoteToken(candidate.ExecutablePath)} update-check --json --refresh";
            return await _processRunner
                .RunAsync("cmd.exe", ["/d", "/s", "/c", cmdInvocation], ProbeTimeout)
                .ConfigureAwait(false);
        }

        if (candidate.RuntimeType == CliRuntimeType.NodeScript && !string.IsNullOrWhiteSpace(candidate.EntryScriptPath))
        {
            return await _processRunner
                .RunAsync(candidate.ExecutablePath, [candidate.EntryScriptPath, "update-check", "--json", "--refresh"], ProbeTimeout)
                .ConfigureAwait(false);
        }

        return await _processRunner
            .RunAsync(candidate.ExecutablePath, ["update-check", "--json", "--refresh"], ProbeTimeout)
            .ConfigureAwait(false);
    }

    private static bool TryParseUpdateCheckTargetVersion(string? json, out string? targetVersion)
    {
        targetVersion = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!document.RootElement.TryGetProperty("latest", out var latestElement))
            {
                // Structured output with no latest version (for example '{}'
                // when SQUAD_NO_UPDATE_CHECK=1) is still a successful probe.
                return true;
            }

            if (latestElement.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (latestElement.ValueKind == JsonValueKind.String &&
                TryParseSemVersion(latestElement.GetString(), out _, out var parsed))
            {
                targetVersion = parsed;
                return true;
            }
        }
        catch (JsonException ex)
        {
            SquadDashTrace.Write("CliResolution", $"Failed to parse update-check JSON output: {ex.Message}");
        }

        return false;
    }

    private async Task<(string? Prefix, bool TimedOut)> ProbeNpmPrefixAsync()
    {
        var result = await RunSafeProbeAsync(() => RunNpmAsync(["config", "get", "prefix"])).ConfigureAwait(false);

        if (result.TimedOut || result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout))
        {
            return (null, result.TimedOut);
        }

        var normalized = NormalizePath(result.Stdout.Trim());
        return (normalized, false);
    }

    private Task<CliInvocationResult> RunNpmAsync(string[] arguments)
    {
        if (OperatingSystem.IsWindows())
        {
            var mergedPathEntries = GetMergedPathEntries();
            if (FindNpmNodeInvocation() is { } npm)
                return _processRunner.RunAsync(npm.Node, new[] { npm.Script }.Concat(arguments).ToArray(), ProbeTimeout);

            var npmExePath = FindExecutableOnPath(mergedPathEntries, "npm.exe");
            if (!string.IsNullOrWhiteSpace(npmExePath))
            {
                return _processRunner.RunAsync(npmExePath, arguments, ProbeTimeout);
            }
        }

        return _processRunner.RunAsync("npm", arguments, ProbeTimeout);
    }

    private (string Node, string Script)? FindNpmNodeInvocation()
    {
        var paths = GetMergedPathEntries();
        var node = FindExecutableOnPath(paths, "node.exe");
        if (node is null) return null;
        foreach (var path in paths)
        {
            var script = Path.Combine(path, "node_modules", "npm", "bin", "npm-cli.js");
            if (_environmentProvider.FileExists(script)) return (node, script);
        }
        return null;
    }

    private CliUpdateInstruction CreateUpdateInstruction(
        ResolvedCliCandidate candidate,
        string? installedVersion,
        string? targetVersion)
    {
        var canAutoUpdate = false;
        if (candidate.IsAvailable &&
            (candidate.DetectedSource is CliInstallSource.WorkspaceNpm or CliInstallSource.GlobalNpm) &&
            string.IsNullOrWhiteSpace(candidate.ProbeError) &&
            TryParseSemVersion(installedVersion, out _, out _) &&
            TryParseSemVersion(targetVersion, out _, out _) &&
            GetReleaseChannel(installedVersion) is not (null or "unknown") &&
            GetReleaseChannel(installedVersion) == GetReleaseChannel(targetVersion))
        {
            canAutoUpdate = CompareSemVersions(targetVersion!, installedVersion!) > 0;
        }

        return candidate.DetectedSource switch
        {
            CliInstallSource.WorkspaceNpm when !candidate.IsAvailable =>
                new CliUpdateInstruction(
                    UpdateCommand: null,
                    CanAutoUpdate: false,
                    DisplayMessage: candidate.IsPresent ? candidate.ProbeError :
                        $"Run 'npm install --save-dev --save-exact {SquadAcquisitionPolicy.NpmRegistryArguments} {SquadPackageName}@{SquadAcquisitionPolicy.NpmVersion}' to install Squad CLI in this workspace.",
                    TargetVersion: targetVersion),

            CliInstallSource.WorkspaceNpm =>
                new CliUpdateInstruction(
                    UpdateCommand: canAutoUpdate ? $"npm install --save-dev --save-exact {SquadPackageName}@{targetVersion}" : null,
                    CanAutoUpdate: canAutoUpdate,
                    DisplayMessage: candidate.ProbeError ?? "Check for updates explicitly to discover a target in the selected release channel.",
                    TargetVersion: targetVersion),

            CliInstallSource.GlobalNpm =>
                new CliUpdateInstruction(
                    UpdateCommand: canAutoUpdate ? $"npm install -g {SquadPackageName}@{targetVersion}" : null,
                    CanAutoUpdate: canAutoUpdate,
                    DisplayMessage: candidate.ProbeError ?? candidate.UpdateInstruction.DisplayMessage ??
                        "Check for updates explicitly to discover a target in the selected release channel.",
                    TargetVersion: targetVersion),

            CliInstallSource.NativeWinget =>
                new CliUpdateInstruction(
                    UpdateCommand: null,
                    CanAutoUpdate: false,
                    DisplayMessage: candidate.PackageId is not null
                        ? $"Squad CLI package '{candidate.PackageId}' was detected at '{candidate.ProvenancePath}'. Check that exact WinGet package for available versions; no published target has been verified."
                        : $"WinGet path '{candidate.ProvenancePath}' was detected, but the package identity is ambiguous. Verify the owning package before updating.",
                    TargetVersion: null),

            CliInstallSource.NativeOther =>
                new CliUpdateInstruction(
                    UpdateCommand: null,
                    CanAutoUpdate: false,
                    DisplayMessage: "Squad CLI was installed outside npm. Check your installation source for updates.",
                    TargetVersion: targetVersion),

            CliInstallSource.Custom =>
                new CliUpdateInstruction(
                    UpdateCommand: null,
                    CanAutoUpdate: false,
                    DisplayMessage: "Check your custom installation source for updates.",
                    TargetVersion: targetVersion),

            _ => new CliUpdateInstruction(
                UpdateCommand: null,
                CanAutoUpdate: false,
                DisplayMessage: null,
                TargetVersion: targetVersion)
        };
    }

    private IReadOnlyList<string> GetMergedPathEntries()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<string>();
        foreach (var target in new[]
                 {
                     EnvironmentVariableTarget.Process,
                     EnvironmentVariableTarget.User,
                     EnvironmentVariableTarget.Machine
                 })
        {
            var pathValue = _environmentProvider.GetEnvironmentVariable("PATH", target);
            if (string.IsNullOrWhiteSpace(pathValue))
            {
                continue;
            }

            foreach (var entry in pathValue.Split(
                         Path.PathSeparator,
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var normalized = NormalizePath(entry);
                if (string.IsNullOrWhiteSpace(normalized) || !seen.Add(normalized))
                {
                    continue;
                }

                merged.Add(normalized);
            }
        }

        return merged;
    }

    private string? ResolveEntryScriptPath(string packageRoot)
    {
        var packageJsonPath = Path.Combine(packageRoot, "package.json");
        var binValue = TryReadBinPathFromPackageJson(packageJsonPath);
        if (!string.IsNullOrWhiteSpace(binValue))
        {
            var candidatePath = Path.Combine(packageRoot, NormalizeRelativePath(binValue));
            if (_environmentProvider.FileExists(candidatePath))
            {
                return candidatePath;
            }
        }

        var fallbackPath = Path.Combine(packageRoot, "dist", "cli-entry.js");
        return _environmentProvider.FileExists(fallbackPath) ? fallbackPath : null;
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        return relativePath
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);
    }

    private string? TryReadBinPathFromPackageJson(string packageJsonPath)
    {
        if (!_environmentProvider.FileExists(packageJsonPath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (!document.RootElement.TryGetProperty("bin", out var binElement))
            {
                return null;
            }

            if (binElement.ValueKind == JsonValueKind.String)
            {
                return binElement.GetString();
            }

            if (binElement.ValueKind == JsonValueKind.Object &&
                binElement.TryGetProperty("squad", out var squadElement) &&
                squadElement.ValueKind == JsonValueKind.String)
            {
                return squadElement.GetString();
            }
        }
        catch (Exception ex)
        {
            SquadDashTrace.Write("CliResolution", $"Unable to read package.json bin.squad path: {ex.Message}");
        }

        return null;
    }

    private string? FindExecutableOnPath(IReadOnlyList<string> mergedPathEntries, string fileName)
    {
        foreach (var pathEntry in mergedPathEntries)
        {
            var candidate = Path.Combine(pathEntry, fileName);
            if (_environmentProvider.FileExists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool TryParseSemVersion(string? value, out ParsedSemVersion version, out string normalized)
    {
        version = default;
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var match = SemVersionRegex.Match(value);
        if (!match.Success ||
            !int.TryParse(match.Groups["major"].Value, out var major) ||
            !int.TryParse(match.Groups["minor"].Value, out var minor) ||
            !int.TryParse(match.Groups["patch"].Value, out var patch))
        {
            return false;
        }

        version = new ParsedSemVersion(major, minor, patch);
        normalized = match.Value.TrimStart('v', 'V');
        return SquadRuntimeCompatibility.TryParseVersion(normalized, out _);
    }

    private static string? GetReleaseChannel(string? version)
    {
        if (!SquadRuntimeCompatibility.TryParseVersion(version, out _)) return null;
        var withoutBuild = version!.Split('+')[0];
        var dash = withoutBuild.IndexOf('-');
        if (dash < 0) return "stable";
        var qualifier = withoutBuild[(dash + 1)..].Split('.')[0].ToLowerInvariant();
        return qualifier switch
        {
            "preview" => "preview",
            "insider" or "insiders" => "insider",
            _ => "unknown"
        };
    }

    private static int CompareSemVersions(string left, string right)
    {
        SquadRuntimeCompatibility.TryParseVersion(left, out var leftCore);
        SquadRuntimeCompatibility.TryParseVersion(right, out var rightCore);
        var comparison = leftCore.CompareTo(rightCore);
        if (comparison != 0) return comparison;
        var leftPre = left.Split('+')[0].Split('-', 2).Skip(1).FirstOrDefault();
        var rightPre = right.Split('+')[0].Split('-', 2).Skip(1).FirstOrDefault();
        if (leftPre is null || rightPre is null) return leftPre == rightPre ? 0 : leftPre is null ? 1 : -1;
        var leftParts = leftPre.Split('.');
        var rightParts = rightPre.Split('.');
        for (var i = 0; i < Math.Min(leftParts.Length, rightParts.Length); i++)
        {
            var leftNumeric = leftParts[i].All(char.IsDigit);
            var rightNumeric = rightParts[i].All(char.IsDigit);
            comparison = leftNumeric && rightNumeric
                ? leftParts[i].Length.CompareTo(rightParts[i].Length)
                : leftNumeric == rightNumeric ? 0 : leftNumeric ? -1 : 1;
            if (comparison == 0) comparison = string.CompareOrdinal(leftParts[i], rightParts[i]);
            if (comparison != 0) return comparison;
        }
        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static string? BuildProbeError(CliInvocationResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.Stderr))
        {
            return result.Stderr.Trim();
        }

        if (!string.IsNullOrWhiteSpace(result.Stdout))
        {
            return result.Stdout.Trim();
        }

        return $"CLI exited with code {result.ExitCode}.";
    }

    private static ResolvedCliCandidate CreateResolvedCandidate(
        CliSelectionMode selectionMode,
        CliInstallSource source,
        CliRuntimeType runtimeType,
        string executablePath,
        string? entryScriptPath = null)
    {
        return new ResolvedCliCandidate(
            SelectionMode: selectionMode,
            DetectedSource: source,
            RuntimeType: runtimeType,
            ExecutablePath: executablePath,
            EntryScriptPath: entryScriptPath,
            Version: null,
            IsAvailable: true,
            AgentCmdSupport: CliCapabilityStatus.Unknown,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null))
        {
            ProvenancePath = entryScriptPath ?? executablePath
        };
    }

    private static ResolvedCliCandidate CreateUnavailableCandidate(
        CliSelectionMode selectionMode,
        CliInstallSource source,
        string? displayMessage = null)
    {
        return new ResolvedCliCandidate(
            SelectionMode: selectionMode,
            DetectedSource: source,
            RuntimeType: CliRuntimeType.NpmShim,
            ExecutablePath: string.Empty,
            EntryScriptPath: null,
            Version: null,
            IsAvailable: false,
            AgentCmdSupport: CliCapabilityStatus.Unknown,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(
                UpdateCommand: null,
                CanAutoUpdate: false,
                DisplayMessage: displayMessage,
                TargetVersion: null));
    }

    private static CliRuntimeType GetRuntimeTypeFromExtension(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".exe" => CliRuntimeType.NativeExecutable,
            ".cmd" or ".bat" => CliRuntimeType.NpmShim,
            _ => CliRuntimeType.NodeScript
        };
    }

    private static bool ContainsNodeModules(string path)
    {
        return path.IndexOf("node_modules", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsPathWithin(string candidatePath, string containerPath)
    {
        var normalizedCandidate = NormalizePath(candidatePath);
        var normalizedContainer = NormalizePath(containerPath);
        if (normalizedCandidate.Length == 0 || normalizedContainer.Length == 0)
        {
            return false;
        }

        if (string.Equals(normalizedCandidate, normalizedContainer, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = normalizedContainer.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedContainer
            : normalizedContainer + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(trimmed)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            SquadDashTrace.Write("CliResolution", $"Path normalization failed for '{trimmed}': {ex.Message}");
            return trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private readonly record struct ParsedSemVersion(int Major, int Minor, int Patch) : IComparable<ParsedSemVersion>
    {
        public int CompareTo(ParsedSemVersion other)
        {
            var major = Major.CompareTo(other.Major);
            if (major != 0)
            {
                return major;
            }

            var minor = Minor.CompareTo(other.Minor);
            if (minor != 0)
            {
                return minor;
            }

            return Patch.CompareTo(other.Patch);
        }

        public static bool operator >(ParsedSemVersion left, ParsedSemVersion right) => left.CompareTo(right) > 0;
        public static bool operator <(ParsedSemVersion left, ParsedSemVersion right) => left.CompareTo(right) < 0;
        public static bool operator >=(ParsedSemVersion left, ParsedSemVersion right) => left.CompareTo(right) >= 0;
        public static bool operator <=(ParsedSemVersion left, ParsedSemVersion right) => left.CompareTo(right) <= 0;
    }

    private static string GetExecutableProvenancePath(string executablePath)
    {
        try { return File.ResolveLinkTarget(executablePath, returnFinalTarget: true)?.FullName ?? executablePath; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return executablePath; }
    }

    private static string? GetWingetPackageId(string executablePath)
    {
        var segments = NormalizePath(executablePath).Split(Path.DirectorySeparatorChar);
        var packages = Array.FindIndex(segments, s => s.Equals("Packages", StringComparison.OrdinalIgnoreCase));
        if (packages < 1 || !segments[packages - 1].Equals("WinGet", StringComparison.OrdinalIgnoreCase) ||
            packages + 1 >= segments.Length)
            return null;
        var packageDirectory = segments[packages + 1];
        foreach (var id in new[] { SquadCliCommands.WingetPackageId, SquadCliCommands.LegacyWingetPackageId })
            if (packageDirectory.StartsWith(id + "_", StringComparison.OrdinalIgnoreCase) ||
                packageDirectory.Equals(id, StringComparison.OrdinalIgnoreCase))
                return id;
        return null;
    }

    private static CliInstallSource GetNativeInstallSource(string executablePath)
    {
        var normalized = NormalizePath(executablePath)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (normalized.IndexOf($"{Path.DirectorySeparatorChar}Microsoft{Path.DirectorySeparatorChar}WinGet{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return CliInstallSource.NativeWinget;
        }

        return CliInstallSource.NativeOther;
    }
}

using System.IO;
using System.Text;
using System.Text.Json;

namespace SquadDash;

internal sealed class SquadInstallationStateService {
    public SquadInstallationState GetState(string activeDirectory, ResolvedCliCandidate resolvedCandidate) {
        ArgumentException.ThrowIfNullOrWhiteSpace(activeDirectory);
        ArgumentNullException.ThrowIfNull(resolvedCandidate);

        var normalizedDirectory = Path.GetFullPath(activeDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var layout = SquadWorkspaceLayoutResolver.Resolve(normalizedDirectory);
        var squadFolderPath = layout?.TeamSquadFolderPath ?? Path.Combine(normalizedDirectory, ".squad");
        var teamFilePath = layout?.TeamFilePath ?? Path.Combine(squadFolderPath, "team.md");
        var packageJsonPath = Path.Combine(normalizedDirectory, "package.json");
        var workspaceInitialized = layout?.IsTeamStateResolved != false && File.Exists(teamFilePath);
        var hasPackageManifest = File.Exists(packageJsonPath);
        var resolvedCommandPath = resolvedCandidate.EntryScriptPath ?? resolvedCandidate.ExecutablePath;
        var hasResolvedCli = resolvedCandidate.IsAvailable && !string.IsNullOrWhiteSpace(resolvedCommandPath);
        var mutationSafety = SquadWorkspaceMutationSafety.Observe(normalizedDirectory);

        return new SquadInstallationState(
            normalizedDirectory,
            squadFolderPath,
            teamFilePath,
            packageJsonPath,
            resolvedCommandPath ?? string.Empty,
            workspaceInitialized,
            hasPackageManifest,
            hasResolvedCli,
            workspaceInitialized && hasResolvedCli && layout?.RequiresReadOnly != true && !mutationSafety.ProtectCasting,
            layout?.ProjectSquadFolderPath,
            layout?.TeamSquadFolderPath,
            layout?.IsRemote ?? false,
            layout?.StateBackend,
            layout?.StateLocation,
            layout?.ProjectKey,
            layout?.ResolutionReason,
            resolvedCandidate.DetectedSource,
            resolvedCandidate.UpdateInstruction.DisplayMessage,
            SquadRuntimeCompatibility.Assess(resolvedCandidate),
            mutationSafety,
            layout);
    }

}

internal sealed record SquadInstallationState(
    string ActiveDirectory,
    string SquadFolderPath,
    string TeamFilePath,
    string PackageJsonPath,
    string LocalSquadCommandPath,
    bool IsWorkspaceInitialized,
    bool HasPackageManifest,
    bool HasLocalCliCommand,
    bool IsSquadInstalledForActiveDirectory,
    string? ProjectSquadFolderPath = null,
    string? TeamSquadFolderPath = null,
    bool UsesRemoteTeamRoot = false,
    string? StateBackend = null,
    string? StateLocation = null,
    string? ProjectKey = null,
    string? SquadResolutionReason = null,
    CliInstallSource DetectedCliSource = CliInstallSource.Unknown,
    string? CliUpdateGuidance = null,
    SquadRuntimeAssessment? RuntimeAssessment = null,
    SquadWorkspaceMutationSafety? MutationSafety = null,
    SquadWorkspaceLayout? WorkspaceLayout = null) {

    public bool RequiresReadOnly => WorkspaceLayout?.RequiresReadOnly == true || MutationSafety?.ProtectCasting == true;
}

internal static class SquadInstallDiagnosticsFormatter {
    public static string Build(SquadInstallationState state) {
        var localSquadShimPath = Path.Combine(
            state.ActiveDirectory,
            "node_modules",
            ".bin",
            "squad.cmd");
        var localSquadCliEntryPath = ResolveWorkspaceRelativePath(
            state.ActiveDirectory,
            SquadCliCommands.LocalCliEntryPath);
        var localSquadCliPackagePath = ResolveWorkspaceRelativePath(
            state.ActiveDirectory,
            SquadCliCommands.LocalCliPackagePath);
        var localShimFound = File.Exists(localSquadShimPath);
        var localEntryFound = File.Exists(localSquadCliEntryPath);
        var localPackageFound = File.Exists(localSquadCliPackagePath);

        var builder = new StringBuilder();
        builder.AppendLine($"Workspace: {state.ActiveDirectory}");
        builder.AppendLine($".squad/team.md: {FoundOrMissing(File.Exists(state.TeamFilePath))}");
        builder.AppendLine($"workspace package.json: {FoundOrMissing(File.Exists(state.PackageJsonPath))}");
        builder.AppendLine($"workspace-local Squad CLI shim: {FoundOrMissing(localShimFound)}");
        builder.AppendLine($"workspace-local Squad CLI entry: {FoundOrMissing(localEntryFound)}");
        builder.AppendLine($"workspace-local Squad CLI package metadata: {FoundOrMissing(localPackageFound)}");
        builder.AppendLine($"resolved .squad path: {state.SquadFolderPath}");
        builder.AppendLine();
        builder.AppendLine("Paths");
        builder.AppendLine($"team.md: {state.TeamFilePath}");
        builder.AppendLine($"workspace package.json: {state.PackageJsonPath}");
        builder.AppendLine($"selected CLI command: {ValueOrNone(state.LocalSquadCommandPath)}");
        builder.AppendLine($"workspace-local Squad CLI shim: {localSquadShimPath}");
        builder.AppendLine($"workspace-local Squad CLI entry: {localSquadCliEntryPath}");
        builder.AppendLine($"workspace-local Squad CLI package metadata: {localSquadCliPackagePath}");
        builder.AppendLine();
        builder.AppendLine("State");
        builder.AppendLine($"workspace initialized: {YesOrNo(state.IsWorkspaceInitialized)}");
        builder.AppendLine($"SquadDash workspace status: {DescribeWorkspaceStatus(state)}");
        builder.AppendLine($"selected CLI available: {YesOrNo(state.HasLocalCliCommand)}");
        builder.AppendLine($"selected CLI source: {DescribeCliSource(state.DetectedCliSource)}");
        builder.AppendLine($"selected CLI version: {state.RuntimeAssessment?.FullVersion ?? "(unknown)"}");
        builder.AppendLine($"workspace-local CLI files: {DescribeLocalCliFiles(localShimFound, localEntryFound)}");
        builder.AppendLine($"workspace-local CLI version: {ReadLocalCliVersion(localSquadCliPackagePath)}");
        builder.AppendLine($"runtime assessment: {state.RuntimeAssessment?.Diagnostic ?? "Not yet assessed."}");
        builder.AppendLine($"workspace mutation safety: {state.MutationSafety?.Diagnostic ?? "Not yet observed."}");
        builder.AppendLine($"workspace state access: {(state.WorkspaceLayout?.RequiresReadOnly == true ? "read-only" : "normal")}");
        builder.AppendLine($"casting state access: {(state.MutationSafety?.ProtectCasting == true ? "protected" : "normal")}");
        if (state.WorkspaceLayout is { } layout) {
            builder.AppendLine($"project config: {layout.Config.Status} ({layout.ProjectConfigPath})");
            builder.AppendLine($"config schema version (not CLI version): {layout.Config.SchemaVersion ?? "(none)"}");
            builder.AppendLine($"config diagnostic: {layout.Config.Diagnostic}");
            builder.AppendLine($"team state resolved: {YesOrNo(layout.IsTeamStateResolved)}");
            var backendSupport = layout.Config.Status is SquadWorkspaceConfigStatus.Invalid or SquadWorkspaceConfigStatus.Unreadable
                ? "unknown (config invalid or unreadable)"
                : YesOrNo(layout.Config.IsBackendSupported);
            builder.AppendLine($"state backend supported: {backendSupport}");
        }

        if (!string.IsNullOrWhiteSpace(state.SquadResolutionReason))
            builder.AppendLine($"resolution: {state.SquadResolutionReason}");
        if (!string.IsNullOrWhiteSpace(state.CliUpdateGuidance))
            builder.AppendLine($"update guidance: {state.CliUpdateGuidance}");
        if (state.ProjectSquadFolderPath is { Length: > 0 } &&
            !string.Equals(state.ProjectSquadFolderPath, state.SquadFolderPath, StringComparison.OrdinalIgnoreCase))
            builder.AppendLine($"project .squad path: {state.ProjectSquadFolderPath}");
        if (!string.IsNullOrWhiteSpace(state.StateLocation))
            builder.AppendLine($"state location: {state.StateLocation}");
        if (!string.IsNullOrWhiteSpace(state.StateBackend))
            builder.AppendLine($"state backend: {state.StateBackend}");
        if (!string.IsNullOrWhiteSpace(state.ProjectKey))
            builder.AppendLine($"project key: {state.ProjectKey}");

        return builder.ToString().TrimEnd();
    }

    private static string ResolveWorkspaceRelativePath(string workspacePath, string relativePath) =>
        Path.Combine(new[] { workspacePath }
            .Concat(relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .ToArray());

    private static string FoundOrMissing(bool exists) => exists ? "found" : "missing";

    private static string YesOrNo(bool value) => value ? "yes" : "no";

    private static string ValueOrNone(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "(none)" : value;

    private static string DescribeWorkspaceStatus(SquadInstallationState state) {
        if (state.WorkspaceLayout?.RequiresReadOnly == true)
            return "workspace state is read-only";
        if (state.MutationSafety?.ProtectCasting == true)
            return "casting changes are protected";
        if (!state.IsWorkspaceInitialized)
            return "not initialized";
        if (!state.HasLocalCliCommand)
            return "selected CLI unavailable";
        return "ready";
    }

    private static string DescribeLocalCliFiles(bool shimFound, bool entryFound) =>
        (shimFound, entryFound) switch {
            (true, true) => "shim and entry found",
            (true, false) => "shim found; entry missing",
            (false, true) => "entry found; shim missing",
            _ => "not found"
        };

    private static string ReadLocalCliVersion(string packagePath) {
        if (!File.Exists(packagePath))
            return "(unknown; package metadata missing)";
        try {
            using var document = JsonDocument.Parse(File.ReadAllText(packagePath));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("version", out var version) &&
                version.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(version.GetString()))
                return version.GetString()!;
            return "(unknown; package version missing)";
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or
                                   NotSupportedException or System.Security.SecurityException) {
            return $"(unreadable: {ex.Message})";
        }
    }

    private static string DescribeCliSource(CliInstallSource source) =>
        source switch {
            CliInstallSource.WorkspaceNpm => "workspace npm",
            CliInstallSource.GlobalNpm => "global npm",
            CliInstallSource.NativeWinget => "native (winget)",
            CliInstallSource.NativeOther => "native",
            CliInstallSource.Custom => "custom",
            _ => "unknown"
        };
}

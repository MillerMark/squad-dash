using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace SquadDash;

internal static class SquadTeamRootRepairService {
    // Squad-specific folder names that are safe to remove when duplicated at the workspace root.
    private static readonly string[] SquadOwnedFolderNames = [
        "agents", "casting", "code-health-reports", "orchestration-log"
    ];

    // Squad-specific file names that are safe to remove when duplicated at the workspace root.
    private static readonly string[] SquadOwnedFileNames = [
        "code-health.md"
    ];

    public static SquadTeamRootAssessment Assess(string workspaceFolder) {
        var normalized = Path.GetFullPath(workspaceFolder)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var layout = SquadWorkspaceLayoutResolver.Resolve(normalized);
        var squadDir = layout?.ProjectSquadFolderPath ?? Path.Combine(normalized, ".squad");
        if (!Directory.Exists(squadDir))
            return SquadTeamRootAssessment.Clean(normalized);

        try {
            var configPath = Path.Combine(squadDir, "config.json");
            var configNeedsRepair = File.Exists(configPath) &&
                IsTeamRootMisconfigured(configPath, Path.GetDirectoryName(squadDir)!);
            var pollution = FindRootPollution(normalized, squadDir);
            var safety = SquadWorkspaceMutationSafety.Observe(normalized);
            return new SquadTeamRootAssessment(normalized, configNeedsRepair, pollution,
                safety.ProtectCasting ? safety.Diagnostic : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   ArgumentException or NotSupportedException or System.Security.SecurityException) {
            var diagnostic = $"Root pollution inspection is incomplete: {ex.Message} No repair was attempted.";
            SquadDashTrace.Write(TraceCategory.General, diagnostic);
            return new(normalized, false, [], diagnostic);
        }
    }

    public static bool RepairConfig(string workspaceFolder, ResolvedCliCandidate candidate) =>
        RepairConfig(workspaceFolder, SquadRuntimeCompatibility.Assess(candidate));

    public static bool RepairConfig(string workspaceFolder, SquadRuntimeAssessment assessment) {
        var normalized = Path.GetFullPath(workspaceFolder)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var layout = SquadWorkspaceLayoutResolver.Resolve(normalized);
        var squadDir = layout?.ProjectSquadFolderPath ?? Path.Combine(normalized, ".squad");
        var projectDirectory = Path.GetDirectoryName(squadDir)!;
        var configPath = Path.Combine(squadDir, "config.json");

        var blocked = SquadInstallerService.GetHostMutationBlockReason(normalized, assessment);
        if (blocked is not null)
            throw new InvalidOperationException(blocked);

        if (!IsTeamRootMisconfigured(configPath, projectDirectory))
            return false;

        var rootCastingBlock = GetRootCastingBlockReason(projectDirectory, squadDir);
        if (rootCastingBlock is not null)
            throw new InvalidOperationException(rootCastingBlock);

        var obj = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        obj["teamRoot"] = Path.GetFileName(squadDir);
        var updated = obj.ToJsonString(JsonFileStorage.PrettyPrint);
        File.WriteAllText(configPath, updated + Environment.NewLine, Encoding.UTF8);
        return true;
    }

    public static SquadTeamRootCleanupResult CleanRootPollution(string workspaceFolder, ResolvedCliCandidate candidate) =>
        CleanRootPollution(workspaceFolder, SquadRuntimeCompatibility.Assess(candidate));

    public static SquadTeamRootCleanupResult CleanRootPollution(string workspaceFolder, SquadRuntimeAssessment assessment) {
        var normalized = Path.GetFullPath(workspaceFolder)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var layout = SquadWorkspaceLayoutResolver.Resolve(normalized);
        var squadDir = layout?.ProjectSquadFolderPath ?? Path.Combine(normalized, ".squad");
        var cleaned = new List<string>();
        var failed = new List<string>();

        try {
            var blocked = SquadInstallerService.GetHostMutationBlockReason(normalized, assessment);
            if (blocked is not null)
                return new([], [blocked]);
            if (!Directory.Exists(squadDir))
                return new([], []);
            if (layout is null || !PathsEqual(layout.TeamSquadFolderPath, squadDir) || layout.IsRemote ||
                !PathsEqual(Path.GetDirectoryName(squadDir)!, normalized))
                return new([], ["Root cleanup requires resolved project-local state; linked or external state is not root pollution."]);
            var castingBlock = GetRootCastingBlockReason(normalized, squadDir);
            if (castingBlock is not null)
                return new([], [castingBlock]);
            if (RepairConfig(normalized, assessment))
                cleaned.Add(Path.GetFileName(squadDir) + "/config.json (teamRoot repaired)");
        }
        catch (Exception ex) {
            return new([], [$"Root cleanup could not be safely prepared: {ex.Message}"]);
        }

        foreach (var name in SquadOwnedFolderNames) {
            var rootPath = Path.Combine(normalized, name);
            if (!Directory.Exists(rootPath) || !Directory.Exists(Path.Combine(squadDir, name)))
                continue;

            try {
                Directory.Delete(rootPath, recursive: true);
                cleaned.Add(name + "/");
            }
            catch (Exception ex) {
                failed.Add($"{name}/: {ex.Message}");
            }
        }

        foreach (var name in SquadOwnedFileNames) {
            var rootPath = Path.Combine(normalized, name);
            if (!File.Exists(rootPath) || !File.Exists(Path.Combine(squadDir, name)))
                continue;

            try {
                File.Delete(rootPath);
                cleaned.Add(name);
            }
            catch (Exception ex) {
                failed.Add($"{name}: {ex.Message}");
            }
        }

        string[] loopFiles;
        try {
            loopFiles = EnumerateLoopFiles(normalized).ToArray();
        }
        catch (Exception ex) {
            failed.Add($"Root loop files could not be read: {ex.Message}");
            return new(cleaned, failed);
        }
        foreach (var file in loopFiles) {
            var name = Path.GetFileName(file);
            try {
                File.Delete(file);
                cleaned.Add(name);
            }
            catch (Exception ex) {
                failed.Add($"{name}: {ex.Message}");
            }
        }

        return new SquadTeamRootCleanupResult(cleaned, failed);
    }

    private static bool IsTeamRootMisconfigured(string configPath, string workspaceFolder) {
        var config = SquadWorkspaceLayoutResolver.LoadConfig(Path.GetDirectoryName(configPath)!);
        if (config.Status != SquadWorkspaceConfigStatus.Valid || config.RequiresReadOnly ||
            config.StateLocation is not null || string.IsNullOrWhiteSpace(config.TeamRoot))
            return false;

        var resolved = Path.GetFullPath(Path.Combine(workspaceFolder, config.TeamRoot.Trim()));
        return PathsEqual(resolved, workspaceFolder);
    }

    private static string? GetRootCastingBlockReason(string workspaceFolder, string squadDir) {
        var rootCasting = Path.Combine(workspaceFolder, "casting");
        if (!Directory.Exists(rootCasting))
            return null;
        if ((File.GetAttributes(rootCasting) & FileAttributes.ReparsePoint) != 0)
            return "Root casting is a filesystem link; it has been preserved.";

        // Observe has already qualified the resolved .squad casting. Only exact duplicates
        // of that qualified state may be removed; unknown root-only files are never pollution.
        foreach (var entry in Directory.EnumerateFileSystemEntries(rootCasting)) {
            var name = Path.GetFileName(entry);
            if (name is not ("policy.json" or "registry.json" or "history.json") ||
                (File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return "Root casting contains unqualified state; no root cleanup or config repair was performed.";
            var counterpart = Path.Combine(squadDir, "casting", name);
            if (!File.Exists(counterpart) ||
                !File.ReadAllBytes(entry).SequenceEqual(File.ReadAllBytes(counterpart)))
                return "Root casting is not an exact duplicate of qualified .squad state; it has been preserved.";
        }
        return null;
    }

    private static IReadOnlyList<string> FindRootPollution(string workspaceFolder, string squadDir) {
        var items = new List<string>();

        foreach (var name in SquadOwnedFolderNames) {
            if (Directory.Exists(Path.Combine(workspaceFolder, name)) &&
                Directory.Exists(Path.Combine(squadDir, name)))
                items.Add(name + "/");
        }

        foreach (var name in SquadOwnedFileNames) {
            if (File.Exists(Path.Combine(workspaceFolder, name)) &&
                File.Exists(Path.Combine(squadDir, name)))
                items.Add(name);
        }

        items.AddRange(EnumerateLoopFiles(workspaceFolder).Select(Path.GetFileName).OfType<string>());

        return items;
    }

    private static IEnumerable<string> EnumerateLoopFiles(string folder) {
        return Directory.EnumerateFiles(folder, "loop-*.md", SearchOption.TopDirectoryOnly);
    }

    private static bool PathsEqual(string left, string right) {
        var nl = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var nr = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(nl, nr, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed record SquadTeamRootAssessment(
    string WorkspaceFolder,
    bool ConfigNeedsRepair,
    IReadOnlyList<string> PollutionItems,
    string? Diagnostic = null) {

    public bool HasPollution => PollutionItems.Count > 0;

    public static SquadTeamRootAssessment Clean(string workspaceFolder) =>
        new(workspaceFolder, ConfigNeedsRepair: false, PollutionItems: []);
}

internal sealed record SquadTeamRootCleanupResult(
    IReadOnlyList<string> CleanedItems,
    IReadOnlyList<string> FailedItems) {

    public bool AnySuccess => CleanedItems.Count > 0;
    public bool AnyFailure => FailedItems.Count > 0;
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SquadDash;

internal enum SquadWorkspaceConfigStatus { Missing, Valid, Invalid, Unreadable }

internal sealed record SquadWorkspaceConfig(
    SquadWorkspaceConfigStatus Status,
    string? SchemaVersion = null,
    string? TeamRoot = null,
    string? StateBackend = null,
    string? StateLocation = null,
    string? ProjectKey = null,
    bool IsKnownSchema = false,
    bool HasUnknownProperties = false,
    string Diagnostic = "") {

    public bool IsBackendSupported => StateBackend is null ||
        string.Equals(StateBackend, "local", StringComparison.OrdinalIgnoreCase);
    public bool RequiresReadOnly => Status is SquadWorkspaceConfigStatus.Invalid or SquadWorkspaceConfigStatus.Unreadable ||
        (Status == SquadWorkspaceConfigStatus.Valid && (!IsKnownSchema || HasUnknownProperties || !IsBackendSupported));
}

internal sealed record SquadWorkspaceLayout(
    string ActiveDirectory,
    string ProjectSquadFolderPath,
    string TeamSquadFolderPath,
    string DirectoryName,
    bool IsRemote,
    string? StateBackend,
    string? StateLocation,
    string? ProjectKey,
    string ResolutionReason) {

    public string TeamFilePath => Path.Combine(TeamSquadFolderPath, "team.md");
    public string ProjectConfigPath => Path.Combine(ProjectSquadFolderPath, "config.json");
    public SquadWorkspaceConfig Config { get; init; } = new(SquadWorkspaceConfigStatus.Missing);
    public bool IsTeamStateResolved { get; init; } = true;
    public bool RequiresReadOnly => Config.RequiresReadOnly || !IsTeamStateResolved;
}

internal static class SquadWorkspaceLayoutResolver {
    private static readonly string[] SquadDirectoryNames = [".squad", ".ai-team"];

    public static string ResolveTeamFilePath(string activeDirectory, params string[] relativeSegments) {
        var normalizedDirectory = Path.GetFullPath(activeDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var teamSquadFolder = Resolve(normalizedDirectory)?.TeamSquadFolderPath
            ?? Path.Combine(normalizedDirectory, ".squad");
        return Path.Combine(new[] { teamSquadFolder }.Concat(relativeSegments).ToArray());
    }

    public static SquadWorkspaceLayout? Resolve(string activeDirectory) {
        if (string.IsNullOrWhiteSpace(activeDirectory))
            return null;

        var normalizedDirectory = Path.GetFullPath(activeDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var resolved = FindSquadDirectory(normalizedDirectory);
        if (resolved is null)
            return null;

        var (projectSquadDir, directoryName, reason) = resolved.Value;
        var config = LoadConfig(projectSquadDir);
        var teamRoot = config.TeamRoot;
        var teamSquadDir = projectSquadDir;
        var isRemote = false;
        var resolutionReason = reason;
        var isTeamStateResolved = config.Status is SquadWorkspaceConfigStatus.Missing or SquadWorkspaceConfigStatus.Valid;

        var isExternalState =
            string.Equals(config.StateLocation, "external", StringComparison.OrdinalIgnoreCase);
        if (!isTeamStateResolved) {
            resolutionReason = $"{reason}; {config.Diagnostic} Project state is available for inspection only.";
        }
        else if (config.StateLocation is not null && !isExternalState) {
            isTeamStateResolved = false;
            resolutionReason = $"Unsupported state location '{config.StateLocation}'; project state is available for inspection only.";
        }
        else if (isExternalState) {
            var externalStateDir = TryResolveExternalStateDir(config.ProjectKey);
            if (!string.IsNullOrWhiteSpace(externalStateDir)) {
                teamSquadDir = externalStateDir;
                isRemote = true;
                isTeamStateResolved = File.Exists(Path.Combine(teamSquadDir, "team.md"));
                resolutionReason = isTeamStateResolved
                    ? $"Resolved external Squad state from {directoryName}/config.json"
                    : $"External Squad state is unavailable at '{teamSquadDir}': team.md is missing or inaccessible. No local fallback.";
            }
            else {
                isTeamStateResolved = false;
                resolutionReason = "External Squad state is unavailable: projectKey is missing or invalid. Project state is available for inspection only; no local fallback.";
            }
        }

        if (isTeamStateResolved && !isExternalState && !string.IsNullOrWhiteSpace(teamRoot)) {
            try {
                var resolvedTeamSquadDir = TryResolveTeamSquadDirectory(projectSquadDir, teamRoot);
                if (resolvedTeamSquadDir is null) {
                    isTeamStateResolved = false;
                    resolutionReason = "Configured teamRoot could not be resolved; project state is available for inspection only.";
                }
                else if (config.IsBackendSupported && ShouldPreferProjectSquadDirectory(projectSquadDir, resolvedTeamSquadDir)) {
                    teamSquadDir = projectSquadDir;
                    isRemote = false;
                    resolutionReason = "Using project .squad because configured teamRoot has no team.md";
                }
                else {
                    teamSquadDir = resolvedTeamSquadDir;
                    isRemote = !PathsEqual(teamSquadDir, projectSquadDir);
                    resolutionReason = reason;
                    // A resolved project-local path can still need explicit initialization.
                    // Missing linked state must never be treated as a new local workspace.
                    if (isRemote && !File.Exists(Path.Combine(teamSquadDir, "team.md"))) {
                        isTeamStateResolved = false;
                        resolutionReason = $"Configured team state is unavailable at '{teamSquadDir}': team.md is missing or inaccessible.";
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) {
                isTeamStateResolved = false;
                resolutionReason = $"Configured teamRoot is invalid or inaccessible: {ex.Message} Project state is available for inspection only.";
            }
        }

        if (!config.IsBackendSupported)
            resolutionReason += $" State backend '{config.StateBackend}' is unsupported; read-only observation only. No local backend initialization or fallback.";

        return new SquadWorkspaceLayout(
            normalizedDirectory,
            projectSquadDir,
            teamSquadDir,
            directoryName,
            isRemote,
            config.StateBackend,
            config.StateLocation,
            config.ProjectKey,
            resolutionReason) {
            Config = config,
            IsTeamStateResolved = isTeamStateResolved
        };
    }

    private static (string Path, string DirectoryName, string Reason)? FindSquadDirectory(string startDirectory) {
        var current = startDirectory;

        while (true) {
            foreach (var directoryName in SquadDirectoryNames) {
                var candidate = Path.Combine(current, directoryName);
                if (Directory.Exists(candidate)) {
                    return (
                        Path.GetFullPath(candidate),
                        directoryName,
                        $"Found {directoryName} in repository tree");
                }
            }

            var gitMarker = Path.Combine(current, ".git");
            if (Directory.Exists(gitMarker))
                return null;

            if (File.Exists(gitMarker)) {
                var mainCheckout = TryResolveMainWorktreePath(current, gitMarker);
                if (!string.IsNullOrWhiteSpace(mainCheckout)) {
                    foreach (var directoryName in SquadDirectoryNames) {
                        var mainCandidate = Path.Combine(mainCheckout, directoryName);
                        if (Directory.Exists(mainCandidate)) {
                            return (
                                Path.GetFullPath(mainCandidate),
                                directoryName,
                                $"Found {directoryName} in main worktree");
                        }
                    }
                }

                return null;
            }

            var parent = Directory.GetParent(current)?.FullName;
            if (string.IsNullOrWhiteSpace(parent) ||
                string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) {
                return null;
            }

            current = parent;
        }
    }

    private static string? TryResolveMainWorktreePath(string worktreeDirectory, string gitFilePath) {
        try {
            var content = File.ReadAllText(gitFilePath).Trim();
            const string prefix = "gitdir:";
            if (!content.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            var rawGitDir = content[prefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(rawGitDir))
                return null;

            var worktreeGitDir = Path.GetFullPath(Path.Combine(worktreeDirectory, rawGitDir));
            var mainGitDir = Path.GetFullPath(Path.Combine(worktreeGitDir, "..", ".."));
            if (!Directory.Exists(mainGitDir))
                return null;

            return Directory.GetParent(mainGitDir)?.FullName;
        }
        catch {
            return null;
        }
    }

    internal static SquadWorkspaceConfig LoadConfig(string projectSquadDir) {
        var configPath = Path.Combine(projectSquadDir, "config.json");
        try {
            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(SquadWorkspaceConfigStatus.Invalid, Diagnostic: "Squad config must be a JSON object.");

            var errors = new List<string>();
            var hasVersion = root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number;
            if (!hasVersion)
                errors.Add("'version' must be a number (config schema, not CLI version).");
            var teamRoot = ReadOptionalString(root, "teamRoot", errors);
            var backend = ReadOptionalString(root, "stateBackend", errors);
            var location = ReadOptionalString(root, "stateLocation", errors);
            var key = ReadOptionalString(root, "projectKey", errors);
            var usedFields = new HashSet<string>(StringComparer.Ordinal);
            var hasUnknownProperties = false;
            foreach (var property in root.EnumerateObject()) {
                if (property.Name is "version" or "teamRoot" or "stateBackend" or "stateLocation" or "projectKey") {
                    if (!usedFields.Add(property.Name))
                        errors.Add($"'{property.Name}' is duplicated and ambiguous.");
                }
                else {
                    hasUnknownProperties = true;
                }
            }
            return new SquadWorkspaceConfig(
                errors.Count == 0 ? SquadWorkspaceConfigStatus.Valid : SquadWorkspaceConfigStatus.Invalid,
                hasVersion ? version.GetRawText() : null,
                teamRoot, backend, location, key,
                hasVersion && version.TryGetInt32(out var schema) && schema == 1,
                hasUnknownProperties,
                errors.Count == 0
                    ? "Squad config parsed; numeric version identifies the config schema, not the CLI. Unknown properties are left untouched."
                    : string.Join(" ", errors));
        }
        catch (FileNotFoundException) {
            return new(SquadWorkspaceConfigStatus.Missing, Diagnostic: "No Squad config; using existing workspace discovery.");
        }
        catch (DirectoryNotFoundException) {
            return new(SquadWorkspaceConfigStatus.Missing, Diagnostic: "No Squad config; using existing workspace discovery.");
        }
        catch (JsonException ex) {
            return new(SquadWorkspaceConfigStatus.Invalid, Diagnostic: $"Malformed Squad config JSON: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) {
            return new(SquadWorkspaceConfigStatus.Unreadable, Diagnostic: $"Squad config could not be read: {ex.Message}");
        }
    }

    private static string? TryResolveExternalStateDir(string? projectKey) {
        if (!IsValidProjectKey(projectKey))
            return null;

        try {
            var globalDir = ResolveGlobalSquadPath();
            if (!Path.IsPathFullyQualified(globalDir))
                return null;
            return Path.GetFullPath(Path.Combine(globalDir, "projects", projectKey!));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) {
            return null;
        }
    }

    private static string? TryResolveTeamSquadDirectory(string projectSquadDir, string teamRoot) {
        var projectRoot = Directory.GetParent(projectSquadDir)?.FullName;
        if (string.IsNullOrWhiteSpace(projectRoot))
            return null;

        var resolvedTeamRoot = Path.GetFullPath(Path.Combine(projectRoot, teamRoot));
        var nestedSquadDir = Path.Combine(resolvedTeamRoot, ".squad");

        if (File.Exists(Path.Combine(nestedSquadDir, "team.md")) ||
            Directory.Exists(nestedSquadDir)) {
            return Path.GetFullPath(nestedSquadDir);
        }

        var legacySquadDir = Path.Combine(resolvedTeamRoot, ".ai-team");
        if (Directory.Exists(legacySquadDir))
            return Path.GetFullPath(legacySquadDir);

        if (File.Exists(Path.Combine(resolvedTeamRoot, "team.md")) ||
            Directory.Exists(resolvedTeamRoot)) {
            return resolvedTeamRoot;
        }

        return resolvedTeamRoot;
    }

    private static bool ShouldPreferProjectSquadDirectory(string projectSquadDir, string resolvedTeamSquadDir) {
        if (PathsEqual(projectSquadDir, resolvedTeamSquadDir))
            return false;

        return File.Exists(Path.Combine(projectSquadDir, "team.md")) &&
               !File.Exists(Path.Combine(resolvedTeamSquadDir, "team.md"));
    }

    private static bool PathsEqual(string left, string right) {
        var normalizedLeft = Path.GetFullPath(left)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedRight = Path.GetFullPath(right)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidProjectKey(string? projectKey) {
        if (string.IsNullOrWhiteSpace(projectKey) || projectKey.Contains("..", StringComparison.Ordinal) ||
            projectKey.EndsWith('.') ||
            projectKey.Any(c => !((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                (c >= '0' && c <= '9') || c is '.' or '_' or '-')))
            return false;

        // Never sanitize an invalid key into a different project's existing state.
        var stem = projectKey.Split('.')[0];
        return !new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5",
            "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5",
            "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(stem, StringComparer.OrdinalIgnoreCase);
    }

    private static string ResolveGlobalSquadPath() {
        var appData = Environment.GetEnvironmentVariable("APPDATA");
        if (string.IsNullOrWhiteSpace(appData))
            appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (string.IsNullOrWhiteSpace(appData)) {
            appData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(appData))
                appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        if (string.IsNullOrWhiteSpace(appData)) {
            var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            appData = string.IsNullOrWhiteSpace(userProfile)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : Path.Combine(userProfile, "AppData", "Roaming");
        }

        return Path.Combine(appData, "squad");
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName, List<string> errors) {
        if (!element.TryGetProperty(propertyName, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            return value.GetString();
        errors.Add($"'{propertyName}' must be a non-empty string when present.");
        return null;
    }
}

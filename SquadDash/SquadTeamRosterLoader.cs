using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SquadDash;

internal sealed class SquadTeamRosterLoader {
    private static readonly string[] UtilityAgentFolderNames = ["ralph", "scribe", "Rai", "fact-checker", "rory"];

    internal static bool HasNonUtilityMembers(IEnumerable<SquadTeamMember> members) =>
        members.Any(member => !member.IsUtilityAgent);

    internal static IReadOnlyList<string> GetMissingUtilityAgentNames(string workspaceFolder) {
        if (string.IsNullOrWhiteSpace(workspaceFolder))
            return UtilityAgentFolderNames.Select(TitleCase).ToArray();

        var normalizedWorkspace = Path.GetFullPath(workspaceFolder)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var squadFolder = ResolveSquadFolder(normalizedWorkspace);
        var agentsFolder = Path.Combine(squadFolder, "agents");
        var lifecycle = LoadInactiveIdentitiesFromRegistry(squadFolder);
        if (lifecycle.IsAmbiguous)
            return [];
        var inactiveIdentities = lifecycle.InactiveIdentities;
        var listedMembers = LoadFromTeamFile(normalizedWorkspace, Path.Combine(squadFolder, "team.md"));
        var listedUtilityNames = new HashSet<string>(
            listedMembers
                .Select(FactCheckerInstructions.Canonicalize)
                .Where(member => member.IsUtilityAgent)
                .Select(member => member.Name),
            StringComparer.OrdinalIgnoreCase);

        return UtilityAgentFolderNames
            .Where(folderName =>
                 !inactiveIdentities.ContainsKey(NormalizeIdentityKey(folderName)) &&
                 !Directory.Exists(Path.Combine(agentsFolder, folderName)) &&
                 !listedUtilityNames.Contains(folderName == FactCheckerInstructions.Handle
                     ? FactCheckerInstructions.DisplayName
                     : TitleCase(folderName)))
            .Select(TitleCase)
            .ToArray();
    }

    public IReadOnlyList<SquadTeamMember> Load(string workspaceFolder) {
        if (string.IsNullOrWhiteSpace(workspaceFolder))
            throw new ArgumentException("Workspace folder cannot be empty.", nameof(workspaceFolder));

        var normalizedWorkspace = Path.GetFullPath(workspaceFolder)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var squadFolder = ResolveSquadFolder(normalizedWorkspace);
        var agentsFolder = Path.Combine(squadFolder, "agents");

        var lifecycle = LoadInactiveIdentitiesFromRegistry(squadFolder);
        var inactiveIdentities = lifecycle.InactiveIdentities;

        var members = LoadFromTeamFile(normalizedWorkspace, Path.Combine(squadFolder, "team.md"), inactiveIdentities);
        if (members.Count == 0)
            return ApplyRegistrySafety(ReconcileFactChecker(LoadFromAgentFolders(agentsFolder, inactiveIdentities), agentsFolder), lifecycle);

        var existingFolders = new HashSet<string>(
            members
                .Select(member => member.FolderPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => NormalizePath(path!)),
            StringComparer.OrdinalIgnoreCase);

        var existingNames = new HashSet<string>(
            members
                .Select(member => member.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!.Trim()),
            StringComparer.OrdinalIgnoreCase);

        foreach (var utilityFolderName in UtilityAgentFolderNames) {
            if (members.Any(member => string.Equals(GetUtilityIdentity(member), utilityFolderName, StringComparison.OrdinalIgnoreCase)))
                continue;
            var folderPath = Path.Combine(agentsFolder, utilityFolderName);
            if (!Directory.Exists(folderPath))
                continue;

            var normalizedFolderPath = NormalizePath(folderPath);
            if (existingFolders.Contains(normalizedFolderPath))
                continue;

            var folderMember = ApplyInactiveStatus(BuildFromDirectory(folderPath, isUtility: true), inactiveIdentities);
            if (existingNames.Contains(folderMember.Name))
                continue;

            members.Add(folderMember);
        }

        return ApplyRegistrySafety(ReconcileFactChecker(members, agentsFolder), lifecycle);
    }

    private static IReadOnlyList<SquadTeamMember> ApplyRegistrySafety(
        IReadOnlyList<SquadTeamMember> members, RegistryLifecycle lifecycle) =>
        lifecycle.IsAmbiguous
            ? members.Select(member => IsInactiveStatus(member.Status) ? member : member with { Status = "Inactive" }).ToArray()
            : members;

    internal static bool IsUtilityAgentSuppressed(string workspaceFolder, string folderName) {
        var inactiveIdentities = LoadInactiveIdentitiesFromRegistry(ResolveSquadFolder(workspaceFolder), requireReadable: true).InactiveIdentities;
        return inactiveIdentities.ContainsKey(NormalizeIdentityKey(folderName)) ||
            new SquadTeamRosterLoader().Load(workspaceFolder).Any(member =>
                string.Equals(GetUtilityIdentity(member), folderName, StringComparison.OrdinalIgnoreCase) &&
                IsInactiveStatus(member.Status));
    }

    internal static void ValidateLifecycleForRepair(string workspaceFolder) =>
        LoadInactiveIdentitiesFromRegistry(ResolveSquadFolder(workspaceFolder), requireReadable: true);

    internal static void ValidateRegistryLifecycleForRepair(string registryPath) =>
        LoadInactiveIdentitiesFromRegistryFile(registryPath, requireReadable: true);

    private static string? GetUtilityIdentity(SquadTeamMember member) {
        if (FactCheckerInstructions.IsAgent(member.Name, member.FolderPath))
            return FactCheckerInstructions.Handle;
        return UtilityAgentFolderNames.FirstOrDefault(name =>
            string.Equals(name, Path.GetFileName(member.FolderPath), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(NormalizeIdentityKey(name), NormalizeIdentityKey(member.Name), StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsInactiveStatus(string? status) =>
        string.Equals(status?.Trim(), "Inactive", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status?.Trim(), "Retired", StringComparison.OrdinalIgnoreCase);

    private static SquadTeamMember ApplyInactiveStatus(
        SquadTeamMember member, IReadOnlyDictionary<string, string> inactiveIdentities) {
        var status = member.Status;
        foreach (var identity in new[] { member.Name, Path.GetFileName(member.FolderPath), GetUtilityIdentity(member) }) {
            if (inactiveIdentities.TryGetValue(NormalizeIdentityKey(identity), out var inactiveStatus) &&
                !string.Equals(status, "Retired", StringComparison.OrdinalIgnoreCase))
                status = inactiveStatus;
        }
        return member with { Status = status };
    }

    private static IReadOnlyList<SquadTeamMember> ReconcileFactChecker(
        IReadOnlyList<SquadTeamMember> members, string agentsFolder) {
        var canonicalized = members.Select(FactCheckerInstructions.Canonicalize).ToArray();
        var verifier = canonicalized.FirstOrDefault(member =>
            member.AccentKey == FactCheckerInstructions.Handle &&
            FactCheckerInstructions.IsAgentFolder(member.FolderPath));
        if (verifier is null) {
            verifier = canonicalized.FirstOrDefault(member => member.AccentKey == FactCheckerInstructions.Handle);
            if (verifier is null)
                return canonicalized;

            // A legacy name may have suppressed appending the built-in folder above.
            // Keep that row's state but route charter/history access to the stable folder.
            var canonicalFolder = Path.Combine(agentsFolder, FactCheckerInstructions.Handle);
            if (Directory.Exists(canonicalFolder)) {
                var folderMember = BuildFromDirectory(canonicalFolder, isUtility: true);
                verifier = verifier with {
                    FolderPath = folderMember.FolderPath,
                    CharterPath = folderMember.CharterPath,
                    HistoryPath = folderMember.HistoryPath
                };
            }
        }

        var inactiveVerifier = canonicalized
            .Where(member => member.AccentKey == FactCheckerInstructions.Handle && IsInactiveStatus(member.Status))
            .OrderByDescending(member => string.Equals(member.Status, "Retired", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
        if (inactiveVerifier is not null)
            verifier = verifier with { Status = inactiveVerifier.Status };

        var result = new List<SquadTeamMember>(canonicalized.Length);
        var addedVerifier = false;
        foreach (var member in canonicalized) {
            if (member.AccentKey != FactCheckerInstructions.Handle) {
                result.Add(member);
            }
            else if (!addedVerifier) {
                result.Add(verifier);
                addedVerifier = true;
            }
        }

        return result;
    }

    /// <summary>
    /// Reads explicit inactive/retired identities without requiring their agent folders to exist.
    /// </summary>
    private sealed record RegistryLifecycle(Dictionary<string, string> InactiveIdentities, bool IsAmbiguous);

    private static RegistryLifecycle LoadInactiveIdentitiesFromRegistry(string squadFolder, bool requireReadable = false) {
        var registryPath = Path.Combine(squadFolder, "casting", "registry.json");
        return LoadInactiveIdentitiesFromRegistryFile(registryPath, requireReadable);
    }

    private static RegistryLifecycle LoadInactiveIdentitiesFromRegistryFile(string registryPath, bool requireReadable) {
        var inactive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(registryPath))
            return new(inactive, false);

        try {
            using var stream = File.OpenRead(registryPath);
            using var doc    = JsonDocument.Parse(stream);
            var invalidEntry = SquadWorkspaceMutationSafety.HasDuplicateProperties(doc.RootElement);
            // Enumerate every occurrence so ambiguity cannot erase explicit retirement evidence.
            foreach (var membership in doc.RootElement.EnumerateObject().Where(p => p.Name == "agents")) {
                if (membership.Value.ValueKind != JsonValueKind.Object) {
                    invalidEntry = true;
                    continue;
                }
                foreach (var entry in membership.Value.EnumerateObject()) {
                    if (entry.Value.ValueKind != JsonValueKind.Object) {
                        invalidEntry = true;
                        continue;
                    }
                    foreach (var statusProperty in entry.Value.EnumerateObject().Where(p => p.Name == "status")) {
                        if (statusProperty.Value.ValueKind != JsonValueKind.String) {
                            invalidEntry = true;
                            continue;
                        }
                        if (!IsInactiveStatus(statusProperty.Value.GetString()))
                            continue;
                        var status = NormalizeStatus(statusProperty.Value.GetString());
                        AddIdentity(entry.Name);
                        foreach (var name in entry.Value.EnumerateObject().Where(p =>
                                     p.Name is "name" or "display_name" or "persistent_name")) {
                            if (name.Value.ValueKind == JsonValueKind.String)
                                AddIdentity(name.Value.GetString());
                        }

                        void AddIdentity(string? identity) {
                            var key = FactCheckerInstructions.IsAgent(identity, null)
                                ? FactCheckerInstructions.Handle : NormalizeIdentityKey(identity);
                            if (!inactive.TryGetValue(key, out var existing) || existing != "Retired")
                                inactive[key] = status;
                        }
                    }
                }
            }
            if (invalidEntry)
                throw new InvalidOperationException("Casting registry contains duplicate or unreadable lifecycle metadata.");
            return new(inactive, false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                   or InvalidOperationException or System.Security.SecurityException) {
            SquadDashTrace.Write("Workspace", $"Cannot read casting registry '{registryPath}': {ex.Message}. Roster is diagnostic only; no repair was attempted.");
            if (requireReadable)
                throw new InvalidOperationException("Casting membership cannot be safely interpreted; built-in repair is blocked.", ex);
            return new(inactive, true);
        }
    }

    private static List<SquadTeamMember> LoadFromTeamFile(string workspaceFolder, string teamFilePath, IReadOnlyDictionary<string, string>? inactiveIdentities = null) {
        if (!File.Exists(teamFilePath))
            return [];

        var tableRows = ReadMembersTable(teamFilePath);
        if (tableRows.Count < 2)
            return [];

        var header = tableRows[0];
        var nameIndex = FindColumnIndex(header, "Name");
        var roleIndex = FindColumnIndex(header, "Role");
        var charterIndex = FindColumnIndex(header, "Charter");
        var statusIndex = FindColumnIndex(header, "Status");

        if (nameIndex < 0)
            return [];

        var members = new List<SquadTeamMember>();
        foreach (var row in tableRows.Skip(1)) {
            var name = GetCell(row, nameIndex);
            var role = GetCell(row, roleIndex);
            var charter = GetCell(row, charterIndex);
            var status = GetCell(row, statusIndex);

            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(charter))
                continue;

            members.Add(BuildFromTeamRow(workspaceFolder, name, role, charter, status, inactiveIdentities));
        }

        return members;
    }

    private static IReadOnlyList<SquadTeamMember> LoadFromAgentFolders(
        string agentsFolder, IReadOnlyDictionary<string, string> inactiveIdentities) {
        if (!Directory.Exists(agentsFolder))
            return [];

        return Directory
            .GetDirectories(agentsFolder)
            .Select(directory => ApplyInactiveStatus(BuildFromDirectory(
                directory,
                IsUtilityDirectory(directory)), inactiveIdentities))
            .OrderBy(member => member.IsUtilityAgent)
            .ThenBy(member => member.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static SquadTeamMember BuildFromTeamRow(
        string workspaceFolder,
        string? name,
        string? role,
        string? charterPathText,
        string? status,
        IReadOnlyDictionary<string, string>? inactiveIdentities = null) {
        var charterPath = ResolvePath(workspaceFolder, charterPathText);
        var folderPath = !string.IsNullOrWhiteSpace(charterPath)
            ? Path.GetDirectoryName(charterPath)
            : null;
        var metadata = ReadCharterMetadata(charterPath);
        var normalizedFolderPath = NormalizeNullablePath(folderPath);
        var displayName = FirstNonEmpty(
                name,
                metadata.Name,
                normalizedFolderPath is null ? null : TitleCase(Path.GetFileName(normalizedFolderPath)))
            ?? "Agent";

        // Some Squad team.md formats use the Charter column for a prose responsibility summary
        // rather than a charter file path. In that case, recover the stable roster identity from
        // the casting registry or matching .squad/agents folder instead of treating the prose as
        // a path below the workspace. Treating it as a path makes every row's parent directory the
        // workspace root and therefore gives every agent the same AccentKey.
        if (normalizedFolderPath is null) {
            normalizedFolderPath = ResolveAgentFolder(workspaceFolder, displayName);
            if (normalizedFolderPath is not null) {
                var inferredCharterPath = Path.Combine(normalizedFolderPath, "charter.md");
                if (File.Exists(inferredCharterPath)) {
                    charterPath = inferredCharterPath;
                    metadata = ReadCharterMetadata(charterPath);
                    displayName = FirstNonEmpty(name, metadata.Name, TitleCase(Path.GetFileName(normalizedFolderPath)))
                        ?? displayName;
                }
            }
        }

        var displayRole = FirstNonEmpty(role, metadata.Role) ?? string.Empty;
        var isUtility = IsUtilityIdentity(displayName, normalizedFolderPath);

        var member = new SquadTeamMember(
            displayName,
            displayRole,
            NormalizeStatus(status),
            charterPath,
            BuildHistoryPath(normalizedFolderPath),
            normalizedFolderPath,
            isUtility,
            GetAccentKey(normalizedFolderPath, displayName));
        return inactiveIdentities is null ? member : ApplyInactiveStatus(member, inactiveIdentities);
    }

    private static SquadTeamMember BuildFromDirectory(string directoryPath, bool isUtility) {
        var normalizedFolderPath = NormalizePath(directoryPath);
        var charterPath = Path.Combine(normalizedFolderPath, "charter.md");
        var metadata = ReadCharterMetadata(charterPath);
        var displayName = FirstNonEmpty(
                metadata.Name,
                TitleCase(Path.GetFileName(normalizedFolderPath)))
            ?? "Agent";
        var displayRole = metadata.Role ?? string.Empty;

        return new SquadTeamMember(
            displayName,
            displayRole,
            "Ready",
            File.Exists(charterPath) ? charterPath : null,
            BuildHistoryPath(normalizedFolderPath),
            normalizedFolderPath,
            isUtility,
            GetAccentKey(normalizedFolderPath, displayName));
    }

    private static List<string[]> ReadMembersTable(string teamFilePath) {
        var lines = File.ReadAllLines(teamFilePath);
        var rows = new List<string[]>();
        var inMembersSection = false;
        var inTable = false;

        foreach (var rawLine in lines) {
            var line = rawLine.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal)) {
                if (inTable)
                    break;

                inMembersSection = string.Equals(line, "## Members", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inMembersSection)
                continue;

            if (line.StartsWith("|", StringComparison.Ordinal)) {
                inTable = true;
                var cells = ParseMarkdownRow(line);
                if (cells.Length == 0 || IsSeparatorRow(cells))
                    continue;

                rows.Add(cells);
                continue;
            }

            if (inTable && line.Length > 0)
                break;
        }

        return rows;
    }

    private static string[] ParseMarkdownRow(string line) {
        return line
            .Trim()
            .Trim('|')
            .Split('|')
            .Select(cell => cell.Trim().Trim('`'))
            .ToArray();
    }

    private static bool IsSeparatorRow(IReadOnlyList<string> cells) {
        return cells.All(cell => cell.Length > 0 && cell.All(character => character is '-' or ':' or ' '));
    }

    private static int FindColumnIndex(IReadOnlyList<string> header, string columnName) {
        for (var index = 0; index < header.Count; index++) {
            if (string.Equals(header[index], columnName, StringComparison.OrdinalIgnoreCase))
                return index;
        }

        return -1;
    }

    private static string? GetCell(IReadOnlyList<string> row, int index) {
        return index >= 0 && index < row.Count
            ? row[index]
            : null;
    }

    private static string? ResolvePath(string workspaceFolder, string? pathText) {
        if (string.IsNullOrWhiteSpace(pathText))
            return null;

        var cleaned = pathText.Trim().Trim('`').Replace('/', Path.DirectorySeparatorChar);

        // Treat common placeholder values as absent
        if (cleaned is "—" or "-" or "–" or "N/A" or "n/a")
            return null;

        if (Path.IsPathRooted(cleaned)) {
            var rootedPath = NormalizePath(cleaned);
            return File.Exists(rootedPath) || LooksLikeCharterPath(cleaned)
                ? rootedPath
                : null;
        }

        var squadFolder = ResolveSquadFolder(workspaceFolder);
        foreach (var prefix in new[] { $".squad{Path.DirectorySeparatorChar}", $".ai-team{Path.DirectorySeparatorChar}" }) {
            if (cleaned.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return NormalizePath(Path.Combine(squadFolder, cleaned[prefix.Length..]));
        }
        if (cleaned.StartsWith($"agents{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            return NormalizePath(Path.Combine(squadFolder, cleaned));

        var workspaceRelative = NormalizePath(Path.Combine(workspaceFolder, cleaned));
        if (File.Exists(workspaceRelative))
            return workspaceRelative;

        var squadRelative = NormalizePath(Path.Combine(squadFolder, cleaned));
        if (File.Exists(squadRelative))
            return squadRelative;

        // Preserve an explicitly path-shaped missing charter so its intended agent folder can
        // still provide stable identity. Plain prose is not a path and must not be returned here.
        return LooksLikeCharterPath(cleaned) ? workspaceRelative : null;
    }

    private static bool LooksLikeCharterPath(string value) {
        if (value.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return true;

        var normalized = value.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return normalized.Contains($"{Path.DirectorySeparatorChar}.squad{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains($"{Path.DirectorySeparatorChar}agents{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith($".squad{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith($"agents{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveAgentFolder(string workspaceFolder, string displayName) {
        var squadFolder = ResolveSquadFolder(workspaceFolder);
        var agentsFolder = Path.Combine(squadFolder, "agents");
        if (!Directory.Exists(agentsFolder))
            return null;

        var normalizedDisplayName = NormalizeIdentityKey(displayName);
        var registryPath = Path.Combine(squadFolder, "casting", "registry.json");
        if (File.Exists(registryPath)) {
            try {
                using var stream = File.OpenRead(registryPath);
                using var document = JsonDocument.Parse(stream);
                if (document.RootElement.TryGetProperty("agents", out var agents)) {
                    foreach (var entry in agents.EnumerateObject()) {
                        var persistentName = entry.Value.TryGetProperty("persistent_name", out var nameProperty)
                            ? nameProperty.GetString()
                            : null;
                        if (!string.Equals(persistentName?.Trim(), displayName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(NormalizeIdentityKey(entry.Name), normalizedDisplayName, StringComparison.Ordinal))
                            continue;

                        var registeredFolder = Path.Combine(agentsFolder, entry.Name);
                        if (Directory.Exists(registeredFolder))
                            return NormalizePath(registeredFolder);
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or InvalidOperationException or System.Security.SecurityException) {
                SquadDashTrace.Write("Workspace", $"Cannot resolve agent from registry '{registryPath}': {ex.Message}. Using diagnostic folder lookup only.");
                // A malformed optional registry must not prevent folder/name fallback below.
            }
        }

        foreach (var directory in Directory.GetDirectories(agentsFolder)) {
            if (string.Equals(
                    NormalizeIdentityKey(Path.GetFileName(directory)),
                    normalizedDisplayName,
                    StringComparison.Ordinal))
                return NormalizePath(directory);
        }

        foreach (var directory in Directory.GetDirectories(agentsFolder)) {
            var metadata = ReadCharterMetadata(Path.Combine(directory, "charter.md"));
            if (string.Equals(metadata.Name?.Trim(), displayName.Trim(), StringComparison.OrdinalIgnoreCase))
                return NormalizePath(directory);
        }

        return null;
    }

    private static string NormalizeIdentityKey(string? value) {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var builder = new System.Text.StringBuilder(value.Length);
        var separatorPending = false;
        foreach (var character in value.Trim()) {
            if (char.IsLetterOrDigit(character)) {
                if (separatorPending && builder.Length > 0)
                    builder.Append('-');
                builder.Append(char.ToLowerInvariant(character));
                separatorPending = false;
            }
            else {
                separatorPending = builder.Length > 0;
            }
        }

        return builder.ToString();
    }

    private static string ResolveSquadFolder(string workspaceFolder) {
        return SquadWorkspaceLayoutResolver.Resolve(workspaceFolder)?.TeamSquadFolderPath
               ?? Path.Combine(workspaceFolder, ".squad");
    }

    private static SquadAgentCharterMetadata ReadCharterMetadata(string? charterPath) {
        if (string.IsNullOrWhiteSpace(charterPath) || !File.Exists(charterPath))
            return SquadAgentCharterMetadata.Empty;

        string? headingName = null;
        string? headingRole = null;
        string? explicitName = null;
        string? explicitRole = null;

        foreach (var rawLine in File.ReadLines(charterPath).Take(32)) {
            var line = rawLine.Trim();
            if (headingName is null && line.StartsWith("#", StringComparison.Ordinal)) {
                var heading = line.TrimStart('#', ' ').Trim();
                if (!string.IsNullOrWhiteSpace(heading)) {
                    var separator = heading.IndexOf(" \u2014 ", StringComparison.Ordinal);
                    if (separator >= 0) {
                        headingName = heading[..separator].Trim();
                        headingRole = heading[(separator + 3)..].Trim();
                    }
                    else {
                        headingName = heading;
                    }
                }
            }

            if (line.StartsWith("- **Name:**", StringComparison.OrdinalIgnoreCase))
                explicitName = ExtractMarkdownFieldValue(line);

            if (line.StartsWith("- **Role:**", StringComparison.OrdinalIgnoreCase))
                explicitRole = ExtractMarkdownFieldValue(line);
        }

        return new SquadAgentCharterMetadata(
            FirstNonEmpty(explicitName, headingName),
            FirstNonEmpty(explicitRole, headingRole));
    }

    private static string? ExtractMarkdownFieldValue(string line) {
        var separator = line.IndexOf(':');
        if (separator < 0 || separator == line.Length - 1)
            return null;

        return line[(separator + 1)..].Trim().Trim('*').Trim();
    }

    private static string NormalizeStatus(string? status) {
        if (string.IsNullOrWhiteSpace(status))
            return "Ready";

        return status.Trim() switch {
            var value when value.Equals("Active", StringComparison.OrdinalIgnoreCase) => "Ready",
            var value when value.Equals("Watching", StringComparison.OrdinalIgnoreCase) => "Ready",
            var value when value.Equals("Observed", StringComparison.OrdinalIgnoreCase) => "Ready",
            _ => TitleCase(status)
        };
    }

    private static string GetAccentKey(string? folderPath, string displayName) {
        return !string.IsNullOrWhiteSpace(folderPath)
            ? Path.GetFileName(folderPath)
            : displayName;
    }

    private static string? BuildHistoryPath(string? folderPath) {
        if (string.IsNullOrWhiteSpace(folderPath))
            return null;

        var historyPath = Path.Combine(folderPath, "history.md");
        return File.Exists(historyPath) ? historyPath : null;
    }

    private static bool IsUtilityDirectory(string directoryPath) {
        var folderName = Path.GetFileName(directoryPath);
        return UtilityAgentFolderNames.Any(name =>
            string.Equals(name, folderName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsUtilityIdentity(string displayName, string? folderPath) {
        if (!string.IsNullOrWhiteSpace(folderPath) && IsUtilityDirectory(folderPath))
            return true;

        return UtilityAgentFolderNames.Any(name =>
            string.Equals(TitleCase(name), displayName?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static string? FirstNonEmpty(params string?[] values) {
        foreach (var value in values) {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }

    private static string? NormalizeNullablePath(string? path) {
        return string.IsNullOrWhiteSpace(path)
            ? null
            : NormalizePath(path);
    }

    private static string NormalizePath(string path) {
        return Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string TitleCase(string value) {
        return string.Join(
            " ",
            value
                .Replace('-', ' ')
                .Replace('_', ' ')
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(word => word.Length switch {
                    0 => word,
                    1 => char.ToUpperInvariant(word[0]).ToString(),
                    _ => char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant()
                }));
    }
}

internal sealed record SquadTeamMember(
    string Name,
    string Role,
    string Status,
    string? CharterPath,
    string? HistoryPath,
    string? FolderPath,
    bool IsUtilityAgent,
    string AccentKey);

internal sealed record SquadAgentCharterMetadata(string? Name, string? Role) {
    public static SquadAgentCharterMetadata Empty { get; } = new(null, null);
}

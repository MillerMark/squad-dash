using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace SquadDash;

internal enum SquadRuntimeLane { Unknown, Unsupported, Legacy012, Legacy013, One, Two }
internal enum SquadRuntimeProbeStatus { Unavailable, Failed, Unrecognized, Succeeded }

internal sealed record SquadRuntimeAssessment(
    string? FullVersion,
    CliSelectionMode SelectionMode,
    CliInstallSource Source,
    CliRuntimeType RuntimeType,
    string ExecutablePath,
    string? EntryScriptPath,
    SquadRuntimeProbeStatus ProbeStatus,
    SquadRuntimeLane Lane,
    string Diagnostic) {
    public bool PersonalSquadEligible => Lane is SquadRuntimeLane.Legacy012 or SquadRuntimeLane.Legacy013 or SquadRuntimeLane.One;
    public bool RequiresManagedCasting => !PersonalSquadEligible;
    // Source-qualified against github/squad 26654f0c (v2.0.0), not a floating 2.x promise.
    public bool VerifiedCastingOperations => ProbeStatus == SquadRuntimeProbeStatus.Succeeded &&
        FullVersion?.Trim().TrimStart('v', 'V') == "2.0.0";

    // 2.x command semantics need source-qualified evidence from the command/upgrade tasks.
    // Merely clearing the old minimum-version gate is not evidence of support.
    public bool UpdateCheckJson => PersonalSquadEligible;
    public bool WorkspaceUpgradeDryRun => PersonalSquadEligible;
    public bool ModelsRefresh => PersonalSquadEligible;
}

internal static class SquadRuntimeCompatibility {
    private static readonly Regex SemanticVersion = new(
        @"^[vV]?(?<major>0|[1-9]\d*)\.(?<minor>0|[1-9]\d*)\.(?<patch>0|[1-9]\d*)(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
        RegexOptions.CultureInvariant);

    internal static bool TryParseVersion(string? value, out Version version) {
        version = new Version(0, 0, 0);
        var match = SemanticVersion.Match(value?.Trim() ?? string.Empty);
        if (!match.Success ||
            !int.TryParse(match.Groups["major"].Value, out var major) ||
            !int.TryParse(match.Groups["minor"].Value, out var minor) ||
            !int.TryParse(match.Groups["patch"].Value, out var patch))
            return false;
        foreach (var identifier in match.Groups["pre"].Value.Split('.')) {
            if (identifier.Length > 1 && identifier[0] == '0' && identifier.All(char.IsDigit))
                return false;
        }
        version = new Version(major, minor, patch);
        return true;
    }

    public static SquadRuntimeAssessment Assess(ResolvedCliCandidate candidate) {
        var status = !candidate.IsAvailable ? SquadRuntimeProbeStatus.Unavailable
            : !string.IsNullOrWhiteSpace(candidate.ProbeError) ? SquadRuntimeProbeStatus.Failed
            : TryParseVersion(candidate.Version, out _) ? SquadRuntimeProbeStatus.Succeeded
            : SquadRuntimeProbeStatus.Unrecognized;
        var lane = SquadRuntimeLane.Unknown;
        if (status == SquadRuntimeProbeStatus.Succeeded && TryParseVersion(candidate.Version, out var version)) {
            lane = (version.Major, version.Minor) switch {
                (0, 12) => SquadRuntimeLane.Legacy012,
                (0, 13) => SquadRuntimeLane.Legacy013,
                (1, _) => SquadRuntimeLane.One,
                (2, _) => SquadRuntimeLane.Two,
                _ => SquadRuntimeLane.Unsupported
            };
        }
        var diagnostic = status switch {
            SquadRuntimeProbeStatus.Unavailable => "Selected Squad CLI is unavailable. Select an installed CLI and refresh.",
            SquadRuntimeProbeStatus.Failed => $"Selected Squad CLI version probe failed: {candidate.ProbeError} Refresh after correcting the selected installation.",
            SquadRuntimeProbeStatus.Unrecognized => "Selected Squad CLI version is missing or malformed. Refresh or select a supported CLI.",
            _ when lane == SquadRuntimeLane.Unsupported => $"Squad CLI {candidate.Version} is outside the supported 0.12, 0.13, 1.x and 2.x lanes. Diagnostic reads only.",
            _ when lane == SquadRuntimeLane.Two => "Squad 2.x has no Personal Squad and requires managed casting. Upgrade, update-check JSON and models-refresh commands await source qualification.",
            _ => $"Selected Squad CLI {candidate.Version} uses the legacy command contract."
        };
        return new(candidate.Version, candidate.SelectionMode, candidate.DetectedSource,
            candidate.RuntimeType, candidate.ExecutablePath, candidate.EntryScriptPath, status, lane, diagnostic);
    }

    private static bool SupportsLegacyCommands(string? version) =>
        TryParseVersion(version, out var parsed) &&
        (parsed.Major == 1 || (parsed.Major == 0 && parsed.Minor is 12 or 13));

    public const string BaselineCliVersion = "0.12.0";
    public static readonly Version MinimumReasoningEffortPassThroughVersion = new(0, 12, 0);

    public static bool SupportsUpdateCheckJson(string? installedVersion) =>
        SupportsLegacyCommands(installedVersion);

    public static bool SupportsModelsRefresh(string? installedVersion) =>
        SupportsLegacyCommands(installedVersion);

    public static bool SupportsWorkspaceUpgradeDryRunPreview(string? installedVersion) =>
        SupportsLegacyCommands(installedVersion);

    public static bool SupportsReasoningEffortPassThrough(string? installedVersion) =>
        IsVersionAtLeast(installedVersion, MinimumReasoningEffortPassThroughVersion);

    public static SquadCommandResult Repair(string rootDirectory, string displayName) {
        var output = new StringBuilder();
        try {
            var root = Path.GetFullPath(rootDirectory);
            if (!Directory.Exists(Path.Combine(root, "node_modules")))
                throw new InvalidOperationException($"dependencies were not found under {root}.");

            var lockPath = Path.Combine(root, "package-lock.json");
            var lockBytes = ReadRepairBytes(root, lockPath);
            var lockJson = ParseRepairJson(lockBytes, lockPath);
            if (lockJson["lockfileVersion"]?.GetValue<int>() is not (2 or 3) ||
                lockJson["packages"] is not JsonObject packages)
                throw new InvalidOperationException($"Failed unknown: {lockPath} needs a v2/v3 packages lock.");

            var edits = new List<CompatibilityEdit>();
            var evidence = new Dictionary<string, byte[]> { [lockPath] = lockBytes };
            AssessJsonrpcRepair(root, packages, edits, evidence, output);
            AssessCopilotRepair(root, packages, edits, evidence, output);

            // Validate the complete bundle before the first write, including unchanged metadata.
            foreach (var (path, original) in evidence)
                RequireUnchanged(root, path, original);
            CommitRepairs(root, edits);
            foreach (var edit in edits)
                output.AppendLine($"Repaired: {edit.Path}");

            return new SquadCommandResult(
                true,
                0,
                output.ToString().TrimEnd(),
                string.Empty,
                $"{displayName} compatibility checks completed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or JsonException or DecoderFallbackException or FormatException or NotSupportedException or ArgumentException) {
            return new SquadCommandResult(
                false,
                null,
                output.ToString().TrimEnd(),
                ex.Message,
                $"{displayName} compatibility repair failed: {ex.Message}");
        }
    }

    private sealed record CompatibilityEdit(string Path, byte[] Original, byte[] Replacement);
    private static readonly UTF8Encoding RepairEncoding = new(false, true);
    private const string RepairStageSuffix = ".squaddash-repair.new";
    private const string RepairBackupSuffix = ".squaddash-repair.bak";

    // 8.2.1's main/browser/typings shape is present in the locked, unmodified nested
    // root fixture. Do not apply this legacy exports map to 9.x (which has its own map).
    private const string JsonrpcExports = """
        {".":{"types":"./lib/common/api.d.ts","default":"./lib/node/main.js"},
        "./node":{"node":"./lib/node/main.js","types":"./lib/node/main.d.ts"},
        "./node.js":{"node":"./lib/node/main.js","types":"./lib/node/main.d.ts"},
        "./browser":{"types":"./lib/browser/main.d.ts","browser":"./lib/browser/main.js"}}
        """;

    private static void AssessJsonrpcRepair(string root, JsonObject packages,
        List<CompatibilityEdit> edits, Dictionary<string, byte[]> evidence, StringBuilder output) {
        var (path, bytes, json, version) = ReadLockedPackage(root, packages, "vscode-jsonrpc", evidence);
        if (version != "8.2.1") {
            output.AppendLine($"Unaffected by this repair: vscode-jsonrpc {version} (not allowlisted; compatibility not assessed).");
            return;
        }
        var expectedExports = JsonNode.Parse(JsonrpcExports);
        if (JsonNode.DeepEquals(json["exports"], expectedExports)) {
            output.AppendLine("Already repaired: vscode-jsonrpc 8.2.1 exports.");
            return;
        }
        if (json.ContainsKey("exports") ||
            json["main"]?.GetValue<string>() != "./lib/node/main.js" ||
            json["typings"]?.GetValue<string>() != "./lib/common/api.d.ts" ||
            !JsonNode.DeepEquals(json["browser"], JsonNode.Parse("""{"./lib/node/main.js":"./lib/browser/main.js"}""")))
            throw new InvalidOperationException($"Failed unknown: {path} has an unrecognized 8.2.1 exports shape; left unchanged.");

        // Insert only the allowlisted member; retain every original byte (including BOM/newlines).
        var text = RepairEncoding.GetString(bytes);
        var close = text.LastIndexOf('}');
        edits.Add(new(path, bytes, RepairEncoding.GetBytes(text.Insert(close, ",\"exports\":" + JsonrpcExports))));
        output.AppendLine("Repairable: vscode-jsonrpc 8.2.1 exports.");
    }

    private static void AssessCopilotRepair(string root, JsonObject packages,
        List<CompatibilityEdit> edits, Dictionary<string, byte[]> evidence, StringBuilder output) {
        var (path, _, _, version) = ReadLockedPackage(root, packages, "@github/copilot-sdk", evidence);
        if (version != "0.1.32") {
            output.AppendLine($"Unaffected by this repair: @github/copilot-sdk {version} (not allowlisted; compatibility not assessed).");
            return;
        }
        var dist = Path.Combine(Path.GetDirectoryName(path)!, "dist");
        // Provenance: Squad.SDK/patches/@github+copilot-sdk+0.1.32.patch.
        AssessImportRepair(root, Path.Combine(dist, "session.js"), "",
            "import { ConnectionError, ResponseError }", edits, evidence, output);
        AssessImportRepair(root, Path.Combine(dist, "session.d.ts"),
            "/**\n * Copilot Session - represents a single conversation session with the Copilot CLI.\n * @module session\n */\n",
            "import type { MessageConnection }", edits, evidence, output);
    }

    private static void AssessImportRepair(string root, string path, string header, string import,
        List<CompatibilityEdit> edits, Dictionary<string, byte[]> evidence, StringBuilder output) {
        var bytes = ReadRepairBytes(root, path);
        evidence.Add(path, bytes);
        var content = RepairEncoding.GetString(bytes);
        var bom = content.StartsWith('\uFEFF') ? "\uFEFF" : "";
        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var prefix = bom + header.Replace("\n", newline, StringComparison.Ordinal);
        var suffix = newline + "import { createSessionRpc } from \"./generated/rpc.js\";" + newline;
        var broken = import + " from \"vscode-jsonrpc/node\";";
        var repaired = import + " from \"vscode-jsonrpc/node.js\";";
        if (content.StartsWith(prefix + repaired + suffix, StringComparison.Ordinal)) {
            output.AppendLine($"Already repaired: {path}");
            return;
        }
        if (!content.StartsWith(prefix + broken + suffix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Failed unknown: {path} does not have the locked 0.1.32 import shape; left unchanged.");
        edits.Add(new(path, bytes, RepairEncoding.GetBytes(
            content[..prefix.Length] + repaired + content[(prefix.Length + broken.Length)..])));
        output.AppendLine($"Repairable: {path}");
    }

    private static (string Path, byte[] Bytes, JsonObject Json, string Version) ReadLockedPackage(
        string root, JsonObject packages, string name, Dictionary<string, byte[]> evidence) {
        var key = "node_modules/" + name;
        var lockedVersion = packages[key]?["version"]?.GetValue<string>();
        if (lockedVersion is null || !TryParseVersion(lockedVersion, out _) ||
            lockedVersion != lockedVersion.Trim() || lockedVersion.StartsWith('v') || lockedVersion.StartsWith('V'))
            throw new InvalidOperationException($"Failed unknown: {key} has no valid locked version.");
        var path = Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar), "package.json");
        var bytes = ReadRepairBytes(root, path);
        var json = ParseRepairJson(bytes, path);
        if (json["name"]?.GetValue<string>() != name || json["version"]?.GetValue<string>() != lockedVersion)
            throw new InvalidOperationException($"Failed unknown: {path} does not match locked {name} {lockedVersion}; left unchanged.");
        evidence.Add(path, bytes);
        return (path, bytes, json, lockedVersion);
    }

    private static JsonObject ParseRepairJson(byte[] bytes, string path) {
        try {
            var text = RepairEncoding.GetString(bytes);
            if (text.StartsWith('\uFEFF'))
                text = text[1..];
            using var document = JsonDocument.Parse(text);
            RejectDuplicateProperties(document.RootElement);
            return JsonNode.Parse(text) as JsonObject ??
                throw new InvalidOperationException("Expected a JSON object.");
        } catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException) {
            throw new InvalidOperationException($"Failed unknown: malformed metadata in {path}: {ex.Message}", ex);
        }
    }

    private static void RejectDuplicateProperties(JsonElement element) {
        if (element.ValueKind == JsonValueKind.Object) {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject()) {
                if (!names.Add(property.Name))
                    throw new InvalidOperationException($"Failed unknown: duplicate JSON property '{property.Name}'.");
                RejectDuplicateProperties(property.Value);
            }
        } else if (element.ValueKind == JsonValueKind.Array) {
            foreach (var item in element.EnumerateArray())
                RejectDuplicateProperties(item);
        }
    }

    private static void RequireRegularPath(string root, string path) {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current)) {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Failed unknown: linked dependency path is unsafe to repair: {current}");
            // A caller-selected workspace may itself live beneath a drive junction.
            // Reject links inside the repair boundary, not unrelated ancestors.
            if (string.Equals(Path.TrimEndingDirectorySeparator(current),
                Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
                return;
        }
        throw new IOException($"Repair path is outside the selected root: {path}");
    }

    private static byte[] ReadRepairBytes(string root, string path) {
        RequireRegularPath(root, path);
        foreach (var suffix in new[] { RepairStageSuffix, RepairBackupSuffix }) {
            if (File.Exists(path + suffix) || Directory.Exists(path + suffix))
                throw new IOException($"Interrupted repair: inspect/recover {path + suffix} before retrying; no files changed.");
        }
        return File.ReadAllBytes(path);
    }

    private static void RequireUnchanged(string root, string path, byte[] original) {
        RequireRegularPath(root, path);
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
            throw new IOException($"Dependency changed during compatibility repair: {path}; retry after other writers finish.");
    }

    private static void CommitRepairs(string root, List<CompatibilityEdit> edits) {
        var staged = new List<CompatibilityEdit>();
        var committed = new List<CompatibilityEdit>();
        try {
            foreach (var edit in edits) {
                using var stream = new FileStream(edit.Path + RepairStageSuffix, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None);
                staged.Add(edit);
                stream.Write(edit.Replacement);
                stream.Flush(flushToDisk: true);
            }
            foreach (var edit in edits) {
                RequireUnchanged(root, edit.Path, edit.Original);
                if (File.Exists(edit.Path + RepairBackupSuffix) || Directory.Exists(edit.Path + RepairBackupSuffix))
                    throw new IOException($"Recovery backup already exists: {edit.Path + RepairBackupSuffix}");
                File.Replace(edit.Path + RepairStageSuffix, edit.Path, edit.Path + RepairBackupSuffix);
                committed.Add(edit);
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or ArgumentException) {
            var recoveryErrors = new List<string>();
            for (var index = committed.Count - 1; index >= 0; index--) {
                var edit = committed[index];
                try {
                    RequireUnchanged(root, edit.Path, edit.Replacement);
                    File.Replace(edit.Path + RepairBackupSuffix, edit.Path, null);
                } catch (Exception recoveryError) when (recoveryError is IOException or UnauthorizedAccessException
                    or InvalidOperationException or NotSupportedException or ArgumentException) {
                    recoveryErrors.Add($"{edit.Path + RepairBackupSuffix}: {recoveryError.Message}");
                }
            }
            if (recoveryErrors.Count > 0)
                throw new IOException($"{error.Message} Recovery required from retained backups: {string.Join("; ", recoveryErrors)}", error);
            throw;
        } finally {
            foreach (var edit in staged) {
                if (File.Exists(edit.Path + RepairStageSuffix))
                    File.Delete(edit.Path + RepairStageSuffix);
            }
        }
        foreach (var edit in committed)
            File.Delete(edit.Path + RepairBackupSuffix);
    }

    private static bool IsVersionAtLeast(string? installedVersion, Version minimumVersion) {
        if (string.IsNullOrWhiteSpace(installedVersion))
            return false;

        var normalized = installedVersion.Trim().TrimStart('v', 'V');
        var suffixIndex = normalized.IndexOfAny(['-', '+']);
        if (suffixIndex >= 0)
            normalized = normalized[..suffixIndex];

        return Version.TryParse(normalized, out var parsedVersion) &&
               parsedVersion.CompareTo(minimumVersion) >= 0;
    }
}

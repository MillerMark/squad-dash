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
        var normalizedDirectory = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var nodeModulesDirectory = Path.Combine(normalizedDirectory, "node_modules");
        var output = new StringBuilder();

        if (!Directory.Exists(nodeModulesDirectory)) {
            return new SquadCommandResult(
                false,
                null,
                string.Empty,
                string.Empty,
                $"{displayName} dependencies were not found under {nodeModulesDirectory}.");
        }

        try {
            var patchedAnything = false;
            patchedAnything |= PatchVscodeJsonrpcExports(nodeModulesDirectory, output);
            patchedAnything |= PatchCopilotSdkSessionImport(nodeModulesDirectory, output);

            if (!patchedAnything && output.Length == 0)
                output.AppendLine("No compatibility patches were needed.");

            return new SquadCommandResult(
                true,
                0,
                output.ToString().TrimEnd(),
                string.Empty,
                $"{displayName} compatibility checks completed.");
        }
        catch (Exception ex) {
            return new SquadCommandResult(
                false,
                null,
                output.ToString().TrimEnd(),
                ex.Message,
                $"{displayName} compatibility repair failed: {ex.Message}");
        }
    }

    private static bool PatchVscodeJsonrpcExports(string nodeModulesDirectory, StringBuilder output) {
        var packageJsonPath = Path.Combine(nodeModulesDirectory, "vscode-jsonrpc", "package.json");
        if (!File.Exists(packageJsonPath)) {
            output.AppendLine("vscode-jsonrpc package was not found.");
            return false;
        }

        var packageNode = JsonNode.Parse(File.ReadAllText(packageJsonPath))?.AsObject();
        if (packageNode is null)
            throw new InvalidOperationException($"Unable to parse {packageJsonPath}.");

        var exportsNode = packageNode["exports"] as JsonObject;
        if (exportsNode is not null &&
            exportsNode.ContainsKey("./node") &&
            exportsNode.ContainsKey("./node.js")) {
            output.AppendLine("vscode-jsonrpc exports are already patched.");
            return false;
        }

        packageNode["exports"] = new JsonObject {
            ["."] = new JsonObject {
                ["types"] = "./lib/common/api.d.ts",
                ["default"] = "./lib/node/main.js"
            },
            ["./node"] = new JsonObject {
                ["node"] = "./lib/node/main.js",
                ["types"] = "./lib/node/main.d.ts"
            },
            ["./node.js"] = new JsonObject {
                ["node"] = "./lib/node/main.js",
                ["types"] = "./lib/node/main.d.ts"
            },
            ["./browser"] = new JsonObject {
                ["types"] = "./lib/browser/main.d.ts",
                ["browser"] = "./lib/browser/main.js"
            }
        };

        File.WriteAllText(
            packageJsonPath,
            packageNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
            Encoding.UTF8);
        output.AppendLine("Patched vscode-jsonrpc exports for Node ESM compatibility.");
        return true;
    }

    private static bool PatchCopilotSdkSessionImport(string nodeModulesDirectory, StringBuilder output) {
        var sessionJsPath = Path.Combine(nodeModulesDirectory, "@github", "copilot-sdk", "dist", "session.js");
        if (!File.Exists(sessionJsPath)) {
            output.AppendLine("@github/copilot-sdk session.js was not found.");
            return false;
        }

        var content = File.ReadAllText(sessionJsPath);
        const string brokenImport = "\"vscode-jsonrpc/node\"";
        const string fixedImport = "\"vscode-jsonrpc/node.js\"";

        if (!content.Contains(brokenImport, StringComparison.Ordinal)) {
            output.AppendLine("@github/copilot-sdk session.js is already patched.");
            return false;
        }

        File.WriteAllText(
            sessionJsPath,
            content.Replace(brokenImport, fixedImport, StringComparison.Ordinal),
            Encoding.UTF8);
        output.AppendLine("Patched @github/copilot-sdk session.js import.");
        return true;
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

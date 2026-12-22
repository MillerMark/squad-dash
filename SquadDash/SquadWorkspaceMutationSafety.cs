using System.IO;
using System.Text.Json;

namespace SquadDash;

// Workspace evidence is deliberately separate from selected CLI version and embedded SDK APIs.
internal sealed record SquadWorkspaceMutationSafety(bool ProtectCasting, string Diagnostic) {
    public static SquadWorkspaceMutationSafety Observe(string workspaceDirectory) {
        try {
            var layout = SquadWorkspaceLayoutResolver.Resolve(workspaceDirectory);
            if (layout is null)
                return new(false, "No existing Squad state.");
            if (!layout.IsTeamStateResolved || !layout.Config.IsBackendSupported)
                return Protected(layout.ResolutionReason);
            string? qualifiedLegacyDiagnostic = null;
            foreach (var root in new[] { layout.ProjectSquadFolderPath, layout.TeamSquadFolderPath }.Distinct(StringComparer.OrdinalIgnoreCase)) {
                var config = string.Equals(root, layout.ProjectSquadFolderPath, StringComparison.OrdinalIgnoreCase)
                    ? layout.Config
                    : SquadWorkspaceLayoutResolver.LoadConfig(root);
                if (config.Status != SquadWorkspaceConfigStatus.Missing) {
                    if (config.Status != SquadWorkspaceConfigStatus.Valid)
                        return Protected(config.Diagnostic);
                    if (!config.IsKnownSchema)
                        return Protected("Workspace config schema is not qualified for legacy mutation (not CLI version evidence).");
                    if (config.HasUnknownProperties)
                        return Protected("Workspace configuration has unqualified state metadata.");
                    if (!config.IsBackendSupported)
                        return Protected($"Workspace state backend '{config.StateBackend}' is unsupported; read-only observation only.");
                    if (config.StateLocation is not null &&
                        (!string.Equals(root, layout.ProjectSquadFolderPath, StringComparison.OrdinalIgnoreCase) ||
                         !string.Equals(config.StateLocation, "external", StringComparison.OrdinalIgnoreCase) ||
                         !layout.IsRemote || !File.Exists(layout.TeamFilePath)))
                         return Protected("Workspace state location is ambiguous.");
                    if (config.TeamRoot is not null && config.StateLocation is null) {
                        var configuredRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(root)!, config.TeamRoot));
                        if (!Directory.Exists(configuredRoot))
                            return Protected("Configured team state is missing.");
                    }
                }
                foreach (var name in new[] { "policy.json", "registry.json", "history.json" }) {
                    var path = Path.Combine(root, "casting", name);
                    var castingSafety = ObserveCastingFile(path, name);
                    if (castingSafety.ProtectCasting)
                        return castingSafety;
                    if (castingSafety.Diagnostic.StartsWith("Observed qualified legacy", StringComparison.Ordinal))
                        qualifiedLegacyDiagnostic = castingSafety.Diagnostic;
                }
            }
            return new(false, qualifiedLegacyDiagnostic ??
                "Observed legacy workspace metadata; no managed ownership inferred from CLI selection.");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException) {
            return Protected($"Workspace state cannot be safely interpreted: {ex.Message}");
        }
    }

    internal static SquadWorkspaceMutationSafety ObserveCastingFile(string path, string name) {
        try {
            if (!File.Exists(path))
                return new(false, "No existing casting file.");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Protected("Casting metadata is not a recognized legacy object.");
            if (HasDuplicateProperties(document.RootElement))
                return Protected("Casting metadata contains duplicate properties; ownership and membership are ambiguous.");
            if (name == "policy.json" && HasLegacy08PolicyMarker(document.RootElement))
                return ObserveLegacy08Policy(document.RootElement);
            // Do not invent a 2.x schema. Unrecognized ownership/schema markers protect state
            // until the managed-casting task qualifies the exact producer format.
            var allowed = name switch {
                "policy.json" => new[] { "casting_policy_version", "universe", "allowlist", "universes", "rules", "max_agents", "overflow_strategy", "allowlist_universes", "universe_capacity" },
                "registry.json" => new[] { "version", "agents", "universe", "created", "updated" },
                _ => new[] { "version", "entries", "history", "universe_usage", "assignments", "universe_usage_history", "assignment_cast_snapshots" }
            };
            if (document.RootElement.EnumerateObject().Any(p => !allowed.Contains(p.Name)))
                return Protected("Casting state contains managed or unqualified metadata.");
            if (document.RootElement.TryGetProperty("version", out var version) &&
                (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1))
                return Protected("Casting schema version is not qualified for legacy mutation.");
            if (document.RootElement.TryGetProperty("casting_policy_version", out var policyVersion) &&
                (policyVersion.ValueKind != JsonValueKind.String || policyVersion.GetString() is not ("1.0" or "1.1")))
                return Protected("Casting policy version is not qualified for legacy mutation.");
            if (document.RootElement.TryGetProperty("agents", out var agents) && agents.ValueKind != JsonValueKind.Object)
                return Protected("Casting membership is ambiguous.");
            return new(false, "Observed legacy casting metadata.");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException) {
            return Protected($"Casting state cannot be safely interpreted: {ex.Message}");
        }
    }

    private static bool HasLegacy08PolicyMarker(JsonElement root) =>
        root.TryGetProperty("universe_allowlist", out _) || root.TryGetProperty("max_capacity", out _);

    private static SquadWorkspaceMutationSafety ObserveLegacy08Policy(JsonElement root) {
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 2 ||
            properties.Any(property => property.Name is not ("universe_allowlist" or "max_capacity")) ||
            !root.TryGetProperty("universe_allowlist", out var allowlist) ||
            !root.TryGetProperty("max_capacity", out var capacity))
            return Protected("Legacy casting policy metadata is incomplete or mixed with an unqualified schema.");

        if (allowlist.ValueKind != JsonValueKind.Array ||
            allowlist.EnumerateArray().Any(item =>
                item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())))
            return Protected("Legacy casting policy universe allowlist is invalid.");

        if (capacity.ValueKind != JsonValueKind.Number ||
            !capacity.TryGetInt32(out var maximum) || maximum <= 0)
            return Protected("Legacy casting policy maximum capacity is invalid.");

        return new(false,
            "Observed qualified legacy casting policy metadata (universe_allowlist/max_capacity).");
    }

    internal static bool HasDuplicateProperties(JsonElement element) {
        if (element.ValueKind == JsonValueKind.Object) {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject()) {
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value))
                    return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array) {
            foreach (var item in element.EnumerateArray()) {
                if (HasDuplicateProperties(item))
                    return true;
            }
        }
        return false;
    }

    private static SquadWorkspaceMutationSafety Protected(string reason) =>
        new(true, reason + " Casting writes are blocked; inspect state without repairing it.");
}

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
            foreach (var root in new[] { layout.ProjectSquadFolderPath, layout.TeamSquadFolderPath }.Distinct(StringComparer.OrdinalIgnoreCase)) {
                var configPath = Path.Combine(root, "config.json");
                if (File.Exists(configPath)) {
                    using var document = JsonDocument.Parse(File.ReadAllText(configPath));
                    var config = document.RootElement;
                    if (config.ValueKind != JsonValueKind.Object ||
                        !config.TryGetProperty("version", out var schema) ||
                        !schema.TryGetInt32(out var schemaVersion) || schemaVersion != 1 ||
                        !config.TryGetProperty("teamRoot", out var teamRoot) ||
                        teamRoot.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(teamRoot.GetString()))
                        return Protected("Unrecognized or incomplete workspace configuration.");
                    foreach (var property in config.EnumerateObject()) {
                        if (property.Name is not ("version" or "teamRoot" or "stateBackend" or "stateLocation" or "projectKey"))
                            return Protected("Workspace configuration has unqualified state metadata.");
                        if (property.Name is "stateBackend" or "stateLocation" or "projectKey" &&
                            property.Value.ValueKind != JsonValueKind.String)
                            return Protected("Workspace state metadata has an unexpected type.");
                    }
                    if (config.TryGetProperty("stateBackend", out var backend) &&
                        backend.GetString() is not ("local" or "orphan" or "two-layer"))
                        return Protected("Workspace state backend is not qualified for legacy mutation.");
                    if (config.TryGetProperty("stateLocation", out var location) &&
                        (location.GetString() != "external" ||
                         !config.TryGetProperty("projectKey", out var key) || string.IsNullOrWhiteSpace(key.GetString()) ||
                         !layout.IsRemote || !Directory.Exists(layout.TeamSquadFolderPath)))
                        return Protected("Workspace state location is ambiguous.");
                    var configuredRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(root)!, teamRoot.GetString()!));
                    if (!Directory.Exists(configuredRoot))
                        return Protected("Configured team state is missing.");
                }
                foreach (var name in new[] { "policy.json", "registry.json", "history.json" }) {
                    var path = Path.Combine(root, "casting", name);
                    if (!File.Exists(path))
                        continue;
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                        return Protected("Casting metadata is not a recognized legacy object.");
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
                }
            }
            return new(false, "Observed legacy workspace metadata; no managed ownership inferred from CLI selection.");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) {
            return Protected($"Workspace state cannot be safely interpreted: {ex.Message}");
        }
    }

    private static SquadWorkspaceMutationSafety Protected(string reason) =>
        new(true, reason + " Casting writes are blocked; inspect state without repairing it.");
}

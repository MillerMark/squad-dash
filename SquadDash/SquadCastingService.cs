using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SquadDash;

internal enum SquadCastingAction { List, Add, Restore, Deactivate, Retire, AddBuiltIn, RemoveBuiltIn }

internal sealed record SquadCastingRequest(
    SquadCastingAction Action,
    string? Name = null,
    string? Role = null,
    bool Confirmed = false,
    bool DryRun = false);

internal sealed class SquadCastingService {
    public const string MutationDisclosure =
        "The selected Squad CLI will manage this change, not SquadDash file edits. Adding a specialist can write " +
        "agent charter/history, team.md, routing.md, casting registry/history/policy, squad.config.ts, " +
        "coordinator capabilities and configured client projections/config. It can also expose installed Scribe, " +
        "Ralph, Rai and Fact Checker in team.md. Roster add/remove changes team.md and roster backup/provenance; " +
        "it does not deactivate agents or delete charters. Failure may leave partial CLI changes. " +
        "There is no verified specialist restore/deactivate/retire operation or cast dry-run; force is never used.";
    public const string LifecycleBlocker =
        "A supported specialist restoration, deactivation or retirement operation has not been established for this runtime. " +
        "SquadDash will not edit casting files or substitute cast --force. Leave the member unchanged and use upstream lifecycle guidance.";

    private readonly ISquadCommandRunner _runner;
    private readonly ISquadCliResolutionService _resolver;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SquadCastingService() : this(new SquadInstallerServiceProcessRunner(),
        new SquadCliResolutionService(new SystemProcessRunner(), new SystemEnvironmentProvider())) { }

    internal SquadCastingService(ISquadCommandRunner runner, ISquadCliResolutionService resolver) {
        _runner = runner;
        _resolver = resolver;
    }

    internal static string? GetRequestBlockReason(SquadCastingRequest request) {
        if (request.Action is SquadCastingAction.Restore or SquadCastingAction.Deactivate or SquadCastingAction.Retire)
            return LifecycleBlocker;
        if (!Enum.IsDefined(request.Action))
            return "No verified casting operation is available for this action.";
        if (request.DryRun && request.Action is not (SquadCastingAction.AddBuiltIn or SquadCastingAction.RemoveBuiltIn))
            return "Squad cast does not support dry-run. No command was attempted.";
        if (request.Action == SquadCastingAction.List)
            return request.Name is null && request.Role is null ? null : "Casting list does not accept member arguments.";
        if (request.Action == SquadCastingAction.Add) {
            // Upstream inserts values in Markdown and single-quoted config literals; argv escaping alone is insufficient.
            if (!SafeValue(request.Name, isRole: false) || !SafeValue(request.Role, isRole: true))
                return "Enter a plain name and role using letters, numbers, spaces, periods, underscores or hyphens " +
                    "(roles also allow / and parentheses). Quotes, shell syntax, control characters and option-like values are not supported.";
        } else if (request.Name is not ("rai" or "fact-checker" or "all") || request.Role is not null) {
            return "Only optional rai, fact-checker or all have verified roster add/remove operations. Other built-ins remain disabled.";
        }
        return !request.DryRun && !request.Confirmed
            ? "Review the CLI mutation scope and explicitly confirm before applying this casting action."
            : null;
    }

    private static bool SafeValue(string? value, bool isRole) {
        var trimmed = value?.Trim();
        return !string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith('-') &&
            Regex.IsMatch(trimmed, isRole ? @"^[A-Za-z0-9 ._()/\-]+$" : @"^[A-Za-z0-9 ._\-]+$") &&
            trimmed.Any(char.IsAsciiLetterOrDigit);
    }

    public static string? GetBlockReason(SquadRuntimeBinding? runtime, SquadCastingRequest request) {
        var requestError = GetRequestBlockReason(request);
        if (requestError is not null)
            return requestError;
        if (runtime is null || !runtime.IsCurrent())
            return SquadRuntimeBinding.StaleMessage;
        if (!runtime.Assessment.VerifiedCastingOperations)
            return "Managed casting operations are qualified only for stable Squad CLI 2.0.0. " +
                "Refresh/select that runtime; no legacy mutation fallback will be attempted.";
        if (runtime.Candidate.RuntimeType == CliRuntimeType.NpmShim &&
            runtime.Candidate.ExecutablePath.IndexOfAny(['"', '%', '!', '^', '&', '|', '<', '>', '\r', '\n']) >= 0)
            return "The selected CLI shim path contains unsupported shell syntax. Select a direct Node script or native CLI.";
        try {
            var layout = SquadWorkspaceLayoutResolver.Resolve(runtime.WorkspaceDirectory);
            if (layout is null || layout.RequiresReadOnly || layout.IsRemote || layout.Config.TeamRoot is not null ||
                !PathsEqual(layout.ProjectSquadFolderPath, Path.Combine(runtime.WorkspaceDirectory, layout.DirectoryName)) ||
                !PathsEqual(layout.ProjectSquadFolderPath, layout.TeamSquadFolderPath))
                return "Casting requires resolved, project-local team state. Linked, external, worktree-fallback and ambiguous targets remain disabled.";
            if (!File.Exists(layout.TeamFilePath))
                return "Initialize the team explicitly before managing casting.";
            foreach (var relative in new[] { "", "casting", "agents", "team.md", "routing.md", "config.json",
                Path.Combine("casting", "registry.json"), Path.Combine("casting", "history.json"), Path.Combine("casting", "policy.json") }) {
                var path = Path.Combine(layout.TeamSquadFolderPath, relative);
                if ((Directory.Exists(path) || File.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    return "Linked casting or membership paths are not qualified for managed mutation.";
            }
            if (request.Action == SquadCastingAction.Add)
                return GetExistingMemberBlocker(layout, request.Name!);
            return null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException) {
            return $"Casting state cannot be safely inspected: {ex.Message}. No command was attempted.";
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

    private static string? GetExistingMemberBlocker(SquadWorkspaceLayout layout, string name) {
        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug is "scribe" or "ralph" or "rai" or "fact-checker" or "rory")
            return "Built-in identities cannot be added as specialists. Use a verified optional roster action where supported.";
        var blocked = "This name is already reserved by an existing, inactive or retired member. " + LifecycleBlocker;
        var agentsFolder = Path.Combine(layout.TeamSquadFolderPath, "agents");
        if (Directory.Exists(Path.Combine(agentsFolder, slug)) ||
            Directory.Exists(Path.Combine(agentsFolder, "_alumni", slug)))
            return blocked;
        var registryPath = Path.Combine(layout.TeamSquadFolderPath, "casting", "registry.json");
        if (File.Exists(registryPath)) {
            using var registry = JsonDocument.Parse(File.ReadAllText(registryPath));
            if (registry.RootElement.ValueKind != JsonValueKind.Object ||
                !registry.RootElement.TryGetProperty("agents", out var agents) || agents.ValueKind != JsonValueKind.Object)
                return "Casting membership is ambiguous. Inspect the registry without changing it.";
            foreach (var agent in agents.EnumerateObject()) {
                if (string.Equals(agent.Name, slug, StringComparison.OrdinalIgnoreCase))
                    return blocked;
                if (agent.Value.ValueKind != JsonValueKind.Object)
                    return "Casting membership is ambiguous. Inspect the registry without changing it.";
                foreach (var field in new[] { "name", "display_name", "persistent_name" }) {
                    if (agent.Value.TryGetProperty(field, out var display) &&
                        display.ValueKind == JsonValueKind.String &&
                        string.Equals(display.GetString()?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
                        return blocked;
                }
            }
        }
        if (new SquadTeamRosterLoader().Load(layout.ActiveDirectory).Any(member =>
            string.Equals(member.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)))
            return blocked;
        return null;
    }

    public async Task<SquadCommandResult> ExecuteAsync(SquadRuntimeBinding runtime, SquadCastingRequest request) {
        await _gate.WaitAsync().ConfigureAwait(false);
        var attemptedMutation = false;
        try {
            var reason = GetBlockReason(runtime, request);
            if (reason is not null)
                return Rejected(reason);
            var confirmed = false;
            try {
                var candidate = await _resolver.ProbeVersionAsync(runtime.Candidate).ConfigureAwait(false);
                runtime.EnsureMatches(candidate, runtime.WorkspaceDirectory);
                confirmed = true;
            } finally {
                if (!confirmed)
                    runtime.InvalidateIfCurrent?.Invoke();
            }
            reason = GetBlockReason(runtime, request);
            if (reason is not null)
                return Rejected(reason);
            runtime.EnsureCurrent();
            var arguments = SquadCliCommands.BuildCastingArguments(request);
            attemptedMutation = request.Action != SquadCastingAction.List && !request.DryRun;
            SquadDashTrace.Write("Casting", $"Authorized selected-CLI operation: {request.Action}; dryRun={request.DryRun}; " +
                $"runtime={runtime.Candidate.ExecutablePath}; workspace={runtime.WorkspaceDirectory}. No host casting edits.");
            var result = await _runner.RunAsync(runtime.Candidate, runtime.WorkspaceDirectory,
                "Selected CLI casting", arguments).ConfigureAwait(false);
            runtime.EnsureCurrent();
            return result with {
                Message = result.Success ? "Selected CLI casting completed. " + result.Message :
                    "Selected CLI casting failed. No host fallback was attempted; inspect refreshed state for partial CLI changes. " + result.Message
            };
        } finally {
            // Upstream may write before failing; both outcomes invalidate cached state and require a fresh observation.
            if (attemptedMutation)
                runtime.InvalidateIfCurrent?.Invoke();
            _gate.Release();
        }
    }

    private static SquadCommandResult Rejected(string reason) {
        SquadDashTrace.Write("Casting", "Rejected casting action: " + reason);
        return new(false, null, string.Empty, string.Empty, reason);
    }
}

using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SquadDash;

internal sealed record WorkspaceUpgradeSourceEvidence(string Fingerprint)
{
    // Exact locally inspected npm artifacts, not a version-range capability claim.
    // Evidence: cli-entry ordinary upgrade dispatch; core/upgrade runUpgrade and
    // runEnsureChecks; migrations; patch-esm-imports; doctorCommand (always exits 0).
    internal const string CliTreeHash = "2C0E8468060D9E39A9F1177B953011F81A39ED2C8CE54D04B263830B45654855";
    internal const string SdkTreeHash = "F0BA6284C8AE9A1742D44765DBED0EEF74E610253B2B53FE5E3FB00441C0B7AF";
    internal const string JsoncTreeHash = "00542EA7DB5A9A8A47B4BF401D1507217DD1FDAAD949C55B951FB1A95A4122D0";
    internal const string WsTreeHash = "D4C641DE3D9D8C9055EC9F58DB105926052E90A0D9D0A8F668F0C4F5446AAD96";
    internal const string OtelApiTreeHash = "96E6A013151E8969678BA30F3B84DC7327BED8D98BF115DABDBAE5E67FBA7AF5";
    // Pinned templates/casting-policy.json: version 1.2, custom universes enabled,
    // descriptive naming, and the exact shipped allowlist/capacities. upgrade.js
    // copies it flat (1098) and writes the same UTF-8 content canonically (569-576).
    internal const string PristineCastingPolicyHash = "60DAFF31FC25E2CE9EA8F4F5EBC2C1D47D0868F158C8B7E123801526F60F026D";

    // templates.js TEMPLATE_MANIFEST, filtered exactly as upgrade.js:1026.
    // These are producer spellings, not a general traversal/path grammar.
    private static readonly HashSet<string> PreviewDestinations = new(StringComparer.Ordinal)
    {
        "casting-history.json", "casting-policy.json", "casting-registry.json",
        "templates/charter.md", "templates/constraint-tracking.md", "templates/copilot-instructions.md",
        "templates/history.md", "templates/mcp-config.md", "templates/multi-agent-format.md",
        "templates/orchestration-log.md", "templates/plugin-marketplace.md", "templates/raw-agent-output.md",
        "templates/roster.md", "templates/run-output.md", "templates/scribe-charter.md", "templates/Rai-charter.md",
        "templates/rai-policy.md", "templates/fact-checker-charter.md", "templates/fact-checker-policy.md",
        "templates/skill.md", "templates/issue-lifecycle.md", "templates/session-init-reference.md",
        "../.github/skills/squad-conventions/SKILL.md", "../.github/skills/error-recovery/SKILL.md",
        "../.github/skills/secret-handling/SKILL.md", "../.github/skills/git-workflow/SKILL.md",
        "../.github/skills/session-recovery/SKILL.md", "../.github/skills/reviewer-protocol/SKILL.md",
        "../.github/skills/test-discipline/SKILL.md", "../.github/skills/agent-collaboration/SKILL.md",
        "../.github/skills/squad/SKILL.md", "../.github/skills/squad-version-check/SKILL.md",
        "../.github/skills/squad-help/SKILL.md", "../.github/skills/cross-squad-communication/SKILL.md",
        "../.github/skills/tiered-memory/SKILL.md", "../.github/skills/iterative-retrieval/SKILL.md",
        "../.github/skills/reflect/SKILL.md", "../.github/skills/cross-squad/SKILL.md",
        "../.github/skills/coordinator-source-of-truth/SKILL.md",
        "../.github/skills/coordinator-response-mode/SKILL.md",
        "../.github/skills/coordinator-init-mode/SKILL.md",
        "../.github/workflows/squad-ci.yml", "../.github/workflows/squad-docs.yml",
        "../.github/workflows/squad-heartbeat.yml", "../.github/workflows/squad-insider-release.yml",
        "../.github/workflows/squad-issue-assign.yml", "../.github/workflows/squad-label-enforce.yml",
        "../.github/workflows/squad-preview.yml", "../.github/workflows/squad-promote.yml",
        "../.github/workflows/squad-release.yml", "../.github/workflows/squad-triage.yml",
        "../.github/workflows/sync-squad-labels.yml"
    };

    internal static bool TryGetPreviewPath(string destination, out string relative)
    {
        relative = "";
        if (!PreviewDestinations.Contains(destination))
            return false;
        // Node joins these exact destinations to <workspace>/.squad. The only
        // parent segment in the pinned manifest leads to <workspace>/.github.
        relative = (destination.StartsWith("../", StringComparison.Ordinal)
            ? destination[3..] : ".squad/" + destination).Replace('/', '\\');
        return true;
    }

    internal static WorkspaceUpgradeSourceEvidence Qualify(ResolvedCliCandidate candidate)
    {
        if (!candidate.IsAvailable || !string.IsNullOrWhiteSpace(candidate.ProbeError) ||
            candidate.Version?.TrimStart('v', 'V') != "0.12.0" ||
            candidate.RuntimeType != CliRuntimeType.NodeScript ||
            candidate.DetectedSource is not (CliInstallSource.WorkspaceNpm or CliInstallSource.GlobalNpm) ||
            candidate.EntryScriptPath is null || !Path.IsPathFullyQualified(candidate.EntryScriptPath) ||
            !Path.IsPathFullyQualified(candidate.ExecutablePath))
            throw new InvalidOperationException(
                "Upgrade unavailable: source/scope is unqualified for this exact selected executable. " +
                "Only the locally inspected 0.12.0 npm source is qualified; 0.13, 1.x, 2.x, shims and native bundles require their own artifact evidence. " +
                "Select a qualified absolute Node executable and entry script, or use a reviewed manual upgrade.");
        WorkspaceUpgradeSnapshot.AssertSafePath(candidate.ExecutablePath);
        WorkspaceUpgradeSnapshot.AssertSafePath(candidate.EntryScriptPath);
        var root = Path.GetDirectoryName(Path.GetDirectoryName(candidate.EntryScriptPath)!)!;
        if (!string.Equals(Path.Combine(root, "dist", "cli-entry.js"), candidate.EntryScriptPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Selected entry script is not the qualified CLI entry point.");
        WorkspaceUpgradeSnapshot.AssertSafePath(Path.Combine(root, "package.json"));
        using var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "package.json")));
        if (!package.RootElement.TryGetProperty("name", out var packageName) ||
            packageName.GetString() != "@bradygaster/squad-cli" ||
            !package.RootElement.TryGetProperty("version", out var packageVersion) ||
            packageVersion.GetString() != "0.12.0")
            throw new InvalidOperationException("Selected package metadata does not match source evidence.");
        var cli = TreeHash(root);
        var sdkRoot = Path.Combine(Path.GetDirectoryName(root)!, "squad-sdk");
        var sdk = TreeHash(sdkRoot);
        if (cli != CliTreeHash || sdk != SdkTreeHash)
            throw new InvalidOperationException("Selected CLI/SDK source bytes differ from qualified 0.12.0 evidence. No preview or mutation was authorized.");
        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            var name = (string)variable.Key;
            if ((name.StartsWith("SQUAD_", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("NODE_OPTIONS", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("NODE_PATH", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrEmpty(variable.Value?.ToString()))
                throw new InvalidOperationException($"Upgrade isolation cannot qualify ambient {name}; clear that override before previewing.");
        }
        var closure = QualifyDependencyClosure(root, sdkRoot, candidate.ExecutablePath);
        // The guard, hermetic metadata grammar and unavailable Copilot probe are
        // approval identity. Workspace config/HEAD are separately snapshot-bound.
        return new(cli + ":" + sdk + ":" + closure + ":" + WorkspaceUpgradeHelperPolicy.Fingerprint + ":" +
            WorkspaceUpgradeSnapshot.Hash(File.ReadAllBytes(candidate.ExecutablePath)));
    }

    private static string QualifyDependencyClosure(string cliRoot, string sdkRoot, string executable)
    {
        // Source trace for ONLY version, ordinary upgrade (--dry-run included), doctor:
        // cli-entry -> init -> jsonc-parser (main: lib/umd/main.js);
        // SDK barrel -> remote/bridge -> ws (exports.import: wrapper.mjs -> index.js);
        // SDK barrel -> runtime/otel-api -> createRequire(@opentelemetry/api)
        // (exports.default: build/src/index.js). Their internal loads are relative
        // or Node builtins, except ws's optional native probes below.
        // Dynamic upgrade/migrate-directory/install-hooks/doctor, npm-registry and
        // scripts/patch-esm-imports.mjs are inside CliTreeHash and use only builtins
        // and the SDK. The patcher reads/patches copilot-sdk/jsonrpc; it does NOT
        // import them. Shell, config/script loaders, sql.js and OTel exporters
        // are lazy functions not invoked by these command paths. This is import
        // evidence only: upgrade invokes bare git before its dry-run guard and
        // doctor probes shell/copilot. HelperPolicy bridges ONLY the exact origin
        // read and reports the optional probe unavailable, without starting either.
        // upgrade.js:728-750 imports the canonical patcher IN THIS PROCESS and
        // passes only dest/node_modules; its direct-execution SEARCH_ROOTS branch
        // does not run. The package tree pins all nearer script search candidates.
        // It inherits the guard and Job Object; no Node subprocess is authorized.
        //
        // This is an exact-layout gate, not an approximate JavaScript resolver.
        // Entire package trees pin main/exports/type and all relative targets;
        // nearer node_modules candidates are rejected before Node can resolve.
        var modules = Path.GetDirectoryName(Path.GetDirectoryName(cliRoot)!)!;
        if (!Path.GetFileName(modules).Equals("node_modules", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unqualified npm dependency layout.");
        var evidence = new StringBuilder();
        RequirePackage(cliRoot, @"dist\cli-entry.js", "@bradygaster/squad-sdk", sdkRoot, SdkTreeHash);
        RequirePackage(cliRoot, @"dist\cli\core\init.js", "jsonc-parser",
            Path.Combine(modules, "jsonc-parser"), JsoncTreeHash);
        var wsRoot = Path.Combine(modules, "ws");
        RequirePackage(sdkRoot, @"dist\remote\bridge.js", "ws", wsRoot, WsTreeHash);
        RequirePackage(sdkRoot, @"dist\runtime\otel-api.js", "@opentelemetry/api",
            Path.Combine(modules, "@opentelemetry", "api"), OtelApiTreeHash);

        // Node CJS tries LOAD_AS_FILE before LOAD_AS_DIRECTORY, then legacy
        // global folders. Never execute a newly installed optional native addon,
        // even if it would throw or an environment flag would normally disable it.
        foreach (var optional in new[] { "bufferutil", "utf-8-validate" })
        {
            foreach (var search in ModuleSearchDirectories(Path.Combine(wsRoot, "lib"))
                         .Concat(CommonJsGlobalDirectories(executable)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                AssertNoModuleCandidate(Path.Combine(search, optional));
                evidence.Append(search).Append('\0').Append(optional).Append("=absent\n");
            }
        }
        return WorkspaceUpgradeSnapshot.Hash(Encoding.UTF8.GetBytes(evidence.ToString()));

        void RequirePackage(string importerRoot, string importer, string name, string expectedRoot, string hash)
        {
            var found = false;
            foreach (var search in ModuleSearchDirectories(Path.GetDirectoryName(Path.Combine(importerRoot, importer))!))
            {
                var path = Path.Combine(search, name.Replace('/', '\\'));
                if (string.Equals(path, expectedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
                AssertNoModuleCandidate(path);
            }
            if (!found || TreeHash(expectedRoot) != hash)
                throw new InvalidOperationException($"Executable dependency {name} differs from qualified source evidence. No CLI probe or command is authorized.");
            // Require-mode file candidates can precede the qualified package directory.
            foreach (var extension in new[] { ".js", ".json", ".node" })
                AssertNoModuleCandidate(expectedRoot + extension);
            evidence.Append(name).Append('\0').Append(Path.GetFullPath(expectedRoot))
                .Append('\0').Append(hash).Append('\n');
        }
    }

    private static IEnumerable<string> ModuleSearchDirectories(string importerDirectory)
    {
        // NODE_MODULES_PATHS / ESM node_modules ancestor lookup: do not append
        // another node_modules to an ancestor already named node_modules.
        for (var current = importerDirectory; current is not null; current = Path.GetDirectoryName(current))
            if (!Path.GetFileName(current).Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                yield return Path.Combine(current, "node_modules");
    }

    private static IEnumerable<string> CommonJsGlobalDirectories(string executable)
    {
        // Windows Node's Module._initPaths uses USERPROFILE and execPath.
        // NODE_PATH/NODE_OPTIONS are rejected before reaching this gate.
        var home = Environment.GetEnvironmentVariable("USERPROFILE");
        if (!string.IsNullOrEmpty(home))
        {
            if (!Path.IsPathFullyQualified(home))
                throw new InvalidOperationException("Unqualified relative Node USERPROFILE search path.");
            yield return Path.Combine(home, ".node_modules");
            yield return Path.Combine(home, ".node_libraries");
        }
        yield return Path.Combine(Path.GetDirectoryName(executable)!, "lib", "node");
    }

    private static void AssertNoModuleCandidate(string path)
    {
        foreach (var candidate in new[] { path, path + ".js", path + ".json", path + ".node" })
        {
            WorkspaceUpgradeSnapshot.AssertSafePath(candidate);
            if (File.Exists(candidate) || Directory.Exists(candidate))
                throw new InvalidOperationException($"Unqualified executable dependency resolution candidate: {candidate}");
        }
    }

    internal static string Identity(ResolvedCliCandidate c) => string.Join("\n",
        c.SelectionMode, c.DetectedSource, c.RuntimeType, c.ExecutablePath, c.EntryScriptPath, c.Version,
        c.IsAvailable, c.ProbeError, c.StructuralError, c.PackageId, c.PackageJsonPath, c.ProvenancePath,
        c.NodeExecutablePath, c.NodeVersion, c.NodeEngineRequirement, c.ReleaseChannel);

    internal static string TreeHash(string root)
    {
        var tree = WorkspaceUpgradeSnapshot.CaptureTree(root);
        return WorkspaceUpgradeSnapshot.Hash(Encoding.UTF8.GetBytes(string.Concat(
            tree.Entries.Where(e => e.Value != "directory").OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => e.Key + "\0" + e.Value + "\n"))));
    }

    internal static void ValidateWorkspace(string workspace)
    {
        // Snapshot first: existing layout helpers must not read through links.
        WorkspaceUpgradeSnapshot.Capture(workspace);
        if (!Directory.Exists(Path.Combine(workspace, ".squad")) ||
            Directory.Exists(Path.Combine(workspace, ".ai-team")) ||
            File.Exists(Path.Combine(workspace, "squad-hub.json")))
            throw new InvalidOperationException("Only local .squad ordinary upgrades are qualified. Legacy directory/hub migration is not an upgrade preview.");
        var gitConfig = Path.Combine(workspace, ".git", "config");
        if (File.Exists(gitConfig) && Regex.IsMatch(File.ReadAllText(gitConfig), @"(?im)^\s*\[\s*include(?:if)?(?:\s|\])"))
            throw new InvalidOperationException("Git configuration includes external files whose scope is not in the upgrade snapshot. Use a reviewed manual upgrade.");
        var configPath = Path.Combine(workspace, ".squad", "config.json");
        if (File.Exists(configPath))
        {
            using var config = JsonDocument.Parse(File.ReadAllText(configPath));
            if (config.RootElement.ValueKind != JsonValueKind.Object ||
                config.RootElement.TryGetProperty("teamRoot", out _) ||
                config.RootElement.TryGetProperty("stateLocation", out _))
                throw new InvalidOperationException(
                    "External/linked team scope is unqualified: this CLI's ordinary upgrade writes local .squad while doctor follows teamRoot. No external state will be touched.");
            if (config.RootElement.TryGetProperty("stateBackend", out var backend) &&
                (backend.ValueKind != JsonValueKind.String || backend.GetString() is not ("local" or "worktree")))
                throw new InvalidOperationException("Only the local state backend is qualified; hook installation and backend Git helpers are blocked.");
        }
        // Validate source metadata before the service copies a reduced .git.
        // Otherwise commondir/config.worktree could disappear from its snapshot.
        if (Directory.Exists(Path.Combine(workspace, ".git")) && !IsExplicitAzureWorkspace(workspace))
            WorkspaceUpgradeHelperPolicy.ReadOrigin(workspace);
        var safety = SquadWorkspaceMutationSafety.ObserveForUpgradePreservingCasting(workspace);
        if (safety.ProtectCasting)
            throw new InvalidOperationException(safety.Diagnostic);
        foreach (var name in new[] { "registry", "policy", "history" })
        {
            var flatSafety = ObserveCastingForUpgradePreservingState(
                Path.Combine(workspace, ".squad", "casting-" + name + ".json"), name + ".json");
            if (flatSafety.ProtectCasting)
                throw new InvalidOperationException(flatSafety.Diagnostic);
        }
    }

    internal static SquadWorkspaceMutationSafety ObserveCastingForUpgradePreservingState(string path, string name)
    {
        // This exception is only for the source-qualified upgrade/doctor path.
        // It does not qualify a schema or grant permission to change existing
        // casting bytes: EnsureCastingPreserved still gates every rehearsal.
        if (name == "policy.json" && File.Exists(path) &&
            WorkspaceUpgradeSnapshot.Hash(WorkspaceUpgradeSnapshot.ReadFileBytes(path)) == PristineCastingPolicyHash)
            return new(false, "Exact pinned pristine casting policy; observation only, existing bytes must be preserved.");
        return SquadWorkspaceMutationSafety.ObserveCastingFile(path, name);
    }

    internal static bool IsExplicitAzureWorkspace(string workspace)
    {
        var path = Path.Combine(workspace, ".squad", "config.json");
        if (!File.Exists(path))
            return false;
        using var config = JsonDocument.Parse(WorkspaceUpgradeSnapshot.ReadFileBytes(path));
        return config.RootElement.ValueKind == JsonValueKind.Object &&
            config.RootElement.TryGetProperty("platform", out var platform) &&
            platform.ValueKind == JsonValueKind.String && platform.GetString() == "azure-devops";
    }

    internal static void EnsureCastingPreserved(WorkspaceUpgradeSnapshot before, WorkspaceUpgradeSnapshot after)
    {
        foreach (var entry in before.Entries)
        {
            var p = entry.Key;
            if ((p.StartsWith(@".squad\casting", StringComparison.OrdinalIgnoreCase) ||
                 p.StartsWith(@".squad\agents\", StringComparison.OrdinalIgnoreCase) ||
                 p.Equals(@".squad\team.md", StringComparison.OrdinalIgnoreCase) ||
                 p.Equals(@".squad\routing.md", StringComparison.OrdinalIgnoreCase)) &&
                after.Entries.GetValueOrDefault(p) != entry.Value)
                throw new InvalidOperationException($"Ordinary CLI upgrade would alter existing casting/team state ({p}). It is not authorized; use a reviewed migration.");
        }
    }

    internal static string Clean(string value) =>
        Regex.Replace(value.Replace("\r\n", "\n", StringComparison.Ordinal), @"\x1B\[[0-9;]*m", "");

    internal static string[] Lines(string value) =>
        Clean(value).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static bool IsKnownRehearsal(string stdout, string stderr)
    {
        if (!string.IsNullOrWhiteSpace(stderr))
            return false;
        var lines = Lines(stdout);
        var workflows = lines.Count(l => Regex.IsMatch(l, @"^\u2713 upgraded squad workflows \(\d+ files\)$")) == 1;
        var coordinator = Array.FindIndex(lines, l => Regex.IsMatch(l, @"^\u2713 upgraded coordinator from \S+ to 0\.12\.0$"));
        var normal = lines.Length >= 6 && workflows &&
            coordinator >= 0 && lines.Take(coordinator).All(l =>
                l.StartsWith("\u26A0", StringComparison.Ordinal) ||
                l == "To restore: copy squad.agent.md.local-backup \u2192 squad.agent.md") &&
            lines.Count(l => Regex.IsMatch(l, @"^\u2713 upgraded \d+ squad-owned files$")) == 1 &&
            Regex.IsMatch(lines[^2], @"^Upgrade complete: v\S+ \u2192 v0\.12\.0$") &&
            (lines[^1] == "Preserves user state: team.md, decisions/, agents/*/history.md" ||
             lines[^1] == "Privacy scrub applied to .squad/ files (email addresses removed)");
        var workflowIndex = Array.FindIndex(lines, l => Regex.IsMatch(l, @"^\u2713 upgraded squad workflows \(\d+ files\)$"));
        var agentIndex = Array.IndexOf(lines, "\u2713 upgraded squad.agent.md");
        var refreshIndex = Array.IndexOf(lines, "\u2713 refreshed .squad/templates/");
        // upgrade.js:1038-1073 returns after ensure checks: there is no
        // "Upgrade complete"/"Preserves user state" terminal on this branch.
        var current = lines.FirstOrDefault() == "Already up to date (v0.12.0)" && workflows &&
            lines.Count(l => l == "Already up to date (v0.12.0)") == 1 &&
            lines.Count(l => l == "\u2713 upgraded squad.agent.md") == 1 &&
            workflowIndex > 0 && agentIndex > workflowIndex && refreshIndex > agentIndex &&
            !lines.Any(l => Regex.IsMatch(l,
                @"^(Upgrade complete:|Preserves user state:|Privacy scrub applied to|\u2713 upgraded coordinator|\u2713 upgraded \d+ squad-owned files)"));
        normal &= !lines.Any(l => l.StartsWith("Already up to date", StringComparison.Ordinal) ||
            l == "\u2713 upgraded squad.agent.md");
        if (lines.Count(l => l == "\u2713 refreshed .squad/templates/") != 1 || !(normal || current))
            return false;
        // These are output statements in the pinned runUpgrade/runEnsureChecks,
        // not speculative grammars for later CLI releases.
        return lines.All(l => Regex.IsMatch(l,
            @"^(Already up to date \(v0\.12\.0\)|Upgrade complete: v\S+ \u2192 v0\.12\.0|" +
            @"Preserves user state: team\.md, decisions/, agents/\*/history\.md|" +
            @"Privacy scrub applied to \.squad/ files \(email addresses removed\)|" +
            @"\u2713 (upgraded coordinator from \S+ to 0\.12\.0|upgraded squad\.agent\.md|" +
            @"upgraded \d+ squad-owned files|upgraded squad workflows \(\d+ files\)|upgraded \.github/copilot-instructions\.md|" +
            @"ensured \.gitattributes \(\d+ rules added\)|ensured \.gitignore \(\d+ entries added\)|" +
            @"created \d+ missing directories|scaffolded \d+ default casting files|" +
            @"scaffolded memory governance defaults \(\d+ files/directories\)|" +
            @"scaffolded \d+ built-in agent\(s\): .+|installed \d+ missing user-owned template\(s\): .+|" +
            @"migrated \d+ skill\(s\) from \.copilot/skills/ \u2192 \.github/skills/|" +
            @"removed \d+ stale \.copilot/skills entries \(now live at \.github/skills/\)|" +
            @"synced \d+ skills to \.github/skills/|refreshed \.squad/templates/|" +
            @"installed squad_state MCP server to \.mcp\.json \(.+\) \u2014 Copilot CLI will auto-load on next invocation|" +
            @"removed stale squad_state from .+ \(now lives in \.mcp\.json\)|" +
            @"patched ESM imports in repo-local node_modules \(vscode-jsonrpc / copilot-sdk, see #449\)|" +
            @"Privacy migration: scrubbed email addresses from \d+ file\(s\)|Migrated skills to \.copilot/skills: .+)|" +
            @"\u26A0\uFE0F (squad\.agent\.md has local customizations \u2014 backed up to squad\.agent\.md\.local-backup|" +
            @"Skill '.+' has been customized \u2014 overwriting with built-in version)|" +
            @"To restore: copy squad\.agent\.md\.local-backup \u2192 squad\.agent\.md|" +
            @"\u23ED\uFE0F\s+vscode-jsonrpc already has complete exports field \u2014 skipping \(.+\)|" +
            @"\u2705 Patched (vscode-jsonrpc/package\.json with exports field|@github/copilot-sdk session\.js ESM imports) \(.+\))$",
            RegexOptions.CultureInvariant));
    }

    internal static bool DoctorPassed(string stdout, string stderr, WorkspaceUpgradeSnapshot? expected = null)
    {
        if (!string.IsNullOrWhiteSpace(stderr))
            return false;
        var lines = Lines(stdout);
        if (lines.Length < 5 || lines[0] != "\U0001FA7A Squad Doctor" ||
            lines[1] != new string('\u2550', 15) || lines[2] != "Mode: local")
            return false;
        var summary = Regex.Match(lines[^1], @"^Summary: (\d+) passed, 0 failed, (\d+) warnings, (\d+) info$");
        if (!summary.Success)
            return false;
        var checks = lines.Skip(3).SkipLast(1).ToArray();
        string[] required =
        [
            ".squad/ directory exists", "team.md found with ## Members header", "routing.md found",
            "agents/ directory exists", "casting/registry.json exists", "decisions.md exists",
            ".github/agents/squad.agent.md", "Node.js \u226522.5.0 (node:sqlite)",
            "vscode-jsonrpc exports field", "copilot-sdk session.js ESM patch", "Copilot CLI available"
        ];
        var names = new List<string>();
        foreach (var check in checks)
        {
            var parsed = Regex.Match(check, @"^(\u2705|\u26A0\uFE0F|\u2139\uFE0F)  (.+?) \u2014 (.+)$");
            if (!parsed.Success)
                return false;
            var name = parsed.Groups[2].Value;
            if (!required.Contains(name) && name is not ("config.json valid" or "rate limit status") ||
                names.Contains(name))
                return false;
            names.Add(name);
        }
        if (!names.Where(n => n is not ("config.json valid" or "rate limit status")).SequenceEqual(required) ||
            names.Contains("config.json valid") && names.IndexOf("config.json valid") != 1 ||
            names.Contains("rate limit status") && names.IndexOf("rate limit status") != names.IndexOf("decisions.md exists") + 1 ||
            expected is not null &&
            (names.Contains("config.json valid") != expected.Entries.ContainsKey(@".squad\config.json") ||
             names.Contains("rate limit status") != expected.Entries.ContainsKey(@".squad\rate-limit-status.json")))
            return false;
        return int.TryParse(summary.Groups[1].Value, out var passed) &&
            int.TryParse(summary.Groups[2].Value, out var warned) &&
            int.TryParse(summary.Groups[3].Value, out var infos) &&
            checks.All(l => Regex.IsMatch(l, @"^(\u2705|\u26A0\uFE0F|\u2139\uFE0F)  .+ \u2014 .+$")) &&
            checks.Count(l => l.StartsWith("\u2705", StringComparison.Ordinal)) == passed &&
            checks.Count(l => l.StartsWith("\u26A0", StringComparison.Ordinal)) == warned &&
            checks.Count(l => l.StartsWith("\u2139", StringComparison.Ordinal)) == infos;
    }
}

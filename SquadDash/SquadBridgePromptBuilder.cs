using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.RegularExpressions;
using System.Text;

namespace SquadDash;

internal sealed record BuildResult(string PromptText, string RoutingSummary);

internal sealed class SquadBridgePromptBuilder : ISquadBridgePromptBuilder {
    internal Func<SquadRuntimeBinding?>? RuntimeBindingProvider { get; set; }
    internal const string ProtectedCastingInstruction =
        "Targeted Squad casting protection is active. Do not follow legacy direct-edit hiring or casting instructions. " +
        "Do not modify the resolved team's team.md, routing.md, casting registry.json/history.json/policy.json, or agent membership/charter files. " +
        "Reads, non-protected file edits, shell commands, builds, git and delegation remain available; children inherit the same protected paths. " +
        "Do not run squad cast with --name, --role or --force, hire, or roster add/remove through AI tools; non-mutating cast listing is allowed. " +
        "Request an explicit confirmed host action using the verified selected CLI for a supported casting operation; " +
        "if no supported operation has been established, explain that it is unsupported. Restoration is not cast --force.";

    internal static SquadRuntimeBinding? RefreshCastingBinding(SquadRuntimeBinding? binding, string workspaceFolder) {
        if (binding is null)
            return null;
        binding.EnsureMatches(binding.Candidate, workspaceFolder);
        var observed = SquadWorkspaceMutationSafety.Observe(workspaceFolder);
        binding.EnsureCurrent();
        return binding with {
            WorkspaceSafety = new SquadWorkspaceMutationSafety(
                binding.WorkspaceSafety.ProtectCasting || observed.ProtectCasting, observed.Diagnostic)
        };
    }

    internal static string CastingInstruction(SquadRuntimeBinding? binding) =>
        binding?.ProtectCasting == false ? string.Empty
            : ProtectedCastingInstruction + Environment.NewLine + binding?.CastingInstruction;
    private static readonly Regex MentionRegex = new(@"(?<![A-Za-z0-9_-])@(?<handle>[a-z0-9][a-z0-9_-]{1,63})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BacktickTokenRegex = new(@"`(?<token>[^`\r\n]{3,})`", RegexOptions.CultureInvariant);
    private static readonly Regex[] HiringIntentRegexes = [
        new(@"\b(?:please\s+)?(?:hire|recruit|bring\s+in|add)\b[\s\S]{0,80}?\b(?:teammate|team member|agent|specialist|reviewer|architect)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\b(?:need|want|looking\s+for|can\s+we\s+get|could\s+we\s+get|let'?s\s+get|we\s+need)\b[\s\S]{0,80}?\b(?:another|new)\s+(?:teammate|team member|agent|specialist|reviewer|architect)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
    ];
    private static readonly Regex[] HiringFalsePositiveRegexes = [
        new(@"\bhire\s+(?:a\s+)?new\s+agent\s+(?:window|dialog|screen|panel|view)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\bhire\s+agent\s+(?:window|dialog|screen|panel|view)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\b(?:window|dialog|screen|panel|view)\b[\s\S]{0,40}?\bhire\s+(?:a\s+)?new\s+agent\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
    ];

    private sealed record TeamRoutingMember(string Name, string Handle, string Role, string? CharterPath);

    private sealed record RoutingRule(string WorkType, string RouteTo, string Examples);

    private sealed record RoutingContext(
        string? GenericInstruction,
        string? ExplicitInstruction,
        string? StrongInstruction,
        string Summary);

    public BuildResult Build(
        string prompt,
        string quickReplyInstruction,
        string? quickReplyRoutingInstruction,
        string? quickReplyRouteMode,
        string? supplementalInstruction,
        string? workspaceFolder,
        string? coordinatorDelegationAccountabilityInstruction = null,
        SquadRuntimeBinding? expectedRuntimeBinding = null) {
        expectedRuntimeBinding?.EnsureMatches(expectedRuntimeBinding.Candidate, workspaceFolder ?? string.Empty);
        var trimmedPrompt = string.IsNullOrWhiteSpace(prompt)
            ? null
            : prompt.TrimEnd();
        var builder = new StringBuilder();

        static void AppendSegment(StringBuilder builder, string? segment) {
            if (string.IsNullOrWhiteSpace(segment))
                return;

            if (builder.Length > 0) {
                builder.Append(Environment.NewLine);
                builder.Append(Environment.NewLine);
            }

            builder.Append(segment.Trim());
        }

        var routingContext = BuildRoutingContext(prompt, workspaceFolder, quickReplyRouteMode);

        AppendSegment(builder, trimmedPrompt);
        AppendSegment(builder, quickReplyRoutingInstruction);
        AppendSegment(builder, routingContext.ExplicitInstruction);
        AppendSegment(builder, routingContext.StrongInstruction);
        AppendSegment(builder, supplementalInstruction);
        AppendSegment(builder, routingContext.GenericInstruction);
        AppendSegment(builder, coordinatorDelegationAccountabilityInstruction);

        var customUniverseContext = BuildCustomUniverseContext(prompt, workspaceFolder, expectedRuntimeBinding);
        AppendSegment(builder, customUniverseContext);
        AppendSegment(builder, quickReplyInstruction);

        return new BuildResult(builder.ToString(), routingContext.Summary);
    }

    internal string? BuildCustomUniverseContext(
        string prompt, string? workspaceFolder, SquadRuntimeBinding? expectedRuntimeBinding = null) {
        var binding = RefreshCastingBinding(expectedRuntimeBinding ?? RuntimeBindingProvider?.Invoke(), workspaceFolder ?? string.Empty);
        if (binding?.ProtectCasting != false)
            return CastingInstruction(binding);
        if (string.IsNullOrWhiteSpace(prompt) ||
            string.IsNullOrWhiteSpace(workspaceFolder) ||
            !LooksLikeHiringPrompt(prompt)) {
            return null;
        }

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspaceFolder);
        var squadDirectory = layout?.TeamSquadFolderPath ?? Path.Combine(workspaceFolder, ".squad");
        var customUniversePath = Path.Combine(squadDirectory, "universes", "squaddash.md");
        if (!File.Exists(customUniversePath))
            return null;

        return $"The authoritative roster for this workspace is `{Path.Combine(squadDirectory, "team.md")}`. When adding or hiring a teammate, consult `{Path.Combine(squadDirectory, "casting", "policy.json")}`, `{Path.Combine(squadDirectory, "casting", "history.json")}`, and `{Path.Combine(squadDirectory, "casting", "registry.json")}` first. If the user's request explicitly names a preferred universe, treat that universe choice as authoritative for this hire as long as it is allowlisted; do not override it just because the workspace previously used the SquadDash Universe. Use `{customUniversePath}` when the selected universe is the SquadDash Universe or when you need the SquadDash roster as a reference. Do not invent an ad hoc temporary role when a real team member should be recruited.";
    }

    private bool LooksLikeHiringPrompt(string prompt) {
        var normalizedPrompt = prompt.Trim();
        if (normalizedPrompt.Length == 0)
            return false;

        if (HiringFalsePositiveRegexes.Any(regex => regex.IsMatch(normalizedPrompt)))
            return false;

        return HiringIntentRegexes.Any(regex => regex.IsMatch(normalizedPrompt));
    }

    private RoutingContext BuildRoutingContext(string prompt, string? workspaceFolder, string? quickReplyRouteMode) {
        if (string.IsNullOrWhiteSpace(prompt) || string.IsNullOrWhiteSpace(workspaceFolder))
            return new RoutingContext(null, null, null, "routing=none");

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspaceFolder);
        var squadDirectory = layout?.TeamSquadFolderPath ?? Path.Combine(workspaceFolder, ".squad");
        var teamPath = Path.Combine(squadDirectory, "team.md");
        var routingPath = Path.Combine(squadDirectory, "routing.md");

        var members = LoadTeamMembers(teamPath, squadDirectory);
        var rules = LoadRoutingRules(routingPath);

        var genericInstruction = File.Exists(teamPath) && File.Exists(routingPath)
            ? $"The active squad roster for this workspace is defined in `{teamPath}`, and its routing guide is `{routingPath}`. These are authoritative even when the Git repository root or current shell directory is different. Consult those exact files before deciding who should handle this request. If one specialist is the clear primary owner, route to that specialist instead of keeping the work in the Coordinator. If the task spans multiple specialties, keep the Coordinator responsible for delegation and orchestration. When you name owners in plans, delegated follow-up work, backlog breakdowns, reviews, or recommendations, keep those named owners aligned with `{routingPath}` instead of assigning by convenience. In particular, keep testing, QA, verification, and coverage work with the testing owner from `{routingPath}` unless that file explicitly says otherwise or the work is clearly described as collaboration under that testing owner."
            : null;

        var explicitInstruction = BuildMentionRoutingInstruction(prompt, members);
        var strongInstruction = explicitInstruction is null && !IsForcedNamedAgentQuickReply(quickReplyRouteMode)
            ? BuildStrongMatchRoutingInstruction(prompt, members, rules, workspaceFolder)
            : null;

        var summaryParts = new List<string>();
        if (genericInstruction is not null)
            summaryParts.Add("generic");
        if (explicitInstruction is not null)
            summaryParts.Add("explicit-mention");
        if (strongInstruction is not null)
            summaryParts.Add("strong-match");
        if (GetForcedNamedAgentQuickReplySummary(quickReplyRouteMode) is { } quickReplySummary)
            summaryParts.Add(quickReplySummary);

        return new RoutingContext(
            genericInstruction,
            explicitInstruction,
            strongInstruction,
            summaryParts.Count == 0 ? "routing=none" : $"routing={string.Join(",", summaryParts)}");
    }

    private string? BuildMentionRoutingInstruction(string prompt, IReadOnlyList<TeamRoutingMember> members) {
        if (members.Count == 0)
            return null;

        var membersByHandle = members.ToDictionary(m => m.Handle, StringComparer.OrdinalIgnoreCase);

        var matches = MentionRegex.Matches(prompt)
            .Select(match => match.Groups["handle"].Value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(handle => membersByHandle.ContainsKey(handle))
            .Select(handle => membersByHandle[handle])
            .DistinctBy(member => member.Handle)
            .ToArray();

        if (matches.Length == 0)
            return null;

        if (matches.Length == 1) {
            var member = matches[0];
            return $"The user explicitly addressed @{member.Handle}. Route this request to {member.Name} and have that specialist follow their charter unless the user explicitly asked only for coordination.";
        }

        var handles = string.Join(", ", matches.Select(member => "@" + member.Handle));
        return $"The user explicitly addressed {handles}. Keep the Coordinator responsible for orchestration long enough to involve those named specialists according to `.squad/team.md` and `.squad/routing.md`.";
    }

    private string? BuildStrongMatchRoutingInstruction(
        string prompt,
        IReadOnlyList<TeamRoutingMember> members,
        IReadOnlyList<RoutingRule> rules,
        string workspaceFolder) {
        if (members.Count == 0)
            return null;

        var knownMemberNames = members
            .Select(static m => m.Name)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var matches = members
            .Select(member => new {
                Member = member,
                Matches = BuildOwnershipSignals(member, knownMemberNames, rules, workspaceFolder)
                    .Where(signal => PromptContainsSignal(prompt, signal))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            })
            .Where(candidate => candidate.Matches.Length > 0)
            .ToArray();

        if (matches.Length != 1)
            return null;

        var winner = matches[0];
        var signalList = string.Join(", ", winner.Matches.Take(3).Select(signal => $"`{signal}`"));
        return $"This request contains signals matching {winner.Member.Name}'s domain ({signalList}). Consider routing to {winner.Member.Name} — verify against `.squad/routing.md` first, as it is the authoritative source for routing decisions.";
    }

    private bool PromptContainsSignal(string prompt, string signal) {
        if (string.IsNullOrWhiteSpace(signal))
            return false;

        if (signal.Contains('.', StringComparison.Ordinal) ||
            signal.Contains('_', StringComparison.Ordinal) ||
            signal.Any(char.IsUpper)) {
            return prompt.Contains(signal, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private IReadOnlyList<string> BuildOwnershipSignals(
        TeamRoutingMember member,
        IReadOnlySet<string> knownMemberNames,
        IReadOnlyList<RoutingRule> rules,
        string workspaceFolder) {
        var signals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in rules.Where(rule => string.Equals(rule.RouteTo, member.Name, StringComparison.OrdinalIgnoreCase))) {
            foreach (var token in ExtractOwnershipTokens(rule.WorkType, knownMemberNames))
                signals.Add(token);
            foreach (var token in ExtractOwnershipTokens(rule.Examples, knownMemberNames))
                signals.Add(token);
        }

        if (!string.IsNullOrWhiteSpace(member.CharterPath)) {
            var charterPath = Path.IsPathRooted(member.CharterPath)
                ? member.CharterPath
                : Path.Combine(workspaceFolder, member.CharterPath);

            if (File.Exists(charterPath)) {
                foreach (var token in ExtractOwnershipTokens(File.ReadAllText(charterPath), knownMemberNames))
                    signals.Add(token);
            }
        }

        return signals.ToArray();
    }

    private IEnumerable<string> ExtractOwnershipTokens(string? text, IReadOnlySet<string> knownMemberNames) {
        if (string.IsNullOrWhiteSpace(text))
            yield break;

        foreach (Match match in BacktickTokenRegex.Matches(text)) {
            var token = match.Groups["token"].Value.Trim();
            if (LooksLikeOwnershipToken(token, knownMemberNames))
                yield return token;
        }

        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)) {
            var trimmedLine = line.Trim();
            // Skip markdown table rows (lines starting with |) to avoid treating
            // table headers like "| Trigger | Behavior |" as ownership signals.
            if (trimmedLine.StartsWith("|", StringComparison.Ordinal))
                continue;
            foreach (var rawToken in trimmedLine.Split([','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                if (LooksLikeOwnershipToken(rawToken, knownMemberNames))
                    yield return rawToken.Trim();
            }
        }
    }

    private bool LooksLikeOwnershipToken(string token, IReadOnlySet<string> knownMemberNames) {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        token = token.Trim();
        if (knownMemberNames.Contains(token))
            return false;

        return token.Length >= 6 &&
               (token.Contains('.', StringComparison.Ordinal) ||
                token.Contains('_', StringComparison.Ordinal) ||
                token.Any(char.IsUpper));
    }

    private bool IsForcedNamedAgentQuickReply(string? quickReplyRouteMode) {
        var normalizedMode = quickReplyRouteMode?.Trim();
        return string.Equals(normalizedMode, "start_named_agent", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalizedMode, "continue_current_agent", StringComparison.OrdinalIgnoreCase);
    }

    private string? GetForcedNamedAgentQuickReplySummary(string? quickReplyRouteMode) =>
        quickReplyRouteMode?.Trim().ToLowerInvariant() switch {
            "start_named_agent" => "quick-reply-start-named-agent",
            "continue_current_agent" => "quick-reply-continue-current-agent",
            _ => null
        };

    private TeamRoutingMember[] LoadTeamMembers(string teamPath, string squadDirectory) {
        if (!File.Exists(teamPath))
            return [];

        var lines = File.ReadAllLines(teamPath);
        var membersHeader = Array.FindIndex(lines, line => line.Trim().Equals("## Members", StringComparison.OrdinalIgnoreCase));
        if (membersHeader < 0)
            return [];

        var rows = new List<TeamRoutingMember>();
        var headerIndex = -1;
        for (var i = membersHeader + 1; i < lines.Length; i++) {
            var line = lines[i].Trim();
            if (line.Length == 0)
                continue;
            if (!line.StartsWith("|", StringComparison.Ordinal))
                break;

            if (headerIndex < 0) {
                headerIndex = i;
                continue;
            }

            if (line.Contains("---", StringComparison.Ordinal))
                continue;

            var cells = line.Split('|', StringSplitOptions.TrimEntries);
            if (cells.Length < 5)
                continue;

            var name = cells[1].Trim();
            var role = cells[2].Trim();
            var charterPath = cells[3].Trim();
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var handle = DeriveHandle(name, charterPath);
            var resolvedCharter = string.IsNullOrWhiteSpace(charterPath)
                ? null
                : Path.Combine(squadDirectory, charterPath.Replace('/', Path.DirectorySeparatorChar));
            rows.Add(new TeamRoutingMember(name, handle, role, resolvedCharter));
        }

        return rows.ToArray();
    }

    private RoutingRule[] LoadRoutingRules(string routingPath) {
        if (!File.Exists(routingPath))
            return [];

        return File.ReadAllLines(routingPath)
            .Select(ParseRoutingRule)
            .Where(rule => rule is not null)
            .Cast<RoutingRule>()
            .ToArray();
    }

    private RoutingRule? ParseRoutingRule(string line) {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith("|", StringComparison.Ordinal) ||
            trimmed.Contains("---", StringComparison.Ordinal)) {
            return null;
        }

        var cells = trimmed.Split('|', StringSplitOptions.TrimEntries);
        if (cells.Length < 5)
            return null;

        var workType = cells[1].Trim();
        var routeTo = cells[2].Trim();
        var examples = cells[3].Trim();
        if (string.IsNullOrWhiteSpace(workType) ||
            string.IsNullOrWhiteSpace(routeTo) ||
            workType.Equals("Work Type", StringComparison.OrdinalIgnoreCase)) {
            return null;
        }

        return new RoutingRule(workType, routeTo, examples);
    }

    private string DeriveHandle(string name, string? charterPath) {
        if (!string.IsNullOrWhiteSpace(charterPath)) {
            var normalized = charterPath.Replace('\\', '/');
            const string marker = "agents/";
            var markerIndex = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex >= 0) {
                var afterMarker = normalized[(markerIndex + marker.Length)..];
                var slashIndex = afterMarker.IndexOf('/');
                if (slashIndex > 0)
                    return afterMarker[..slashIndex].Trim().ToLowerInvariant();
            }
        }

        var builder = new StringBuilder();
        var previousWasSeparator = false;
        foreach (var ch in name.Trim().ToLowerInvariant()) {
            if (char.IsLetterOrDigit(ch)) {
                builder.Append(ch);
                previousWasSeparator = false;
                continue;
            }

            if (previousWasSeparator)
                continue;

            builder.Append('-');
            previousWasSeparator = true;
        }

        return builder.ToString().Trim('-');
    }
}

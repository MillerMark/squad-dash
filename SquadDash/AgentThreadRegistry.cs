using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;

namespace SquadDash;

/// <summary>
/// Owns the lifecycle and identity-resolution of all agent transcript threads —
/// creation, aliasing, key lookup, status updates, and finalization.
/// </summary>
internal sealed class AgentThreadRegistry {

    // ── Core state ──────────────────────────────────────────────────────────

    private readonly Dictionary<string, TranscriptThreadState> _agentThreadsByKey
        = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, TranscriptThreadState> _agentThreadsByToolCallId
        = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, BackgroundAgentLaunchInfo> _agentLaunchesByToolCallId
        = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<TranscriptThreadState> _agentThreadOrder = [];

    private readonly Dictionary<string, ToolTranscriptEntry> _toolEntries
        = new(StringComparer.Ordinal);

    // ── Exposed collection accessors (read-only) ─────────────────────────────

    internal IReadOnlyDictionary<string, TranscriptThreadState> ThreadsByKey
        => _agentThreadsByKey;

    internal IReadOnlyDictionary<string, TranscriptThreadState> ThreadsByToolCallId
        => _agentThreadsByToolCallId;

    internal IReadOnlyDictionary<string, BackgroundAgentLaunchInfo> LaunchesByToolCallId
        => _agentLaunchesByToolCallId;

    internal IReadOnlyList<TranscriptThreadState> ThreadOrder
        => _agentThreadOrder;

    internal IReadOnlyDictionary<string, ToolTranscriptEntry> ToolEntries
        => _toolEntries;

    // ── Mutation methods ─────────────────────────────────────────────────────

    internal void ClearAll() {
        _agentThreadsByKey.Clear();
        _agentThreadsByToolCallId.Clear();
        _agentLaunchesByToolCallId.Clear();
        _agentThreadOrder.Clear();
        _toolEntries.Clear();
    }

    internal void RemoveThreads(IEnumerable<TranscriptThreadState> threads) {
        var toRemove = threads as IReadOnlyCollection<TranscriptThreadState>
            ?? threads.ToArray();

        foreach (var key in _agentThreadsByKey
            .Where(e => toRemove.Contains(e.Value))
            .Select(e => e.Key)
            .ToArray())
            _agentThreadsByKey.Remove(key);

        foreach (var key in _agentThreadsByToolCallId
            .Where(e => toRemove.Contains(e.Value))
            .Select(e => e.Key)
            .ToArray())
            _agentThreadsByToolCallId.Remove(key);

        foreach (var thread in toRemove)
            _agentThreadOrder.Remove(thread);
    }

    internal bool TryGetToolEntry(string key, out ToolTranscriptEntry entry)
        => _toolEntries.TryGetValue(key, out entry!);

    internal void SetToolEntry(string key, ToolTranscriptEntry entry)
        => _toolEntries[key] = entry;

    internal void RemoveToolEntries(Func<ToolTranscriptEntry, bool> predicate)
    {
        foreach (var key in _toolEntries.Where(pair => predicate(pair.Value)).Select(pair => pair.Key).ToArray())
            _toolEntries.Remove(key);
    }

    // ── Constructor delegates ────────────────────────────────────────────────

    private readonly Action<TranscriptThreadState, string?> _beginTranscriptTurn;
    private readonly Action<TranscriptThreadState> _finalizeCurrentTurnResponse;
    private readonly Action<TranscriptThreadState> _collapseCurrentTurnThinking;
    private readonly Action<ToolTranscriptEntry> _renderToolEntry;
    private readonly Action _updateToolSpinnerState;
    private readonly Action _syncActiveToolName;
    private readonly Action<TranscriptThreadState> _syncThreadChip;
    private readonly Action<TranscriptThreadState> _syncTaskToolTranscriptLink;
    private readonly Action<TranscriptThreadState, string> _appendText;
    private readonly Action _syncAgentCards;
    private readonly Action _syncAgentCardsWithThreads;
    private readonly Func<TeamAgentDescriptor[]> _getKnownTeamAgentDescriptors;
    private readonly Action _updateTranscriptThreadBadge;
    private readonly Func<TranscriptThreadState, bool> _isThreadActiveForDisplay;
    private readonly Action<TranscriptThreadState, string> _observeBackgroundAgentActivity;
    private readonly Func<TranscriptThreadState, IReadOnlyList<TranscriptTurnRecord>, Task> _renderConversationHistory;
    private readonly Func<SquadBackgroundAgentInfo, string> _resolveBackgroundAgentDisplayLabel;
    private readonly Func<TranscriptThreadState, string> _buildAgentLabel;
    private readonly Action<TranscriptThreadState>? _notifyThreadEnded;

    /// <summary>
    /// When set, called for each APPROVAL_GROUP_JSON block found in a completed
    /// sub-agent response. First arg = 7-char commit SHA, second arg = feature group name.
    /// </summary>
    internal Action<string, string>? OnAgentApprovalGroup { get; set; }

    internal AgentThreadRegistry(
        Action<TranscriptThreadState, string?> beginTranscriptTurn,
        Action<TranscriptThreadState> finalizeCurrentTurnResponse,
        Action<TranscriptThreadState> collapseCurrentTurnThinking,
        Action<ToolTranscriptEntry> renderToolEntry,
        Action updateToolSpinnerState,
        Action syncActiveToolName,
        Action<TranscriptThreadState> syncThreadChip,
        Action<TranscriptThreadState> syncTaskToolTranscriptLink,
        Action<TranscriptThreadState, string> appendText,
        Action syncAgentCards,
        Action syncAgentCardsWithThreads,
        Func<TeamAgentDescriptor[]> getKnownTeamAgentDescriptors,
        Action updateTranscriptThreadBadge,
        Func<TranscriptThreadState, bool> isThreadActiveForDisplay,
        Action<TranscriptThreadState, string> observeBackgroundAgentActivity,
        Func<TranscriptThreadState, IReadOnlyList<TranscriptTurnRecord>, Task> renderConversationHistory,
        Func<SquadBackgroundAgentInfo, string> resolveBackgroundAgentDisplayLabel,
        Func<TranscriptThreadState, string> buildAgentLabel,
        Action<TranscriptThreadState>? notifyThreadEnded = null) {

        _beginTranscriptTurn              = beginTranscriptTurn;
        _finalizeCurrentTurnResponse      = finalizeCurrentTurnResponse;
        _collapseCurrentTurnThinking      = collapseCurrentTurnThinking;
        _renderToolEntry                  = renderToolEntry;
        _updateToolSpinnerState           = updateToolSpinnerState;
        _syncActiveToolName               = syncActiveToolName;
        _syncThreadChip                   = syncThreadChip;
        _syncTaskToolTranscriptLink       = syncTaskToolTranscriptLink;
        _appendText                       = appendText;
        _syncAgentCards                   = syncAgentCards;
        _syncAgentCardsWithThreads        = syncAgentCardsWithThreads;
        _getKnownTeamAgentDescriptors     = getKnownTeamAgentDescriptors;
        _updateTranscriptThreadBadge      = updateTranscriptThreadBadge;
        _isThreadActiveForDisplay         = isThreadActiveForDisplay;
        _observeBackgroundAgentActivity   = observeBackgroundAgentActivity;
        _renderConversationHistory        = renderConversationHistory;
        _resolveBackgroundAgentDisplayLabel = resolveBackgroundAgentDisplayLabel;
        _buildAgentLabel                  = buildAgentLabel;
        _notifyThreadEnded                = notifyThreadEnded;
    }

    // ── Thread creation ──────────────────────────────────────────────────────

    internal TranscriptThreadState GetOrCreateAgentThread(SquadSdkEvent evt) {
        var toolCallId = evt.ParentToolCallId ?? evt.ToolCallId;
        var thread = GetOrCreateAgentThread(
            toolCallId,
            evt.AgentId,
            evt.AgentName,
            evt.AgentDisplayName,
            evt.AgentDescription,
            evt.Status,
            evt.Prompt,
            evt.StartedAt);
        TryApplyOriginMetadataFromParentToolCall(thread, evt.ParentToolCallId);

        if (!string.IsNullOrWhiteSpace(evt.Type) &&
            evt.Type.StartsWith("subagent_", StringComparison.OrdinalIgnoreCase)) {
            thread.WasObservedAsBackgroundTask = true;
        }

        return thread;
    }

    internal TranscriptThreadState GetOrCreateAgentThread(
        string? toolCallId,
        string? agentId,
        string? agentName,
        string? agentDisplayName,
        string? agentDescription,
        string? status,
        string? prompt,
        string? startedAt) {

        var threadKey = !string.IsNullOrWhiteSpace(toolCallId)
            ? toolCallId.Trim()
            : !string.IsNullOrWhiteSpace(agentId)
                ? "agent:" + agentId.Trim()
                : "agent:" + Guid.NewGuid().ToString("N");

        var created = false;
        if (!_agentThreadsByKey.TryGetValue(threadKey, out var thread)) {
            if (string.IsNullOrWhiteSpace(toolCallId)) {
                // No toolCallId: search for a matching thread by agentId/name.
                thread = FindExistingAgentThread(toolCallId, agentId, agentName, agentDisplayName);
            } else if (!string.IsNullOrWhiteSpace(agentId) &&
                       _agentThreadsByKey.TryGetValue("agent:" + agentId.Trim(), out var byAgentKey) &&
                       string.IsNullOrWhiteSpace(byAgentKey.ToolCallId)) {
                // toolCallId is newly known; reuse a thread previously keyed by agentId alone
                // (no toolCallId yet) to avoid a duplicate card on backend thread restoration.
                thread = byAgentKey;
            }
        }

        if (thread is null) {
            thread = new TranscriptThreadState(
                threadKey,
                TranscriptThreadKind.Agent,
                ResolveThreadDisplayName(agentDisplayName, agentName, agentId),
                ParseTimestamp(startedAt));
            _agentThreadOrder.Add(thread);
            created = true;
        }

        _agentThreadsByKey[threadKey] = thread;

        if (!string.IsNullOrWhiteSpace(toolCallId))
            _agentThreadsByToolCallId[toolCallId.Trim()] = thread;

        if (!string.IsNullOrWhiteSpace(toolCallId))
            thread.ToolCallId = toolCallId.Trim();
        if (!string.IsNullOrWhiteSpace(agentId))
            thread.AgentId = agentId.Trim();
        if (!string.IsNullOrWhiteSpace(agentName))
            thread.AgentName = agentName.Trim();
        if (!string.IsNullOrWhiteSpace(agentDisplayName))
            thread.AgentDisplayName = agentDisplayName.Trim();
        if (!string.IsNullOrWhiteSpace(agentDescription))
            thread.AgentDescription = agentDescription.Trim();
        if (!string.IsNullOrWhiteSpace(prompt))
            thread.Prompt = prompt.Trim();

        if (!string.IsNullOrWhiteSpace(toolCallId) &&
            _agentLaunchesByToolCallId.TryGetValue(toolCallId.Trim(), out var launchInfo)) {
            ApplyBackgroundLaunchInfo(thread, launchInfo);
        }

        if (!string.IsNullOrWhiteSpace(toolCallId) ||
            !string.IsNullOrWhiteSpace(agentId) ||
            !string.IsNullOrWhiteSpace(agentName) ||
            !string.IsNullOrWhiteSpace(agentDisplayName) ||
            !string.IsNullOrWhiteSpace(agentDescription) ||
            !string.IsNullOrWhiteSpace(status) ||
            !string.IsNullOrWhiteSpace(prompt)) {
            thread.IsPlaceholderThread = false;
        }

        NormalizeThreadAgentIdentity(thread);
        AliasThreadKeys(thread, toolCallId, agentId, agentName, agentDisplayName);
        _syncTaskToolTranscriptLink(thread);

        thread.Title = ResolveThreadDisplayName(thread.AgentDisplayName, thread.AgentName, thread.AgentId);
        if (!string.IsNullOrWhiteSpace(status))
            thread.StatusText = HumanizeThreadStatus(status);

        if (created) {
            SquadDashTrace.Write(
                "Agents",
                $"AgentThread.Created thread={thread.ThreadId} toolCallId={toolCallId ?? "(none)"} agentId={agentId ?? "(none)"} agentName={agentName ?? "(none)"} display={agentDisplayName ?? "(none)"} status={status ?? "(none)"}");
            _syncAgentCards();
        }

        return thread;
    }

    internal TranscriptThreadState GetOrCreateAgentDisplayThread(AgentStatusCard agentCard) {
        var existingThread = agentCard.Threads
            .Where(thread => !thread.IsPlaceholderThread)
            .OrderByDescending(GetThreadLastActivityAt)
            .ThenByDescending(thread => thread.StartedAt)
            .FirstOrDefault();
        if (existingThread is not null) {
            // The thread title may be stale if the roster lookup failed at launch time and
            // fell back to "Temporary Agent". Refresh from the card's known display name.
            if (existingThread.Title == "Temporary Agent" && !string.IsNullOrWhiteSpace(agentCard.DisplayName)) {
                existingThread.AgentDisplayName = agentCard.DisplayName;
                existingThread.Title = agentCard.DisplayName;
            }
            return existingThread;
        }

        var placeholderKey = "placeholder-thread:" + agentCard.AccentStorageKey;
        if (_agentThreadsByKey.TryGetValue(placeholderKey, out var existingPlaceholder))
            return existingPlaceholder;

        var placeholderThread = new TranscriptThreadState(
            placeholderKey,
            TranscriptThreadKind.Agent,
            agentCard.Name,
            DateTimeOffset.Now) {
            AgentDisplayName = agentCard.Name,
            AgentDescription = agentCard.RoleText,
            AgentType = agentCard.RoleText,
            AgentCardKey = agentCard.AccentStorageKey,
            IsPlaceholderThread = true,
            StatusText = string.Empty,
            DetailText = string.Empty
        };

        _agentThreadsByKey[placeholderKey] = placeholderThread;
        _agentThreadOrder.Add(placeholderThread);
        AliasThreadKeys(placeholderThread, toolCallId: null, agentId: null, agentName: null, agentDisplayName: agentCard.Name);
        _syncAgentCardsWithThreads();
        return placeholderThread;
    }

    // ── Thread lookup ────────────────────────────────────────────────────────

    internal TranscriptThreadState? FindAgentThread(SquadBackgroundAgentInfo agent) {
        if (!string.IsNullOrWhiteSpace(agent.ToolCallId) &&
            _agentThreadsByToolCallId.TryGetValue(agent.ToolCallId.Trim(), out var byToolCallId)) {
            return byToolCallId;
        }

        if (!string.IsNullOrWhiteSpace(agent.AgentId)) {
            var agentId = agent.AgentId.Trim();
            var byAgentId = _agentThreadOrder.FirstOrDefault(thread =>
                string.Equals(thread.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
            if (byAgentId is not null)
                return byAgentId;
        }

        var byAlias = FindExistingAgentThread(
            agent.ToolCallId,
            agent.AgentId,
            agent.AgentName,
            agent.AgentDisplayName);
        if (byAlias is not null)
            return byAlias;

        var label = _resolveBackgroundAgentDisplayLabel(agent);
        return _agentThreadOrder.FirstOrDefault(thread =>
            string.Equals(_buildAgentLabel(thread), label, StringComparison.OrdinalIgnoreCase));
    }

    internal TranscriptThreadState? FindExistingAgentThread(
        string? toolCallId,
        string? agentId,
        string? agentName,
        string? agentDisplayName) {

        var expectedAgentCardKey = ResolveExpectedAgentCardKey(agentId, agentName, agentDisplayName);

        if (!string.IsNullOrWhiteSpace(toolCallId)) {
            var normalizedToolCallId = toolCallId.Trim();
            if (_agentThreadsByToolCallId.TryGetValue(normalizedToolCallId, out var byToolCallId) &&
                ThreadMatchesExpectedAgent(byToolCallId, expectedAgentCardKey))
                return byToolCallId;
        }

        if (!string.IsNullOrWhiteSpace(agentId)) {
            var normalizedAgentId = agentId.Trim();
            if (_agentThreadsByKey.TryGetValue("agent:" + normalizedAgentId, out var byAgentKey) &&
                ThreadMatchesExpectedAgent(byAgentKey, expectedAgentCardKey))
                return byAgentKey;

            var byAgentId = _agentThreadOrder.FirstOrDefault(thread =>
                ThreadMatchesExpectedAgent(thread, expectedAgentCardKey) &&
                (string.Equals(thread.AgentId, normalizedAgentId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(thread.AgentName, normalizedAgentId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(thread.AgentCardKey, normalizedAgentId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(thread.AgentDisplayName, HumanizeAgentName(normalizedAgentId), StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(thread.Title, HumanizeAgentName(normalizedAgentId), StringComparison.OrdinalIgnoreCase)));
            if (byAgentId is not null)
                return byAgentId;
        }

        if (AgentThreadIdentityPolicy.CanReuseByAgentName(agentName, expectedAgentCardKey)) {
            var normalizedAgentName = agentName!.Trim();
            var humanizedAgentName = HumanizeAgentName(normalizedAgentName);
            var byAgentName = _agentThreadOrder.FirstOrDefault(thread =>
                ThreadMatchesExpectedAgent(thread, expectedAgentCardKey) &&
                (string.Equals(thread.AgentName, normalizedAgentName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(thread.AgentDisplayName, humanizedAgentName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(thread.Title, humanizedAgentName, StringComparison.OrdinalIgnoreCase)));
            if (byAgentName is not null)
                return byAgentName;
        }

        if (AgentThreadIdentityPolicy.CanReuseByDisplayName(agentDisplayName, expectedAgentCardKey)) {
            var normalizedDisplayName = agentDisplayName!.Trim();
            return _agentThreadOrder.FirstOrDefault(thread =>
                ThreadMatchesExpectedAgent(thread, expectedAgentCardKey) &&
                (string.Equals(thread.AgentDisplayName, normalizedDisplayName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(thread.Title, normalizedDisplayName, StringComparison.OrdinalIgnoreCase)));
        }

        return null;
    }

    // ── Identity & aliasing ──────────────────────────────────────────────────

    private string? ResolveExpectedAgentCardKey(
        string? agentId,
        string? agentName,
        string? agentDisplayName) =>
        AgentThreadIdentityPolicy.ResolveExpectedAgentCardKey(
            agentId,
            agentName,
            agentDisplayName,
            _getKnownTeamAgentDescriptors());

    private static bool ThreadMatchesExpectedAgent(TranscriptThreadState thread, string? expectedAgentCardKey) =>
        AgentThreadIdentityPolicy.ThreadMatchesExpectedAgent(
            thread.AgentCardKey,
            thread.IsPlaceholderThread,
            expectedAgentCardKey);

    internal void AliasThreadKeys(
        TranscriptThreadState thread,
        string? toolCallId,
        string? agentId,
        string? agentName,
        string? agentDisplayName) {
        if (!string.IsNullOrWhiteSpace(toolCallId))
            _agentThreadsByKey[toolCallId.Trim()] = thread;

        foreach (var key in EnumerateThreadAliases(thread, agentId, agentName, agentDisplayName))
            _agentThreadsByKey[key] = thread;
    }

    private IEnumerable<string> EnumerateThreadAliases(
        TranscriptThreadState thread,
        string? agentId,
        string? agentName,
        string? agentDisplayName) {
        foreach (var candidate in new[] { agentId, thread.AgentId, thread.AgentCardKey }) {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            yield return "agent:" + candidate.Trim();
            yield return "agent:" + HumanizeAgentName(candidate.Trim());
        }

        foreach (var candidate in new[] { agentName, thread.AgentName }) {
            if (!AgentThreadIdentityPolicy.CanAliasByAgentName(candidate, thread.AgentCardKey))
                continue;

            var normalizedCandidate = candidate!.Trim();
            yield return "agent:" + normalizedCandidate;
            yield return "agent:" + HumanizeAgentName(normalizedCandidate);
        }

        foreach (var candidate in new[] { agentDisplayName, thread.AgentDisplayName }) {
            if (!AgentThreadIdentityPolicy.CanAliasByDisplayName(candidate, thread.AgentCardKey))
                continue;

            var normalizedCandidate = candidate!.Trim();
            yield return "agent:" + normalizedCandidate;
            yield return "agent:" + HumanizeAgentName(normalizedCandidate);
        }
    }

    internal void NormalizeThreadAgentIdentity(TranscriptThreadState thread) {
        var roster = _getKnownTeamAgentDescriptors();
        if (roster.Length == 0)
            return;

        if (thread.RosterIdentityVerified == false) {
            thread.AgentCardKey = null;
            return;
        }

        var previousAgentCardKey = thread.AgentCardKey;
        var normalizedAgentCardKey = AgentThreadIdentityPolicy.NormalizeAgentCardKey(
            new AgentThreadIdentitySnapshot(
                thread.Title,
                thread.AgentId,
                thread.AgentName,
                thread.AgentDisplayName,
                thread.AgentCardKey,
                thread.IsPlaceholderThread),
            roster);

        if (!string.Equals(previousAgentCardKey, normalizedAgentCardKey, StringComparison.OrdinalIgnoreCase)) {
            thread.AgentCardKey = normalizedAgentCardKey;
            SquadDashTrace.Write(
                "Threads",
                $"Normalized thread identity threadId={thread.ThreadId} previousCard={previousAgentCardKey ?? "(none)"} currentCard={normalizedAgentCardKey ?? "(none)"} title={thread.Title}");
        }

        PromoteRosterDisplayIdentity(thread, roster, normalizedAgentCardKey);
    }

    internal void NormalizeInactiveThreadState(TranscriptThreadState thread) {
        if (thread.IsPlaceholderThread || _isThreadActiveForDisplay(thread) || IsTerminalBackgroundStatus(thread.StatusText))
            return;

        if (!string.IsNullOrWhiteSpace(thread.StatusText))
            thread.StatusText = string.Empty;

        _syncThreadChip(thread);
    }

    // ── Lifecycle ────────────────────────────────────────────────────────────

    internal void UpdateAgentThreadLifecycle(
        TranscriptThreadState thread,
        SquadSdkEvent evt,
        string statusText,
        string detailText) {
        if (!string.IsNullOrWhiteSpace(evt.AgentId))
            thread.AgentId = evt.AgentId;
        if (!string.IsNullOrWhiteSpace(evt.ParentToolCallId ?? evt.ToolCallId))
            thread.ToolCallId = evt.ParentToolCallId ?? evt.ToolCallId;
        if (!string.IsNullOrWhiteSpace(evt.AgentName))
            thread.AgentName = evt.AgentName;
        if (!string.IsNullOrWhiteSpace(evt.AgentDisplayName))
            thread.AgentDisplayName = evt.AgentDisplayName;
        if (!string.IsNullOrWhiteSpace(evt.AgentDescription))
            thread.AgentDescription = evt.AgentDescription;
        if (!string.IsNullOrWhiteSpace(evt.WorkingDirectory))
            thread.WorkingDirectory = evt.WorkingDirectory.Trim();
        if (!string.IsNullOrWhiteSpace(evt.ProviderSessionId))
            thread.ProviderSessionId = evt.ProviderSessionId.Trim();
        TryApplyOriginMetadataFromParentToolCall(thread, evt.ParentToolCallId);

        if (!string.IsNullOrWhiteSpace(thread.ToolCallId) &&
            _agentLaunchesByToolCallId.TryGetValue(thread.ToolCallId.Trim(), out var launchInfo)) {
            ApplyBackgroundLaunchInfo(thread, launchInfo);
        }

        thread.Title = ResolveThreadDisplayName(thread.AgentDisplayName, thread.AgentName, thread.AgentId);
        thread.StatusText = statusText;
        thread.DetailText = BuildFailureDetailText(thread, evt, statusText, detailText);
        thread.WasObservedAsBackgroundTask = true;
        thread.IsCurrentBackgroundRun = !IsTerminalBackgroundStatus(statusText);
        if (DateTimeOffset.TryParse(evt.StartedAt, out var startedAt))
            thread.StartedAt = startedAt;
        if (DateTimeOffset.TryParse(evt.FinishedAt, out var finishedAt))
            thread.CompletedAt = finishedAt;
        else if (string.Equals(statusText, "Completed", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(statusText, "Failed", StringComparison.OrdinalIgnoreCase)) {
            thread.CompletedAt = DateTimeOffset.Now;
        }

        SquadDashTrace.Write(
            "Agents",
            $"AgentThread.Lifecycle status={thread.StatusText} thread={thread.ThreadId} agentId={thread.AgentId ?? "(none)"} agentName={thread.AgentName ?? "(none)"} display={thread.AgentDisplayName ?? "(none)"} toolCallId={thread.ToolCallId ?? "(none)"} completed={thread.CompletedAt is not null} responseChars={thread.LatestResponse?.Length ?? 0}");
    }

    internal void EnsureAgentThreadTurnStarted(TranscriptThreadState thread) {
        if (thread.CurrentTurn is not null)
            return;

        var prompt = thread.Prompt;
        if (string.IsNullOrWhiteSpace(prompt))
            prompt = "Background task";

        _beginTranscriptTurn(thread, prompt);
    }

    internal void FinalizeAgentThread(TranscriptThreadState thread, string? rawResponse = null) {
        CompleteOutstandingAgentTools(thread);
        _finalizeCurrentTurnResponse(thread);
        _collapseCurrentTurnThinking(thread);
        thread.ResponseStreamed = false;
        thread.CompletedAt ??= DateTimeOffset.Now;
        if (IsTerminalBackgroundStatus(thread.StatusText))
            thread.IsCurrentBackgroundRun = false;
        if (IsTerminalBackgroundStatus(thread.StatusText)) {
            thread.IsSteeringTurnActive = false;
            thread.SteeringTurnId = null;
            _notifyThreadEnded?.Invoke(thread);
        }
        _syncThreadChip(thread);
        ParseAndApplyApprovalGroups(thread, rawResponse);
    }

    private void ParseAndApplyApprovalGroups(TranscriptThreadState thread, string? rawResponse = null) {
        if (OnAgentApprovalGroup is null) return;
        // Prefer the raw (unsanitized) response so APPROVAL_GROUP_JSON blocks that are
        // stripped by SanitizeResponseText can still be found here.
        var response = rawResponse ?? thread.LatestResponse;
        if (string.IsNullOrWhiteSpace(response)) return;

        foreach (var assignment in ApprovalGroupParser.Parse(response))
            OnAgentApprovalGroup(assignment.Sha, assignment.Group);
    }

    internal void CompleteOutstandingAgentTools(TranscriptThreadState thread) {
        if (thread.CurrentTurn is null)
            return;

        var success = thread.StatusText.Trim() switch {
            "Completed" => true,
            "Failed" => false,
            "Cancelled" => false,
            "Interrupted" => false,
            _ => (bool?)null
        };
        if (!success.HasValue)
            return;

        var finishedAt = thread.CompletedAt ?? DateTimeOffset.Now;
        foreach (var entry in thread.CurrentTurn.ToolEntries.Where(entry => !entry.IsCompleted)) {
            entry.IsCompleted = true;
            entry.Success = success.Value;
            entry.FinishedAt ??= finishedAt;
            entry.DetailContent = ToolTranscriptFormatter.BuildDetailContent(new ToolTranscriptDetail(
                entry.Descriptor,
                entry.ArgsJson,
                entry.OutputText,
                entry.StartedAt,
                entry.FinishedAt,
                entry.ProgressText,
                entry.IsCompleted,
                entry.Success));
            _renderToolEntry(entry);
        }

        _updateToolSpinnerState();
        if (thread.Kind == TranscriptThreadKind.Coordinator)
            _syncActiveToolName();
    }

    internal void SyncBackgroundAgentThreads(IReadOnlyList<SquadBackgroundAgentInfo> agents) {
        foreach (var agent in agents) {
            if (SilentBackgroundAgentPolicy.ShouldSuppressThread(agent.AgentId, agent.AgentName, agent.AgentDisplayName))
                continue;

            var thread = GetOrCreateAgentThread(
                agent.ToolCallId,
                agent.AgentId,
                agent.AgentName,
                agent.AgentDisplayName,
                agent.Description,
                agent.Status,
                agent.Prompt,
                agent.StartedAt);

            thread.WasObservedAsBackgroundTask = true;
            if (!string.IsNullOrWhiteSpace(agent.AgentId))
                thread.BackgroundTaskId = agent.AgentId.Trim();
            thread.AgentType = agent.AgentType ?? thread.AgentType;
            thread.Prompt ??= agent.Prompt;
            thread.LatestIntent = agent.LatestIntent ?? thread.LatestIntent;
            thread.RecentActivity = agent.RecentActivity ?? thread.RecentActivity;
            thread.ErrorText = agent.Error ?? thread.ErrorText;
            if (!string.IsNullOrWhiteSpace(agent.WorkingDirectory))
                thread.WorkingDirectory = agent.WorkingDirectory.Trim();
            thread.StatusText = HumanizeThreadStatus(agent.Status);
            thread.DetailText = BuildBackgroundAgentDetail(agent, thread);
            thread.IsCurrentBackgroundRun = !IsTerminalBackgroundStatus(thread.StatusText);

            if (thread.IsSelected)
                _updateTranscriptThreadBadge();

            if (DateTimeOffset.TryParse(agent.CompletedAt, out var completedAt))
                thread.CompletedAt = completedAt;
            if (DateTimeOffset.TryParse(agent.StartedAt, out var startedAt))
                thread.StartedAt = startedAt;

            if (!string.IsNullOrWhiteSpace(agent.LatestResponse)) {
                EnsureAgentThreadTurnStarted(thread);
                var currentResponse = GetSanitizedTurnResponseText(thread.CurrentTurn);
                if (string.IsNullOrWhiteSpace(currentResponse)) {
                    _appendText(thread, agent.LatestResponse!);
                    _finalizeCurrentTurnResponse(thread);
                    thread.ResponseStreamed = false;
                }
                else if (thread.CurrentTurn?.ResponseTextBuilder is { } builder) {
                    var merged = TranscriptTextUtilities.MergeStreamingAndFinalResponse(
                        builder.ToString(),
                        agent.LatestResponse,
                        out var tailToAppend);
                    if (!string.IsNullOrEmpty(tailToAppend)) {
                        _appendText(thread, tailToAppend);
                    }
                    else if (!string.Equals(merged, builder.ToString(), StringComparison.Ordinal)) {
                        builder.Clear();
                        builder.Append(merged);
                    }
                }

                thread.LatestResponse = SanitizeResponseTextOrNull(agent.LatestResponse);
            }

            if (string.Equals(agent.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(agent.Status, "failed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(agent.Status, "cancelled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(agent.Status, "killed", StringComparison.OrdinalIgnoreCase)) {
                // Pass the raw response before sanitization so ParseAndApplyApprovalGroups can
                // find APPROVAL_GROUP_JSON blocks that SanitizeResponseText would strip.
                FinalizeAgentThread(thread, rawResponse: agent.LatestResponse);
                _observeBackgroundAgentActivity(thread, "background_snapshot");
            }

            _syncThreadChip(thread);
        }
    }

    // ── Launch info ──────────────────────────────────────────────────────────

    internal BackgroundAgentLaunchInfo? CaptureBackgroundAgentLaunchInfo(
        SquadSdkEvent evt,
        PlanExecutionAttemptState? activeAttempt = null,
        bool launchedByCoordinator = false,
        string? launchingOwnerToolCallId = null) {
        var isTemporaryTask =
            string.Equals(evt.ToolName, "task", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(evt.ToolName, "delegate_temporary_agent", StringComparison.OrdinalIgnoreCase);
        var isNamedRosterTask = string.Equals(evt.ToolName, "delegate_roster_agent", StringComparison.OrdinalIgnoreCase);
        if ((!isTemporaryTask && !isNamedRosterTask) ||
            string.IsNullOrWhiteSpace(evt.ToolCallId)) {
            return null;
        }

        string? trustedNamedAgentHandle = null;
        if (isNamedRosterTask &&
            evt.Args.ValueKind == JsonValueKind.Object &&
            evt.Args.TryGetProperty("agent_handle", out var handleProperty) &&
            handleProperty.ValueKind == JsonValueKind.String) {
            trustedNamedAgentHandle = handleProperty.GetString();
        }

        var launchInfo = BackgroundAgentLaunchInfoResolver.TryResolve(
            evt.ToolCallId,
            evt.Args,
            _getKnownTeamAgentDescriptors(),
            activeAttempt,
            launchedByCoordinator,
            launchingOwnerToolCallId,
            TryParseTimestamp(evt.StartedAt),
            trustedNamedAgentHandle);
        if (launchInfo is null)
            return null;

        _agentLaunchesByToolCallId[launchInfo.ToolCallId] = launchInfo;
        SquadDashTrace.Write(
            "Agents",
            $"TaskLaunch.Captured requested={launchInfo.TaskName ?? "(none)"} toolCallId={launchInfo.ToolCallId} mode={launchInfo.Mode ?? "(none)"} display={launchInfo.DisplayName ?? "(none)"} agentType={launchInfo.AgentType ?? "(none)"} assignedAgent={launchInfo.AssignedAgentHandle ?? "(none)"} verified={launchInfo.IsVerifiedRosterAssignment}");

        if (_agentThreadsByToolCallId.TryGetValue(launchInfo.ToolCallId, out var existingThread)) {
            ApplyBackgroundLaunchInfo(existingThread, launchInfo);
            _syncAgentCardsWithThreads();
        }
        return launchInfo;
    }

    private static DateTimeOffset? TryParseTimestamp(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;

    private static string BuildFailureDetailText(TranscriptThreadState thread, SquadSdkEvent evt, string statusText, string? detailText) {
        var providerError = FirstNonEmpty(evt.Reason, evt.Message, evt.OutputText, evt.PartialOutput, evt.Text, evt.Description, detailText, thread.ErrorText);
        var retryParts = new List<string>();

        if (evt.RetryCount is { } retryCount && retryCount > 0)
            retryParts.Add(retryCount == 1 ? "1 retry" : $"{retryCount} retries");
        if (evt.TotalRetryDelayMs is { } totalRetryDelayMs && totalRetryDelayMs > 0)
            retryParts.Add($"{totalRetryDelayMs}ms total retry delay");
        if (evt.RetryDelayMs is { } retryDelayMs && retryDelayMs > 0)
            retryParts.Add($"{retryDelayMs}ms until next retry");
        if (evt.SessionResumeDurationMs is { } resumeDelay && resumeDelay > 0)
            retryParts.Add($"{resumeDelay}ms resume delay");
        if (evt.TimeToFirstResponseMs is { } responseMs && responseMs > 0)
            retryParts.Add($"{responseMs}ms to first response");

        var statusBits = new List<string>();
        if (!string.IsNullOrWhiteSpace(evt.SessionReuseKind))
            statusBits.Add(evt.SessionReuseKind.Trim());
        if (!string.IsNullOrWhiteSpace(evt.SessionResumeFailureMessage))
            statusBits.Add(RedactSecrets(evt.SessionResumeFailureMessage));
        if (evt.SessionAgeMs is { } ageMs && ageMs > 0)
            statusBits.Add($"session age {ageMs}ms");
        if (!string.IsNullOrWhiteSpace(evt.RequestId))
            statusBits.Add($"request {RedactSecrets(evt.RequestId)}");

        var normalizedStatus = statusText.Trim();
        var failureKind = normalizedStatus.Equals("cancelled", StringComparison.OrdinalIgnoreCase) ? "Cancelled" :
            normalizedStatus.Equals("interrupted", StringComparison.OrdinalIgnoreCase) ? "Interrupted" :
            normalizedStatus.Equals("timeout", StringComparison.OrdinalIgnoreCase) || normalizedStatus.Contains("timeout", StringComparison.OrdinalIgnoreCase) ? "Timed out" :
            normalizedStatus.Contains("thrott", StringComparison.OrdinalIgnoreCase) || normalizedStatus.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ? "Throttled" :
            normalizedStatus.Equals("failed", StringComparison.OrdinalIgnoreCase) ? "Failed" :
            "Failed";

        var segments = new List<string> { failureKind };
        if (!string.IsNullOrWhiteSpace(providerError))
            segments.Add(RedactSecrets(providerError.Trim()));
        if (retryParts.Count > 0)
            segments.Add(string.Join(", ", retryParts));
        if (statusBits.Count > 0)
            segments.Add(string.Join(", ", statusBits));

        return string.Join(" — ", segments.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static string? FirstNonEmpty(params string?[] values) {
        foreach (var value in values) {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }

    private static string RedactSecrets(string value) {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        return System.Text.RegularExpressions.Regex.Replace(value,
            @"(?i)(api[_-]?key|token|secret|password|bearer)\s*[:=]\s*\S+",
            m => m.Groups[1].Value + ": [REDACTED]");
    }

    internal void ApplyBackgroundLaunchInfo(TranscriptThreadState thread, BackgroundAgentLaunchInfo launchInfo) {
        if (!string.IsNullOrWhiteSpace(launchInfo.AssignedTaskId))
            thread.AssignedPlanTaskId = launchInfo.AssignedTaskId.Trim();
        thread.RosterIdentityVerified = launchInfo.IsVerifiedRosterAssignment;
        if (!launchInfo.IsVerifiedRosterAssignment)
            thread.AgentCardKey = null;
        if (!string.IsNullOrWhiteSpace(launchInfo.TaskName)) {
            var previousBackgroundTaskId = thread.BackgroundTaskId;
            thread.BackgroundTaskId = launchInfo.TaskName.Trim();
            if (!string.Equals(previousBackgroundTaskId, thread.BackgroundTaskId, StringComparison.OrdinalIgnoreCase)) {
                SquadDashTrace.Write(
                    "Agents",
                    $"TaskLaunch.Mapped requested={launchInfo.TaskName ?? "(none)"} assigned={thread.AgentId ?? "(none)"} thread={thread.ThreadId} toolCallId={launchInfo.ToolCallId} backgroundTaskId={thread.BackgroundTaskId} mode={launchInfo.Mode ?? "(none)"} previous={previousBackgroundTaskId ?? "(none)"}");
            }

            if (string.IsNullOrWhiteSpace(thread.AgentId) ||
                AgentThreadIdentityPolicy.IsGenericLooseIdentity(thread.AgentId) ||
                IsTransientToolCallIdentity(thread.AgentId, thread.ToolCallId)) {
                thread.AgentId = launchInfo.TaskName;
            }

            if (string.IsNullOrWhiteSpace(thread.AgentName) ||
                AgentThreadIdentityPolicy.IsGenericLooseIdentity(thread.AgentName)) {
                thread.AgentName = launchInfo.TaskName;
            }
        }

        if (!string.IsNullOrWhiteSpace(launchInfo.DisplayName))
            thread.AgentDisplayName = launchInfo.DisplayName;
        if (!string.IsNullOrWhiteSpace(launchInfo.AccentKey))
            thread.AgentCardKey = launchInfo.AccentKey;
        if (!string.IsNullOrWhiteSpace(launchInfo.Description) && string.IsNullOrWhiteSpace(thread.AgentDescription))
            thread.AgentDescription = launchInfo.Description;
        if (!string.IsNullOrWhiteSpace(launchInfo.AgentType) && string.IsNullOrWhiteSpace(thread.AgentType))
            thread.AgentType = launchInfo.AgentType;
        if (!string.IsNullOrWhiteSpace(launchInfo.Prompt) && string.IsNullOrWhiteSpace(thread.Prompt))
            thread.Prompt = launchInfo.Prompt;

        thread.Title = ResolveThreadDisplayName(thread.AgentDisplayName, thread.AgentName, thread.AgentId);

        if (launchInfo.IsVerifiedRosterAssignment)
            NormalizeThreadAgentIdentity(thread);
        else
            thread.AgentCardKey = null;
        AliasThreadKeys(thread, thread.ToolCallId, thread.AgentId, thread.AgentName, thread.AgentDisplayName);
        _syncTaskToolTranscriptLink(thread);
    }

    private static bool IsTransientToolCallIdentity(string? agentId, string? toolCallId) {
        if (string.IsNullOrWhiteSpace(agentId))
            return false;

        var normalizedAgentId = agentId.Trim();
        return normalizedAgentId.StartsWith("toolu_", StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrWhiteSpace(toolCallId) &&
                string.Equals(normalizedAgentId, toolCallId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    internal void ApplyOriginMetadata(
        TranscriptThreadState thread,
        TranscriptThreadState originThread,
        string? parentToolCallId) {
        thread.OriginThread = originThread;
        var originDisplayName = ResolveThreadDisplayName(
            originThread.AgentDisplayName,
            originThread.AgentName,
            originThread.AgentId);
        if (!string.IsNullOrWhiteSpace(originDisplayName))
            thread.OriginAgentDisplayName = originDisplayName;
        if (!string.IsNullOrWhiteSpace(parentToolCallId))
            thread.OriginParentToolCallId = parentToolCallId.Trim();
        if (!string.IsNullOrWhiteSpace(originThread.AssignedPlanTaskId))
            thread.AssignedPlanTaskId = originThread.AssignedPlanTaskId;
        if (!string.IsNullOrWhiteSpace(originThread.PlanId))
            thread.PlanId = originThread.PlanId;
        if (!string.IsNullOrWhiteSpace(originThread.PlanWorkItemKind))
            thread.PlanWorkItemKind = originThread.PlanWorkItemKind;
        if (!string.IsNullOrWhiteSpace(originThread.PlanWorkItemId))
            thread.PlanWorkItemId = originThread.PlanWorkItemId;
    }

    internal void TryApplyOriginMetadataFromParentToolCall(
        TranscriptThreadState thread,
        string? parentToolCallId) {
        if (string.IsNullOrWhiteSpace(parentToolCallId))
            return;

        var normalizedParentToolCallId = parentToolCallId.Trim();
        if (!_toolEntries.TryGetValue(normalizedParentToolCallId, out var parentToolEntry))
            return;

        ApplyOriginMetadata(thread, parentToolEntry.Turn.OwnerThread, normalizedParentToolCallId);
    }

    // ── Restore from persistence ─────────────────────────────────────────────

    // Returns the list of (thread, turns) pairs that need rendering, in start-time order.
    // Callers are responsible for rendering them sequentially to avoid O(n²) dispatcher
    // queue stacking: when all renders fire concurrently each one waits for all previous
    // renders to complete, so the k-th thread waits O(k) × render_time.
    internal IReadOnlyList<(TranscriptThreadState Thread, IReadOnlyList<TranscriptTurnRecord> Turns)>
        RestorePersistedAgentThreads(IReadOnlyList<TranscriptThreadRecord> threads) {
        var pendingRenders = new List<(TranscriptThreadState, IReadOnlyList<TranscriptTurnRecord>)>();
        foreach (var record in threads.OrderBy(thread => thread.StartedAt)) {
            if (_agentThreadsByKey.ContainsKey(record.ThreadId))
                continue;

            var thread = CreateRestoredThread(record);
            NormalizeThreadAgentIdentity(thread);
            NormalizeInactiveThreadState(thread);
            _agentThreadsByKey[record.ThreadId] = thread;
            _agentThreadOrder.Add(thread);

            if (!string.IsNullOrWhiteSpace(record.ToolCallId))
                _agentThreadsByToolCallId[record.ToolCallId] = thread;

            _syncTaskToolTranscriptLink(thread);

            // Collect for sequential rendering by caller — do NOT fire here.
            if (record.Turns.Count > 0)
                pendingRenders.Add((thread, record.Turns));
        }
        return pendingRenders;
    }

    // Materialization is shared by execution restore and detached workstream browsing.
    // It must not register threads or invoke callbacks on the live execution registry.
    internal static TranscriptThreadState CreateRestoredThread(TranscriptThreadRecord record) {
        var thread = new TranscriptThreadState(
            record.ThreadId,
            TranscriptThreadKind.Agent,
            record.Title,
            record.StartedAt) {
            AgentId = record.AgentId,
            ToolCallId = record.ToolCallId,
            AgentName = record.AgentName,
            AgentDisplayName = record.AgentDisplayName,
            AgentDescription = record.AgentDescription,
            AgentType = record.AgentType,
            AgentCardKey = record.AgentCardKey,
            OriginAgentDisplayName = record.OriginAgentDisplayName,
            OriginParentToolCallId = record.OriginParentToolCallId,
            AssignedPlanTaskId = record.AssignedPlanTaskId,
            PlanId = record.PlanId,
            PlanWorkItemKind = record.PlanWorkItemKind,
            PlanWorkItemId = record.PlanWorkItemId,
            RosterIdentityVerified = record.RosterIdentityVerified,
            Prompt = record.Prompt,
            LatestResponse = SanitizeResponseTextOrNull(record.LatestResponse),
            LastCoordinatorAnnouncedResponse = SanitizeResponseTextOrNull(record.LastCoordinatorAnnouncedResponse),
            LatestIntent = record.LatestIntent,
            RecentActivity = record.RecentActivity.ToArray(),
            ErrorText = record.ErrorText,
            StatusText = record.StatusText,
            DetailText = record.DetailText,
            CompletedAt = record.CompletedAt,
            CompletionFooterProfileAlias = record.CompletionFooterProfileAlias,
            SuppressCoordinatorPromotion = record.SuppressCoordinatorPromotion == true,
            InternalPlanProtocolSourceTag = record.InternalPlanProtocolSourceTag,
            IsCurrentBackgroundRun = false,
            WasObservedAsBackgroundTask = record.WasObservedAsBackgroundTask == true ||
                                           IsPersistedBackgroundThread(record)
        };

        thread.SavedTurns.AddRange(record.Turns);
        RecoverInterruptedRestoredThread(thread);
        if (IsTerminalBackgroundStatus(thread.StatusText)) {
            thread.LastObservedActivityAt = thread.CompletedAt ?? record.CompletedAt ?? record.StartedAt;
        }
        else {
            thread.LastObservedActivityAt = record.CompletedAt ?? record.StartedAt;
            thread.StatusText = string.Empty;
        }

        return thread;
    }

    private static bool IsPersistedBackgroundThread(TranscriptThreadRecord record) =>
        !string.IsNullOrWhiteSpace(record.ToolCallId) ||
        !string.IsNullOrWhiteSpace(record.AgentId) ||
        !string.IsNullOrWhiteSpace(record.AgentName) ||
        !string.IsNullOrWhiteSpace(record.AgentDisplayName) ||
        !string.IsNullOrWhiteSpace(record.Prompt) ||
        record.Turns.Count > 0;

    private static void RecoverInterruptedRestoredThread(TranscriptThreadState thread) {
        if (thread.CompletedAt is not null || IsTerminalBackgroundStatus(thread.StatusText))
            return;

        var latestCompletedTurnAt = GetLatestSavedTurnCompletedAt(thread.SavedTurns);
        if (latestCompletedTurnAt is null)
            return;

        thread.StatusText = "Interrupted";
        thread.CompletedAt = latestCompletedTurnAt.Value;
        thread.IsCurrentBackgroundRun = false;
        if (string.IsNullOrWhiteSpace(thread.DetailText))
            thread.DetailText = "Interrupted by restart before SquadDash received the agent completion event.";

        SquadDashTrace.Write(
            "Threads",
            $"Recovered interrupted restored agent thread={thread.ThreadId} completedAt={thread.CompletedAt:O} title={thread.Title ?? "(unknown)"}");
    }

    private static DateTimeOffset? GetLatestSavedTurnCompletedAt(IEnumerable<TranscriptTurnRecord> turns) {
        DateTimeOffset? latest = null;
        foreach (var turn in turns) {
            if (turn.CompletedAt is not { } completedAt)
                continue;

            if (latest is null || completedAt > latest.Value)
                latest = completedAt;
        }

        return latest;
    }

    // ── Static helpers (used here and by BackgroundTaskPresenter) ────────────

    internal static string HumanizeAgentName(string agentName) =>
        AgentNameHumanizer.Humanize(agentName);

    internal static string ResolveThreadDisplayName(
        string? agentDisplayName,
        string? agentName,
        string? agentId) {
        if (!string.IsNullOrWhiteSpace(agentDisplayName))
            return agentDisplayName.Trim();

        if (!string.IsNullOrWhiteSpace(agentName))
            return HumanizeAgentName(agentName);

        if (!string.IsNullOrWhiteSpace(agentId))
            return HumanizeAgentName(agentId);

        return "Background Agent";
    }

    internal static string ResolveSecondaryTranscriptDisplayName(
        TranscriptThreadState thread,
        string fallbackDisplayName) {
        if (!HasRosterBackedIdentity(thread) &&
            IsGeneralPurposeAgent(thread) &&
            TryExtractFirstName(thread.OriginAgentDisplayName) is { Length: > 0 } firstName) {
            return $"{firstName}'s GPA";
        }

        return fallbackDisplayName;
    }

    private static bool IsGeneralPurposeAgent(TranscriptThreadState thread) {
        return MatchesGeneralPurpose(thread.AgentDisplayName) ||
               MatchesGeneralPurpose(thread.AgentName) ||
               MatchesGeneralPurpose(thread.Title);
    }

    private static bool MatchesGeneralPurpose(string? value) {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        return string.Equals(trimmed, "General Purpose Agent", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "general-purpose", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "general purpose", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "GPA", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryExtractFirstName(string? displayName) {
        if (string.IsNullOrWhiteSpace(displayName))
            return null;

        var trimmed = displayName.Trim();
        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? null : parts[0];
    }

    internal static string HumanizeThreadStatus(string? status) {
        if (string.IsNullOrWhiteSpace(status))
            return string.Empty;

        return status.Trim().ToLowerInvariant() switch {
            "running" => "Running",
            "idle" => "Waiting",
            "completed" => "Completed",
            "failed" => "Failed",
            "cancelled" => "Cancelled",
            "killed" => "Cancelled",
            "interrupted" => "Interrupted",
            _ => HumanizeAgentName(status)
        };
    }

    internal static bool IsTerminalBackgroundStatus(string? statusText) {
        if (string.IsNullOrWhiteSpace(statusText))
            return false;

        return statusText.Trim() switch {
            "Completed" => true,
            "Failed" => true,
            "Cancelled" => true,
            "Interrupted" => true,
            "Lost" => true,
            _ => false
        };
    }

    internal static DateTimeOffset GetThreadLastActivityAt(TranscriptThreadState thread) {
        if (thread.LastObservedActivityAt is { } lastObservedActivityAt)
            return lastObservedActivityAt;

        if (thread.CompletedAt is { } completedAt)
            return completedAt;

        return thread.StartedAt;
    }

    internal static bool HasPersistableThreadContent(TranscriptThreadState thread) {
        if (thread.IsPlaceholderThread)
            return false;

        return thread.SavedTurns.Count > 0 ||
               thread.CurrentTurn is not null ||
               !string.IsNullOrWhiteSpace(thread.Prompt) ||
               !string.IsNullOrWhiteSpace(thread.DetailText) ||
               !string.IsNullOrWhiteSpace(thread.LatestResponse) ||
               !string.IsNullOrWhiteSpace(thread.AgentDescription);
    }

    internal static bool HasMeaningfulThreadTranscript(TranscriptThreadState thread) {
        if (thread.IsPlaceholderThread)
            return false;

        return thread.SavedTurns.Count > 0 ||
               thread.CurrentTurn is not null ||
               !string.IsNullOrWhiteSpace(thread.LatestResponse) ||
               !string.IsNullOrWhiteSpace(thread.Prompt) ||
               !string.IsNullOrWhiteSpace(thread.DetailText) ||
               !string.IsNullOrWhiteSpace(thread.AgentDescription);
    }

    internal static bool HasRosterBackedIdentity(TranscriptThreadState thread) =>
        AgentThreadIdentityPolicy.HasRosterBackedIdentity(thread.AgentCardKey);

    internal static BackgroundTaskThreadSnapshot CreateBackgroundTaskThreadSnapshot(TranscriptThreadState thread) {
        return new BackgroundTaskThreadSnapshot(
            thread.ThreadId,
            thread.Title,
            thread.ToolCallId,
            thread.AgentId,
            thread.AgentCardKey,
            thread.StatusText,
            thread.WasObservedAsBackgroundTask,
            thread.IsPlaceholderThread,
            thread.StartedAt,
            thread.LastObservedActivityAt,
            thread.CompletedAt);
    }

    internal static string BuildBackgroundAgentDetail(
        SquadBackgroundAgentInfo agent,
        TranscriptThreadState thread) {
        if (!string.IsNullOrWhiteSpace(agent.Error))
            return agent.Error.Trim();

        if (agent.RecentActivity is { Length: > 0 })
            return agent.RecentActivity[^1];

        if (!string.IsNullOrWhiteSpace(agent.LatestIntent))
            return agent.LatestIntent.Trim();

        if (!string.IsNullOrWhiteSpace(agent.LatestResponse))
            return BuildThreadPreview(agent.LatestResponse);

        if (!string.IsNullOrWhiteSpace(thread.DetailText))
            return thread.DetailText;

        return agent.Description?.Trim() ?? string.Empty;
    }

    internal static string BuildThreadCompletionDetail(TranscriptThreadState thread, SquadSdkEvent evt) {
        var response = GetSanitizedTurnResponseText(thread.CurrentTurn);
        if (!string.IsNullOrWhiteSpace(response))
            return BuildThreadPreview(response);

        if (evt.TotalToolCalls is { } toolCalls && evt.DurationMs is { } durationMs)
            return $"{toolCalls} tools in {TimeSpan.FromMilliseconds(durationMs):m\\:ss}";

        if (!string.IsNullOrWhiteSpace(thread.AgentDescription))
            return thread.AgentDescription!;

        return "Background work completed.";
    }

    // ── Private static helpers ───────────────────────────────────────────────

    private static DateTimeOffset ParseTimestamp(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.Now;

    private static void PromoteRosterDisplayIdentity(
        TranscriptThreadState thread,
        IReadOnlyList<TeamAgentDescriptor> roster,
        string? normalizedAgentCardKey) {
        if (string.IsNullOrWhiteSpace(normalizedAgentCardKey))
            return;

        var rosterCard = roster.FirstOrDefault(card =>
            string.Equals(card.AccentKey, normalizedAgentCardKey.Trim(), StringComparison.OrdinalIgnoreCase));
        if (rosterCard is null)
            return;

        if (string.IsNullOrWhiteSpace(thread.AgentDisplayName) ||
            AgentThreadIdentityPolicy.IsGenericLooseIdentity(thread.AgentDisplayName)) {
            thread.AgentDisplayName = rosterCard.DisplayName;
        }

        if (string.IsNullOrWhiteSpace(thread.AgentName) ||
            AgentThreadIdentityPolicy.IsGenericLooseIdentity(thread.AgentName)) {
            thread.AgentName = rosterCard.AccentKey;
        }
    }

    private static string GetSanitizedTurnResponseText(TranscriptTurnView? turn) =>
        ToolTranscriptFormatter.StripSystemNotifications(
            turn?.ResponseTextBuilder.ToString()).TrimEnd();

    private static string? SanitizeResponseTextOrNull(string? text) {
        var sanitized = ToolTranscriptFormatter.StripSystemNotifications(text).TrimEnd();
        return string.IsNullOrWhiteSpace(sanitized) ? null : sanitized;
    }

    private static string BuildThreadPreview(string text) {
        // Collapse whitespace
        var sanitized = ToolTranscriptFormatter.StripSystemNotifications(text).TrimEnd();
        // Remove quick-reply suffix
        if (QuickReplyOptionParser.TryExtract(sanitized, out var body, out _))
            sanitized = body;
        var collapsed = string.IsNullOrWhiteSpace(sanitized)
            ? string.Empty
            : string.Join(" ", sanitized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= 120)
            return collapsed;
        return collapsed[..117] + "...";
    }
}

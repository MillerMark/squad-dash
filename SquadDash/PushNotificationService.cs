using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SquadDash;

internal interface IPushNotificationProvider {
    Task<bool> SendAsync(string title, string message, string? tags = null);
}

internal sealed class NtfyNotificationProvider : IPushNotificationProvider {
    private static readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly string _topic;

    public NtfyNotificationProvider(string topic) {
        _topic = topic;
    }

    public async Task<bool> SendAsync(string title, string message, string? tags = null) {
        try {
            var url = $"https://ntfy.sh/{Uri.EscapeDataString(_topic)}";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("Title", title);
            if (!string.IsNullOrWhiteSpace(tags)) {
                request.Headers.Add("Tags", tags);
            }
            request.Content = new StringContent(message, Encoding.UTF8, "text/plain");

            var response = await _httpClient.SendAsync(request).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return true;
        }
        catch (Exception ex) when (ex is not UnauthorizedAccessException and not System.Security.SecurityException) {
            SquadDashTrace.Write("Notifications", $"Failed to send ntfy notification: {ex.Message}");
            return false;
        }
    }
}

internal sealed class RateLimiterDecision {
    public bool ShouldSend { get; init; }
    public bool IsDigest { get; init; }
    public string? DigestMessage { get; init; }
}

internal sealed class RateLimiterState {
    public DateTimeOffset LastSent { get; set; }
    public int CountInWindow { get; set; }
}

internal sealed class NotificationRateLimiter {
    private readonly ConcurrentDictionary<string, RateLimiterState> _eventTypeTimestamps = new();
    private readonly ConcurrentDictionary<long, int> _minuteWindows = new();
    private readonly object _escalationLock = new();
    private TimeSpan _currentDigestInterval = TimeSpan.FromMinutes(1);
    private DateTimeOffset _lastDigestSent = DateTimeOffset.MinValue;
    private int _pendingDigestCount = 0;
    private DateTimeOffset _lastEscalationCheck = DateTimeOffset.MinValue;

    public RateLimiterDecision ShouldSend(string eventType) {
        var now = DateTimeOffset.UtcNow;

        // Track per-minute rate
        var currentMinute = now.Ticks / TimeSpan.TicksPerMinute;
        _minuteWindows.AddOrUpdate(currentMinute, 1, (_, count) => count + 1);

        // Clean old minute windows
        foreach (var key in _minuteWindows.Keys.ToArray()) {
            if (key < currentMinute - 2) {
                _minuteWindows.TryRemove(key, out _);
            }
        }

        // Calculate events per minute
        var eventsInLastMinute = _minuteWindows.TryGetValue(currentMinute, out var count) ? count : 0;
        if (currentMinute > 0 && _minuteWindows.TryGetValue(currentMinute - 1, out var prevCount)) {
            eventsInLastMinute += prevCount;
        }

        lock (_escalationLock) {
            // Check escalation thresholds
            if (eventsInLastMinute > 3 && (now - _lastEscalationCheck).TotalMinutes >= 1) {
                _lastEscalationCheck = now;

                // Escalate digest interval if still exceeding rate
                if (_currentDigestInterval == TimeSpan.FromMinutes(1) && eventsInLastMinute > 5) {
                    _currentDigestInterval = TimeSpan.FromMinutes(10);
                    SquadDashTrace.Write("Notifications", "Escalating digest interval to 10 minutes");
                }
                else if (_currentDigestInterval == TimeSpan.FromMinutes(10) && eventsInLastMinute > 5) {
                    _currentDigestInterval = TimeSpan.FromHours(1);
                    SquadDashTrace.Write("Notifications", "Escalating digest interval to 1 hour");
                }
                else if (_currentDigestInterval == TimeSpan.FromHours(1) && eventsInLastMinute > 5) {
                    _currentDigestInterval = TimeSpan.FromHours(24);
                    SquadDashTrace.Write("Notifications", "Escalating digest interval to 24 hours");
                }
            }
            else if (eventsInLastMinute <= 2 && (now - _lastEscalationCheck).TotalMinutes >= 1) {
                // Reset escalation if traffic drops
                if (_currentDigestInterval != TimeSpan.FromMinutes(1)) {
                    _currentDigestInterval = TimeSpan.FromMinutes(1);
                    _lastEscalationCheck = now;
                    SquadDashTrace.Write("Notifications", "Resetting digest interval to 1 minute");
                }
            }

            // Handle digest mode
            if (eventsInLastMinute > 3) {
                _pendingDigestCount++;

                if ((now - _lastDigestSent) >= _currentDigestInterval) {
                    _lastDigestSent = now;
                    var digestMsg = $"{_pendingDigestCount} events in the last {FormatInterval(_currentDigestInterval)}";
                    _pendingDigestCount = 0;
                    return new RateLimiterDecision {
                        ShouldSend = true,
                        IsDigest = true,
                        DigestMessage = digestMsg
                    };
                }

                return new RateLimiterDecision { ShouldSend = false };
            }
        }

        // Normal mode: per-event-type throttling
        var state = _eventTypeTimestamps.GetOrAdd(eventType, _ => new RateLimiterState { LastSent = DateTimeOffset.MinValue });

        lock (state) {
            if ((now - state.LastSent).TotalSeconds < 10) {
                return new RateLimiterDecision { ShouldSend = false };
            }

            state.LastSent = now;
            state.CountInWindow++;
        }

        return new RateLimiterDecision { ShouldSend = true };
    }

    private static string FormatInterval(TimeSpan interval) {
        if (interval.TotalDays >= 1) return "day";
        if (interval.TotalHours >= 1) return "hour";
        if (interval.TotalMinutes >= 10) return "10 minutes";
        return "minute";
    }
}

internal sealed partial class PushNotificationService {
    private readonly ApplicationSettingsStore _settingsStore;
    private readonly NotificationRateLimiter _rateLimiter = new();
    private IPushNotificationProvider? _provider;

    // Git native format with commit message: "[branch sha] message"
    [GeneratedRegex(@"\[[\w/.-]+\s+([0-9a-f]{7,40})\]\s+(.+)", RegexOptions.IgnoreCase)]
    private static partial Regex GitNativeWithMessageRegex();

    // Git native format SHA-only fallback: "[anything sha7+]"
    [GeneratedRegex(@"\[\S+\s+([0-9a-f]{7,})\]", RegexOptions.IgnoreCase)]
    private static partial Regex GitNativeRegex();

    // Agent-reported formats like "Committed as `abc1234`" or "**Commit `abc1234`**"
    [GeneratedRegex(@"(?:commit(?:ted)?)\s*(?:as|:)?\s*[*]*\s*`([0-9a-f]{7,40})`", RegexOptions.IgnoreCase)]
    private static partial Regex AgentCommitRegex();

    // Plain "Committed: abc1234" without backticks (coordinator instruction format)
    [GeneratedRegex(@"\bCommitted:\s+([0-9a-f]{7,40})\b", RegexOptions.IgnoreCase)]
    private static partial Regex PlainCommittedRegex();

    // Feature-Group commit trailer: "Feature-Group: UI & UX"
    [GeneratedRegex(@"^Feature-Group:\s*(.+)$", RegexOptions.Multiline)]
    private static partial Regex FeatureGroupRegex();

    private static readonly IReadOnlyDictionary<string, bool> DefaultEventToggles = new Dictionary<string, bool> {
        ["assistant_turn_complete"] = true,
        ["loop_stopped"] = true,
        ["rc_connection_dropped"] = true,
        ["git_commit_pushed"] = false,
        ["loop_iteration_complete"] = false,
        ["rc_connection_established"] = false,
        ["quick_reply_needed"] = true,
        ["maintenance_completed"] = true,
        ["plan_gate_approval_required"] = true,
        ["plan_step_long_running"] = true,
    };

    public PushNotificationService(ApplicationSettingsStore settingsStore) {
        _settingsStore = settingsStore;
        ReloadProvider();
    }

    public void ReloadProvider() {
        try {
            var settings = _settingsStore.Load();

            // Check environment variable override
            var ntfyTopic = Environment.GetEnvironmentVariable("SQUADASH_NTFY_TOPIC");

            if (!string.IsNullOrWhiteSpace(ntfyTopic)) {
                _provider = new NtfyNotificationProvider(ntfyTopic);
                SquadDashTrace.Write("Notifications", $"Loaded ntfy provider from env var: {ntfyTopic}");
                return;
            }

            if (string.IsNullOrWhiteSpace(settings.NotificationProvider)) {
                _provider = null;
                return;
            }

            if (settings.NotificationProvider.Equals("ntfy", StringComparison.OrdinalIgnoreCase)) {
                if (settings.NotificationEndpoint?.TryGetValue("topic", out var topic) == true
                    && !string.IsNullOrWhiteSpace(topic)) {
                    _provider = new NtfyNotificationProvider(topic);
                    SquadDashTrace.Write("Notifications", $"Loaded ntfy provider: {topic}");
                }
                else {
                    _provider = null;
                    SquadDashTrace.Write("Notifications", "ntfy provider configured but no topic specified");
                }
            }
            else {
                _provider = null;
                SquadDashTrace.Write("Notifications", $"Unknown notification provider: {settings.NotificationProvider}");
            }
        }
        catch (Exception ex) when (ex is not UnauthorizedAccessException and not System.Security.SecurityException) {
            SquadDashTrace.Write("Notifications", $"Failed to reload provider: {ex.Message}");
            _provider = null;
        }
    }

    public async Task NotifyEventAsync(string eventName, string title, string message) {
        try {
            if (_provider == null) {
                return;
            }

            var settings = _settingsStore.Load();
            var eventToggles = settings.NotificationEventToggles ?? DefaultEventToggles;

            // Check if event is enabled (default to the DefaultEventToggles value, or false if not in defaults)
            var isEnabled = eventToggles.TryGetValue(eventName, out var enabled)
                ? enabled
                : (DefaultEventToggles.TryGetValue(eventName, out var defaultEnabled) && defaultEnabled);

            if (!isEnabled) {
                return;
            }

            var decision = _rateLimiter.ShouldSend(eventName);
            if (!decision.ShouldSend) {
                return;
            }

            var finalMessage = decision.IsDigest && decision.DigestMessage != null
                ? decision.DigestMessage
                : message;

            await _provider.SendAsync(title, finalMessage).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not UnauthorizedAccessException and not System.Security.SecurityException) {
            SquadDashTrace.Write("Notifications", $"NotifyEventAsync failed for {eventName}: {ex.Message}");
        }
    }

    internal static string? ExtractNotificationJson(string? responseText) {
        if (string.IsNullOrWhiteSpace(responseText)) {
            return null;
        }

        try {
            // First check the new unified format: {"squadash": {"notification": "...", ...}}
            var squadashPayload = ExtractSquadashPayload(responseText);
            if (!string.IsNullOrWhiteSpace(squadashPayload?.Notification))
                return squadashPayload.Notification;

            // Fall back to legacy standalone: {"notification": "..."}
            var pattern = @"\{\s*""notification""\s*:\s*""([^""]*)""\s*\}";
            var match = Regex.Match(responseText, pattern, RegexOptions.IgnoreCase);

            if (match.Success && match.Groups.Count > 1) {
                return match.Groups[1].Value;
            }
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Notifications", $"ExtractNotificationJson failed: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Extracts a <c>{"squadash": {"command": "...", "notification": "..."}}</c> payload
    /// from an AI response. Either field is optional. Returns null if the pattern is absent.
    /// </summary>
    internal static SquadashPayload? ExtractSquadashPayload(string? responseText) {
        if (string.IsNullOrWhiteSpace(responseText))
            return null;

        try {
            // Match {"squadash": { ... }} — capture the inner object content
            var outerMatch = Regex.Match(
                responseText,
                @"\{\s*""squadash""\s*:\s*\{([^}]*)\}\s*\}",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (!outerMatch.Success)
                return null;

            var inner = outerMatch.Groups[1].Value;

            var cmdMatch = Regex.Match(inner, @"""command""\s*:\s*""([^""]*)""", RegexOptions.IgnoreCase);
            var notifMatch = Regex.Match(inner, @"""notification""\s*:\s*""([^""]*)""", RegexOptions.IgnoreCase);

            var command      = cmdMatch.Success   ? cmdMatch.Groups[1].Value   : null;
            var notification = notifMatch.Success ? notifMatch.Groups[1].Value : null;

            if (command is null && notification is null)
                return null;

            return new SquadashPayload(command, notification);
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Notifications", $"ExtractSquadashPayload failed: {ex.Message}");
            return null;
        }
    }

    // Scans tool output text and agent response text from a completed turn for a git commit SHA.
    // Git outputs "[branch abc1234] message" on a successful commit.
    // Squad agents report commits in prose like "Committed as `abc1234`" or "Commit: `abc1234`".
    // Returns the short SHA (7+ hex chars) if found, or null if no commit occurred this turn.
    internal static string? ExtractGitCommitSha(IEnumerable<string?> toolOutputs, string? agentResponse = null) {
        var result = ExtractGitCommitInfo(toolOutputs, agentResponse);
        return result?.CommitSha;
    }

    /// <summary>
    /// Collects the tool output strings from saved agent turns that started at or after
    /// <paramref name="mainTurnStartedAt"/>. Turns older than the current main turn are
    /// excluded so that commits from prior session turns cannot be re-detected.
    /// </summary>
    internal static IEnumerable<string?> CollectAgentTurnOutputsSince(
        IEnumerable<IReadOnlyList<TranscriptTurnRecord>> allThreadSavedTurns,
        DateTimeOffset mainTurnStartedAt)
    {
        foreach (var threadTurns in allThreadSavedTurns)
            foreach (var turn in threadTurns)
                if (turn.StartedAt >= mainTurnStartedAt && turn.Tools is not null)
                    foreach (var tool in turn.Tools)
                        yield return tool.OutputText;
    }

    // Scans tool outputs and agent response for git commit information.
    // Returns CommitSha and CommitMessage when found, prioritizing git's native output
    // which contains both SHA and the meaningful commit message.
    internal static GitCommitInfo? ExtractGitCommitInfo(IEnumerable<string?> toolOutputs, string? agentResponse = null) {
        // Priority 1: Scan tool outputs for git native format with commit message
        foreach (var output in toolOutputs) {
            if (string.IsNullOrWhiteSpace(output)) continue;
            var match = GitNativeWithMessageRegex().Match(output);
            if (match.Success) {
                var sha = match.Groups[1].Value;
                var message = match.Groups[2].Value.Trim();
                var fgMatch = FeatureGroupRegex().Match(output);
                var featureGroup = fgMatch.Success
                    ? fgMatch.Groups[1].Value.Trim()
                    : ExtractApprovalGroupForSha(agentResponse, sha);
                return new GitCommitInfo(sha, message, featureGroup);
            }
        }
        
        // Priority 2: Try agent-reported backtick pattern in the response text (SHA only)
        if (!string.IsNullOrWhiteSpace(agentResponse)) {
            var match = AgentCommitRegex().Match(agentResponse);
            if (match.Success)
            {
                var sha = match.Groups[1].Value;
                return new GitCommitInfo(sha, null, ExtractApprovalGroupForSha(agentResponse, sha));
            }
        }

        // Priority 2b: Plain "Committed: sha" in the response text — coordinator instruction
        // format. Also extract the feature group from APPROVAL_GROUP_JSON in the same text.
        if (!string.IsNullOrWhiteSpace(agentResponse)) {
            var match = PlainCommittedRegex().Match(agentResponse);
            if (match.Success) {
                var sha = match.Groups[1].Value;
                return new GitCommitInfo(sha, null, ExtractApprovalGroupForSha(agentResponse, sha));
            }
        }
        
        // Priority 3: Try git native pattern in tool outputs (SHA only)
        foreach (var output in toolOutputs) {
            if (string.IsNullOrWhiteSpace(output)) continue;
            var match = GitNativeRegex().Match(output);
            if (match.Success)
                return new GitCommitInfo(
                    match.Groups[1].Value,
                    null,
                    ExtractApprovalGroupForSha(agentResponse, match.Groups[1].Value));
        }
        
        // Priority 4: Try agent pattern in tool outputs as final fallback (SHA only)
        foreach (var output in toolOutputs) {
            if (string.IsNullOrWhiteSpace(output)) continue;
            var match = AgentCommitRegex().Match(output);
            if (match.Success)
                return new GitCommitInfo(
                    match.Groups[1].Value,
                    null,
                    ExtractApprovalGroupForSha(agentResponse, match.Groups[1].Value));
        }
        
        return null;
    }

    internal static string? BuildMissingDelegatedCommitCompletionNote(
        GitCommitInfo? commitInfo,
        string? visibleCoordinatorResponse,
        IEnumerable<string?> readAgentOutputs)
    {
        if (commitInfo is null || string.IsNullOrWhiteSpace(commitInfo.CommitSha))
            return null;

        var sha = commitInfo.CommitSha.Trim();
        if (ContainsSha(visibleCoordinatorResponse, sha))
            return null;

        var hasDelegatedCompletion = readAgentOutputs.Any(output =>
            LooksLikeDelegatedCompletionReport(output, sha));
        if (!hasDelegatedCompletion)
            return null;

        var note = $"Note: A delegated agent reported build/test completion and commit `{sha}`.";
        if (!string.IsNullOrWhiteSpace(commitInfo.CommitMessage))
            note += $" Commit message: {commitInfo.CommitMessage.Trim()}.";
        note += " The coordinator's final text did not mention that result, so SquadDash surfaced it here.";
        return note;
    }

    private static string? ExtractApprovalGroupForSha(string? agentResponse, string sha) {
        if (string.IsNullOrWhiteSpace(agentResponse) || string.IsNullOrWhiteSpace(sha))
            return null;

        foreach (var assignment in ApprovalGroupParser.Parse(agentResponse)) {
            if (ShaMatches(assignment.Sha, sha))
                return assignment.Group;
        }

        return null;
    }

    private static bool ShaMatches(string left, string right) {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        return left.StartsWith(right, StringComparison.OrdinalIgnoreCase) ||
               right.StartsWith(left, StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeDelegatedCompletionReport(string? output, string sha)
    {
        if (string.IsNullOrWhiteSpace(output) || !ContainsSha(output, sha))
            return false;

        return output.Contains("(Full response provided to agent)", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("Committed", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("Build", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("Tests", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsSha(string? text, string sha)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(sha))
            return false;

        var shortSha = sha.Length > 7 ? sha[..7] : sha;
        return text.Contains(sha, StringComparison.OrdinalIgnoreCase) ||
               text.Contains(shortSha, StringComparison.OrdinalIgnoreCase);
    }

    // Returns a best-effort summary of the prompt by stripping common stop words
    // and joining the first handful of meaningful tokens. Used as a fallback when
    // the AI response did not include a {"notification": "..."} summary.
    internal static string? BuildFallbackSummary(string? prompt) {
        if (string.IsNullOrWhiteSpace(prompt))
            return null;

        var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "a", "an", "the", "and", "or", "but", "in", "on", "at", "to", "for",
            "of", "with", "by", "from", "up", "as", "is", "are", "was", "were",
            "be", "been", "being", "have", "has", "had", "do", "does", "did",
            "will", "would", "could", "should", "may", "might", "shall", "can",
            "that", "this", "these", "those", "it", "its", "i", "you", "we",
            "they", "he", "she", "my", "your", "our", "their", "his", "her",
            "me", "us", "him", "them", "not", "no", "so", "if", "then", "than",
            "just", "also", "even", "very", "some", "any", "all", "each", "both",
            "uh", "um", "like", "about", "into", "out", "when", "what",
            "which", "who", "how", "where", "want", "need", "make", "get", "go",
            "there", "here", "now", "ve", "re", "ll", "d", "m", "s",
            "probably", "actually", "basically", "really", "quite", "rather",
            "irregardless", "regardless", "something", "everything", "anything"
        };

        var words = Regex.Split(prompt.Trim(), @"[^a-zA-Z0-9'-]+")
            .Where(w => w.Length >= 2 && !stopWords.Contains(w))
            .Take(7)
            .ToArray();

        if (words.Length == 0)
            return null;

        var summary = string.Join(" ", words);
        return char.ToUpperInvariant(summary[0]) + summary[1..];
    }
}

/// <summary>
/// Represents the parsed content of a <c>{"squadash": {...}}</c> payload embedded
/// in an AI response. Either field may be null if not present in the response.
/// </summary>
internal sealed record SquadashPayload(string? Command, string? Notification);

/// <summary>
/// Represents extracted git commit information from tool outputs or agent responses.
/// CommitMessage is populated when git's native output is found (richest source).
/// </summary>
internal sealed record GitCommitInfo(string CommitSha, string? CommitMessage, string? FeatureGroup = null);

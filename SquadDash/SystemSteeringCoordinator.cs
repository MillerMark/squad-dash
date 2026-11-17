namespace SquadDash;

internal enum SystemSteeringNoticeKind
{
    NoWriteGentle,
    NoWriteStrong,
    RepeatedShellPoll,
}

internal sealed record SystemSteeringToolObservation(
    string ToolCallId,
    string ToolName,
    string? ArgsJson,
    string? OutputText,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    bool IsCompleted,
    bool Success,
    IReadOnlyList<string?> ChangedPaths);

internal sealed record SystemSteeringTurnObservation(
    string Key,
    string ThreadId,
    DateTimeOffset StartedAt,
    bool HasLiveDescendant,
    DateTimeOffset? ThrottleRetryAt,
    DateTimeOffset? DirectLastActivityAt,
    bool ExpectsWorkspaceWrites,
    IReadOnlyList<SystemSteeringToolObservation> Tools);

internal sealed record SystemSteeringNotice(
    string TurnKey,
    SystemSteeringNoticeKind Kind,
    string Message,
    int MinutesSinceWrite = 0,
    string? ShellId = null,
    int PollCount = 0,
    TimeSpan UnchangedWait = default);

/// <summary>
/// Owns all state and policy orchestration for automatic system steering. The UI supplies
/// transcript observations and delivers returned notices; policy timing and latching stay here.
/// </summary>
internal sealed class SystemSteeringCoordinator
{
    private readonly Dictionary<string, TurnState> _states = new(StringComparer.Ordinal);
    private readonly Action<string>? _trace;

    internal SystemSteeringCoordinator(Action<string>? trace = null)
    {
        _trace = trace;
    }

    internal static string BuildTurnKey(string threadId, DateTimeOffset turnStartedAt) =>
        $"{threadId}:{turnStartedAt.UtcTicks}";

    internal IReadOnlyList<SystemSteeringNotice> Evaluate(
        DateTimeOffset now,
        IReadOnlyList<SystemSteeringTurnObservation> turns)
    {
        var liveKeys = turns.Select(turn => turn.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in _states.Keys.Where(key => !liveKeys.Contains(key)).ToArray())
            _states.Remove(stale);

        var notices = new List<SystemSteeringNotice>();
        foreach (var turn in turns)
        {
            if (!_states.TryGetValue(turn.Key, out var state))
            {
                state = new TurnState { EpochStartedAt = turn.StartedAt };
                _states[turn.Key] = state;
            }

            if (turn.HasLiveDescendant)
            {
                if (state.DescendantPauseStartedAt is null)
                {
                    state.DescendantPauseStartedAt = now;
                    _trace?.Invoke($"Write timer paused thread={turn.ThreadId} reason=live-descendant.");
                }
                continue;
            }

            if (state.DescendantPauseStartedAt is { } pauseStartedAt)
            {
                state.EpochStartedAt = SystemSteeringPolicy.ResumeEpochAfterPause(
                    state.EpochStartedAt,
                    pauseStartedAt,
                    now);
                state.DescendantPauseStartedAt = null;
                _trace?.Invoke(
                    $"Write timer resumed thread={turn.ThreadId} pausedMs={(long)(now - pauseStartedAt).TotalMilliseconds}.");
            }

            if (turn.ThrottleRetryAt is { } retryAt && retryAt > now)
                continue;

            var lastWrite = turn.Tools
                .Where(tool => tool.IsCompleted && tool.Success &&
                               IsSteeringProgressWrite(tool, turn.ExpectsWorkspaceWrites))
                .Select(tool => tool.FinishedAt ?? tool.StartedAt)
                .DefaultIfEmpty()
                .Max();
            if (lastWrite != default &&
                (state.LastWriteAt is null || lastWrite > state.LastWriteAt.Value))
            {
                state.LastWriteAt = lastWrite;
                state.EpochStartedAt = lastWrite;
                state.FirstNoWriteNoticeSent = false;
                state.NextStrongNoticeMinute = SystemSteeringPolicy.FirstStrongNoticeMinute;
                state.ToolCountAtLastNoWriteNotice = turn.Tools.Count;
                state.LastNoWriteNoticeAt = null;
                state.DeliveryPending = false;
                _trace?.Invoke($"Write epoch reset thread={turn.ThreadId} at={lastWrite:O}.");
                continue;
            }

            if (state.DeliveryPending)
                continue;

            var repeatedPoll = ObserveRepeatedShellPolls(
                state,
                state.LastWriteAt is { } lastWriteAt
                    ? turn.Tools.Where(tool =>
                        (tool.FinishedAt ?? tool.StartedAt) > lastWriteAt).ToArray()
                    : turn.Tools);
            if (repeatedPoll is not null)
            {
                state.DeliveryPending = true;
                notices.Add(new SystemSteeringNotice(
                    turn.Key,
                    SystemSteeringNoticeKind.RepeatedShellPoll,
                    RepeatedShellPollSteeringTracker.Guidance,
                    ShellId: repeatedPoll.ShellId,
                    PollCount: repeatedPoll.PollCount,
                    UnchangedWait: repeatedPoll.UnchangedWait));
                continue;
            }

            var minutesSinceWrite = Math.Max(
                0,
                (int)Math.Floor((now - state.EpochStartedAt).TotalMinutes));
            var lastToolActivityAt = turn.Tools
                .Select(tool => tool.FinishedAt ?? tool.StartedAt)
                .DefaultIfEmpty()
                .Max();
            if (turn.Tools.Any(tool => !tool.IsCompleted) &&
                turn.DirectLastActivityAt is { } directActivityAt &&
                (lastToolActivityAt == default || directActivityAt > lastToolActivityAt))
            {
                lastToolActivityAt = directActivityAt;
            }

            var hasRecentToolActivity = SystemSteeringPolicy.HasRecentToolActivity(
                now,
                lastToolActivityAt == default ? null : lastToolActivityAt);
            var minutesSinceLastNotice = state.LastNoWriteNoticeAt is { } lastNoticeAt
                ? Math.Max(0, (int)Math.Floor((now - lastNoticeAt).TotalMinutes))
                : int.MaxValue;
            var decision = SystemSteeringPolicy.Decide(
                minutesSinceWrite,
                state.FirstNoWriteNoticeSent,
                state.NextStrongNoticeMinute,
                turn.Tools.Count,
                state.ToolCountAtLastNoWriteNotice,
                minutesSinceLastNotice,
                hasRecentToolActivity,
                turn.ExpectsWorkspaceWrites);
            if (decision == SystemSteeringDecision.None)
                continue;

            state.DeliveryPending = true;
            notices.Add(new SystemSteeringNotice(
                turn.Key,
                decision == SystemSteeringDecision.Strong
                    ? SystemSteeringNoticeKind.NoWriteStrong
                    : SystemSteeringNoticeKind.NoWriteGentle,
                BuildNoWriteMessage(turn.ExpectsWorkspaceWrites, minutesSinceWrite, decision),
                MinutesSinceWrite: minutesSinceWrite));
        }

        return notices;
    }

    internal bool Accept(
        SystemSteeringNotice notice,
        DateTimeOffset acceptedAt,
        IReadOnlyList<SystemSteeringToolObservation> currentTools)
    {
        if (!_states.TryGetValue(notice.TurnKey, out var state))
            return false;

        if (notice.Kind == SystemSteeringNoticeKind.RepeatedShellPoll)
            return true;

        var writeArrivedDuringDelivery = currentTools.Any(tool =>
            tool.IsCompleted && tool.Success &&
            WorkToolClassifier.IsWrite(tool.ToolName) &&
            (tool.FinishedAt ?? tool.StartedAt) > state.EpochStartedAt);
        if (writeArrivedDuringDelivery)
            return false;

        state.FirstNoWriteNoticeSent = true;
        state.ToolCountAtLastNoWriteNotice = currentTools.Count;
        state.LastNoWriteNoticeAt = acceptedAt;
        if (notice.Kind == SystemSteeringNoticeKind.NoWriteStrong)
        {
            state.NextStrongNoticeMinute = SystemSteeringPolicy.NextStrongMinute(
                state.NextStrongNoticeMinute,
                notice.MinutesSinceWrite);
        }

        return true;
    }

    internal void CompleteDelivery(string turnKey)
    {
        if (_states.TryGetValue(turnKey, out var state))
            state.DeliveryPending = false;
    }

    internal void Clear() => _states.Clear();

    private static RepeatedShellPollNotice? ObserveRepeatedShellPolls(
        TurnState state,
        IReadOnlyList<SystemSteeringToolObservation> tools)
    {
        foreach (var tool in tools)
        {
            var notice = state.RepeatedShellPolls.Observe(new RepeatedShellPollObservation(
                tool.ToolCallId,
                tool.ToolName,
                tool.ArgsJson,
                tool.OutputText,
                tool.StartedAt,
                tool.FinishedAt,
                tool.IsCompleted,
                tool.Success));
            if (notice is not null)
                return notice;
        }

        return null;
    }

    private static bool IsSteeringProgressWrite(
        SystemSteeringToolObservation tool,
        bool expectsWorkspaceWrites) =>
        expectsWorkspaceWrites
            ? WorkToolClassifier.IsImplementationWrite(tool.ToolName, tool.ChangedPaths)
            : WorkToolClassifier.IsWrite(tool.ToolName);

    private static string BuildNoWriteMessage(
        bool expectsWorkspaceWrites,
        int minutesSinceWrite,
        SystemSteeringDecision decision)
    {
        var progressDescription = expectsWorkspaceWrites
            ? "source or implementation-bearing file change"
            : "workspace file-writing tool call";
        return decision == SystemSteeringDecision.Strong
            ? $"Squad Dash still has not observed a successful {progressDescription} in the last {minutesSinceWrite} minutes. " +
              "Please stop any repetitive exploration, identify the smallest concrete next action, and continue. " +
              "If the task legitimately requires research only, continue that research. " +
              "This is a progress check, not a request to create or modify a file merely to reset the timer."
            : $"Squad Dash has not observed a successful {progressDescription} in the last {minutesSinceWrite} minutes. " +
              "Please check whether the current reading and searching has identified a concrete next change. " +
              "If it has, make that smallest safe change now; otherwise narrow the remaining investigation. " +
              "This is a progress check, not a request to create or modify a file merely to reset the timer.";
    }

    private sealed class TurnState
    {
        internal DateTimeOffset EpochStartedAt { get; set; }
        internal DateTimeOffset? LastWriteAt { get; set; }
        internal bool FirstNoWriteNoticeSent { get; set; }
        internal int NextStrongNoticeMinute { get; set; } = SystemSteeringPolicy.FirstStrongNoticeMinute;
        internal int ToolCountAtLastNoWriteNotice { get; set; } = -1;
        internal DateTimeOffset? LastNoWriteNoticeAt { get; set; }
        internal DateTimeOffset? DescendantPauseStartedAt { get; set; }
        internal bool DeliveryPending { get; set; }
        internal RepeatedShellPollSteeringTracker RepeatedShellPolls { get; } = new();
    }
}

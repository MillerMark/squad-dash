namespace SquadDash;

internal sealed record LongRunningPlanStepObservation(
    string PlanId,
    string TaskId,
    DateTimeOffset StartedAt,
    int ActiveSessionCount,
    int DelegationCount,
    string WorkItemKind);

internal sealed record LongRunningPlanStepNotice(
    LongRunningPlanStepObservation Observation,
    int ElapsedMinutes);

internal sealed record LongRunningPlanStepNotificationContent(
    string Title,
    string Message);

internal static class LongRunningPlanStepNotificationPresentation
{
    internal static LongRunningPlanStepNotificationContent Build(
        string planName,
        string displayStep,
        string? taskTitle,
        LongRunningPlanStepNotice notice,
        WorkMetricsAggregateSnapshot? accounting = null)
    {
        var observation = notice.Observation;
        var phase = observation.WorkItemKind == PlanWorkItemKinds.Verification
            ? "verification"
            : "implementation";
        var taskText = string.IsNullOrWhiteSpace(taskTitle)
            ? string.Empty
            : $" {taskTitle.Trim()}.";
        var accountingText = accounting is null
            ? string.Empty
            : $" Runs: {accounting.RunCount}; child runs: {accounting.ChildRunCount}; " +
              $"recorded session time: {StatusTimingPresentation.FormatDuration(accounting.RecordedSessionTime)}.";
        return new LongRunningPlanStepNotificationContent(
            $"Plan: {planName} · Step {displayStep}",
            $"Still running after {notice.ElapsedMinutes} minutes.{taskText} " +
            $"Phase: {phase}. Active AI sessions: {observation.ActiveSessionCount}. " +
            $"Delegations: {(accounting?.DelegationCalls ?? observation.DelegationCount)}.{accountingText}");
    }
}

/// <summary>
/// Emits one notice after a plan step has run for thirty minutes, then one notice for
/// every additional ten minutes. This is deliberately informational: it never pauses,
/// cancels, or otherwise changes plan execution.
/// </summary>
internal sealed class LongRunningPlanStepNotificationPolicy
{
    internal const int FirstNoticeMinute = 30;
    internal const int RepeatIntervalMinutes = 10;

    private readonly Dictionary<string, NotificationSchedule> _schedules = new(StringComparer.Ordinal);

    internal IReadOnlyList<LongRunningPlanStepNotice> Evaluate(
        DateTimeOffset now,
        IReadOnlyList<LongRunningPlanStepObservation> observations)
    {
        var liveKeys = observations
            .Select(BuildKey)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var staleKey in _schedules.Keys.Where(key => !liveKeys.Contains(key)).ToArray())
            _schedules.Remove(staleKey);

        var notices = new List<LongRunningPlanStepNotice>();
        foreach (var observation in observations)
        {
            var key = BuildKey(observation);
            if (!_schedules.TryGetValue(key, out var schedule))
            {
                schedule = new NotificationSchedule(observation.StartedAt, FirstNoticeMinute);
                _schedules.Add(key, schedule);
            }
            else if (observation.StartedAt < schedule.StartedAt)
            {
                schedule = schedule with { StartedAt = observation.StartedAt };
                _schedules[key] = schedule;
            }

            var elapsedMinutes = Math.Max(
                0,
                (int)Math.Floor((now - schedule.StartedAt).TotalMinutes));
            if (elapsedMinutes < schedule.NextNoticeMinute)
                continue;

            notices.Add(new LongRunningPlanStepNotice(observation, elapsedMinutes));
            _schedules[key] = schedule with { NextNoticeMinute = NextNoticeMinute(elapsedMinutes) };
        }

        return notices;
    }

    private static int NextNoticeMinute(int elapsedMinutes) =>
        FirstNoticeMinute +
        (((elapsedMinutes - FirstNoticeMinute) / RepeatIntervalMinutes) + 1) * RepeatIntervalMinutes;

    private static string BuildKey(LongRunningPlanStepObservation observation) =>
        $"{observation.PlanId}\n{observation.TaskId}";

    private sealed record NotificationSchedule(
        DateTimeOffset StartedAt,
        int NextNoticeMinute);
}

namespace SquadDash;

internal sealed record TaskPlanHostCandidate(
    string ToolCallId,
    string AgentName,
    string RawResponse);

/// <summary>
/// Validates the host-owned completion envelope used when the verified Planning Architect
/// returns a new-plan proposal directly from <c>delegate_roster_agent</c>. This is an ingress
/// boundary only: it never persists or advances a plan. Accepted payloads continue through the
/// normal validation pipeline, and durable transitions remain owned by <see cref="PlanExecutionEngine"/>.
/// </summary>
internal static class TaskPlanHostCollection
{
    internal const string Protocol = "task_plan_proposal";
    internal const string PlanningAgentHandle = "rory";

    internal static bool TryCreateCandidate(
        SquadSdkEvent evt,
        out TaskPlanHostCandidate? candidate,
        out string? error)
    {
        candidate = null;
        error = null;
        if (!string.Equals(evt.Type, "subagent_completed", StringComparison.Ordinal) ||
            evt.HostProtocolVerified != true ||
            !string.Equals(evt.HostProtocol, Protocol, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(evt.ToolCallId) ||
            string.IsNullOrWhiteSpace(evt.AgentName) ||
            string.IsNullOrWhiteSpace(evt.LatestResponse))
        {
            error = "The verified task-plan completion event was missing collection data.";
            return false;
        }

        if (!string.Equals(
                evt.AgentName.Trim(), PlanningAgentHandle, StringComparison.OrdinalIgnoreCase))
        {
            error = "The verified task-plan completion did not come from the Planning Architect.";
            return false;
        }

        if (!evt.LatestResponse.Contains("TASKS_JSON:", StringComparison.Ordinal) &&
            !evt.LatestResponse.Contains(TaskPlanResponseResolver.FileMarker, StringComparison.Ordinal))
        {
            error = "The verified task-plan completion did not contain a task-plan transport.";
            return false;
        }

        candidate = new TaskPlanHostCandidate(
            evt.ToolCallId.Trim(),
            evt.AgentName.Trim(),
            evt.LatestResponse);
        return true;
    }
}

namespace SquadDash;

/// <summary>
/// Keeps host-owned plan protocol turns authoritative. Generic model-authored host commands are
/// useful in ordinary conversation, but they must not start, stop, or otherwise perturb the plan
/// runner while SquadDash is accepting a task, verification, repair, or recovery envelope.
/// </summary>
internal static class PlanProtocolHostCommandPolicy
{
    internal static bool ShouldExecuteLegacyCommand(
        string? command,
        bool planProtocolTurn) =>
        !string.IsNullOrWhiteSpace(command) && !planProtocolTurn;

    internal static IReadOnlyList<HostCommandInvocation> FilterForExecution(
        IReadOnlyList<HostCommandInvocation> commands,
        bool planProtocolTurn)
    {
        if (!planProtocolTurn || commands.Count == 0)
            return commands;

        return [];
    }
}

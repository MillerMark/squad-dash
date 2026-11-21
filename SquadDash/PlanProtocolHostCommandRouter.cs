namespace SquadDash;

internal sealed record PlanProtocolHostCommandRoutingResult(
    IReadOnlyList<(HostCommandInvocation Invocation, HostCommandDescriptor Descriptor, HostCommandResult Result)>?
        CommandResults,
    int SuppressedCommandCount);

/// <summary>
/// Owns the boundary between model-authored generic host commands and the host-owned plan
/// protocol. MainWindow supplies the desktop executor and renders results; parsing, authority
/// filtering, and execution routing stay testable here.
/// </summary>
internal static class PlanProtocolHostCommandRouter
{
    internal static bool RouteLegacyCommand(
        string command,
        bool planProtocolTurn,
        Action<string> execute)
    {
        if (!PlanProtocolHostCommandPolicy.ShouldExecuteLegacyCommand(command, planProtocolTurn))
        {
            SquadDashTrace.Write(
                "PlanRuntime",
                $"Ignored legacy SquadDash command '{command}' because the current response belongs " +
                "to the host-owned plan protocol.");
            return false;
        }

        execute(command);
        return true;
    }

    internal static PlanProtocolHostCommandRoutingResult Route(
        string rawResponse,
        bool planProtocolTurn,
        HostCommandExecutor executor,
        HostCommandRegistry registry,
        string? workspaceFolder)
    {
        var normalized = ToolTranscriptFormatter.StripSystemNotifications(rawResponse);
        if (!HostCommandParser.TryExtract(normalized, out _, out var parsedCommands))
            return new PlanProtocolHostCommandRoutingResult(null, 0);

        var executableCommands = PlanProtocolHostCommandPolicy.FilterForExecution(
            parsedCommands,
            planProtocolTurn);
        var suppressedCount = parsedCommands.Length - executableCommands.Count;
        if (suppressedCount > 0)
        {
            SquadDashTrace.Write(
                "PlanRuntime",
                $"Ignored {suppressedCount} generic host command(s) because the current response belongs " +
                "to the host-owned plan protocol.");
        }
        return new PlanProtocolHostCommandRoutingResult(
            executor.Execute(executableCommands, registry, workspaceFolder),
            suppressedCount);
    }
}

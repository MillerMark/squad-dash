using System;

namespace SquadDash;

/// <summary>
/// Defines the tool-call family that owns a child-agent transcript. Keep UI link
/// visibility based on this policy so live and restored delegation tools behave
/// consistently when the host adds a specialized delegation entry point.
/// </summary>
internal static class AgentDelegationToolPolicy
{
    internal static bool IsAgentDelegationTool(string? toolName) =>
        string.Equals(toolName, "task", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(toolName, "delegate_temporary_agent", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(toolName, "delegate_roster_agent", StringComparison.OrdinalIgnoreCase);
}

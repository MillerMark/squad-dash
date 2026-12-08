using System;

namespace SquadDash;

/// <summary>
/// Execution actions must wait until the current prompt finishes. Plan collection is automatic
/// after host validation and is not a user-dispatched action.
/// </summary>
internal static class DecomposePlanActionDispatchPolicy
{
    internal static bool CanApplyWhilePromptRunning(string? action) => false;
}

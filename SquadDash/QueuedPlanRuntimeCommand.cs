using System.Text;
using System.Text.Json;

namespace SquadDash;

/// <summary>
/// Durable queue payload for a correlated plan-runtime command that must wait behind an active
/// prompt or automation turn. Queue pause controls dispatch; it never becomes plan lifecycle state.
/// </summary>
internal sealed record QueuedPlanRuntimeCommand(
    string PlanId,
    string Revision,
    string OperationId,
    string Kind,
    string DisplayName)
{
    internal const string Resume = "resume";
    private const string Prefix = "SQUADDASH_QUEUED_PLAN_RUNTIME_V1:";

    internal string Encode() => Prefix + Convert.ToBase64String(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this)));

    internal static bool TryDecode(string? value, out QueuedPlanRuntimeCommand? command)
    {
        command = null;
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(value[Prefix.Length..]));
            var parsed = JsonSerializer.Deserialize<QueuedPlanRuntimeCommand>(json);
            if (parsed is null ||
                string.IsNullOrWhiteSpace(parsed.PlanId) ||
                string.IsNullOrWhiteSpace(parsed.Revision) ||
                string.IsNullOrWhiteSpace(parsed.OperationId) ||
                !string.Equals(parsed.Kind, Resume, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(parsed.DisplayName))
                return false;
            command = parsed with
            {
                PlanId = parsed.PlanId.Trim(),
                Revision = parsed.Revision.Trim(),
                OperationId = parsed.OperationId.Trim(),
                DisplayName = parsed.DisplayName.Trim(),
            };
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

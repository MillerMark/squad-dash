namespace SquadDash;

/// <summary>
/// Normalizes representation-only whitespace at plan protocol boundaries. Identity comparison
/// remains ordinal and case-sensitive after normalization; this does not guess or repair IDs.
/// </summary>
internal static class PlanProtocolIdentity
{
    internal static string Normalize(string? value) => value?.Trim() ?? string.Empty;

    internal static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

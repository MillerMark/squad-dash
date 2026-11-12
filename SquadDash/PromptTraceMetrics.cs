using System;

namespace SquadDash;

internal static class PromptTraceMetrics {
    private const int CompactIdLength = 8;

    internal static string FormatCharsPerSecond(int characterCount, DateTimeOffset? firstAt, DateTimeOffset? lastAt) {
        if (characterCount <= 0 || firstAt is not { } first || lastAt is not { } last)
            return "n/a";

        var seconds = (last - first).TotalSeconds;
        if (seconds <= 0)
            return "n/a";

        return (characterCount / seconds).ToString("0.0");
    }

    internal static string FormatAverageChunkSize(int characterCount, int chunkCount) =>
        characterCount > 0 && chunkCount > 0
            ? (characterCount / (double)chunkCount).ToString("0.0")
            : "n/a";

    internal static string CompactId(string? id) {
        if (string.IsNullOrWhiteSpace(id))
            return "null";

        return id.Length <= CompactIdLength ? id : id[..CompactIdLength];
    }

    internal static string DraftHash(string? text) =>
        text is null ? "null" : StableTextHash(text);

    internal static string StableTextHash(string text) {
        unchecked
        {
            const uint offset = 2166136261;
            const uint prime = 16777619;
            var hash = offset;
            foreach (var ch in text)
            {
                hash ^= ch;
                hash *= prime;
            }
            return hash.ToString("x8");
        }
    }
}

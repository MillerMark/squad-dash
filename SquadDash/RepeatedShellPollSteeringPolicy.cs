using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SquadDash;

internal sealed record RepeatedShellPollObservation(
    string ToolCallId,
    string ToolName,
    string? ArgsJson,
    string? OutputText,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    bool IsCompleted,
    bool Success);

internal sealed record RepeatedShellPollNotice(
    string ShellId,
    int PollCount,
    TimeSpan UnchangedWait);

/// <summary>
/// Detects repeated polling of one still-running shell command when the command returns no
/// substantive new output. Each output episode is latched after one notice; changing only the
/// requested poll duration does not start a new episode.
/// </summary>
internal sealed class RepeatedShellPollSteeringTracker
{
    internal const int MinimumPollCount = 2;
    internal static readonly TimeSpan LongPollDuration = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan CumulativeWaitThreshold = TimeSpan.FromMinutes(3);
    internal const string Guidance =
        "Repeated long polls returned no new output. Before waiting again, inspect the command’s progress source—such as its log, output file, or process state. " +
        "If it is progressing, use a shorter poll; otherwise diagnose, isolate, or stop the stalled command.";

    private readonly HashSet<string> _processedToolCalls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ShellEpisode> _episodes = new(StringComparer.OrdinalIgnoreCase);

    internal RepeatedShellPollNotice? Observe(RepeatedShellPollObservation observation)
    {
        if (string.IsNullOrWhiteSpace(observation.ToolCallId) ||
            !_processedToolCalls.Add(observation.ToolCallId) ||
            !observation.IsCompleted)
            return null;

        if (!TryReadShellId(observation.ArgsJson, out var shellId))
            return null;

        if (string.Equals(observation.ToolName, "stop_powershell", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(observation.ToolName, "write_powershell", StringComparison.OrdinalIgnoreCase))
        {
            _episodes.Remove(shellId);
            return null;
        }

        if (!string.Equals(observation.ToolName, "read_powershell", StringComparison.OrdinalIgnoreCase) ||
            !observation.Success)
            return null;

        if (CommandExited(observation.OutputText))
        {
            _episodes.Remove(shellId);
            return null;
        }

        var fingerprint = FingerprintSubstantiveOutput(observation.OutputText);
        var duration = PollDuration(observation.StartedAt, observation.FinishedAt);
        if (!_episodes.TryGetValue(shellId, out var episode) ||
            !string.Equals(episode.OutputFingerprint, fingerprint, StringComparison.Ordinal))
        {
            episode = new ShellEpisode(fingerprint);
            _episodes[shellId] = episode;
        }

        episode.PollCount++;
        episode.UnchangedWait += duration;
        if (duration >= LongPollDuration)
            episode.LongPollCount++;

        if (episode.NoticeLatched || episode.PollCount < MinimumPollCount)
            return null;

        if (episode.LongPollCount < MinimumPollCount &&
            episode.UnchangedWait < CumulativeWaitThreshold)
            return null;

        // Latch before asynchronous delivery. A rejected or delayed steering request must not
        // create a five-second retry loop in the host timer.
        episode.NoticeLatched = true;
        return new RepeatedShellPollNotice(shellId, episode.PollCount, episode.UnchangedWait);
    }

    private static TimeSpan PollDuration(DateTimeOffset startedAt, DateTimeOffset? finishedAt)
    {
        var duration = (finishedAt ?? startedAt) - startedAt;
        return duration > TimeSpan.Zero ? duration : TimeSpan.Zero;
    }

    private static bool TryReadShellId(string? argsJson, out string shellId)
    {
        shellId = string.Empty;
        if (string.IsNullOrWhiteSpace(argsJson))
            return false;

        try
        {
            using var document = JsonDocument.Parse(argsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("shellId", out var value))
                return false;

            shellId = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()?.Trim() ?? string.Empty,
                JsonValueKind.Number => value.GetRawText(),
                _ => string.Empty
            };
            return shellId.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool CommandExited(string? output) =>
        !string.IsNullOrWhiteSpace(output) &&
        (output.Contains(" exited with exit code ", StringComparison.OrdinalIgnoreCase) ||
         output.Contains(" command is no longer running", StringComparison.OrdinalIgnoreCase) ||
         output.Contains(" command has already completed", StringComparison.OrdinalIgnoreCase));

    private static string FingerprintSubstantiveOutput(string? output)
    {
        var normalized = NormalizeSubstantiveOutput(output);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    internal static string NormalizeSubstantiveOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return string.Empty;

        var lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd().Split('\n');
        var count = lines.Length;
        while (count > 0)
        {
            var line = lines[count - 1].Trim();
            if (!line.StartsWith("<command with ", StringComparison.OrdinalIgnoreCase) ||
                !line.Contains(" is still running after ", StringComparison.OrdinalIgnoreCase))
                break;
            count--;
        }

        return string.Join("\n", lines, 0, count).TrimEnd();
    }

    private sealed class ShellEpisode(string outputFingerprint)
    {
        internal string OutputFingerprint { get; } = outputFingerprint;
        internal int PollCount { get; set; }
        internal int LongPollCount { get; set; }
        internal TimeSpan UnchangedWait { get; set; }
        internal bool NoticeLatched { get; set; }
    }
}

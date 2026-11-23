using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SquadDash;

/// <summary>
/// Stores and manages per-workspace agent report files.
/// Each completed background agent report is written to
/// {workspace-state-dir}/reports/{sanitized-name}-{timestamp}.md
/// Unreferenced reports older than <see cref="DefaultMaxAge"/> are pruned automatically.
/// </summary>
internal static class AgentReportStore
{
    internal const string ReportsDirName = "reports";
    internal static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(14);

    /// <summary>
    /// Writes an agent report to disk and returns the file path.
    /// </summary>
    internal static string Store(
        string reportsDir,
        string agentLabel,
        string header,
        string body,
        DateTimeOffset timestamp)
    {
        Directory.CreateDirectory(reportsDir);
        var sanitized = SanitizeForFileName(agentLabel);
        var ts        = timestamp.ToUnixTimeMilliseconds();

        var sb = new StringBuilder();
        sb.AppendLine($"# {FormatReportTitle(agentLabel)}");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(header))
        {
            sb.AppendLine(header.Trim());
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
        }
        sb.Append(body.TrimEnd());
        var content = Encoding.UTF8.GetBytes(sb.ToString());
        for (var suffix = 1; ; suffix++)
        {
            var collisionSuffix = suffix == 1 ? string.Empty : $"-{suffix}";
            var filePath = Path.Combine(reportsDir, $"{sanitized}-{ts}{collisionSuffix}.md");
            try
            {
                using var stream = new FileStream(
                    filePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read);
                stream.Write(content);
                return filePath;
            }
            catch (IOException) when (File.Exists(filePath))
            {
                // A second same-label report may complete in the same millisecond.
                // Keep both files; never let one completion overwrite another.
            }
        }
    }

    /// <summary>
    /// Deletes unreferenced reports whose file write-time exceeds <paramref name="maxAge"/>.
    /// Durable transcript references are protected regardless of age so a persisted report
    /// link never turns into a dead link merely because the application restarted later.
    /// </summary>
    internal static void PruneOld(
        string reportsDir,
        TimeSpan? maxAge = null,
        IEnumerable<string>? protectedPaths = null)
    {
        if (!Directory.Exists(reportsDir)) return;
        var cutoff = DateTimeOffset.UtcNow - (maxAge ?? DefaultMaxAge);
        HashSet<string>? protectedSet = null;
        if (protectedPaths is not null)
        {
            protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in protectedPaths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                try { protectedSet.Add(Path.GetFullPath(path)); }
                catch { /* ignore malformed legacy references */ }
            }
        }
        foreach (var file in Directory.EnumerateFiles(reportsDir, "*.md"))
        {
            try
            {
                if (protectedSet?.Contains(Path.GetFullPath(file)) != true &&
                    File.GetLastWriteTimeUtc(file) < cutoff.UtcDateTime)
                    File.Delete(file);
            }
            catch { /* best effort */ }
        }
    }

    /// <summary>Deletes all report files in the directory (used on /clear).</summary>
    internal static void ClearAll(string reportsDir)
    {
        if (!Directory.Exists(reportsDir)) return;
        foreach (var file in Directory.EnumerateFiles(reportsDir, "*.md"))
        {
            try { File.Delete(file); } catch { }
        }
    }

    internal static string GetReportsDir(string workspaceStateDir) =>
        Path.Combine(workspaceStateDir, ReportsDirName);

    /// <summary>
    /// Returns <c>"{name}'s Report"</c> for known squad members and
    /// <c>"{name} Report"</c> for ad-hoc / purpose-named agents.
    /// </summary>
    internal static string FormatReportTitle(string agentLabel) =>
        IsKnownAgent(agentLabel) ? $"{agentLabel}'s Report" : $"{agentLabel} Report";

    /// <summary>
    /// Returns <c>true</c> if <paramref name="agentLabel"/> is a known squad member name.
    /// </summary>
    internal static bool IsKnownAgent(string agentLabel) =>
        KnownAgentNames.Contains(agentLabel.Trim());

    private static readonly HashSet<string> KnownAgentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Squad",
        "Orion Vale",
        "Lyra Morn",
        "Arjun Sen",
        "Talia Rune",
        "Jae Min Kade",
        "Vesper Knox",
        "Mira Quill",
        "Sorin Pyre",
        "Atlas Wren",
        "Scribe",
        "Ralph",
    };

    private static readonly Regex WhitespaceRegex =
        new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<char> InvalidFileNameChars =
        new(Path.GetInvalidFileNameChars());

    private static string SanitizeForFileName(string name)
    {
        var chars  = name.Select(c => InvalidFileNameChars.Contains(c) ? '_' : c).ToArray();
        var result = WhitespaceRegex.Replace(new string(chars), "-");
        return result.Length > 40 ? result[..40] : result;
    }
}

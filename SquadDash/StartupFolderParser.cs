using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadDash;

internal sealed record StartupArguments(
    string? StartupFolder,
    string? ApplicationRoot,
    bool    RefreshScreenshots     = false,
    string? RefreshScreenshotName  = null,
    bool    NoWorkspaceOnStart     = false,
    bool    RestartRelaunch        = false,
    string? ReviewProfileRoot      = null,
    string? ReviewScenario         = null,
    bool    ReviewReset            = false,
    bool    ReviewCleanup          = false);

internal static class StartupFolderParser {
    internal const string ReviewProfileEnvironmentVariable = "SQUADDASH_WORKSTREAM_REVIEW_PROFILE";
    internal static IReadOnlyList<string> ReviewScenarios { get; } =
        Array.AsReadOnly(new[] { "Panes", "Selection", "DeletionRecency", "Migration",
            "QueuedTargets", "DraftRouting", "Navigation", "PanelLifecycle",
            "ContextPressure", "ContextMenus", "ContextBoundary", "ContextRestartFailure" });
    internal static string NormalizeReviewScenario(string scenario) =>
        ReviewScenarios.FirstOrDefault(value => value.Equals(scenario, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("Unknown workstream review scenario: " + scenario);
    internal static bool IsReviewRequested(string[] args) =>
        Array.Exists(args, arg => arg.StartsWith("--workstream-review", StringComparison.OrdinalIgnoreCase)) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ReviewProfileEnvironmentVariable));

    public static string? Parse(string[] args) {
        return ParseArguments(args).StartupFolder;
    }

    public static StartupArguments ParseArguments(string[] args) {
        if (args.Length == 0)
            return new StartupArguments(null, null);

        string? startupFolder         = null;
        string? applicationRoot       = null;
        var     refreshScreenshots    = false;
        string? refreshScreenshotName = null;
        var     noWorkspaceOnStart    = false;
        var     restartRelaunch       = false;
        string? reviewProfileRoot     = null;
        string? reviewScenario        = null;
        var     reviewReset           = false;
        var     reviewCleanup         = false;

        for (var index = 0; index < args.Length; index++) {
            var arg = args[index];
            if (string.Equals(arg, "--workstream-review-profile", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "--workstream-review-scenario", StringComparison.OrdinalIgnoreCase)) {
                if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith("--"))
                    throw new ArgumentException($"Missing value for {arg}.");
                if (arg.Equals("--workstream-review-profile", StringComparison.OrdinalIgnoreCase))
                    reviewProfileRoot = Normalize(args[++index]);
                else
                    reviewScenario = Normalize(args[++index]);
                continue;
            }
            if (arg.Equals("--workstream-review-reset", StringComparison.OrdinalIgnoreCase)) {
                reviewReset = true;
                continue;
            }
            if (arg.Equals("--workstream-review-cleanup", StringComparison.OrdinalIgnoreCase)) {
                reviewCleanup = true;
                continue;
            }
            if (arg.StartsWith("--workstream-review", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Unknown review switch: " + arg);

            if (string.Equals(arg, "--folder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-f", StringComparison.OrdinalIgnoreCase)) {
                if (index + 1 < args.Length && startupFolder is null)
                    startupFolder = Normalize(args[index + 1]);

                index++;
                continue;
            }

            if (string.Equals(arg, "--workspace", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-w", StringComparison.OrdinalIgnoreCase)) {
                if (index + 1 < args.Length && startupFolder is null)
                    startupFolder = Normalize(args[index + 1]);

                index++;
                continue;
            }

            if (string.Equals(arg, "--app-root", StringComparison.OrdinalIgnoreCase)) {
                if (index + 1 < args.Length && applicationRoot is null)
                    applicationRoot = Normalize(args[index + 1]);

                index++;
                continue;
            }

            if (string.Equals(arg, "--refresh-screenshots", StringComparison.OrdinalIgnoreCase)) {
                refreshScreenshots = true;

                // Consume the next argument as the optional name only if it
                // doesn't look like a flag (i.e. does not start with "--").
                if (index + 1 < args.Length &&
                    !args[index + 1].StartsWith("--", StringComparison.Ordinal)) {
                    refreshScreenshotName = Normalize(args[index + 1]);
                    index++;
                }

                continue;
            }

            if (string.Equals(arg, "--new-window", StringComparison.OrdinalIgnoreCase)) {
                noWorkspaceOnStart = true;
                continue;
            }

            if (string.Equals(arg, "--restart-relaunch", StringComparison.OrdinalIgnoreCase)) {
                restartRelaunch = true;
                continue;
            }

            if (!arg.StartsWith("-", StringComparison.Ordinal) && startupFolder is null)
                startupFolder = Normalize(arg);
        }

        if ((reviewProfileRoot is null) != (reviewScenario is null) ||
            ((reviewReset || reviewCleanup) && reviewProfileRoot is null) ||
            (reviewReset && reviewCleanup))
            throw new ArgumentException("Specify both review profile and scenario; Reset and Cleanup are mutually exclusive.");
        if (reviewScenario is not null)
            reviewScenario = NormalizeReviewScenario(reviewScenario);
        return new StartupArguments(
            startupFolder,
            applicationRoot,
            refreshScreenshots,
            refreshScreenshotName,
            noWorkspaceOnStart,
            restartRelaunch,
            reviewProfileRoot,
            reviewScenario,
            reviewReset,
            reviewCleanup);
    }

    public static string? Normalize(string? value) {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        trimmed = trimmed.Trim('"');

        return string.IsNullOrWhiteSpace(trimmed)
            ? null
            : trimmed;
    }
}

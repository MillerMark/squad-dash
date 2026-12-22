using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace SquadDash;

internal static class SquadCliCommands {
    public const string LocalCliEntryPath = "node_modules\\@bradygaster\\squad-cli\\dist\\cli-entry.js";
    public const string LocalCliPackagePath = "node_modules\\@bradygaster\\squad-cli\\package.json";
    public const string WingetPackageId = "bradygaster.Squad";
    public const string LegacyWingetPackageId = "BradyGaster.SquadCLI";
    public const string WingetUpgradeCommand = "winget upgrade --id bradygaster.Squad --exact";

    private static string LocalCliInstallArguments =>
        $"install --save-dev --save-exact {SquadAcquisitionPolicy.NpmRegistryArguments} @bradygaster/squad-cli@{SquadAcquisitionPolicy.NpmVersion}";

    public static SquadCliCommandDefinition InstallLocalCli { get; } =
        new("cmd.exe", $"/d /c npm {LocalCliInstallArguments}", "Install local Squad CLI");

    internal static SquadCliCommandDefinition InstallLocalCliWithNode(string nodeExecutable, string npmScript) =>
        new(nodeExecutable, $"\"{npmScript}\" {LocalCliInstallArguments}", InstallLocalCli.DisplayName);

    internal static string? GetNewGlobalInstallVersion(ResolvedCliCandidate? globalCandidate) =>
        globalCandidate is { IsPresent: false, PresenceVerified: true }
            ? SquadAcquisitionPolicy.NpmVersion : null;

    // Use node + local path (same pattern as StartWatch) to avoid npx prompting
    // "Need to install? (y)" which blocks forever when stdin is not a real terminal.
    public static SquadCliCommandDefinition Init { get; } =
        new("node", $"\"{LocalCliEntryPath}\" init", "Install Squad");

    public static SquadCliCommandDefinition Doctor { get; } =
        new("node", $"\"{LocalCliEntryPath}\" doctor", "Run Squad Doctor");

    public static SquadCliCommandDefinition WatchHealth { get; } =
        new("node", $"\"{LocalCliEntryPath}\" watch --health", "Check Squad Watch Health");

    public static SquadCliCommandDefinition StartWatch(
        int intervalMinutes,
        bool execute,
        bool verbose,
        string? notifyLevel) {
        var interval = Math.Clamp(intervalMinutes, 1, 1440);
        var arguments = $"\"{LocalCliEntryPath}\" watch --interval {interval}";
        if (execute)
            arguments += " --execute";
        if (verbose)
            arguments += " --verbose";
        if (!string.IsNullOrWhiteSpace(notifyLevel) &&
            notifyLevel is "all" or "important" or "none") {
            arguments += $" --notify-level {notifyLevel}";
        }

        return new SquadCliCommandDefinition("node", arguments, "Start Squad Watch");
    }

    public static SquadCliCommandDefinition DiscoverSquads { get; } =
        new("node", $"\"{LocalCliEntryPath}\" discover", "Discover Squads");

    // v0.10.0 dispatches `upgrade` without honoring --dry-run and can modify the workspace.
    // Output recognition is not proof of non-mutation; the service uses a non-executing reference.
    public const bool WorkspaceUpgradeDryRunSupported = true;
    public const string WorkspaceUpgradeDryRunUnsupportedMessage =
        "Workspace upgrade preview is unavailable: non-mutation has not been established for this CLI specimen. " +
        "No upgrade command was run.";

    public static IReadOnlyList<string> WorkspaceUpgradeDryRunArguments { get; } =
        ["upgrade", "--dry-run"];

    public static IReadOnlyList<string> WorkspaceUpgradeApplyArguments { get; } =
        ["upgrade"];

    internal static IReadOnlyList<string> BuildWorkspaceUpgradePreviewArguments(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count != 2 || arguments[0] != "upgrade" || arguments[1] != "--dry-run")
            throw new ArgumentException(
                "Only ordinary upgrade --dry-run is allowed for preview; migration, self-upgrade and other flags are excluded.",
                nameof(arguments));
        return ["upgrade", "--dry-run"];
    }

    public static IReadOnlyList<string> ModelsRefreshArguments { get; } =
        ["models", "refresh"];

    internal static bool SupportsWorkspaceUpgradeDryRun(string? installedVersion) {
        return SquadRuntimeCompatibility.SupportsWorkspaceUpgradeDryRunPreview(installedVersion);
    }

    internal static bool SupportsModelsRefresh(string? installedVersion) {
        return SquadRuntimeCompatibility.SupportsModelsRefresh(installedVersion);
    }

    internal static ProcessStartInfo BuildCommandStartInfo(
        ResolvedCliCandidate candidate,
        string workingDirectory,
        IReadOnlyList<string> commandArguments)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        ArgumentNullException.ThrowIfNull(commandArguments);

        if (commandArguments.FirstOrDefault() == "upgrade" && commandArguments.Contains("--dry-run"))
            commandArguments = BuildWorkspaceUpgradePreviewArguments(commandArguments);

        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory
        };
        if (commandArguments.FirstOrDefault() is "cast" or "roster")
            startInfo.Environment.Remove("SQUAD_TEAM_ROOT");

        switch (candidate.RuntimeType)
        {
            case CliRuntimeType.NpmShim:
                startInfo.FileName = "cmd.exe";
                startInfo.ArgumentList.Add("/d");
                startInfo.ArgumentList.Add("/s");
                startInfo.ArgumentList.Add("/c");
                startInfo.ArgumentList.Add(BuildCmdInvocation(candidate.ExecutablePath, commandArguments));
                break;
            case CliRuntimeType.NodeScript:
                if (string.IsNullOrWhiteSpace(candidate.EntryScriptPath))
                {
                    throw new InvalidOperationException("NodeScript runtime requires EntryScriptPath.");
                }

                startInfo.FileName = candidate.ExecutablePath;
                startInfo.ArgumentList.Add(candidate.EntryScriptPath);
                AddArgumentTokens(startInfo, commandArguments);
                break;
            case CliRuntimeType.NativeExecutable:
                startInfo.FileName = candidate.ExecutablePath;
                AddArgumentTokens(startInfo, commandArguments);
                break;
            default:
                throw new InvalidOperationException($"Unsupported CLI runtime type: {candidate.RuntimeType}.");
        }

        return startInfo;
    }

    internal static IReadOnlyList<string> BuildCastingArguments(SquadCastingRequest request) {
        var error = SquadCastingService.GetRequestBlockReason(request);
        if (error is not null)
            throw new ArgumentException(error, nameof(request));
        return request.Action switch {
            SquadCastingAction.List => ["cast"],
            SquadCastingAction.Add => ["cast", "--name", request.Name!.Trim(), "--role", request.Role!.Trim()],
            SquadCastingAction.AddBuiltIn or SquadCastingAction.RemoveBuiltIn => request.DryRun
                ? ["roster", request.Action == SquadCastingAction.AddBuiltIn ? "add" : "remove", request.Name!, "--dry-run"]
                : ["roster", request.Action == SquadCastingAction.AddBuiltIn ? "add" : "remove", request.Name!],
            _ => throw new ArgumentException("No verified casting operation.", nameof(request))
        };
    }

    internal static ProcessStartInfo BuildCommandStartInfo(
        ResolvedCliCandidate candidate,
        string workingDirectory,
        params string[] commandArguments)
    {
        return BuildCommandStartInfo(candidate, workingDirectory, (IReadOnlyList<string>)commandArguments);
    }

    private static string BuildCmdInvocation(string executablePath, IReadOnlyList<string> commandArguments)
    {
        var allTokens = new List<string>(commandArguments.Count + 1) { executablePath };
        allTokens.AddRange(commandArguments);
        return string.Join(" ", allTokens.Select(CliCmdEscaping.CmdQuoteToken));
    }

    private static void AddArgumentTokens(ProcessStartInfo startInfo, IReadOnlyList<string> commandArguments)
    {
        foreach (var argument in commandArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
    }
}

internal sealed record SquadCliCommandDefinition(
    string FileName,
    string Arguments,
    string DisplayName);

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;

namespace SquadDash;

internal sealed record WorkspaceIssuePresentation(
    string Title,
    string Message,
    string? DetailText = null,
    bool ShowInstallButton = false,
    bool ShowDoctorButton = false,
    string? HelpButtonLabel = null,
    string? HelpWindowTitle = null,
    string? HelpWindowContent = null,
    WorkspaceIssueAction? Action = null,
    WorkspaceIssueAction? SecondaryAction = null,
    WorkspaceIssueExternalLink? PrimaryLink = null,
    WorkspaceIssueExternalLink? SecondaryLink = null);

internal sealed record WorkspaceIssueAction(string Label, WorkspaceIssueActionKind Kind, string? Argument = null);
internal sealed record WorkspaceIssueExternalLink(string Label, string Url);

internal enum WorkspaceIssueActionKind {
    None,
    CopyText,
    LaunchPowerShellCommand,
    SwitchModelToAuto
}

internal static class WorkspaceIssueFactory {
    private const string PowerShellInstallCommand =
        "winget install --id Microsoft.PowerShell --source winget --accept-source-agreements --accept-package-agreements --disable-interactivity";
    private const string PowerShellInstallDocsUrl =
        "https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows?view=powershell-7.5";
    private const string PowerShellReleasesUrl =
        "https://github.com/PowerShell/PowerShell/releases";

    public static bool IsPowerShellAvailable() => IsCommandAvailable("pwsh");

    public static bool IsMissingPowerShellIssue(WorkspaceIssuePresentation? issue) {
        return issue is not null &&
               issue.Title.Contains("PowerShell 7", StringComparison.OrdinalIgnoreCase);
    }

    public static WorkspaceIssuePresentation? CreateStartupIssue(
        SquadInstallationState? installationState,
        DeveloperStartupIssueSimulation simulation = DeveloperStartupIssueSimulation.None,
        string? applicationRoot = null) {
        if (simulation != DeveloperStartupIssueSimulation.None)
            return CreateSimulatedStartupIssue(simulation, installationState, applicationRoot);

        // No workspace is open yet — skip tool-availability checks until the user
        // selects a folder.  Node.js may not be on the *process* PATH when the app is
        // launched from Explorer (shell extension / context menu), even when it is
        // installed system-wide.  Showing a "Node.js missing" banner before any work
        // has been requested is premature and confusing on a fresh launch.
        if (installationState is null)
            return null;

        if (installationState.RequiresReadOnly) {
            var castingOnly = installationState.WorkspaceLayout?.RequiresReadOnly != true &&
                              installationState.MutationSafety?.ProtectCasting == true;
            var diagnostic = installationState.MutationSafety?.Diagnostic ??
                             installationState.WorkspaceLayout?.Config.Diagnostic ??
                             installationState.SquadResolutionReason ??
                             "Workspace state could not be safely resolved.";
            return new WorkspaceIssuePresentation(
                Title: castingOnly
                    ? "Squad casting changes are disabled"
                    : "Squad workspace state is read-only",
                Message: diagnostic,
                DetailText: castingOnly
                    ? "Normal prompts, non-protected file edits, builds, Git, and delegation remain available. SquadDash will not change casting, roster, membership, or agent charter files. Opening changed no files."
                    : "SquadDash can inspect this workspace but will not change its Squad state. No automatic repair is available for this condition. Opening did not initialize, migrate, or repair any files.",
                HelpButtonLabel: "View Details",
                HelpWindowTitle: castingOnly
                    ? "Squad Casting Protection Details"
                    : "Squad Workspace State Details",
                HelpWindowContent: SquadInstallDiagnosticsFormatter.Build(installationState));
        }

        if (ShouldCheckNodeTooling(installationState)) {
            var missingTools = GetMissingTools();
            if (missingTools.Length > 0) {
                var toolList = string.Join(", ", missingTools);
                return new WorkspaceIssuePresentation(
                    Title: "Node.js tooling is missing",
                    Message: $"SquadDash needs {toolList} on PATH before it can install or run Squad in this repo.",
                    DetailText: "Install a current Node.js LTS release, then restart SquadDash.",
                    HelpButtonLabel: "View Setup Steps",
                    HelpWindowTitle: "Node.js Setup",
                    HelpWindowContent: BuildMissingToolHelpText(missingTools),
                    PrimaryLink: new WorkspaceIssueExternalLink("Node.js Downloads", "https://nodejs.org/en/download"));
            }
        }
        if (!IsPowerShellAvailable()) {
            return CreateMissingPowerShellIssue();
        }

        if (installationState.IsSquadInstalledForActiveDirectory)
            return null;

        if (!installationState.IsWorkspaceInitialized && installationState.HasLocalCliCommand) {
            if (installationState.RuntimeAssessment?.Lane == SquadRuntimeLane.Two) {
                return new WorkspaceIssuePresentation(
                    Title: "Squad CLI available; workspace initialization unavailable",
                    Message: SquadInstallerService.TwoXInitializationUnavailableMessage,
                    DetailText: "Acquiring the CLI does not initialize this folder. Existing workspaces and explicit CLI selections have not been changed.",
                    HelpButtonLabel: "View Diagnostics",
                    HelpWindowTitle: "Squad Workspace Diagnostics",
                    HelpWindowContent: SquadInstallDiagnosticsFormatter.Build(installationState));
            }
            return new WorkspaceIssuePresentation(
                Title: "Initialize Squad workspace for this folder",
                Message: $"Squad CLI is already available ({DescribeCliSource(installationState.DetectedCliSource)}), but this repo has not been initialized yet.",
                DetailText: "Click Install Squad to run workspace initialization for this folder.",
                ShowInstallButton: true,
                HelpButtonLabel: "What Install Does",
                HelpWindowTitle: "Initialize Squad",
                HelpWindowContent: BuildInitializeWorkspaceHelpText(installationState));
        }

        if (installationState.IsWorkspaceInitialized && !installationState.HasLocalCliCommand) {
            return new WorkspaceIssuePresentation(
                Title: "Finish installing Squad for this folder",
                Message: "This repo already has a .squad workspace, but the Squad CLI command is unavailable.",
                DetailText: "Install Squad to repair the CLI setup, then retry your prompt.",
                ShowInstallButton: true,
                HelpButtonLabel: "View Repair Steps",
                HelpWindowTitle: "Finish Installing Squad",
                HelpWindowContent: BuildPartialInstallHelpText(installationState));
        }

        return new WorkspaceIssuePresentation(
            Title: "The Squad CLI isn't installed in this folder yet",
            Message: "This repo needs Squad setup before prompts can run here.",
            DetailText: $"Install Squad acquires CLI {SquadAcquisitionPolicy.NpmVersion} only. Workspace initialization remains unavailable for 2.x.",
            ShowInstallButton: true,
            HelpButtonLabel: "What Install Does",
            HelpWindowTitle: "Install Squad",
            HelpWindowContent: BuildFreshInstallHelpText(installationState));
    }

    public static WorkspaceIssuePresentation CreateRuntimeIssue(
        string errorMessage,
        SquadInstallationState? installationState,
        string? applicationRoot = null) {
        var normalizedMessage = errorMessage ?? string.Empty;

        if (IsMissingPowerShellError(normalizedMessage)) {
            return CreateMissingPowerShellIssue();
        }

        if (normalizedMessage.Contains(
                "GitHub Copilot authentication lookup failed with HTTP",
                StringComparison.OrdinalIgnoreCase)) {
            return new WorkspaceIssuePresentation(
                Title: "GitHub Copilot is temporarily unavailable",
                Message: "SquadDash found the local Copilot sign-in, but GitHub could not complete authentication verification.",
                DetailText: "Wait briefly, then click Retry Validation. You do not need to sign in again or restart SquadDash.",
                HelpButtonLabel: "View Details",
                HelpWindowTitle: "GitHub Copilot Service Availability",
                HelpWindowContent: BuildCopilotServiceFailureHelpText(normalizedMessage),
                PrimaryLink: new WorkspaceIssueExternalLink("GitHub Status", "https://www.githubstatus.com/"));
        }

        if (normalizedMessage.Contains(
                "Session was not created with authentication info or custom provider",
                StringComparison.OrdinalIgnoreCase)) {
            var copilotLoginCommand = BuildCopilotLoginCommand(installationState);
            return new WorkspaceIssuePresentation(
                Title: "GitHub Copilot authentication could not be confirmed",
                Message: "The local Copilot CLI could not establish an authenticated session for this request.",
                DetailText: "If you just signed in, return to SquadDash and retry. SquadDash will reload this instance's Copilot connection automatically.",
                HelpButtonLabel: "View Sign-in Steps",
                HelpWindowTitle: "GitHub Copilot Sign-in",
                HelpWindowContent: BuildCopilotAuthHelpText(copilotLoginCommand),
                Action: copilotLoginCommand is null
                    ? null
                    : new WorkspaceIssueAction(
                        "Sign in to Copilot",
                        WorkspaceIssueActionKind.LaunchPowerShellCommand,
                        copilotLoginCommand),
                PrimaryLink: new WorkspaceIssueExternalLink("Copilot Docs", "https://docs.github.com/copilot"),
                SecondaryLink: new WorkspaceIssueExternalLink("GitHub Copilot", "https://github.com/features/copilot"));
        }

        if (normalizedMessage.Contains("is not available", StringComparison.OrdinalIgnoreCase) &&
            (normalizedMessage.Contains("Model", StringComparison.OrdinalIgnoreCase) ||
             normalizedMessage.Contains("session.create", StringComparison.OrdinalIgnoreCase))) {
            return new WorkspaceIssuePresentation(
                Title: "The selected model is not available",
                Message: "The model you selected isn't available from GitHub Copilot right now.",
                DetailText: "Switch to 'auto' to let Copilot choose an available model, then retry the prompt.",
                HelpButtonLabel: "View Diagnostics",
                HelpWindowTitle: "Model Unavailable",
                HelpWindowContent: BuildModelUnavailableHelpText(normalizedMessage),
                Action: new WorkspaceIssueAction("Switch Model to Auto", WorkspaceIssueActionKind.SwitchModelToAuto));
        }

        if (IsBuildOutputLockError(normalizedMessage)) {
            var buildCommand = BuildRebuildCommand(applicationRoot);
            return new WorkspaceIssuePresentation(
                Title: "Build couldn't update temp files",
                Message: "The current build environment could not replace temporary files under SquadDash\\obj.",
                DetailText: "Run the build check in a normal PowerShell window to confirm whether this is a local environment restriction or a real file lock.",
                HelpButtonLabel: "View Rebuild Steps",
                HelpWindowTitle: "Rebuild Diagnostics",
                HelpWindowContent: BuildBuildLockHelpText(normalizedMessage, buildCommand),
                Action: new WorkspaceIssueAction("Run Build in PowerShell", WorkspaceIssueActionKind.LaunchPowerShellCommand, buildCommand),
                SecondaryAction: new WorkspaceIssueAction("Copy Build Command", WorkspaceIssueActionKind.CopyText, buildCommand));
        }

        if (normalizedMessage.Contains("Error parsing:", StringComparison.OrdinalIgnoreCase) ||
            normalizedMessage.Contains("vscode-jsonrpc", StringComparison.OrdinalIgnoreCase) ||
            normalizedMessage.Contains("tsx", StringComparison.OrdinalIgnoreCase)) {
            return new WorkspaceIssuePresentation(
                Title: "The bundled Squad SDK needs repair",
                Message: "A bundled Node dependency failed before the prompt could complete.",
                DetailText: "Use the repair steps below, then restart SquadDash and retry.",
                HelpButtonLabel: "View Repair Steps",
                HelpWindowTitle: "Bundled SDK Repair",
                HelpWindowContent: BuildBundledSdkRepairHelpText(normalizedMessage));
        }

        if (normalizedMessage.Contains("dependencies were not found under", StringComparison.OrdinalIgnoreCase) ||
            normalizedMessage.Contains("compatibility repair failed", StringComparison.OrdinalIgnoreCase)) {
            return new WorkspaceIssuePresentation(
                Title: "Bundled Squad SDK files are missing or damaged",
                Message: "SquadDash couldn't prepare its bundled SDK runtime on this machine.",
                DetailText: "Rebuild the app and verify the bundled SDK dependencies are present.",
                HelpButtonLabel: "View Repair Steps",
                HelpWindowTitle: "Bundled SDK Repair",
                HelpWindowContent: BuildBundledSdkRepairHelpText(normalizedMessage));
        }

        var providerFailure = ProviderFailurePresentation.Analyze(normalizedMessage);
        if (providerFailure.Category == ProviderFailureCategory.Timeout) {
            return new WorkspaceIssuePresentation(
                Title: providerFailure.Title,
                Message: providerFailure.Explanation,
                DetailText: "SquadDash can preserve partial edits and agent output and resume only the unfinished work.",
                HelpButtonLabel: "View Timeout Details",
                HelpWindowTitle: "Provider Timeout Diagnostics",
                HelpWindowContent: BuildProviderTimeoutHelpText(providerFailure));
        }

        return new WorkspaceIssuePresentation(
            Title: "Squad couldn't finish that prompt",
            Message: "The prompt stopped before Squad returned a complete answer.",
            DetailText: "Review the repair steps, then retry the prompt.",
            HelpButtonLabel: "View Diagnostics",
            HelpWindowTitle: "Squad Runtime Diagnostics",
            HelpWindowContent: BuildGenericRuntimeHelpText(normalizedMessage));
    }

    public static WorkspaceIssuePresentation CreateSimulatedRuntimeIssue(
        DeveloperRuntimeIssueSimulation simulation,
        SquadInstallationState? installationState) {
        var issue = CreateRuntimeIssue(CreateSimulatedRuntimeErrorMessage(simulation), installationState);
        return issue with {
            Title = $"Preview: {issue.Title}",
            DetailText = BuildSimulatedDetailText(issue.DetailText),
            ShowDoctorButton = false,
            ShowInstallButton = false
        };
    }

    public static string CreateSimulatedRuntimeErrorMessage(DeveloperRuntimeIssueSimulation simulation) {
        return simulation switch {
            DeveloperRuntimeIssueSimulation.CopilotAuthRequired =>
                "Execution failed: Error: Session was not created with authentication info or custom provider",
            DeveloperRuntimeIssueSimulation.BundledSdkRepair =>
                "node:internal/modules/run_main:107 Error parsing: C:\\Source\\SquadUI\\Squad.SDK\\node_modules\\vscode-jsonrpc\\package.json",
            DeveloperRuntimeIssueSimulation.BuildTempFiles =>
                "Access to the path 'C:\\Source\\SquadUI\\SquadDash\\obj\\Debug\\net10.0-windows\\SquadDash.tmp' is denied.",
            DeveloperRuntimeIssueSimulation.GenericRuntimeFailure =>
                "The Squad SDK process exited before the prompt completed.",
            _ => "The Squad SDK process exited before the prompt completed."
        };
    }

    private static WorkspaceIssuePresentation CreateSimulatedStartupIssue(
        DeveloperStartupIssueSimulation simulation,
        SquadInstallationState? installationState,
        string? applicationRoot = null) {
        return simulation switch {
            DeveloperStartupIssueSimulation.MissingNodeTooling =>
                new WorkspaceIssuePresentation(
                    Title: "Preview: Node.js tooling is missing",
                    Message: "SquadDash needs node, npm, and npx on PATH before it can install or run Squad in this repo.",
                    DetailText: BuildSimulatedDetailText("Install a current Node.js LTS release, then restart SquadDash."),
                    HelpButtonLabel: "View Setup Steps",
                    HelpWindowTitle: "Node.js Setup",
                    HelpWindowContent: BuildMissingToolHelpText(["node", "npm", "npx"]),
                    PrimaryLink: new WorkspaceIssueExternalLink("Node.js Downloads", "https://nodejs.org/en/download")),
            DeveloperStartupIssueSimulation.SquadNotInstalled =>
                new WorkspaceIssuePresentation(
                    Title: "Preview: Squad isn't installed for this folder yet",
                    Message: "This repo needs a workspace-local Squad setup before prompts can run here.",
                    DetailText: BuildSimulatedDetailText(
                        installationState?.HasPackageManifest == true
                            ? "Install Squad to create the missing .squad files and finish setup."
                            : "Install Squad to create package.json, install the local CLI, and initialize .squad."),
                    ShowInstallButton: true,
                    HelpButtonLabel: "What Install Does",
                    HelpWindowTitle: "Install Squad",
                    HelpWindowContent: BuildFreshInstallHelpText(installationState ?? CreateSimulationInstallationState(applicationRoot))),
            DeveloperStartupIssueSimulation.PartialSquadInstall =>
                new WorkspaceIssuePresentation(
                    Title: "Preview: Finish installing Squad for this folder",
                    Message: "This repo already has a .squad workspace, but the local Squad CLI is still missing.",
                    DetailText: BuildSimulatedDetailText("Install Squad to add the workspace-local CLI, then retry your prompt."),
                    ShowInstallButton: true,
                    HelpButtonLabel: "View Repair Steps",
                    HelpWindowTitle: "Finish Installing Squad",
                    HelpWindowContent: BuildPartialInstallHelpText(installationState ?? CreateSimulationInstallationState(applicationRoot))),
            _ => null!
        };
    }

    private static string[] GetMissingTools() {
        return new[] { "node", "npm", "npx" }
            .Where(tool => !IsCommandAvailable(tool))
            .ToArray();
    }

    private static string BuildSimulatedDetailText(string? detailText) {
        const string simulationNotice = "Developer simulation is active.";
        return string.IsNullOrWhiteSpace(detailText)
            ? simulationNotice
            : $"{detailText} {simulationNotice}";
    }

    private static bool IsCommandAvailable(string commandName) {
        var extensions = Path.HasExtension(commandName)
            ? new[] { string.Empty }
            : (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var directory in EnumerateSearchDirectories()) {
            if (Path.HasExtension(commandName)) {
                if (File.Exists(Path.Combine(directory, commandName)))
                    return true;

                continue;
            }

            foreach (var extension in extensions) {
                if (File.Exists(Path.Combine(directory, commandName + extension)))
                    return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> EnumerateSearchDirectories() {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var scope in new[] {
                     EnvironmentVariableTarget.Process,
                     EnvironmentVariableTarget.User,
                     EnvironmentVariableTarget.Machine
                 }) {
            var pathValue = Environment.GetEnvironmentVariable("PATH", scope);
            if (string.IsNullOrWhiteSpace(pathValue))
                continue;

            foreach (var rawDirectory in pathValue.Split(
                         Path.PathSeparator,
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                var directory = rawDirectory.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                    continue;

                var normalized = NormalizeDirectory(directory);
                if (seen.Add(normalized))
                    yield return normalized;
            }
        }

        // Also probe well-known Node.js install locations.  When SquadDash is launched
        // from Explorer (context-menu shell extension) the child process may not inherit
        // the user's full PATH, so the PATH scan above can miss a valid Node.js install.
        // These directories are checked unconditionally — they are simply skipped when
        // they do not exist on the current machine.
        var pf   = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var wellKnownNodeDirs = new[] {
            // Standard Node.js Windows installer (adds to Machine PATH, but process PATH
            // from Explorer may not reflect it until Explorer is restarted).
            Path.Combine(pf,   "nodejs"),
            Path.Combine(pfx86, "nodejs"),
            // nvm-windows places the active symlink here and adds it to User PATH.
            Path.Combine(appData, "nvm"),
            // Volta (a popular Node.js version manager) installs shims here.
            Path.Combine(localAppData, "Volta", "bin"),
            // fnm (Fast Node Manager) default install location.
            Path.Combine(localAppData, "fnm"),
        };

        foreach (var dir in wellKnownNodeDirs) {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;
            var normalized = NormalizeDirectory(dir);
            if (seen.Add(normalized))
                yield return normalized;
        }
    }

    private static string NormalizeDirectory(string directory) {
        return Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string BuildMissingToolHelpText(IReadOnlyList<string> missingTools) {
        var builder = new StringBuilder();
        builder.AppendLine("SquadDash could not find the required Node.js tools on PATH.");
        builder.AppendLine();
        builder.AppendLine("Missing:");
        builder.AppendLine(string.Join(", ", missingTools));
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("1. Install a current Node.js LTS release on this machine.");
        builder.AppendLine("2. Close every SquadDash window.");
        builder.AppendLine("3. Open a new terminal so PATH refreshes.");
        builder.AppendLine("4. Restart SquadDash and try again.");
        return builder.ToString().TrimEnd();
    }

    private static string BuildFreshInstallHelpText(SquadInstallationState installationState) {
        var builder = new StringBuilder();
        builder.AppendLine($"Folder: {installationState.ActiveDirectory}");
        builder.AppendLine();
        builder.AppendLine("Install Squad will:");
        builder.AppendLine("1. Reuse an existing selected CLI without replacing it.");
        builder.AppendLine($"2. If no CLI is present, acquire exact npm CLI {SquadAcquisitionPolicy.NpmVersion}; native acquisition remains blocked.");
        builder.AppendLine("3. Acquisition does not initialize .squad. Workspace initialization remains unavailable for 2.x because vanilla init can modify external-host state.");
        return builder.ToString().TrimEnd();
    }

    private static string BuildPartialInstallHelpText(SquadInstallationState installationState) {
        var builder = new StringBuilder();
        builder.AppendLine($"Folder: {installationState.ActiveDirectory}");
        builder.AppendLine();
        builder.AppendLine("This repo already has .squad files, but Squad CLI execution is unavailable.");
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("1. Click Install Squad to repair the current CLI path.");
        builder.AppendLine("2. If Install Squad still fails, use Cleanup > Run Squad Doctor to inspect the local setup.");
        builder.AppendLine("3. Retry the prompt after repair completes.");
        return builder.ToString().TrimEnd();
    }

    private static string BuildInitializeWorkspaceHelpText(SquadInstallationState installationState) {
        var builder = new StringBuilder();
        builder.AppendLine($"Folder: {installationState.ActiveDirectory}");
        builder.AppendLine();
        builder.AppendLine($"Detected CLI source: {DescribeCliSource(installationState.DetectedCliSource)}");
        builder.AppendLine();
        builder.AppendLine("Install Squad will:");
        builder.AppendLine("1. Reuse the detected CLI.");
        builder.AppendLine("2. Run Squad initialization for this workspace.");
        builder.AppendLine("3. Create required .squad files so prompts can run.");
        return builder.ToString().TrimEnd();
    }

    private static string BuildCopilotAuthHelpText(string? loginCommand) {
        var builder = new StringBuilder();
        builder.AppendLine("SquadDash uses the local GitHub Copilot CLI credential on this machine. A successful `gh auth status` does not necessarily mean that Copilot CLI is signed in.");
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("1. If you just completed sign-in, return to SquadDash and click Retry Validation. SquadDash reloads this instance's Copilot connection automatically.");
        builder.AppendLine("2. If authentication still cannot be confirmed, click Sign in to Copilot, or run this command in PowerShell:");
        builder.AppendLine(loginCommand ?? ".\\node_modules\\.bin\\copilot.cmd login");
        builder.AppendLine("3. Complete the GitHub device sign-in flow.");
        builder.AppendLine("4. Return to SquadDash and click Retry Validation. No application restart is required, and completed implementation work will not run again.");
        return builder.ToString().TrimEnd();
    }

    private static string BuildCopilotServiceFailureHelpText(string rawError) {
        var builder = new StringBuilder();
        builder.AppendLine("Your Copilot device sign-in completed, but GitHub temporarily could not verify it.");
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("1. Wait briefly.");
        builder.AppendLine("2. Click Retry Validation. SquadDash refreshes this instance's Copilot connection automatically.");
        builder.AppendLine("3. If the service failure continues, check GitHub Status. Do not repeat sign-in unless SquadDash later reports that no credential is available.");
        builder.AppendLine();
        builder.AppendLine("Technical detail");
        builder.AppendLine(rawError);
        return builder.ToString().TrimEnd();
    }

    private static string? BuildCopilotLoginCommand(SquadInstallationState? installationState) {
        if (installationState is null || string.IsNullOrWhiteSpace(installationState.ActiveDirectory))
            return null;
        var command = Path.Combine(
            installationState.ActiveDirectory,
            "node_modules",
            ".bin",
            "copilot.cmd");
        if (!File.Exists(command))
            return null;
        return $"& '{command.Replace("'", "''", StringComparison.Ordinal)}' login";
    }

    private static WorkspaceIssuePresentation CreateMissingPowerShellIssue() {
        return new WorkspaceIssuePresentation(
            Title: "PowerShell 7 is required on this machine",
            Message: "Some Squad tasks need PowerShell 7+ (`pwsh.exe`), but SquadDash couldn't find it on PATH.",
            DetailText: "Install PowerShell 7, then restart SquadDash and retry the task.",
            HelpButtonLabel: "View Install Steps",
            HelpWindowTitle: "Install PowerShell 7",
            HelpWindowContent: BuildMissingPowerShellHelpText(),
            Action: new WorkspaceIssueAction("Install PowerShell 7", WorkspaceIssueActionKind.LaunchPowerShellCommand, PowerShellInstallCommand),
            SecondaryAction: new WorkspaceIssueAction("Copy Install Command", WorkspaceIssueActionKind.CopyText, PowerShellInstallCommand),
            PrimaryLink: new WorkspaceIssueExternalLink("PowerShell Install Docs", PowerShellInstallDocsUrl),
            SecondaryLink: new WorkspaceIssueExternalLink("PowerShell Releases", PowerShellReleasesUrl));
    }

    private static string BuildMissingPowerShellHelpText() {
        var builder = new StringBuilder();
        builder.AppendLine("SquadDash could not find PowerShell 7+ (`pwsh.exe`) on PATH.");
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("1. Click Install PowerShell 7 to start the standard Windows install.");
        builder.AppendLine("2. If you prefer to run it yourself, use this command:");
        builder.AppendLine(PowerShellInstallCommand);
        builder.AppendLine("3. Close every SquadDash window after the install finishes.");
        builder.AppendLine("4. Open SquadDash again and retry the task.");
        return builder.ToString().TrimEnd();
    }

    private static string BuildBundledSdkRepairHelpText(string rawError) {
        var builder = new StringBuilder();
        builder.AppendLine("The bundled SDK runtime failed before your prompt could finish.");
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("1. Close every SquadDash window.");
        builder.AppendLine("2. Rebuild and relaunch SquadDash from this repo.");
        builder.AppendLine("3. If the error persists, reinstall dependencies in the bundled SDK folder and rebuild again.");
        builder.AppendLine();
        builder.AppendLine("Raw error");
        builder.AppendLine(rawError);
        return builder.ToString().TrimEnd();
    }

    private static string BuildGenericRuntimeHelpText(string rawError) {
        var builder = new StringBuilder();
        builder.AppendLine("SquadDash started the prompt, but the runtime stopped before the answer completed.");
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("1. Retry the prompt once.");
        builder.AppendLine("2. If it fails again, use Cleanup > Run Squad Doctor.");
        builder.AppendLine("3. Review the raw error below for the exact failing component.");
        builder.AppendLine();
        builder.AppendLine("Raw error");
        builder.AppendLine(rawError);
        return builder.ToString().TrimEnd();
    }

    private static string BuildProviderTimeoutHelpText(ProviderFailurePresentation failure) {
        var builder = new StringBuilder();
        builder.AppendLine(failure.Explanation);
        builder.AppendLine();
        builder.AppendLine("What this means");
        builder.AppendLine("The allowed request window elapsed before the provider session became idle. Work already performed by agents or tools may still be usable.");
        builder.AppendLine("A timeout alone is not evidence that the model exhausted its token budget, context window, or account quota. SquadDash classifies those conditions separately when they appear in the provider error.");
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("Use the recovery action in the transcript to inspect and continue the same request without discarding partial work.");
        builder.AppendLine();
        builder.AppendLine("Raw error");
        builder.AppendLine(failure.RawError);
        return builder.ToString().TrimEnd();
    }

    private static bool IsBuildOutputLockError(string errorMessage) {
        return errorMessage.Contains("Access to the path", StringComparison.OrdinalIgnoreCase) &&
               errorMessage.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase) &&
               errorMessage.Contains(".tmp", StringComparison.OrdinalIgnoreCase) &&
               errorMessage.Contains("denied", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMissingPowerShellError(string errorMessage) {
        return errorMessage.Contains("pwsh.exe", StringComparison.OrdinalIgnoreCase) &&
               (errorMessage.Contains("PowerShell 6+", StringComparison.OrdinalIgnoreCase) ||
                errorMessage.Contains("PowerShell 7", StringComparison.OrdinalIgnoreCase) ||
                errorMessage.Contains("not available in this environment", StringComparison.OrdinalIgnoreCase) ||
                errorMessage.Contains("isn't installed on this machine", StringComparison.OrdinalIgnoreCase));
    }

    private static SquadInstallationState CreateSimulationInstallationState(string? applicationRoot = null) {
        var folder = applicationRoot ?? string.Empty;
        return new SquadInstallationState(
            folder,
            Path.Combine(folder, ".squad"),
            Path.Combine(folder, ".squad", "team.md"),
            Path.Combine(folder, "package.json"),
            Path.Combine(folder, "node_modules", ".bin", "squad.cmd"),
            IsWorkspaceInitialized: false,
            HasPackageManifest: true,
            HasLocalCliCommand: false,
            IsSquadInstalledForActiveDirectory: false);
    }

    private static string BuildRebuildCommand(string? applicationRoot = null) {
        var solutionPath = Path.Combine(applicationRoot ?? string.Empty, "squad-dash.slnx");
        return $"dotnet build \"{solutionPath}\" --no-restore -verbosity:quiet";
    }

    private static string BuildBuildLockHelpText(string rawError, string buildCommand) {
        var builder = new StringBuilder();
        builder.AppendLine("The build did not fail because of PowerShell syntax.");
        builder.AppendLine("It failed while trying to replace temporary files under SquadDash\\obj.");
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("1. Click Run Build in PowerShell to open a normal terminal and run the verification build automatically.");
        builder.AppendLine("2. If you prefer to run it yourself, use this command:");
        builder.AppendLine(buildCommand);
        builder.AppendLine("3. If that succeeds, the original failure came from the restricted build environment, not from SquadDash itself.");
        builder.AppendLine("4. If it still fails in normal PowerShell, then inspect running dotnet or MSBuild processes and retry.");
        builder.AppendLine();
        builder.AppendLine("Raw error");
        builder.AppendLine(rawError);
        return builder.ToString().TrimEnd();
    }

    private static string BuildModelUnavailableHelpText(string rawError) {
        var builder = new StringBuilder();
        builder.AppendLine("The model you selected isn't available from GitHub Copilot.");
        builder.AppendLine();
        builder.AppendLine("What to do");
        builder.AppendLine("1. Retry the prompt once.");
        builder.AppendLine("2. If it fails again, use Cleanup > Run Squad Doctor.");
        builder.AppendLine("3. Click 'Switch Model to Auto' to change the model to 'auto' and let Copilot choose an available model.");
        builder.AppendLine();
        builder.AppendLine("Raw error");
        builder.AppendLine(rawError);
        return builder.ToString().TrimEnd();
    }

    internal static bool ShouldCheckNodeTooling(SquadInstallationState installationState) {
        return installationState.DetectedCliSource is CliInstallSource.WorkspaceNpm or CliInstallSource.GlobalNpm;
    }

    private static string DescribeCliSource(CliInstallSource source) {
        return source switch {
            CliInstallSource.WorkspaceNpm => "workspace npm",
            CliInstallSource.GlobalNpm => "global npm",
            CliInstallSource.NativeWinget => "native (winget)",
            CliInstallSource.NativeOther => "native",
            CliInstallSource.Custom => "custom",
            _ => "unknown"
        };
    }

}

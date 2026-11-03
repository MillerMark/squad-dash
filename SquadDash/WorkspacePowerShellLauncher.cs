using System;
using System.Diagnostics;

namespace SquadDash;

/// <summary>
/// Builds and launches the interactive PowerShell 7 console exposed by the workspace menu.
/// Keeping process selection here prevents the UI from accidentally falling back to Windows
/// PowerShell 5.1, which is installed side-by-side as powershell.exe.
/// </summary>
internal static class WorkspacePowerShellLauncher
{
    internal static ProcessStartInfo CreateStartInfo(string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        return new ProcessStartInfo
        {
            FileName = "pwsh.exe",
            Arguments = "-NoExit",
            WorkingDirectory = workingDirectory,
            UseShellExecute = true,
        };
    }

    internal static Process? Launch(string workingDirectory) =>
        Process.Start(CreateStartInfo(workingDirectory));
}

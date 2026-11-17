#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Panes', 'Selection', 'DeletionRecency', 'Migration', 'QueuedTargets', 'DraftRouting', 'Navigation', 'PanelLifecycle', 'ContextPressure', 'ContextMenus', 'ContextBoundary', 'ContextRestartFailure')]
    [string]$Scenario,
    [switch]$Reset,
    [switch]$Cleanup,
    [switch]$ValidateOnly
)

$ErrorActionPreference = 'Stop'
if ($Reset -and $Cleanup) { throw 'Reset and Cleanup are mutually exclusive.' }
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\')
$output = Join-Path $root $(if ($Scenario.StartsWith('Context')) { 'artifacts\context-review-build' } else { 'SquadDash\bin\Debug\net10.0-windows' })
$exe = Join-Path $output 'SquadDash.App.exe'
$dll = Join-Path $output 'SquadDash.App.dll'
foreach ($path in @($exe, $dll,
        (Join-Path $output 'SquadDash.App.runtimeconfig.json'),
        (Join-Path $output 'SquadDash.App.deps.json'),
        (Join-Path $root 'docs\workstreams\legacy-review.json'),
        (Join-Path $root 'squad-dash.slnx'))) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Prepared review build/input missing: $path. Build SquadDash before launching."
    }
}
# Reject the older, non-isolated executable rather than falling back to a launcher.
if (-not [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($dll)).Contains('WorkstreamReviewSession')) {
    throw 'The prepared assembly does not contain the review profile infrastructure. Rebuild it first.'
}
$profile = Join-Path $root "artifacts\workstream-review-profiles\$Scenario"
Write-Output "Application root: $root"
Write-Output "REVIEW PROFILE: $profile"
Write-Output "Scenario: $Scenario; assembly SHA256: $((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash)"
if ($ValidateOnly) { return }

$start = [Diagnostics.ProcessStartInfo]::new($exe)
$start.UseShellExecute = $false
$start.WorkingDirectory = $root
foreach ($arg in @('--app-root', $root, '--workstream-review-profile', $profile, '--workstream-review-scenario', $Scenario)) {
    $start.ArgumentList.Add($arg)
}
if ($Reset) { $start.ArgumentList.Add('--workstream-review-reset') }
if ($Cleanup) { $start.ArgumentList.Add('--workstream-review-cleanup') }
$process = [Diagnostics.Process]::Start($start)
if ($Cleanup) {
    if (-not $process.WaitForExit(30000)) {
        throw "Review cleanup did not exit. Inspect and close process $($process.Id); no other process was changed."
    }
    if ($process.ExitCode -ne 0) { throw "Review cleanup failed (exit $($process.ExitCode))." }
    Write-Output 'Owned scenario state removed. Other scenarios and user workspaces were not changed.'
    return
}
if (-not $process.WaitForInputIdle(30000)) {
    throw "Review process $($process.Id) did not become input-ready. No process was terminated."
}
$deadline = [DateTime]::UtcNow.AddSeconds(30)
do {
    Start-Sleep -Milliseconds 200
    $process.Refresh()
    if ($process.HasExited -or $process.MainWindowTitle -eq 'SquadDash Startup Failed') { break }
} until ($process.MainWindowTitle -like "*REVIEW PROFILE - $Scenario*" -or [DateTime]::UtcNow -ge $deadline)
if ($process.HasExited) { throw 'Review process exited. Do not use an unrelated window for this review.' }
if ($process.MainWindowTitle -notlike "*REVIEW PROFILE - $Scenario*") {
    throw "Review startup was not confirmed. Inspect and close process $($process.Id) ($($process.MainWindowTitle)); do not use another window."
}
if (-not [string]::Equals($process.MainModule.FileName, $exe, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Review executable does not match the prepared build.'
}
Write-Output "Review process: $($process.Id). Close before Reset/Cleanup. Re-run this command without Reset to preserve edits."

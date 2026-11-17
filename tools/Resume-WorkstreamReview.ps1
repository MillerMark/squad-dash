#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Panes', 'Selection', 'DeletionRecency', 'Migration', 'QueuedTargets', 'DraftRouting', 'Navigation', 'PanelLifecycle', 'ContextPressure', 'ContextMenus', 'ContextBoundary', 'ContextRestartFailure')]
    [string]$Scenario,
    [Parameter(Mandatory)]
    [ValidateRange(1, 2147483647)]
    [int]$WaitForProcessId,
    [switch]$Reset
)

$ErrorActionPreference = 'Stop'
$process = Get-Process -Id $WaitForProcessId -ErrorAction SilentlyContinue
if ($null -ne $process) {
    $relative = if ($Scenario.StartsWith('Context')) { '..\artifacts\context-review-build\SquadDash.App.exe' } else { '..\SquadDash\bin\Debug\net10.0-windows\SquadDash.App.exe' }
    $expected = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $relative))
    if (-not [string]::Equals($process.Path, $expected, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The closing process is not the prepared review application.'
    }
    $process.WaitForExit()
}
& (Join-Path $PSScriptRoot 'Open-WorkstreamReview.ps1') -Scenario $Scenario -Reset:$Reset

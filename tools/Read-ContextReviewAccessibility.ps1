#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('ContextPressure', 'ContextMenus', 'ContextBoundary', 'ContextRestartFailure')]
    [string]$Scenario,
    [switch]$Boundary
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\')
$expected = Join-Path $root 'artifacts\context-review-build\SquadDash.App.exe'
$processes = @(Get-Process | Where-Object {
    $_.MainWindowTitle -like "*REVIEW PROFILE - $Scenario*" -and
    $_.MainModule.FileName -eq $expected
})
if ($processes.Count -ne 1) {
    throw "Open exactly one prepared $Scenario review application before inspecting accessibility."
}
$process = $processes[0]
$desktop = [Windows.Automation.AutomationElement]::RootElement
$owner = New-Object Windows.Automation.PropertyCondition(
    [Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
$windows = $desktop.FindAll([Windows.Automation.TreeScope]::Children, $owner)
$id = if ($Boundary) { 'ContextBoundary' } else { 'ContextPressureIndicator' }
$condition = New-Object Windows.Automation.PropertyCondition(
    [Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
$found = @()
foreach ($window in $windows) {
    foreach ($element in $window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
        if (-not $element.Current.IsOffscreen) { $found += $element }
    }
}
if ($found.Count -ne 1) {
    throw "Expected one visible $id. Widen the review window or choose Edit > Jump to Context Boundary, then retry."
}
$current = $found[0].Current
[PSCustomObject]@{
    ProcessId = $process.Id
    AutomationId = $current.AutomationId
    Name = $current.Name
    HelpText = $current.HelpText
    Bounds = $current.BoundingRectangle
} | Format-List

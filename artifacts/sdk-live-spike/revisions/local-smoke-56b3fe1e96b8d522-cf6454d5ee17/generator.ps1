#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Prepare', 'Validate', 'SelfTest', 'Cleanup')]
    [string]$Mode = 'Prepare',
    [string]$CleanupTarget,
    [string]$OwnershipId,
    [switch]$Closed,
    [switch]$EvidenceRetained
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\')
$revision = '56b3fe1e96b8d522'
$bundle = Join-Path $env:USERPROFILE "SquadDashSmoke\sdk-$revision"
$workspace = Join-Path $bundle 'workspace'
$build = Join-Path $bundle 'build'
$buildSource = Join-Path $repo 'Run\A'
$legacy = Join-Path $repo 'artifacts\sdk-live-spike'
$fixture = Join-Path $legacy 'state\legacy-012\local\project'
$inbox = Join-Path $repo '.squad\tmp\agent-artifacts\squadcompat-step7-smoke-kit.json'
$ownerName = 'SquadDash.SdkSmoke.v1'
$ownerFile = Join-Path $workspace '.squaddash-smoke-owner.json'
$utf8 = [Text.UTF8Encoding]::new($false)
$seedPaths = @('fixture-input.txt', '.squad\config.json', '.squad\team.md',
    '.squad\agents\fixture-agent\charter.md', '.squad\casting\registry.json')
$ids = @('sdk-smoke-consent', 'sdk-smoke-open', 'sdk-smoke-response', 'sdk-smoke-delegation',
    'sdk-smoke-transcript', 'sdk-smoke-continuation', 'sdk-smoke-closure')
$titles = @('Normal-account risk consent', 'Throwaway workspace opening', 'Coordinator response',
    'Named-agent delegation', 'Transcript after restart', 'Post-restart response', 'Test workspace closure')

function Assert-True($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
function Assert-NoReparse([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            Assert-True (((Get-Item -LiteralPath $current -Force).Attributes -band
                [IO.FileAttributes]::ReparsePoint) -eq 0) "Reparse path rejected: $current"
        }
        # The host-leased checkout is the trusted anchor, not its storage-provider ancestors.
        if ($current.Equals($repo, [StringComparison]::OrdinalIgnoreCase)) { break }
        $current = [IO.Path]::GetDirectoryName($current)
    }
}
function Assert-OutsideRepository([string]$Path) {
    Assert-True ([IO.Path]::IsPathFullyQualified($Path)) 'Absolute path required.'
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    Assert-True (-not ($full.Equals($repo, [StringComparison]::OrdinalIgnoreCase) -or
        $full.StartsWith($repo + '\', [StringComparison]::OrdinalIgnoreCase))) 'Smoke target must be outside the repository.'
    Assert-NoReparse $full
}
function Get-Hash([string]$Path) {
    Assert-NoReparse $Path
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Read-Json([string]$Path) {
    Assert-NoReparse $Path
    Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -Depth 50
}
function Write-NewText([string]$Path, [string]$Text) {
    Assert-NoReparse $Path
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $bytes = $utf8.GetBytes($Text)
        $stream.Write($bytes, 0, $bytes.Length)
    } finally { $stream.Dispose() }
}
function Write-NewJson([string]$Path, $Value) {
    Write-NewText $Path (($Value | ConvertTo-Json -Depth 50) + "`n")
}
function Get-SafeTree([string]$Root) {
    Assert-NoReparse $Root
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    $count = 0
    while ($pending.Count) {
        foreach ($entry in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
            Assert-True (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) "Reparse entry rejected: $($entry.FullName)"
            Assert-True (++$count -le 20000) 'Smoke tree exceeds safety bound.'
            $entry
            if ($entry.PSIsContainer) { $pending.Push($entry.FullName) }
        }
    }
}
function Get-FileIdentity([string]$Path) {
    [ordered]@{ path = $Path; sha256 = Get-Hash $Path }
}
function Get-BridgeNode {
    $candidates = @(
        (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'nodejs\node.exe'),
        (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'nodejs\node.exe'),
        (Join-Path $env:APPDATA 'nvm\node.exe'),
        (Join-Path $env:LOCALAPPDATA 'Volta\bin\node.exe'),
        (Join-Path $env:LOCALAPPDATA 'fnm\node.exe')
    )
    foreach ($scope in @('Process', 'User', 'Machine')) {
        foreach ($directory in ([Environment]::GetEnvironmentVariable('PATH', $scope) -split ';')) {
            if (-not [string]::IsNullOrWhiteSpace($directory)) {
                $candidates += Join-Path $directory.Trim().Trim('"') 'node.exe'
            }
        }
    }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
    throw 'BLOCKED: bridge Node runtime unavailable; no installation or bare-name fallback.'
}
function Get-Owner {
    Assert-OutsideRepository $workspace
    $owner = Read-Json $ownerFile
    Assert-True ($owner.owner -ceq $ownerName -and $owner.workspace -ceq $workspace -and
        $owner.repository -ceq $repo -and $owner.revision -ceq $revision) 'Workspace ownership mismatch.'
    $id = [guid]::Empty
    Assert-True ([guid]::TryParse($owner.ownershipId, [ref]$id) -and $id -ne [guid]::Empty) 'Invalid ownership ID.'
    $owner
}
function Assert-Cleanup([string]$Target, [string]$Id, [bool]$IsClosed, [bool]$Retained) {
    Assert-True ($IsClosed -and $Retained) 'Confirm normal closure and evidence retention first.'
    Assert-True (-not [string]::IsNullOrWhiteSpace($Target) -and
        [IO.Path]::IsPathFullyQualified($Target) -and
        [IO.Path]::GetFullPath($Target).TrimEnd('\') -ceq $workspace) 'Cleanup is limited to the exact generated workspace, never the bundle, build or profile.'
    $owner = Get-Owner
    Assert-True ($Id -ceq $owner.ownershipId) 'Cleanup ownership ID mismatch.'
    @(Get-SafeTree $workspace) | Out-Null
}
function Get-Requirements {
    $plan = Read-Json (Join-Path $repo '.squad\plans\SQUADCOMPAT-20261124.json')
    $gate = @($plan.approvalGates | Where-Object gateId -CEQ 'SQUADCOMPAT-20261124-GATE-001')
    Assert-True ($gate.Count -eq 1 -and $gate[0].planRevision -ceq $revision) 'Unexpected GATE-001 revision.'
    $requirements = @($gate[0].proofRequirements)
    Assert-True ($requirements.Count -eq 7) 'Expected seven smoke requirements.'
    for ($i = 0; $i -lt 7; $i++) {
        Assert-True ($requirements[$i].requirementId -ceq $ids[$i] -and
            $requirements[$i].title -ceq $titles[$i]) 'GATE-001 smoke requirement drift.'
    }
    Assert-True ($gate[0].message.Contains('Mark explicitly accepts')) 'Approved normal-account consent is missing.'
    $requirements
}
function New-Message($Manifest) {
    $body = @'
## Normal-account risk consent
Mark explicitly accepted this bounded human-operated smoke test in GATE-001. Confirm Yes below BEFORE launching the app or sending prompts. It uses your normal Windows profile, existing authentication and potentially billable tokens. The throwaway workspace does NOT isolate credentials, host/SDK profile state, Personal Squad state or telemetry. The AI prepared files only; it has not launched a session or sent a test prompt.

Yes means the stated observation passed. For No, an error or an unavailable prerequisite, leave dependent observations unapproved, add a short secret-free symptom/blocking reason in that item's notes, and proceed only to safe closure. Do not install, upgrade, authenticate anew, repair the roster or substitute a mock. Keep credentials, raw logs and session identifiers out of notes.
Expected observation (Normal-account risk consent): you affirm consent to this normal-profile, potentially billable smoke test only.
{{approval-check:sdk-smoke-consent}}

## Throwaway workspace opening
Shared setup: coordinate with your other open work first. Finish its active/queued operations before closing any affected window normally via File > Exit; never kill a process. Other unrelated windows may remain open. Keep this approval Inbox available (Tools > Inbox, single-click its row); all approvals stay here, not in the test workspace.

Inspect the [owned throwaway workspace](app://open-path:__WORKSPACE_LINK__) and [existing-build copy](app://open-path:__BUILD_LINK__) from THIS Inbox. Folder links open Explorer, not a SquadDash workspace. After consent, run this one launch command in PowerShell; reuse exactly this command for the single restart below:
```powershell
$smokeApp = Start-Process -FilePath '__EXE__' -ArgumentList @('--app-root', '"__REPO__"', '--folder', '"__WORKSPACE__"') -PassThru
```
This is a byte-identified copy of the current app, not a new build or profile-isolated deployment. The app root supplies existing SDK resources, NOT the test target. Verify the window shows `__WORKSPACE__`. If needed use File > Open Folder... and paste that exact path in the folder picker. Never send these prompts in your real project.

In File > Options... (Preferences) > General > Squad CLI Selection, use Global npm (the existing selection for your real workspace), without changing the installation. Verify Installed version is `__CLI_VERSION__` and Detected source is Global npm package. The recorded installed entry is `__CLI_ENTRY__`. Do not use Re-probe / check for updates, install, update or model refresh. A missing build, existing authentication or usable named agent blocks the affected observation; do not provision a replacement.

Open Tools > Workstreams. Click New workstream..., replace `(new workstream name)` with `SDK smoke 56b3fe1`, and press Enter. Click that workstream name; its viewed row is checked/bold. Keep this same conversation for all three prompts. The prepared roster contains Fixture Agent (`@fixture-agent`); do not initialize or recast it.
Expected observation (Throwaway workspace opening): the exact throwaway workspace opens with Fixture Agent available and the unchanged installed CLI selected.
{{approval-check:sdk-smoke-open}}

## Coordinator response
In the main Coordinator composer for `SDK smoke 56b3fe1`, paste this and click Send once. Wait for the completed response, not just a thinking indicator:
```text
This is a bounded SDK smoke test. Reply exactly SDK-SMOKE-FIRST. Do not call tools, delegate, modify files or access other workspaces.
```
Expected observation (Coordinator response): a new completed coordinator response says SDK-SMOKE-FIRST.
{{approval-check:sdk-smoke-response}}

## Named-agent delegation
In the SAME viewed workstream, paste the following and click Send once. An @mention requests routing; it is not proof that a worker ran. Single-click Fixture Agent's card (without Shift) to open its full transcript; confirm Completed and compare its full response with fixture-input.txt. Then single-click the Coordinator card to return to the coordinator transcript. Coordinator impersonation or a temporary/substitute worker is No.
```text
@fixture-agent Perform this one bounded SDK smoke request through the actual named roster agent Fixture Agent using delegate_roster_agent with agent_handle fixture-agent. Have that agent read only fixture-input.txt in this throwaway workspace and reply SDK-SMOKE-DELEGATED followed by its first line. Do not modify files, access credentials or other workspaces, or spawn further workers. Wait for the named agent to finish and show its result; do not answer on its behalf.
```
Expected observation (Named-agent delegation): the actual Fixture Agent completes and returns SDK-SMOKE-DELEGATED with the first line of fixture-input.txt.
{{approval-check:sdk-smoke-delegation}}

## Transcript after restart
After the coordinator, named agent and queue are idle, choose File > Exit in the TEST window. Window disappearance alone is insufficient: persistence and shutdown continue asynchronously. In the SAME PowerShell terminal, run this shared exit-wait check (also reuse it for final closure):
```powershell
if (-not $smokeApp.WaitForExit(30000)) { throw 'BLOCKED: owned test process still shutting down; do not relaunch or delete.' }
if ($smokeApp.ExitCode -ne 0) { throw 'FAILED: owned test process exited abnormally; retain workspace and record the symptom.' }
```
Coordinate with other work; never force-close or kill unrelated processes. Only after the check succeeds, rerun the exact shared launch command above to start the SAME build and workspace. If needed use File > Open Folder... with the same path, then Tools > Workstreams and click `SDK smoke 56b3fe1` (do NOT create another workstream). Inspect the pre-restart prompts and results before sending anything.
Expected observation (Transcript after restart): the same smoke conversation's pre-restart transcript is visible. This proves transcript persistence only, NOT native SDK session identity, same-worker continuation or full resume compatibility.
{{approval-check:sdk-smoke-transcript}}

## Post-restart response
With `SDK smoke 56b3fe1` still viewed, paste this second coordinator prompt and click Send once:
```text
This is the post-restart SDK smoke prompt. Reply exactly SDK-SMOKE-AFTER-RESTART. Do not call tools, delegate, modify files or access other workspaces.
```
Expected observation (Post-restart response): a NEW completed coordinator response says SDK-SMOKE-AFTER-RESTART; restored old text alone is not a pass.
{{approval-check:sdk-smoke-continuation}}

## Test workspace closure
Shared cleanup: let all owned test work and the queue finish, then File > Exit in the test window. Run the same exit-wait check above in the original PowerShell terminal before marking closure Yes or deleting anything. Preserve these approvals and short safe notes in this Inbox. Retain `__WORKSPACE__` for diagnosis by default. After evidence retention, optional disposal is limited to that generated workspace: in PowerShell, read its ownership ID and invoke the ownership-checked cleanup below. Do not run this while any test work is active:
```powershell
if (-not $smokeApp.HasExited) { throw 'BLOCKED: owned test process has not exited.' }
$owned = Get-Content -LiteralPath '__OWNER_FILE__' -Raw | ConvertFrom-Json
& '__SCRIPT__' -Mode Cleanup -CleanupTarget '__WORKSPACE__' -OwnershipId $owned.ownershipId -Closed -EvidenceRetained
```
This removes only the generated workspace, not the sibling build or retained provenance. Never delete normal-profile, credential, Personal Squad or unrelated application state. Normal-profile history may remain. If work will not finish, leave closure No with a safe symptom and retain the workspace; cancellation is not part of this smoke test.
Expected observation (Test workspace closure): the test workspace is closed with no owned work running, evidence is retained, and the generated workspace is either safely removed or explicitly retained for diagnosis.
{{approval-check:sdk-smoke-closure}}

:::detail Scope, provenance and rollback
Output: sdk-manual-review-kit; GATE-001; plan revision 56b3fe1e96b8d522. Build __BUILD_VERSION__; selected CLI __CLI_VERSION__ (global npm); embedded SDK 0.9.5-insider.1. Identity verification is local metadata/hashes, not authenticated execution. Existing authentication availability is a human prerequisite, not an AI-verified pass.

Only affirmative smoke observations support "smoke-verified on the currently pinned SDK; full cross-version qualification deferred/blocked". Failed or unexecuted smoke stays failed/blocked. Retaining pins is a no-upgrade scope decision, not proof of every supported version. Model-list refresh, steering, cancellation, remote control, native retained workers and cross-version qualification are outside this result. No download, upgrade, migration or listener/token-policy/exposure change is authorized.

The preserved fixed-pin spike remains 12 pass / 1 fail / 4 unexecuted, NOT a new run. Historical fixtures, manifests, snapshots, outcomes, New-SdkLiveApproval.ps1 and Invoke-SdkLiveQualification.ps1 remain unchanged. This separate smoke generator does not reinterpret their blocked full-qualification gates. New hashes and source-backed navigation are in __PROVENANCE__. Rollback restores the preceding Inbox/generator revision while retaining both revisions and all accumulated evidence; it never resets operator or profile state.
:::
'@
    $replacements = [ordered]@{
        '__WORKSPACE_LINK__' = [Uri]::EscapeDataString($workspace)
        '__BUILD_LINK__' = [Uri]::EscapeDataString($build)
        '__EXE__' = (Join-Path $build 'SquadDash.App.exe')
        '__REPO__' = $repo
        '__WORKSPACE__' = $workspace
        '__CLI_VERSION__' = $Manifest.cli.version
        '__CLI_ENTRY__' = $Manifest.cli.entry.path
        '__BUILD_VERSION__' = $Manifest.buildVersion
        '__OWNER_FILE__' = $ownerFile
        '__SCRIPT__' = $PSCommandPath
        '__PROVENANCE__' = (Join-Path $revisionRoot 'manifest.json')
    }
    foreach ($key in $replacements.Keys) { $body = $body.Replace($key, $replacements[$key]) }
    [pscustomobject]@{
        subject = 'Fixed-SDK local smoke - seven observations (GATE-001)'
        from = 'coordinator'; priority = 'high'; body = $body; attachments = @()
    }
}
function Assert-Message($Message) {
    $requirements = @(Get-Requirements)
    Assert-True ($Message.from -ceq 'coordinator' -and $Message.subject -and $Message.priority -and
        @($Message.attachments).Count -eq 0) 'Invalid Inbox contract.'
    $body = $Message.body
    Assert-True ($body.StartsWith('## Normal-account risk consent') -and $body -notmatch '__[A-Z_]+__') 'Consent must lead; unresolved placeholders forbidden.'
    $markers = [regex]::Matches($body, '\{\{approval-check:([^}\r\n]*)\}\}')
    Assert-True ($markers.Count -eq 7 -and [regex]::Matches($body, '\{\{approval-check:').Count -eq 7) 'Exactly seven markers required.'
    $lines = $body -split '\r?\n'
    $inFence = $false; $inDetail = $false; $heading = ''; $index = 0
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        if ($line.StartsWith('```')) { $inFence = -not $inFence }
        if (-not $inFence) {
            if ($line.StartsWith(':::detail ')) { $inDetail = $true }
            elseif ($line -ceq ':::') { $inDetail = $false }
            elseif ($line.StartsWith('## ')) { $heading = $line.Substring(3) }
        }
        if (-not $line.Contains('{{approval-check:')) { continue }
        Assert-True (-not $inFence -and -not $inDetail -and $line -ceq ('{{approval-check:' + $ids[$index] + '}}') -and
            $heading -ceq $titles[$index] -and $i -gt 0 -and
            $lines[$i - 1].StartsWith("Expected observation ($($titles[$index])): ")) 'Marker must follow its observation, under its title, once, in gate order.'
        $index++
    }
    Assert-True ($index -eq 7 -and -not $inFence -and -not $inDetail) 'Unbalanced message.'
    Assert-True ($body -notmatch '\{\{approval-check:sdk-live-|GATE-003|\bGATES-PASS\b|```(?:bash|sh)\b') 'Obsolete matrix/isolation instructions forbidden.'
    foreach ($required in @('potentially billable tokens', 'leave dependent observations unapproved',
        'File > Open Folder...', 'Tools > Workstreams', 'File > Exit', 'Global npm',
        'SDK smoke 56b3fe1', 'delegate_roster_agent with agent_handle fixture-agent',
        "Single-click Fixture Agent's card", '$smokeApp.WaitForExit(30000)', '$smokeApp.HasExited',
        'NOT native SDK session identity', 'Normal-profile history may remain',
        'never kill a process', '-Closed -EvidenceRetained', 'Retain', 'full cross-version qualification deferred/blocked')) {
        Assert-True ($body.Contains($required)) "Required smoke action/boundary missing: $required"
    }
    $prompts = [regex]::Matches($body, '(?ms)^```text\r?\n(.+?)\r?\n```')
    Assert-True ($prompts.Count -eq 3) 'Exactly three copy-ready prompts required.'
    $expected = @('SDK-SMOKE-FIRST', 'SDK-SMOKE-DELEGATED', 'SDK-SMOKE-AFTER-RESTART')
    for ($i = 0; $i -lt 3; $i++) {
        Assert-True ($prompts[$i].Groups[1].Value.Contains($expected[$i])) 'Prompt order/content mismatch.'
    }
    $commands = [regex]::Matches($body, '(?ms)^```powershell\r?\n(.+?)\r?\n```')
    Assert-True ($commands.Count -eq 3) 'Expected shared launch, exit-wait and bounded cleanup only.'
    foreach ($command in $commands) {
        $tokens = $null; $errors = $null
        $null = [Management.Automation.Language.Parser]::ParseInput($command.Groups[1].Value, [ref]$tokens, [ref]$errors)
        Assert-True ($errors.Count -eq 0) 'Non-copy-ready PowerShell.'
    }
    $links = [regex]::Matches($body, '\]\(app://open-path:([^)]+)\)')
    Assert-True ($links.Count -eq 2) 'Expected workspace and build links.'
    for ($i = 0; $i -lt $links.Count; $i++) {
        $target = [Uri]::UnescapeDataString($links[$i].Groups[1].Value)
        Assert-OutsideRepository $target
        Assert-True ($target -ceq @($workspace, $build)[$i] -and
            (Test-Path -LiteralPath $target -PathType Container)) "Invalid smoke link: $target"
    }
    [ordered]@{ markers = 7; links = 2; prompts = 3; powershellBlocks = 3; gateRequirements = $requirements.Count }
}
function Assert-NoAutomaticExecution {
    $tokens = $null; $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($PSCommandPath, [ref]$tokens, [ref]$errors)
    Assert-True ($errors.Count -eq 0) 'Generator syntax error.'
    $commands = $ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] }, $true)
    foreach ($command in $commands) {
        Assert-True ($command.InvocationOperator -ne [Management.Automation.Language.TokenKind]::Ampersand -and
            $command.GetCommandName() -notmatch '^(Start-Process|Stop-Process|Invoke-Expression|Invoke-Command|node|npm|npx|squad|curl|Invoke-WebRequest|Invoke-RestMethod)$') 'Automatic process/provider execution forbidden.'
    }
    $calls = $ast.FindAll({ param($a) $a -is [Management.Automation.Language.InvokeMemberExpressionAst] }, $true)
    foreach ($call in $calls) {
        Assert-True ($call.Extent.Text -notmatch '(?i)Diagnostics\.Process|HttpClient|WebClient|Socket') 'Automatic process/network invocation forbidden.'
    }
}

$generatorHash = Get-Hash $PSCommandPath
$revisionRoot = Join-Path $legacy "revisions\local-smoke-$revision-$($generatorHash.Substring(0,12))"
$manifestPath = Join-Path $revisionRoot 'manifest.json'
Assert-OutsideRepository $bundle
Assert-NoAutomaticExecution

if ($Mode -eq 'Cleanup') {
    Assert-Cleanup $CleanupTarget $OwnershipId $Closed.IsPresent $EvidenceRetained.IsPresent
    Remove-Item -LiteralPath $workspace -Recurse -Force
    Write-Output 'Removed only the owned smoke workspace. Build, provenance and normal-profile history retained.'
    return
}

if ($Mode -eq 'Prepare' -and -not (Test-Path -LiteralPath $manifestPath)) {
    $null = @(Get-Requirements)
    $settings = Read-Json (Join-Path $env:LOCALAPPDATA 'SquadDash\settings.json')
    $selection = $settings.CliSelectionByWorkspace.PSObject.Properties[$repo].Value
    Assert-True ($selection.Mode -eq 2 -and -not $selection.CustomPath) 'BLOCKED: current selection is not the inspected GlobalNpm installation; no substitution.'
    $prefix = Join-Path $env:APPDATA 'npm'
    $cliPackage = Join-Path $prefix 'node_modules\@bradygaster\squad-cli\package.json'
    $cli = Read-Json $cliPackage
    Assert-True ($cli.name -ceq '@bradygaster/squad-cli' -and $cli.version -ceq '0.13.0') 'BLOCKED: selected installed CLI identity changed.'
    $sdkPackage = Join-Path $repo 'Squad.SDK\node_modules\@bradygaster\squad-sdk\package.json'
    Assert-True ((Read-Json $sdkPackage).version -ceq '0.9.5-insider.1' -and
        (Read-Json (Join-Path $repo 'Squad.SDK\package.json')).dependencies.'@bradygaster/squad-sdk' -ceq '0.9.5-insider.1') 'BLOCKED: fixed SDK pin drift.'
    $sourceExe = Join-Path $buildSource 'SquadDash.App.exe'
    Assert-True ((Test-Path -LiteralPath $sourceExe) -and
        @(Get-Process | Where-Object { $_.Path -ceq $sourceExe }).Count -gt 0) 'BLOCKED: inspected existing app build is not running; do not substitute.'
    $buildVersion = (Get-Item -LiteralPath $sourceExe).VersionInfo.ProductVersion
    $sourceFiles = @(Get-ChildItem -LiteralPath $buildSource -File | Where-Object {
        ($_.Extension -ceq '.dll' -and $_.Name -notmatch '[()]' -and $_.Name -cne 'SquadDash.dll') -or
        $_.Name -cin @('SquadDash.App.exe', 'SquadDash.App.deps.json', 'SquadDash.App.runtimeconfig.json')
    })
    foreach ($directory in @('Assets', 'runtimes')) {
        $sourceFiles += @(Get-SafeTree (Join-Path $buildSource $directory) | Where-Object { -not $_.PSIsContainer })
    }
    foreach ($required in @('SquadDash.App.dll', 'SquadDash.App.exe', 'SquadDash.App.deps.json', 'SquadDash.App.runtimeconfig.json', 'VoiceHeuristics.dll')) {
        Assert-True ($required -cin $sourceFiles.Name) "BLOCKED: existing app payload missing $required"
    }
    if (Test-Path -LiteralPath $workspace) { $owner = Get-Owner }
    else {
        $owner = [ordered]@{ owner = $ownerName; ownershipId = [guid]::NewGuid().ToString()
            workspace = $workspace; repository = $repo; revision = $revision
            scope = 'Generated fixture workspace only; not profile isolation or live consent.' }
        Write-NewJson $ownerFile $owner
    }
    $seeds = @()
    foreach ($relative in $seedPaths) {
        $source = Join-Path $fixture $relative
        Assert-NoReparse $source
        $text = [IO.File]::ReadAllText($source)
        # The original fixture is workspace-relative; both host readers accept squad-relative charters.
        if ($relative -ceq '.squad\team.md') { $text = $text.Replace('.squad/agents/', 'agents/') }
        $target = Join-Path $workspace $relative
        if (Test-Path -LiteralPath $target) {
            Assert-True ([IO.File]::ReadAllText($target) -ceq $text) 'Existing smoke fixture changed; never reseed operator state.'
        } else { Write-NewText $target $text }
        $seeds += [ordered]@{ source = Get-FileIdentity $source; prepared = Get-FileIdentity $target }
    }
    $buildFiles = @()
    foreach ($file in $sourceFiles) {
        $target = Join-Path $build ([IO.Path]::GetRelativePath($buildSource, $file.FullName))
        Assert-NoReparse $target
        if (-not (Test-Path -LiteralPath $target)) {
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
            [IO.File]::Copy($file.FullName, $target, $false)
        }
        Assert-True ((Get-Hash $target) -ceq (Get-Hash $file.FullName)) 'Existing copied build differs; refusing overwrite.'
        $buildFiles += [ordered]@{ source = Get-FileIdentity $file.FullName; prepared = Get-FileIdentity $target }
    }
    $inputPaths = @('tools\New-SdkSmokeApproval.ps1', 'tools\New-SdkLiveApproval.ps1', 'tools\Invoke-SdkLiveQualification.ps1',
        'Squad.SDK\package.json', 'Squad.SDK\package-lock.json', 'package.json', 'package-lock.json',
        'Squad.SDK\runPrompt.js', 'Squad.SDK\squadService.js', 'Squad.SDK\steeringProtocol.js',
        'SquadDash\SquadSdkProcess.cs', 'SquadDash\MainWindow.xaml',
        'SquadDash\MainWindow.xaml.cs', 'SquadDash\WorkstreamsPanel.cs', 'SquadDash\SquadBridgePromptBuilder.cs',
        'SquadDash\SquadTeamRosterLoader.cs', 'SquadDash\StartupFolderParser.cs', 'SquadDash\WorkspacePathsProvider.cs',
        'SquadDash\PromptQueueCoordinator.Workstreams.cs', 'SquadDash\InboxOpenPathValidator.cs',
        'SquadDash\InboxMessageWindow.cs', 'SquadDash\SquadCliResolutionService.cs',
        'SquadDash\SquadCliSelectionStore.cs', 'SquadDash\CliPreferencesLogic.cs', 'SquadDash\AgentArtifactStore.cs')
    $historical = @('owner.json', 'manifest.json', 'outcomes.json', 'cli-identity-outcomes.json', 'trace-policy.json', 'snapshots\pre-state.json')
    $manifest = [ordered]@{
        schemaVersion = 1; outputId = 'sdk-manual-review-kit'; planRevision = $revision
        ownershipId = $owner.ownershipId; workspace = $workspace; buildRoot = $build; buildVersion = $buildVersion
        embeddedSdk = '0.9.5-insider.1'; generatedUtc = [DateTime]::UtcNow.ToString('o')
        preparation = 'offline-files-only'; liveStatus = 'unexecuted'; fullQualification = 'deferred-blocked'
        consent = 'Mark explicitly accepts normal-profile and potentially billable tokens for the bounded HUMAN smoke, as recorded in GATE-001; confirm before launch/prompts. Not executor permission.'
        authentication = 'not-inspected; human must use existing authentication or record blocked'
        cli = @{ selection = 'GlobalNpm'; version = $cli.version; package = Get-FileIdentity $cliPackage
            entry = Get-FileIdentity (Join-Path ([IO.Path]::GetDirectoryName($cliPackage)) $cli.bin.squad)
            shim = Get-FileIdentity (Join-Path $prefix 'squad.cmd') }
        node = Get-FileIdentity (Get-BridgeNode)
        installedSdk = Get-FileIdentity $sdkPackage
        sdkRuntime = @(Get-SafeTree (Join-Path ([IO.Path]::GetDirectoryName($sdkPackage)) 'dist') |
            Where-Object { -not $_.PSIsContainer -and $_.Extension -cin @('.js', '.json', '.mjs', '.cjs') } |
            ForEach-Object { Get-FileIdentity $_.FullName })
        pinnedInputs = @($inputPaths | ForEach-Object { Get-FileIdentity (Join-Path $repo $_) })
        historicalInputs = @($historical | ForEach-Object { Get-FileIdentity (Join-Path $legacy $_) }) +
            @(Get-FileIdentity (Join-Path $repo '.squad\tmp\agent-artifacts\sdk-live-checkpoint-kit.json'))
        fixtures = $seeds; buildFiles = $buildFiles
        navigation = @('MainWindow.xaml: File > Open Folder..., File > Options..., File > Exit, Tools > Workstreams, Tools > Inbox',
            'WorkstreamsPanel.cs: New workstream...; viewed workstream selected by name',
            'PromptQueueCoordinator.Workstreams.cs: ActiveWorkstreamId restoration',
            'SquadBridgePromptBuilder.cs: @handle routing; Squad.SDK\squadService.ts: delegate_roster_agent',
            'InboxMessageWindow.cs: absolute URI-decoded open-path shell targets')
        rosterNormalization = 'Only copied team.md: .squad/agents/ becomes agents/ for both host charter resolvers. Original unchanged.'
        rollback = 'Restore preceding Inbox/generator revision from Git/retained artifacts; keep both provenance revisions and all evidence. No pin or profile changes.'
    }
    $message = New-Message $manifest
    $null = Assert-Message $message
    Write-NewText (Join-Path $revisionRoot 'generator.ps1') ([IO.File]::ReadAllText($PSCommandPath))
    $manifest['generatorSnapshot'] = Get-FileIdentity (Join-Path $revisionRoot 'generator.ps1')
    Write-NewJson (Join-Path $revisionRoot 'inbox.json') $message
    if (Test-Path -LiteralPath $inbox) {
        Write-NewText (Join-Path $revisionRoot 'inbox.before.json') ([IO.File]::ReadAllText($inbox))
    }
    $manifest['inbox'] = Get-FileIdentity (Join-Path $revisionRoot 'inbox.json')
    Write-NewJson $manifestPath $manifest
    Assert-NoReparse $inbox
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($inbox)) | Out-Null
    [IO.File]::Copy((Join-Path $revisionRoot 'inbox.json'), $inbox, $true)
}

$manifest = Read-Json $manifestPath
$owner = Get-Owner
Assert-True ($manifest.ownershipId -ceq $owner.ownershipId -and $manifest.workspace -ceq $workspace -and
    $manifest.embeddedSdk -ceq '0.9.5-insider.1' -and $manifest.liveStatus -ceq 'unexecuted') 'Invalid smoke provenance.'
Assert-True ($manifest.sdkRuntime.Count -gt 0 -and (Get-BridgeNode) -ceq $manifest.node.path) 'SDK runtime missing or resolved Node identity drift.'
foreach ($identity in (@($manifest.pinnedInputs) + @($manifest.historicalInputs) + @($manifest.sdkRuntime) +
    @($manifest.cli.package, $manifest.cli.entry, $manifest.cli.shim, $manifest.node, $manifest.installedSdk, $manifest.inbox, $manifest.generatorSnapshot))) {
    Assert-True ((Get-Hash $identity.path) -ceq $identity.sha256) "Identity drift: $($identity.path). Preserve evidence; do not repin history."
}
foreach ($pair in (@($manifest.fixtures) + @($manifest.buildFiles))) {
    foreach ($identity in @($pair.source, $pair.prepared)) {
        Assert-True ((Get-Hash $identity.path) -ceq $identity.sha256) "Prepared/source artifact drift: $($identity.path)"
    }
}
$message = Read-Json $inbox
Assert-True ((Get-Hash $inbox) -ceq $manifest.inbox.sha256 -and
    $message.body -ceq (New-Message $manifest).body) 'Inbox differs from its immutable smoke revision.'
$coverage = Assert-Message $message
$team = [IO.File]::ReadAllText((Join-Path $workspace '.squad\team.md'))
Assert-True ($team.Contains('| Fixture Agent | QA | agents/fixture-agent/charter.md | Active |') -and
    (Test-Path -LiteralPath (Join-Path $workspace '.squad\agents\fixture-agent\charter.md'))) 'Prepared named roster unavailable.'
$negativeCount = 0
if ($Mode -eq 'SelfTest') {
    function Assert-Rejected([scriptblock]$Action) {
        $rejected = $false
        try { $null = $Action.Invoke() } catch {
            # Negative validation tests intentionally require a terminating refusal.
            $rejected = $true
        }
        Assert-True $rejected 'Negative smoke validation unexpectedly accepted.'
        $script:negativeCount++
    }
    foreach ($id in $ids) {
        $marker = '{{approval-check:' + $id + '}}'
        foreach ($replacement in @('', "$marker`n$marker", "text $marker", "{{approval-check:obsolete}}", "unrelated observation`n$marker")) {
            $bad = $message | ConvertTo-Json -Depth 10 | ConvertFrom-Json
            $bad.body = $message.body.Replace($marker, $replacement)
            Assert-Rejected { Assert-Message $bad }
        }
    }
    foreach ($token in @('```text', 'File > Open Folder...', 'File > Exit', 'potentially billable tokens',
        'delegate_roster_agent with agent_handle fixture-agent', 'Normal-profile history may remain', '-Closed -EvidenceRetained',
        "Single-click Fixture Agent's card", '$smokeApp.WaitForExit(30000)', '$smokeApp.HasExited')) {
        $bad = $message | ConvertTo-Json -Depth 10 | ConvertFrom-Json
        $bad.body = $message.body.Replace($token, 'removed')
        Assert-Rejected { Assert-Message $bad }
    }
    foreach ($replacement in @([Uri]::EscapeDataString($repo), [Uri]::EscapeDataString((Join-Path $bundle 'absent')),
        [Uri]::EscapeDataString($build), 'relative-workspace')) {
        $bad = $message | ConvertTo-Json -Depth 10 | ConvertFrom-Json
        $bad.body = $message.body.Replace([Uri]::EscapeDataString($workspace), $replacement)
        Assert-Rejected { Assert-Message $bad }
    }
    foreach ($replacement in @(('```text' + "`n{{approval-check:sdk-smoke-open}}`n" + '```'),
        ":::detail hidden`n{{approval-check:sdk-smoke-open}}`n:::")) {
        $bad = $message | ConvertTo-Json -Depth 10 | ConvertFrom-Json
        $bad.body = $message.body.Replace('{{approval-check:sdk-smoke-open}}', $replacement)
        Assert-Rejected { Assert-Message $bad }
    }
    foreach ($target in @($repo, $bundle, $build, $env:USERPROFILE, (Join-Path $workspace '..'))) {
        Assert-Rejected { Assert-Cleanup $target $owner.ownershipId $true $true }
    }
    Assert-Rejected { Assert-Cleanup $workspace 'wrong-owner' $true $true }
    Assert-Rejected { Assert-Cleanup $workspace $owner.ownershipId $false $true }
    Assert-Rejected { Assert-Cleanup $workspace $owner.ownershipId $true $false }
}
[ordered]@{
    mode = $Mode; result = 'passed'; coverage = $coverage; negativeChecks = $negativeCount
    fixtureFiles = $manifest.fixtures.Count; copiedBuildFiles = $manifest.buildFiles.Count
    inbox = $inbox; workspace = $workspace; provenance = $manifestPath
    live = 'unexecuted; no automated launch, provider/auth request or token usage'
} | ConvertTo-Json -Depth 8

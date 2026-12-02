#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Prepare', 'Validate', 'SelfTest', 'Snapshot', 'Consent', 'RecordEvent', 'RecordOutcome', 'Launch', 'Cleanup')]
    [string]$Mode = 'Prepare',
    [string]$Lane = 'legacy-012',
    [string]$Layout = 'local',
    [string]$Scenario = 'startup-health',
    [ValidateSet('unexecuted', 'blocked', 'failed', 'passed')]
    [string]$Status = 'blocked',
    [ValidateSet('host-isolation', 'artifact-missing', 'producer-capture', 'consent-missing', 'auth-missing', 'telemetry-startup', 'native-continuation', 'observed-failure', 'not-run', 'cli-identity')]
    [string]$Reason = 'host-isolation',
    [ValidateSet('bridge-health', 'models-listed', 'session-start', 'delta', 'tool-start', 'tool-end', 'delegation', 'steer-accepted', 'abort', 'shutdown', 'resume', 'remote', 'native-write-agent', 'cli-identity-selected', 'cli-identity-reopened', 'cli-identity-lane-changed')]
    [string]$Event = 'session-start',
    [ValidateRange(0, 1000000)][int]$Correlation = 0,
    [switch]$BillableOptIn,
    [switch]$ConfirmCleanup,
    [switch]$Closed,
    [string]$OwnershipId,
    [string]$CleanupTarget
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\')
$kit = Join-Path $repo 'artifacts\sdk-live-spike'
$inbox = Join-Path $repo '.squad\tmp\agent-artifacts\sdk-live-checkpoint-kit.json'
$ownerName = 'SquadDash.SdkLive.v1'
$utf8 = [Text.UTF8Encoding]::new($false)
$scenarioIds = @('startup-health', 'passive-open', 'models', 'coordinator-stream', 'tool-lifecycle',
    'named-delegation', 'steering', 'abort-shutdown', 'reopen-resume', 'personal-casting',
    'remote-control', 'native-write-agent')
$identityScenario = 'cli-identity'
$laneIds = @('legacy-012', 'legacy-013', 'one-x-npm', 'one-x-native', 'two-managed', 'two-reading-legacy')
$layoutSource = Join-Path $repo 'SquadDash.Tests\Fixtures\SquadCompatibility\layouts.v1.json'
$contractSource = Join-Path $repo 'SquadDash.Tests\Fixtures\SquadCompatibility\compatibility-fixture-contract.v1.json'

function Assert-True($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
function Assert-NoReparse([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    Assert-True ($current.Equals($repo, [StringComparison]::OrdinalIgnoreCase) -or
        $current.StartsWith($repo + '\', [StringComparison]::OrdinalIgnoreCase)) 'Path is outside the approved repository anchor.'
    # The caller-approved checkout is the anchor; its storage-provider ancestors are not owned.
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            $item = Get-Item -LiteralPath $current -Force
            Assert-True (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) "Reparse path rejected: $current"
        }
        if ($current.Equals($repo, [StringComparison]::OrdinalIgnoreCase)) { break }
        $current = [IO.Path]::GetDirectoryName($current)
    }
}
function Assert-Within([string]$Path, [string]$Root) {
    $full = [IO.Path]::GetFullPath($Path)
    $base = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    Assert-True ($full.Equals($base, [StringComparison]::OrdinalIgnoreCase) -or
        $full.StartsWith($base + '\', [StringComparison]::OrdinalIgnoreCase)) 'Path escapes owned root.'
    Assert-NoReparse $full
}
function Get-SafeTree([string]$Root, [switch]$SkipDependencies) {
    Assert-NoReparse $Root
    if (-not (Test-Path -LiteralPath $Root)) { return }
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    $count = 0
    while ($pending.Count) {
        $directory = $pending.Pop()
        foreach ($item in Get-ChildItem -LiteralPath $directory -Force) {
            Assert-True (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) "Reparse entry rejected: $($item.FullName)"
            Assert-Within $item.FullName $Root
            $count++
            Assert-True ($count -le 100000) 'Tree exceeds bounded 100000-entry safety limit.'
            if ($SkipDependencies -and $item.PSIsContainer -and $item.Name -eq 'node_modules') { continue }
            $item
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
        }
    }
}
function Test-SecretPath([string]$Path) {
    return $Path -match '(?i)(^|[\\/])(\.env(?:\..*)?|\.?(?:credentials?|secrets?|tokens?|passwords?|auth)|\.npmrc|\.netrc|\.git-credentials|\.ssh|\.aws|\.azure)([\\/]|$)' -or
        $Path -match '(?i)(^|[\\/])[^\\/]*(?:credential|secret|token|password|auth)[^\\/]*\.(jsonl?|ya?ml|ini|config|db|sqlite|txt|xml)$' -or
        $Path -match '(?i)\.(pem|pfx|p12|key|kdbx)$'
}
function Get-Hash([string]$Path) {
    Assert-NoReparse $Path
    Assert-True (-not (Test-SecretPath $Path)) 'Secret-path contents must not be read.'
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Get-TextHash([string]$Text) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8.GetBytes($Text))).ToLowerInvariant()
}
function Write-NewText([string]$Path, [string]$Text) {
    Assert-Within $Path $kit
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $bytes = $utf8.GetBytes($Text)
        $stream.Write($bytes, 0, $bytes.Length)
    } finally { $stream.Dispose() }
}
function Write-NewJson([string]$Path, $Value) {
    Write-NewText $Path (($Value | ConvertTo-Json -Depth 40) + "`n")
}
function Read-Json([string]$Path) {
    Assert-NoReparse $Path
    Assert-True (-not (Test-SecretPath $Path)) 'Secret-path contents must not be read.'
    Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -Depth 40
}
function Get-Owner {
    Assert-NoReparse $kit
    $value = Read-Json (Join-Path $kit 'owner.json')
    Assert-True ($value.owner -ceq $ownerName -and $value.root -ceq $kit -and $value.repository -ceq $repo) 'Ownership mismatch.'
    $id = [guid]::Empty
    Assert-True ([guid]::TryParse($value.ownershipId, [ref]$id) -and $id -ne [guid]::Empty) 'Invalid ownership identity.'
    $value
}
function Get-PackageInventory([string]$Path) {
    $entries = @(Get-SafeTree $Path -SkipDependencies | Where-Object { -not $_.PSIsContainer })
    $rows = @()
    foreach ($entry in $entries) {
        $relative = [IO.Path]::GetRelativePath($Path, $entry.FullName)
        Assert-True (-not (Test-SecretPath $relative)) 'Package contains a sensitive path; inventory blocked without reading it.'
        $rows += "$relative`t$(Get-Hash $entry.FullName)"
    }
    $rows = @($rows | Sort-Object -CaseSensitive)
    [pscustomobject]@{ fileCount = $entries.Count; treeSha256 = Get-TextHash ($rows -join "`n"); files = $rows }
}
function Get-StateSnapshot($Manifest) {
    $state = Join-Path $kit 'state'
    $entries = [Collections.Generic.List[object]]::new()
    $entries.Add([ordered]@{ path = 'state'; kind = 'directory' })
    foreach ($item in Get-SafeTree $state) {
        $relative = [IO.Path]::GetRelativePath($kit, $item.FullName)
        if ($item.PSIsContainer) {
            $entries.Add([ordered]@{ path = $relative; kind = 'directory' })
        } else {
            # Never ingest operator/provider file contents, even under an innocuous filename.
            $entries.Add([ordered]@{
                path = $relative; kind = 'file'; length = $item.Length
                lastWriteUtc = $item.LastWriteTimeUtc.ToString('o')
                content = 'excluded'; sensitivePath = (Test-SecretPath $relative)
            })
        }
    }
    foreach ($path in $Manifest.watchedPaths) {
        $full = Join-Path $kit $path
        Assert-Within $full $state
        if (-not (Test-Path -LiteralPath $full)) {
            $entries.Add([ordered]@{ path = $path; kind = 'absent' })
        }
    }
    [ordered]@{
        schemaVersion = 1; ownershipId = $Manifest.ownershipId
        scope = 'Entire owned state tree including workspace, main, linked, external and profile directories; watched absences.'
        limitation = 'Metadata-only after preparation: no secret/provider contents read. Equal metadata is NOT proof of byte preservation. Seed hashes identify only generator-authored pre-state bytes.'
        entries = @($entries | Sort-Object { $_.path })
    }
}
function Assert-CleanupTarget([string]$Target, [string]$Id) {
    Assert-True (-not [string]::IsNullOrWhiteSpace($Target)) 'Cleanup target is required.'
    Assert-True ([IO.Path]::GetFullPath($Target).TrimEnd('\').Equals($kit, [StringComparison]::OrdinalIgnoreCase)) 'Cleanup is limited to artifacts\sdk-live-spike.'
    $owned = Get-Owner
    Assert-True ($Id -ceq $owned.ownershipId) 'Cleanup ownership identity mismatch.'
    $manifest = Read-Json (Join-Path $kit 'manifest.json')
    Assert-True ($manifest.ownershipId -ceq $Id) 'Manifest ownership identity mismatch.'
    @(Get-SafeTree $kit) | Out-Null
}
function Get-Row {
    Assert-True ($Lane -cin $laneIds) 'Unknown lane.'
    Assert-True ($Scenario -cin ($scenarioIds + $identityScenario)) 'Unknown scenario.'
    $manifest = Read-Json (Join-Path $kit 'manifest.json')
    Assert-True ($Layout -cin @($manifest.layoutIds)) 'Unknown layout.'
    [ordered]@{ lane = $Lane; layout = $Layout; scenario = $Scenario }
}
function Get-ApprovalRequirements {
    @(
        @{ id = 'sdk-live-preparation'; title = 'Preparation and isolation'; heading = 'Preparation and isolation'; after = '-Mode Launch' },
        @{ id = 'sdk-live-consent'; title = 'Billable consent'; heading = 'Billable consent'; after = '-Mode Consent -BillableOptIn' },
        @{ id = 'sdk-live-build-identity'; title = 'Build and CLI identity'; heading = 'Build and CLI identity'; after = 'Only after this gate passes, record lane startup observations' },
        @{ id = 'sdk-live-models'; title = 'Model list'; heading = 'Model list'; after = '-Scenario models -Event models-listed' },
        @{ id = 'sdk-live-streaming'; title = 'Session streaming'; heading = 'Session streaming'; after = '-Scenario coordinator-stream -Event delta' },
        @{ id = 'sdk-live-tools'; title = 'Tool lifecycle'; heading = 'Tool lifecycle'; after = '-Scenario tool-lifecycle -Event tool-end' },
        @{ id = 'sdk-live-delegation'; title = 'Named delegation'; heading = 'Named delegation'; after = '-Scenario named-delegation -Event delegation' },
        @{ id = 'sdk-live-steering'; title = 'Active-turn steering'; heading = 'Active-turn workflow'; after = 'Change the remaining response to exactly SDK-LIVE-AFTER and then finish.' },
        @{ id = 'sdk-live-abort-shutdown'; title = 'Abort and shutdown'; heading = 'Active-turn workflow'; after = 'Do not terminate unrelated processes.' },
        @{ id = 'sdk-live-resume'; title = 'Persistence and resume'; heading = 'Persistence and resume'; after = '-Scenario reopen-resume -Event resume' },
        @{ id = 'sdk-live-remote'; title = 'Existing remote control'; heading = 'Existing remote control'; after = '-Scenario remote-control -Event remote' },
        @{ id = 'sdk-live-native-continuation'; title = 'Native continuation'; heading = 'Native continuation'; after = '-Scenario native-write-agent -Event native-write-agent' },
        @{ id = 'sdk-live-outcomes'; title = 'Outcome records and disposition'; heading = 'Outcome records and disposition'; after = 'Run that second command ONLY for a real attempted failure.' },
        @{ id = 'sdk-live-cleanup'; title = 'Closure and cleanup'; heading = 'Closure and cleanup'; after = '-ConfirmCleanup -Closed' }
    )
}
function Assert-ApprovalMarkers([string]$Body) {
    $requirements = @(Get-ApprovalRequirements)
    $markers = [regex]::Matches($Body, '\{\{approval-check:([^}\r\n]*)\}\}')
    Assert-True ($markers.Count -eq $requirements.Count -and
        [regex]::Matches($Body, '\{\{approval-check:').Count -eq $requirements.Count) 'Approval markers must contain exactly the 14 known requirements, without unknown, duplicate or obsolete markers.'
    for ($index = 0; $index -lt $requirements.Count; $index++) {
        Assert-True ($markers[$index].Groups[1].Value -ceq $requirements[$index].id) 'Approval markers are missing, duplicated, unknown, obsolete or out of order.'
    }
    $lines = $Body -split '\r?\n'
    $detailDepth = 0
    $inFence = $false
    $heading = ''
    $headingLine = -1
    $index = 0
    for ($lineIndex = 0; $lineIndex -lt $lines.Count; $lineIndex++) {
        $line = $lines[$lineIndex]
        if ($line -match '^\s*```') { $inFence = -not $inFence }
        if (-not $inFence) {
            if ($line -match '^\s*:::detail(?:\s|$)') { $detailDepth++ }
            elseif ($line -match '^\s*:::\s*$') { $detailDepth-- }
            if ($detailDepth -eq 0 -and $line -cmatch '^## (.+)$') {
                $heading = $Matches[1]
                $headingLine = $lineIndex
            }
        }
        if (-not $line.Contains('{{approval-check:')) { continue }
        $requirement = $requirements[$index]
        $marker = '{{approval-check:' + $requirement.id + '}}'
        Assert-True ($line -ceq $marker -and -not $inFence -and $detailDepth -eq 0) 'Approval markers must be standalone and outside detail/code blocks.'
        $observation = 'Expected observation (' + $requirement.title + '):'
        Assert-True ($heading -ceq $requirement.heading -and $lineIndex -gt $headingLine + 1 -and
            $lines[$lineIndex - 1].StartsWith($observation + ' ', [StringComparison]::Ordinal) -and
            $lines[$lineIndex - 1].Length -gt $observation.Length + 1) "Approval markers must immediately follow their scenario observation under the correct heading: $($requirement.id)"
        $section = $lines[($headingLine + 1)..($lineIndex - 2)] -join "`n"
        Assert-True ($section.Contains($requirement.after, [StringComparison]::Ordinal)) "Approval markers must follow their scenario action: $($requirement.id)"
        Assert-True ([regex]::Matches($Body, '(?m)^' + [regex]::Escape($observation)).Count -eq 1) "Approval markers require one corresponding observation: $($requirement.id)"
        $index++
    }
    Assert-True ($index -eq $requirements.Count -and $detailDepth -eq 0 -and -not $inFence) 'Approval markers require balanced detail/code blocks and all scenario controls.'
    $index
}
function Assert-ManualProcedure([string]$Body) {
    Assert-True ($Body -notmatch '(?i)(?:separate(?:ly)?|future|unspecified)\s+(?:(?:approved|verified|isolated|launch|startup|health|live|safe|manual|operator)\s*(?:[/&-]\s*)?){0,6}procedure') 'Manual procedure defers required actions.'
    $required = [ordered]@{
        build = 'dotnet build squad-dash.slnx -p:EnableRunSlotDeployment=false --no-restore'
        health = '$health.StandardInput.WriteLine(''{"type":"health_check","requestId":"sdk-live-health-1"}'')'
        launch = '$app = [Diagnostics.Process]::Start($appStart)'
        cliSelection = 'CLI selection gate (before lane observations):'
        laneObservations = 'Only after this gate passes, record lane startup observations'
        shutdown = '$app.WaitForExit(30000)'
        reopen = '13. Reopen/resume'
    }
    $previous = -1
    foreach ($step in $required.GetEnumerator()) {
        $position = $Body.IndexOf($step.Value, [StringComparison]::Ordinal)
        Assert-True ($position -gt $previous) "Manual procedure missing or out of order: $($step.Key)"
        $previous = $position
    }
    $reopen = $Body.Substring($previous)
    Assert-True ($reopen.Contains($required.launch) -and $reopen.Contains('$app.WaitForInputIdle(30000)')) 'Reopen must include the actual launch command.'
    Assert-True ($Body.Contains('$health.StandardInput.WriteLine(''{"type":"shutdown"}'')') -and
        $Body.Contains("'bridge_health'") -and $Body.Contains("'sdk-live-health-1'")) 'Health must verify the actual response and shut down.'
    $identityGates = @(
        @{ name = 'CLI selection gate'; after = $required.launch; before = $required.laneObservations; action = 'Set Selection mode to Custom path, not Auto (recommended).' },
        @{ name = 'CLI reopen identity gate'; after = 'Write-Host "Reopened owned app PID: $($app.Id)"'; before = 'Confirm the same disposable project and persisted history'; action = 'persisted Selection mode must be Custom path' },
        @{ name = 'CLI lane-change identity gate'; after = '16. Record the disposition'; before = 'Repeat conditional steps 7-15 independently'; action = "explicitly select the new lane's exact executable using Selection mode Custom path" }
    )
    foreach ($gate in $identityGates) {
        $match = [regex]::Match($Body, '(?m)^' + [regex]::Escape($gate.name) + ' \([^\r\n]+')
        $after = $Body.IndexOf($gate.after, [StringComparison]::Ordinal)
        $before = $Body.IndexOf($gate.before, [StringComparison]::Ordinal)
        Assert-True ($match.Success -and $after -ge 0 -and $before -gt $after -and
            $match.Index -gt $after -and $match.Index + $match.Length -lt $before) "Manual procedure missing or out of order: $($gate.name)"
        Assert-True ($match.Value.Contains($gate.action)) "Manual procedure selection action missing in $($gate.name)"
        foreach ($field in @('Preferences > General > Squad CLI Selection', 'Selection mode', 'Custom path',
                'Installed version', 'Detected source', 'full Custom path', 'npm/native', 'SHA-256', 'pinned artifact identity',
                'selection is unavailable', 'STOP this lane and record cli-identity as blocked, never pass',
                'embedded SDK stays independently pinned at 0.9.5-insider.1')) {
            Assert-True ($match.Value.Contains($field)) "Manual procedure identity gate missing $field in $($gate.name)"
        }
    }
    Assert-True ($Body.Contains('This UI does NOT show npm/native distribution in Custom path mode') -and
        $Body.Contains('cli-identity-selected') -and $Body.Contains('cli-identity-reopened') -and
        $Body.Contains('cli-identity-lane-changed')) 'Manual procedure must explain distribution provenance and record each identity stage.'
    $eventCommands = [regex]::Matches($Body, '(?m)^\.\\tools\\Invoke-SdkLiveQualification\.ps1 -Mode RecordEvent .+$')
    Assert-True ($eventCommands.Count -gt 0 -and $Body.Contains('$workspace = Join-Path $kit $fixture[0].workspace')) 'Manual procedure must select a manifest fixture.'
    foreach ($command in $eventCommands) {
        Assert-True ($command.Value.Contains('-Lane $lane -Layout $layout ')) 'Manual procedure event labels must match the selected fixture.'
    }
    $approvalMarkers = Assert-ApprovalMarkers $Body
    $blocks = [regex]::Matches($Body, '(?ms)^```powershell\r?\n(.*?)^```')
    Assert-True ($blocks.Count -gt 0) 'Copy-ready PowerShell commands missing.'
    foreach ($block in $blocks) {
        $tokens = $null
        $parseErrors = $null
        $null = [Management.Automation.Language.Parser]::ParseInput($block.Groups[1].Value, [ref]$tokens, [ref]$parseErrors)
        Assert-True ($parseErrors.Count -eq 0) 'An inline PowerShell command is not syntactically copy-ready.'
    }
    [ordered]@{ requiredStages = $required.Count; cliIdentityGates = $identityGates.Count; powershellBlocks = $blocks.Count; approvalMarkers = $approvalMarkers; result = 'passed' }
}
function Assert-Kit {
    $owned = Get-Owner
    $manifest = Read-Json (Join-Path $kit 'manifest.json')
    Assert-True ($manifest.ownershipId -ceq $owned.ownershipId) 'Manifest owner mismatch.'
    @(Get-SafeTree $kit) | Out-Null
    Assert-True ($manifest.embeddedSdk -ceq '0.9.5-insider.1') 'SDK pin changed.'
    Assert-True ((Read-Json (Join-Path $repo 'Squad.SDK\package.json')).dependencies.'@bradygaster/squad-sdk' -ceq $manifest.embeddedSdk) 'Source SDK pin drift.'
    foreach ($inputFile in $manifest.pinnedInputs) {
        Assert-True ((Get-Hash (Join-Path $repo $inputFile.path)) -ceq $inputFile.sha256) "Pinned input drift: $($inputFile.path). Do not regenerate over evidence."
    }
    foreach ($file in $manifest.copiedFiles) {
        Assert-True ((Get-Hash (Join-Path $kit $file.path)) -ceq $file.sha256) "Copied artifact drift: $($file.path)"
    }
    $outcomes = Read-Json (Join-Path $kit 'outcomes.json')
    Assert-True ($outcomes.ownershipId -ceq $owned.ownershipId) 'Outcome owner mismatch.'
    $baseExpected = $laneIds.Count * @($manifest.layoutIds).Count * $scenarioIds.Count
    Assert-True (@($outcomes.rows).Count -eq $baseExpected) 'Outcome matrix is incomplete.'
    $identityOutcomes = Read-Json (Join-Path $kit 'cli-identity-outcomes.json')
    $identityExpected = $laneIds.Count * @($manifest.layoutIds).Count
    Assert-True ($identityOutcomes.ownershipId -ceq $owned.ownershipId -and
        @($identityOutcomes.rows).Count -eq $identityExpected) 'CLI identity outcome matrix is incomplete or has another owner.'
    foreach ($row in $identityOutcomes.rows) {
        Assert-True ($row.scenario -ceq $identityScenario) 'Invalid CLI identity outcome scenario.'
    }
    $expected = $baseExpected + $identityExpected
    $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($row in (@($outcomes.rows) + @($identityOutcomes.rows))) {
        Assert-True ($row.lane -cin $laneIds -and $row.layout -cin @($manifest.layoutIds) -and $row.scenario -cin ($scenarioIds + $identityScenario)) 'Invalid outcome row.'
        Assert-True ($row.status -cin @('blocked', 'unexecuted', 'failed', 'passed')) 'Invalid outcome status.'
        Assert-True ($keys.Add("$($row.lane)/$($row.layout)/$($row.scenario)")) 'Duplicate outcome row.'
        Assert-True ($row.status -cne 'passed') 'Qualification cannot pass while the live host gate is blocked.'
    }
    $message = Read-Json $inbox
    Assert-True ($message.from -ceq 'coordinator' -and @($message.attachments).Count -eq 0 -and $message.subject -and $message.priority -and $message.body) 'Incomplete Inbox object.'
    Assert-True ($message.body -notmatch '(?m)^\s*[-*]\s+\[[ xX]\]') 'Markdown checkboxes are forbidden.'
    $procedure = Assert-ManualProcedure $message.body
    $generated = & (Join-Path $PSScriptRoot 'New-SdkLiveApproval.ps1')
    Assert-True ($message.body -ceq $generated.body) 'Durable Inbox body differs from the committed generator.'
    $links = [regex]::Matches($message.body, '\]\(app://open-path:([^)]+)\)')
    Assert-True ($links.Count -gt 5) 'Expected contextual artifact links.'
    foreach ($link in $links) {
        $path = Join-Path $repo ([Uri]::UnescapeDataString($link.Groups[1].Value).Replace('/', '\'))
        Assert-Within $path $repo
        Assert-True (Test-Path -LiteralPath $path) "Broken Inbox link: $path"
    }
    [ordered]@{ mode = 'Validate'; result = 'passed'; links = $links.Count; outcomes = $expected; procedure = $procedure; launch = 'blocked'; ownershipId = $owned.ownershipId }
}

Assert-NoReparse $kit
Assert-NoReparse $inbox
if ($Mode -eq 'Launch') {
    throw 'BLOCKED: automation never launches even with consent. --app-root does not redirect Windows KnownFolder data; review profiles forbid providers. The Inbox contains complete conditional human build/health/launch/shutdown/reopen commands for a provisioned disposable Windows account/VM. Consent, isolated authentication, exact artifacts/captures and verified credential/telemetry boundaries remain blocking gates.'
}

if ($Mode -eq 'Prepare') {
    if (Test-Path -LiteralPath $kit) {
        Assert-Kit | ConvertTo-Json
        Write-Output 'Existing kit preserved, including operator outcomes/events/consent and original pre-state. No reseeding.'
        return
    }
    Assert-True (-not (Test-Path -LiteralPath $inbox)) 'Existing Inbox kit must be inspected; refusing overwrite.'
    $layouts = Read-Json $layoutSource
    $contract = Read-Json $contractSource
    $payloadText = [IO.File]::ReadAllText($layoutSource).Replace("`r`n", "`n")
    Assert-True ((Get-TextHash $payloadText) -ceq $contract.layoutPayloadSha256) 'Fixture contract hash mismatch.'
    Assert-True ($layouts.embeddedSdk -ceq $contract.embeddedSdk -and $contract.embeddedSdk -ceq '0.9.5-insider.1') 'Unexpected SDK fixture pin.'
    $cliSource = Join-Path $repo 'node_modules\@bradygaster\squad-cli'
    $cli = Read-Json (Join-Path $cliSource 'package.json')
    $inventory = Get-PackageInventory $cliSource
    $pin = $contract.artifacts | Where-Object id -CEQ 'cli-012-npm-installed'
    Assert-True ($cli.version -ceq $pin.version -and $inventory.treeSha256 -ceq $pin.treeSha256 -and $inventory.fileCount -eq $pin.treeFileCount) 'Installed 0.12.0 tree differs from fixture contract; blocked without repinning.'
    $inputPaths = @(
        'SquadDash.Tests\Fixtures\SquadCompatibility\layouts.v1.json',
        'SquadDash.Tests\Fixtures\SquadCompatibility\compatibility-fixture-contract.v1.json',
        'Squad.SDK\package.json', 'Squad.SDK\package-lock.json', 'package-lock.json',
        'Squad.SDK\runPrompt.js', 'Squad.SDK\squadService.js',
        'SquadDash\SquadDashPaths.cs', 'SquadDash\StartupFolderParser.cs',
        'SquadDash\WorkstreamReviewSession.cs', 'SquadDash\SquadSdkProcess.cs',
        'tools\Open-WorkstreamReview.ps1', 'tools\Invoke-SdkLiveQualification.ps1', 'tools\New-SdkLiveApproval.ps1'
    )
    $pinnedInputs = @($inputPaths | ForEach-Object { [ordered]@{ path = $_; sha256 = Get-Hash (Join-Path $repo $_) } })
    $buildFiles = @('SquadDash.App.exe', 'SquadDash.App.dll', 'SquadDash.App.deps.json', 'SquadDash.App.runtimeconfig.json')
    $buildSource = Join-Path $repo 'SquadDash\bin\Debug\net10.0-windows'
    foreach ($name in $buildFiles) {
        Assert-True (Test-Path -LiteralPath (Join-Path $buildSource $name) -PathType Leaf) "Prepared build missing: $name"
    }
    $id = [guid]::NewGuid().ToString()
    $owned = [ordered]@{ owner = $ownerName; ownershipId = $id; root = $kit; repository = $repo; version = 1 }
    Write-NewJson (Join-Path $kit 'owner.json') $owned
    $copied = [Collections.Generic.List[object]]::new()
    foreach ($entry in Get-SafeTree $cliSource -SkipDependencies) {
        $relative = 'artifacts\cli-012-installed\' + [IO.Path]::GetRelativePath($cliSource, $entry.FullName)
        $destination = Join-Path $kit $relative
        Assert-Within $destination $kit
        if ($entry.PSIsContainer) { [IO.Directory]::CreateDirectory($destination) | Out-Null; continue }
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
        [IO.File]::Copy($entry.FullName, $destination, $false)
        $copied.Add([ordered]@{ path = $relative; sha256 = Get-Hash $destination })
    }
    foreach ($name in $buildFiles) {
        $relative = "artifacts\build-identity\$name"
        $destination = Join-Path $kit $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
        [IO.File]::Copy((Join-Path $buildSource $name), $destination, $false)
        $copied.Add([ordered]@{ path = $relative; sha256 = Get-Hash $destination })
    }
    $watched = [Collections.Generic.List[string]]::new()
    $fixtures = [Collections.Generic.List[object]]::new()
    $seedHashes = [Collections.Generic.List[object]]::new()
    foreach ($laneId in $laneIds) {
        foreach ($layoutItem in $layouts.layouts) {
            $relative = "state\$laneId\$($layoutItem.id)"
            $base = Join-Path $kit $relative
            $worktree = $layoutItem.topology.StartsWith('worktree')
            $configRoot = if ($worktree) { 'main' } else { 'project' }
            $teamRoot = switch ($layoutItem.topology) {
                { $_ -in 'linked', 'worktree-linked' } { 'linked\.squad'; break }
                'external' { 'profile\roaming\squad\projects\fixture'; break }
                'absent' { 'absent\.squad'; break }
                default { "$configRoot\.squad" }
            }
            foreach ($dir in @('project', 'main\.git\worktrees\fixture', 'profile\appdata', 'profile\roaming',
                    'profile\local', 'profile\user', 'empty', "$configRoot\.squad")) {
                [IO.Directory]::CreateDirectory((Join-Path $base $dir)) | Out-Null
            }
            $seed = [ordered]@{
                'fixture-label.json' = (@{
                    provenance = 'SYNTHETIC - NOT release-produced'; lane = $laneId; layout = $layoutItem.id
                    workspaceProducer = $null; schemaVersionIsNotCliVersion = $true
                } | ConvertTo-Json)
                'project\fixture-input.txt' = "SDK-LIVE synthetic input. No provider execution authorized by this file.`n"
            }
            if ($worktree) { $seed['project\.git'] = "gitdir: ..\main\.git\worktrees\fixture`n" }
            else { [IO.Directory]::CreateDirectory((Join-Path $base 'project\.git')) | Out-Null }
            if ($null -ne $layoutItem.config) { $seed["$configRoot\.squad\config.json"] = $layoutItem.config }
            if ($layoutItem.topology -ne 'absent') {
                $seed["$teamRoot\team.md"] = "# Squad Team`n`n## Members`n`n| Name | Role | Charter | Status |`n|---|---|---|---|`n| Fixture Agent | QA | .squad/agents/fixture-agent/charter.md | Active |`n"
                $seed["$teamRoot\agents\fixture-agent\charter.md"] = "# Fixture Agent - QA`n`nSynthetic manual fixture. Read only fixture-input.txt; never access credentials or other workspaces.`n"
                $seed["$teamRoot\casting\registry.json"] = '{"agents":{"fixture-agent":{"persistent_name":"Fixture Agent","status":"active"}}}'
            }
            foreach ($key in $seed.Keys) {
                $file = Join-Path $base $key
                Write-NewText $file $seed[$key]
                $seedHashes.Add([ordered]@{ path = "$relative\$key"; sha256 = Get-TextHash $seed[$key] })
            }
            foreach ($watch in @('absent\.squad', 'linked\.squad', 'project\.squad', 'project\sdk-live-tool.txt',
                    'profile\roaming\squad', 'profile\roaming\squad\personal-squad', 'profile\user\.copilot',
                    "$teamRoot\casting\history.json", "$teamRoot\casting\policy.json", "$teamRoot\agents\scribe",
                    "$teamRoot\agents\fact-checker", "$teamRoot\tmp\host-instructions", "$teamRoot\universes",
                    "$configRoot\.squad\config.json")) {
                $watched.Add("$relative\$watch")
            }
            $fixtures.Add([ordered]@{
                lane = $laneId; layout = $layoutItem.id; topology = $layoutItem.topology
                root = $relative; workspace = "$relative\project"; team = "$relative\$teamRoot"
                reservedHostAppData = "$relative\profile\appdata"; isolatedLiveHostSupported = $false
                personal = "$relative\profile\roaming\squad\personal-squad"; personalInitiallyAbsent = $true
                provenance = 'SYNTHETIC - NOT release-produced'; producer = $null
            })
        }
    }
    $lanes = @(
        @{ id = 'legacy-012'; exactVersion = '0.12.0'; distribution = 'npm installed tree'; artifact = 'present-copy-not-runnable-dependencies-excluded'; producer = 'blocked-no-release-produced-capture' },
        @{ id = 'legacy-013'; exactVersion = '0.13.1'; distribution = 'npm'; artifact = 'blocked-artifact-not-found'; producer = 'blocked' },
        @{ id = 'one-x-npm'; exactVersion = $null; distribution = 'npm'; artifact = 'blocked-exact-1.x-not-provisioned'; producer = 'blocked' },
        @{ id = 'one-x-native'; exactVersion = $null; distribution = 'native'; artifact = 'blocked-exact-1.x-not-provisioned'; producer = 'blocked' },
        @{ id = 'two-managed'; exactVersion = '2.0.0'; distribution = 'npm'; artifact = 'blocked-artifact-not-found'; producer = 'blocked-exact-2.x-schema' },
        @{ id = 'two-reading-legacy'; exactVersion = '2.0.0'; distribution = 'npm'; artifact = 'blocked-artifact-not-found'; producer = 'blocked-012-013-exact-1x-captures' }
    )
    $manifest = [ordered]@{
        schemaVersion = 1; ownershipId = $id; task = 'SQUADCOMPAT-20261124-006'
        embeddedSdk = $contract.embeddedSdk; qualification = 'blocked-not-executed'
        preparationIsConsent = $false; launchSupported = $false
        hostIsolation = 'BLOCKED. --app-root selects installation/workspace resources, not KnownFolder AppData. Review profile isolation forbids providers.'
        startupHealth = 'BLOCKED. runPrompt main invokes initAgentModeTelemetry unconditionally; no verified telemetry/auth-isolated live invocation.'
        authentication = 'not-inspected-not-provisioned'; nativeWriteAgent = 'unverified-retained-worker-continuation'
        snapshotPolicy = 'Whole state tree metadata, empty directories, watched absences; no operator contents. Generator-authored baseline bytes separately hashed.'
        build = 'Identity-only copy of four build files; not a runnable isolated deployment. Never double-click.'
        installedCli = $inventory; lanes = $lanes; fixtures = @($fixtures)
        layoutIds = @($layouts.layouts.id); scenarios = $scenarioIds + $identityScenario; watchedPaths = @($watched)
        pinnedInputs = $pinnedInputs; copiedFiles = @($copied); seedHashes = @($seedHashes)
    }
    Write-NewJson (Join-Path $kit 'manifest.json') $manifest
    Write-NewJson (Join-Path $kit 'snapshots\pre-state.json') (Get-StateSnapshot $manifest)
    $rows = foreach ($laneId in $laneIds) {
        foreach ($layoutId in $layouts.layouts.id) {
            foreach ($scenarioId in $scenarioIds) {
                [ordered]@{
                    lane = $laneId; layout = $layoutId; scenario = $scenarioId
                    status = $(if ($scenarioId -eq 'startup-health') { 'blocked' } else { 'unexecuted' })
                    blockedBy = @('host-isolation', 'consent-missing', 'auth-missing', 'producer-capture', 'telemetry-startup') +
                        $(if ($laneId -ne 'legacy-012') { @('artifact-missing') } else { @() })
                    evidence = @(); qualification = 'not-qualified'
                }
            }
        }
    }
    Write-NewJson (Join-Path $kit 'outcomes.json') @{ schemaVersion = 1; ownershipId = $id; rows = @($rows); amendments = 'Append-only records directory; base rows never overwritten.' }
    $identityRows = foreach ($laneId in $laneIds) {
        foreach ($layoutId in $layouts.layouts.id) {
            [ordered]@{
                lane = $laneId; layout = $layoutId; scenario = $identityScenario
                status = 'blocked'; blockedBy = @('cli-identity', 'artifact-missing')
                evidence = @(); qualification = 'not-qualified'
            }
        }
    }
    Write-NewJson (Join-Path $kit 'cli-identity-outcomes.json') @{
        schemaVersion = 1; ownershipId = $id; rows = @($identityRows)
        amendments = 'Append-only records directory; additive identity rows do not replace the original outcome matrix.'
    }
    foreach ($dir in @('events', 'records', 'consent')) {
        [IO.Directory]::CreateDirectory((Join-Path $kit $dir)) | Out-Null
    }
    Write-NewJson (Join-Path $kit 'trace-policy.json') @{
        format = 'events-only operator observations, NOT automatic SDK telemetry'
        allowedFields = @('schemaVersion', 'lane', 'layout', 'scenario', 'event', 'correlation', 'status', 'utc')
        prohibited = @('raw logs', 'prompt text', 'tool arguments/results', 'tokens', 'credentials', 'URLs', 'model/session/user identifiers')
        redaction = 'Drop all payloads by construction; only validated enum values and numeric local correlation aliases accepted.'
    }
    $message = & (Join-Path $PSScriptRoot 'New-SdkLiveApproval.ps1')
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($inbox)) | Out-Null
    Assert-NoReparse $inbox
    $stream = [IO.File]::Open($inbox, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $bytes = $utf8.GetBytes(($message | ConvertTo-Json -Depth 10) + "`n")
        $stream.Write($bytes, 0, $bytes.Length)
    } finally { $stream.Dispose() }
    Assert-Kit | ConvertTo-Json
    return
}

if ($Mode -eq 'Cleanup') {
    Assert-True ($ConfirmCleanup -and $Closed) 'Explicit -ConfirmCleanup and -Closed attestations required.'
    if (-not $CleanupTarget) { $CleanupTarget = $kit }
    Assert-CleanupTarget $CleanupTarget $OwnershipId
    $items = @(Get-SafeTree $kit | Sort-Object { $_.FullName.Length } -Descending)
    foreach ($item in $items) {
        Assert-Within $item.FullName $kit
        if ($item.PSIsContainer) { [IO.Directory]::Delete($item.FullName, $false) }
        else { [IO.File]::Delete($item.FullName) }
    }
    [IO.Directory]::Delete($kit, $false)
    Write-Output 'Removed only the owned sdk-live-spike tree. Durable Inbox source retained; its artifact links now require a new, separately approved preparation.'
    return
}

$owned = Get-Owner
if ($Mode -eq 'Validate') { Assert-Kit | ConvertTo-Json; return }
if ($Mode -eq 'SelfTest') {
    $validation = Assert-Kit
    $before = @(Get-SafeTree $kit | Where-Object { -not $_.PSIsContainer -and -not (Test-SecretPath $_.FullName) } |
        ForEach-Object { "$($_.FullName)`t$($_.Length)`t$($_.LastWriteTimeUtc.Ticks)" })
    & $PSCommandPath -Mode Prepare | Out-Null
    $after = @(Get-SafeTree $kit | Where-Object { -not $_.PSIsContainer -and -not (Test-SecretPath $_.FullName) } |
        ForEach-Object { "$($_.FullName)`t$($_.Length)`t$($_.LastWriteTimeUtc.Ticks)" })
    Assert-True (($before -join "`n") -ceq ($after -join "`n")) 'Prepare altered existing state or results.'
    $refused = $false
    try { Assert-CleanupTarget $repo $owned.ownershipId } catch { $refused = $_.Exception.Message -like 'Cleanup is limited*' }
    Assert-True $refused 'Cleanup accepted an outside root.'
    $refused = $false
    try { Assert-CleanupTarget $kit ([guid]::NewGuid().ToString()) } catch { $refused = $_.Exception.Message -eq 'Cleanup ownership identity mismatch.' }
    Assert-True $refused 'Cleanup accepted another owner.'
    $pre = Read-Json (Join-Path $kit 'snapshots\pre-state.json')
    Assert-True (@($pre.entries | Where-Object kind -EQ 'absent').Count -gt 0) 'Snapshot lost absent paths.'
    Assert-True (@($pre.entries | Where-Object { $_.kind -eq 'directory' -and $_.path.EndsWith('\empty') }).Count -eq 108) 'Snapshot lost empty directories.'
    Assert-True ((Test-SecretPath 'profile\.env') -and (Test-SecretPath 'profile\credentials.json') -and (Test-SecretPath 'profile\.ssh\id_rsa')) 'Sensitive path guard failed.'
    $refused = $false
    try { & $PSCommandPath -Mode Launch -BillableOptIn } catch { $refused = $_.Exception.Message -like 'BLOCKED:*' }
    Assert-True $refused 'Launch did not fail closed.'
    $body = (Read-Json $inbox).body
    $invalidBodies = @(
        $body.Replace('$app = [Diagnostics.Process]::Start($appStart)', ''),
        $body.Replace('$health.StandardInput.WriteLine(''{"type":"health_check","requestId":"sdk-live-health-1"}'')', ''),
        $body.Replace('$app.WaitForExit(30000)', ''),
        $body.Replace('13. Reopen/resume', ''),
        $body.Replace('-Lane $lane -Layout $layout ', '-Lane legacy-012 -Layout local '),
        ($body + "`nUse a separately approved launch/health procedure."),
        ($body + "`nUse the separate procedure."),
        ($body + "`nAwait a future startup procedure.")
    )
    foreach ($invalid in $invalidBodies) {
        $refused = $false
        try { Assert-ManualProcedure $invalid | Out-Null }
        catch { $refused = $_.Exception.Message -like 'Manual procedure*' }
        Assert-True $refused 'Incomplete/deferred manual procedure was accepted.'
    }
    $identityInvalidBodies = [Collections.Generic.List[string]]::new()
    foreach ($gate in @(
            @{ name = 'CLI selection gate'; late = '8. In the isolated app'; action = 'Set Selection mode to Custom path, not Auto (recommended).' },
            @{ name = 'CLI reopen identity gate'; late = '14. Only in the isolated app'; action = 'persisted Selection mode must be Custom path' },
            @{ name = 'CLI lane-change identity gate'; late = 'For the CURRENT unprovisioned kit'; action = "explicitly select the new lane's exact executable using Selection mode Custom path" })) {
        $paragraph = [regex]::Match($body, '(?m)^' + [regex]::Escape($gate.name) + ' \([^\r\n]+').Value
        Assert-True ($paragraph.Length -gt 0) 'Identity mutation target missing.'
        $removed = $body.Replace($paragraph, '')
        $identityInvalidBodies.Add($removed)
        $identityInvalidBodies.Add($removed.Replace($gate.late, $paragraph + "`n`n" + $gate.late))
        $identityInvalidBodies.Add($body.Replace($paragraph, $paragraph.Replace($gate.action, 'OMITTED')))
        foreach ($field in @('Installed version', 'Detected source', 'Custom path', 'npm/native', 'SHA-256',
                'selection is unavailable', 'STOP this lane and record cli-identity as blocked, never pass')) {
            $identityInvalidBodies.Add($body.Replace($paragraph, $paragraph.Replace($field, 'OMITTED')))
        }
    }
    foreach ($invalid in $identityInvalidBodies) {
        $refused = $false
        try { Assert-ManualProcedure $invalid | Out-Null }
        catch { $refused = $_.Exception.Message -like 'Manual procedure*' }
        Assert-True $refused 'Missing, late or incomplete CLI identity gate was accepted.'
    }
    $markerInvalidBodies = [Collections.Generic.List[string]]::new()
    foreach ($requirement in Get-ApprovalRequirements) {
        $marker = '{{approval-check:' + $requirement.id + '}}'
        $markerInvalidBodies.Add($body.Replace($marker, ''))
        $markerInvalidBodies.Add($body.Replace($marker, "$marker`n$marker"))
        $observation = [regex]::Match($body, '(?m)^Expected observation \(' + [regex]::Escape($requirement.title) + '\):[^\r\n]+').Value
        Assert-True ($observation.Length -gt 0) 'Approval marker mutation target missing.'
        $markerInvalidBodies.Add($body.Replace($observation, ":::detail Hidden proof`n$observation").Replace($marker, "$marker`n:::"))
        $markerInvalidBodies.Add($body.Replace($marker, "Inline $marker"))
        $markerInvalidBodies.Add($body.Replace($marker, "`n$marker"))
        $markerInvalidBodies.Add($body.Replace($observation, '```text' + "`n$observation").Replace($marker, $marker + "`n" + '```'))
        $removed = $body.Replace($observation, '').Replace($marker, '')
        $heading = '## ' + $requirement.heading
        $markerInvalidBodies.Add($removed.Replace($heading, "$heading`n`n$observation`n$marker"))
    }
    $markerInvalidBodies.Add($body.Replace('{{approval-check:sdk-live-cleanup}}', '{{approval-check:sdk-live-unknown}}'))
    $markerInvalidBodies.Add($body.Replace('{{approval-check:sdk-live-cleanup}}', '{{approval-check:sdk-live-disposition}}'))
    $markerInvalidBodies.Add($body.Replace('{{approval-check:sdk-live-steering}}', '{{approval-check:swap}}').
        Replace('{{approval-check:sdk-live-abort-shutdown}}', '{{approval-check:sdk-live-steering}}').
        Replace('{{approval-check:swap}}', '{{approval-check:sdk-live-abort-shutdown}}'))
    foreach ($invalid in $markerInvalidBodies) {
        $refused = $false
        try { Assert-ApprovalMarkers $invalid | Out-Null }
        catch { $refused = $_.Exception.Message -like 'Approval markers*' }
        Assert-True $refused 'Missing, duplicate, unknown, obsolete or misplaced approval marker was accepted.'
    }
    [ordered]@{
        mode = 'SelfTest'; result = 'passed'; prepareIdempotence = 'passed'
        cleanupOutsideRoot = 'refused'; cleanupWrongOwner = 'refused'
        emptyDirectories = 108; absentPaths = 'preserved'; outcomes = $validation.outcomes
        links = $validation.links; launch = 'blocked-even-with-consent'
        manualProcedureNegativeChecks = $invalidBodies.Count
        cliIdentityNegativeChecks = $identityInvalidBodies.Count
        approvalMarkers = $validation.procedure.approvalMarkers
        approvalMarkerNegativeChecks = $markerInvalidBodies.Count
    } | ConvertTo-Json
    return
}
Assert-Kit | Out-Null
$recordId = [guid]::NewGuid().ToString()
switch ($Mode) {
    'Snapshot' {
        $manifest = Read-Json (Join-Path $kit 'manifest.json')
        $path = Join-Path $kit "snapshots\observation-$recordId.json"
        Write-NewJson $path (Get-StateSnapshot $manifest)
        Write-Output $path
    }
    'Consent' {
        Assert-True $BillableOptIn 'Consent requires explicit -BillableOptIn; Prepare never implies permission.'
        Write-NewJson (Join-Path $kit "consent\$recordId.json") @{
            ownershipId = $owned.ownershipId; billableOptIn = $true; utc = [DateTime]::UtcNow.ToString('o')
            scope = 'Future authentic scenarios only after separate isolation/auth/artifact gates; not launch authorization.'
        }
        Write-Output 'Opt-in recorded. Launch and qualification remain BLOCKED.'
    }
    'RecordEvent' {
        $row = Get-Row
        $row.schemaVersion = 1
        $row.event = $Event
        $row.correlation = $Correlation
        $row.status = $Status
        $row.utc = [DateTime]::UtcNow.ToString('o')
        Write-NewJson (Join-Path $kit "events\$recordId.json") $row
        Write-Output 'Allowlisted observation appended; no raw trace or provider payload accepted.'
    }
    'RecordOutcome' {
        Assert-True ($Status -ne 'passed') 'Cannot record qualification as passed: isolated live host, exact producer/auth/startup gates remain blocked.'
        $row = Get-Row
        $row.schemaVersion = 1
        $row.status = $Status
        $row.reason = $Reason
        $row.utc = [DateTime]::UtcNow.ToString('o')
        $row.qualification = 'not-qualified'
        Write-NewJson (Join-Path $kit "records\$recordId.json") $row
        Write-Output 'Outcome amendment appended. Original outcomes and operator records preserved.'
    }
}

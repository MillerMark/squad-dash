#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Generate', 'Validate')]
    [string]$Mode = 'Generate'
)

if ($Mode -eq 'Validate') {
    & (Join-Path $PSScriptRoot 'Invoke-SdkLiveQualification.ps1') -Mode Validate
    return
}

# A single inline Inbox procedure, not a launcher or a separate operator runbook.
$body = @'
Yes approves the completeness and accuracy of that item's evidence, not SDK success or permission to execute. An observed failure or explicit BLOCKED/unexecuted result with its reason and affected lane/layout is valid evidence; unexplained blanks are not. No or unanswered leaves the item unapproved. If a prerequisite blocks live work, skip execution but complete every affected item's notes with its blocking reason. Keep notes secret-free: lane/layout, safe symptom or prerequisite, and local evidence filenames only.

## Preparation and isolation

1. Open the [prepared fixtures](app://open-path:artifacts/sdk-live-spike/state) and [prepared build identity folder](app://open-path:artifacts/sdk-live-spike/artifacts/build-identity). Inspect them only; do not double-click the executable. Keep this Inbox open in the repository workspace. These are synthetic disposable specimens, NOT release-produced workspaces; the build copy is identity-only, not a runnable isolated deployment.

2. From a PowerShell 7 terminal at the repository root, run the shared safe preparation once using [the operation script](app://open-path:tools/Invoke-SdkLiveQualification.ps1). Reruns preserve outcomes, consent, events, workspace changes and original snapshots; a pin mismatch blocks rather than silently replacing evidence.
```powershell
Set-Location 'D:\Drive\Source\SquadDash-public'
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Prepare
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Validate
.\tools\Invoke-SdkLiveQualification.ps1 -Mode SelfTest
```
Expected: preparation and validation succeed without authentication, downloads, CLI execution, provider calls or application startup. This is NOT authentic qualification or permission to incur charges.

3. Inspect the [lane and fixture inventory](app://open-path:artifacts/sdk-live-spike/manifest.json) and [outcome matrix](app://open-path:artifacts/sdk-live-spike/outcomes.json). Keep separate rows for 0.12.0 npm, 0.13.1 npm, exact 1.x npm, exact 1.x native, 2.0.0 managed, and 2.0.0 reading legacy. Each lane has all 18 contract layouts, including local, legacy-dot, linked, external, worktree, minimal, malformed and unknown state. Use only disposable rows; never select a real user workspace. 0.12.0 is only an inventoried installed-tree copy without dependencies or release-produced capture. Exact 0.13.1, both exact 1.x distributions and 2.0.0 are missing: BLOCK those lanes. An unspecified 1.x, parser version, synthetic 2.x config, cached model list or mock is not an exact artifact.

4. Establish the isolation gate BEFORE building or launching the live copy. The exact reserved specimen path is `D:\Drive\Source\SquadDash-public\artifacts\sdk-live-spike\state\legacy-012\local\profile\appdata`; [open that reserved path](app://open-path:artifacts/sdk-live-spike/state/legacy-012/local/profile/appdata). It is NOT wired to a live host. The other reserved `profile\roaming`, `profile\local`, `profile\user` and Personal paths are also specimens. Do not assume HOME, APPDATA or LOCALAPPDATA overrides Windows KnownFolder/.NET paths. `--app-root` selects application resources, NOT host AppData. `--workstream-review-profile` and `SQUADDASH_WORKSTREAM_REVIEW_PROFILE` activate fake/provider guards; neither can qualify a live session. Do not disable those guards or invent switches.

The required environment is an explicitly provisioned disposable Windows VM/account with its OWN local disk checkout at `D:\Drive\Source\SquadDash-public`, restored .NET assets, installed Node/.NET tools and locked npm dependencies/cache. No shared normal-user profile, host drive mapping, credential store, SDK-global/Personal directory or telemetry sink is permitted. The environment owner must confirm these boundaries and deny outbound traffic for the health step before any process starts. Provisioning and authentication are prerequisites, not actions this kit performs. If unavailable: record `host-isolation`, `auth-missing`, `artifact-missing`, `producer-capture` or `telemetry-startup` as appropriate in step 16, STOP and mark disposition blocked. Never run the conditional commands in the normal account.

Automation deliberately refuses to launch even after consent; the complete HUMAN commands are inline in step 7. This command only confirms that refusal:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Launch
```
Expected: a BLOCKED error before any process starts. This is a gate result, not an SDK failure or a live-health pass.

If preparation fails or any isolation/artifact/capture boundary is unconfirmed, leave live work BLOCKED. In this item's notes, record affected lane/layout, the safe preparation result or blocking boundary, and local inventory/evidence filenames; never export actual identity or profile values.
Expected observation (Preparation and isolation): safe preparation preserves existing evidence, automated Launch refuses, and the actual disposable-host isolation decision is documented, including every missing prerequisite rather than treating reserved paths as isolation.
{{approval-check:sdk-live-preparation}}

## Billable consent

5. Decide whether to authorize the authentic, potentially billable scenarios in the provisioned environment. Declining or missing consent means BLOCKED qualification and all authentic actions below stay unexecuted. Only if you explicitly consent, record the opt-in there:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Consent -BillableOptIn
```
Expected: consent is recorded but does not override isolation, authentication, exact-artifact or producer-capture gates. Authentication must already be provisioned inside the isolated environment by its owner; never copy normal-profile credentials or put them in this kit. Confirm exact lane version/distribution, immutable artifact hashes and release-produced capture provenance against the manifest/fixture contract. Missing entries in the current kit are NOT waived by typing an attestation. If any gate is missing, skip live steps 7-15 and proceed directly to recording the blocked disposition in step 16. All conditional commands below run in ONE PowerShell 7 terminal inside that environment.

In this item's notes, record granted, declined or unavailable consent, affected lane/layout, any failed recording or blocking prerequisite, and the local consent filename if created. Yes here does not grant consent; declined consent is complete evidence and leaves authentic execution BLOCKED.
Expected observation (Billable consent): the explicit consent decision is recorded without waiving any other gate or copying credentials.
{{approval-check:sdk-live-consent}}

## Shared snapshots

6. Before and after each permitted stage, take a snapshot using [the snapshot folder](app://open-path:artifacts/sdk-live-spike/snapshots) and compare it with [original pre-state](app://open-path:artifacts/sdk-live-spike/snapshots/pre-state.json). All workspace/main/linked/external/profile trees, empty directories and watched absent paths are included. Snapshots never ingest operator/provider file contents. They are metadata-only after preparation; unchanged metadata does NOT prove unchanged bytes. If byte-preservation evidence is required, mark it incomplete pending an approved secret-safe capture instead of calling it passed.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```
Expected: a new uniquely named observation, never replacement of pre-state. Unrequested global/Personal creation, casting/roster/config writes or writes outside owned state block qualification; stop immediately on an escape.

## Build and CLI identity

7. Prepare a runnable fixed-pin build, launch the actual bridge for health, then launch the app. These commands are conditional on ALL gates above; they do not provision a VM, authenticate, download or approve anything. First confirm the actual Windows identity and KnownFolder paths with the environment owner (inspect locally; never paste identity/profile values into evidence):
```powershell
$ErrorActionPreference = 'Stop'
Set-Location 'D:\Drive\Source\SquadDash-public'
$repo = (Get-Location).Path
$kit = Join-Path $repo 'artifacts\sdk-live-spike'
$manifest = Get-Content -LiteralPath (Join-Path $kit 'manifest.json') -Raw | ConvertFrom-Json -Depth 40
$lane = Read-Host 'Enter the provisioned exact lane ID (for example legacy-012)'
$layout = Read-Host 'Enter its disposable layout ID (for example local)'
$fixture = @($manifest.fixtures | Where-Object { $_.lane -ceq $lane -and $_.layout -ceq $layout })
if ($fixture.Count -ne 1) { throw 'BLOCKED: unknown or ambiguous lane/layout' }
$workspace = Join-Path $kit $fixture[0].workspace
$account = [Security.Principal.WindowsIdentity]::GetCurrent()
$local = [Environment]::GetFolderPath('LocalApplicationData')
$roaming = [Environment]::GetFolderPath('ApplicationData')
$userProfile = [Environment]::GetFolderPath('UserProfile')
Write-Host $account.Name $account.User.Value $local $roaming $userProfile
$hostState = Join-Path $local 'SquadDash'
if ((Read-Host 'Type the owner-confirmed disposable account SID') -cne $account.User.Value) {
    throw 'BLOCKED: disposable Windows identity not confirmed'
}
if ((Read-Host 'Type ISOLATED after confirming private disk, KnownFolders, credentials, SDK-global/Personal and denied health egress') -cne 'ISOLATED') {
    throw 'BLOCKED: host-isolation or telemetry-startup'
}
if (@(Get-ChildItem Env:SQUADDASH_WORKSTREAM_REVIEW_*).Count) {
    throw 'BLOCKED: review shell cannot run live qualification; do not remove its guards'
}
if (-not (Get-ChildItem -LiteralPath (Join-Path $kit 'consent') -Filter '*.json')) {
    throw 'BLOCKED: consent-missing'
}
if ((Read-Host 'Type GATES-PASS only after isolated authentication, exact artifact hashes and release-produced captures are confirmed') -cne 'GATES-PASS') {
    throw 'BLOCKED: auth-missing, artifact-missing or producer-capture'
}
$env:TEMP = $env:TMP = 'C:\t'
if (-not (Test-Path -LiteralPath 'C:\t' -PathType Container)) { throw 'BLOCKED: isolated temp directory missing' }
$expectedSourceCommit = '7e73e15b8df876e6d690e6402f4d3d9950364fac'
git merge-base --is-ancestor $expectedSourceCommit HEAD
if ($LASTEXITCODE) { throw 'BLOCKED: unexpected source ancestry' }
git diff --exit-code $expectedSourceCommit -- SquadDash Squad.SDK SquadDashLauncher VoiceHeuristics package.json package-lock.json squad-dash.slnx global.json
if ($LASTEXITCODE) { throw 'BLOCKED: production sources differ from the fixed spike commit' }
if (git status --porcelain -- SquadDash Squad.SDK SquadDashLauncher VoiceHeuristics package.json package-lock.json squad-dash.slnx global.json) {
    throw 'BLOCKED: build sources are dirty'
}
$buildCommit = git rev-parse HEAD
if ($LASTEXITCODE) { throw 'BLOCKED: cannot identify build commit' }
Write-Host "Build commit: $buildCommit; expected production base: $expectedSourceCommit"
$sdk = Join-Path $repo 'Squad.SDK'
$sdkPin = (Get-Content -LiteralPath (Join-Path $sdk 'package.json') -Raw | ConvertFrom-Json).dependencies.'@bradygaster/squad-sdk'
if ($sdkPin -cne '0.9.5-insider.1') { throw 'BLOCKED: SDK pin drift' }
$env:npm_config_offline = 'true'
$env:npm_config_audit = 'false'
$env:npm_config_fund = 'false'
# Only if locked dependencies are absent; offline ci must fail rather than download.
if (-not (Test-Path -LiteralPath (Join-Path $sdk 'node_modules\@bradygaster\squad-sdk\package.json'))) {
    npm --prefix .\Squad.SDK ci --offline --no-audit --no-fund
    if ($LASTEXITCODE) { throw 'BLOCKED: locked offline npm dependencies unavailable' }
}
$installedPin = (Get-Content -LiteralPath (Join-Path $sdk 'node_modules\@bradygaster\squad-sdk\package.json') -Raw | ConvertFrom-Json).version
if ($installedPin -cne $sdkPin) { throw 'BLOCKED: installed SDK differs from fixed pin' }
npm --prefix .\Squad.SDK run build
if ($LASTEXITCODE) { throw 'BLOCKED: bridge build failed' }
dotnet build squad-dash.slnx -p:EnableRunSlotDeployment=false --no-restore
if ($LASTEXITCODE) { throw 'BLOCKED: app build failed or restored assets missing' }
$exe = Join-Path $repo 'SquadDash\bin\Debug\net10.0-windows\SquadDash.App.exe'
$bridgeScript = Join-Path $sdk 'runPrompt.js'
foreach ($path in @($exe, $bridgeScript, $workspace)) {
    if (-not (Test-Path -LiteralPath $path)) { throw 'BLOCKED: runnable output or disposable workspace missing' }
}
$exeHash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
$dllHash = (Get-FileHash -LiteralPath ([IO.Path]::ChangeExtension($exe, '.dll')) -Algorithm SHA256).Hash
$bridgeHash = (Get-FileHash -LiteralPath $bridgeScript -Algorithm SHA256).Hash
Write-Host "Runnable EXE SHA256: $exeHash; DLL SHA256: $dllHash; bridge SHA256: $bridgeHash"
```
Use the ENTIRE built output directory in place, with the repository's compiled `Squad.SDK` and locked `node_modules` selected by `--app-root`; do not run the four-file identity specimen. The production base must be exactly 7e73e15; a descendant is allowed only when production sources/pins are unchanged (this procedure-only correction). Record the full build commit and these non-secret artifact hashes in the disposition. Do not invoke `squad`, upgrade, repair fixtures or restore missing packages online.

Actual bridge health request: keep VM/account outbound traffic DENIED and the app CLOSED. The bridge has no command-line health flag: arguments would become a provider prompt. Use ONLY the two existing NDJSON requests below on stdin. The pinned SDK activates OTel only with an endpoint; remove telemetry settings and Node injection settings from this disposable shell, not from the normal user's environment. No model listing, prepare-session, authentication or prompt request belongs in this step.
```powershell
Get-ChildItem Env:OTEL_* | Remove-Item
Remove-Item Env:NODE_OPTIONS, Env:NODE_PATH -ErrorAction SilentlyContinue
$node = (Get-Command node -CommandType Application -ErrorAction Stop).Source
$healthStart = [Diagnostics.ProcessStartInfo]::new($node)
$healthStart.UseShellExecute = $false
$healthStart.WorkingDirectory = $sdk
$healthStart.RedirectStandardInput = $true
$healthStart.RedirectStandardOutput = $true
$healthStart.RedirectStandardError = $true
$healthStart.ArgumentList.Add($bridgeScript)
$health = [Diagnostics.Process]::Start($healthStart)
$healthErrors = $health.StandardError.ReadToEndAsync()
try {
    $health.StandardInput.WriteLine('{"type":"health_check","requestId":"sdk-live-health-1"}')
    $reply = $health.StandardOutput.ReadLineAsync()
    if (-not $reply.Wait([TimeSpan]::FromSeconds(15))) { throw 'FAILED: health response timeout' }
    $healthEvent = $reply.Result | ConvertFrom-Json
    if ($healthEvent.type -cne 'bridge_health' -or $healthEvent.requestId -cne 'sdk-live-health-1' -or $healthEvent.message -cne 'ok') {
        throw 'FAILED: unexpected health response; do not persist raw output'
    }
    $health.StandardInput.WriteLine('{"type":"shutdown"}')
    $health.StandardInput.Close()
    if (-not $health.WaitForExit(15000)) { throw 'FAILED: health bridge shutdown timeout' }
    if ($health.ExitCode -ne 0 -or $healthErrors.GetAwaiter().GetResult().Length -ne 0) {
        throw 'FAILED: health process exit/stderr; inspect only inside isolated environment'
    }
} finally {
    if (-not $health.HasExited) { Stop-Process -Id $health.Id -ErrorAction Stop; $health.WaitForExit() }
    $health.Dispose()
}
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario startup-health -Event bridge-health -Status passed -Correlation 10
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```
Expected: exactly `bridge_health`, matching local request alias, `message: ok`, then exit 0 after shutdown, with NO provider call. Record the enum event only after success; a timeout, exit error or unexpected output is `startup-health` failed/`observed-failure`, not passed. Stop before launching the app on any health failure. This is bridge responsiveness, not authenticated session compatibility.

Manual app launch: only after successful health and all gates remain satisfied, have the environment owner permit ONLY the already authorized provider traffic while retaining telemetry containment. This is the boundary after which real startup/model/session traffic may occur and billing consent applies. The app uses the disposable account's actual `$hostState`, `$roaming` and `$userProfile`; the reserved specimen directories do not redirect it. Inspect/snapshot those real isolated paths locally before/after launch and reopen, without reading secrets or exporting raw files; the kit's Snapshot command covers only its owned state tree, not KnownFolders. Use this exact command in the SAME terminal:
```powershell
$appStart = [Diagnostics.ProcessStartInfo]::new($exe)
$appStart.UseShellExecute = $false
$appStart.WorkingDirectory = $repo
foreach ($arg in @('--app-root', $repo, '--folder', $workspace)) { $appStart.ArgumentList.Add($arg) }
$app = [Diagnostics.Process]::Start($appStart)
if (-not $app.WaitForInputIdle(30000)) { throw 'FAILED: isolated app did not become input-ready' }
$app.Refresh()
if ($app.HasExited -or $app.MainWindowTitle -eq 'SquadDash Startup Failed') { throw 'FAILED: isolated app startup' }
Write-Host "Owned app PID: $($app.Id); workspace: $workspace; host state: $hostState"
```
Confirm that this PID's window shows the disposable workspace, not a restored normal project or REVIEW PROFILE banner. Do not run prompts on a mismatch. The preceding bridge-health observation is CLI-independent fixed-SDK responsiveness, NOT evidence that a lane's CLI was selected.

CLI selection gate (before lane observations): only for a provisioned lane with all earlier gates satisfied, open Preferences > General > Squad CLI Selection in this workspace's owned window. Set Selection mode to Custom path, not Auto (recommended). In Custom path, use Browse... (dialog: Select Squad CLI executable) to choose the exact provisioned npm CLI shim (.cmd/.bat) or native executable (.exe) path from this lane's manifest/pinned artifact identity; alternatively paste that full path and move focus away to save and locally probe it. Do not select node.exe, a package directory, an unpinned PATH candidate or the dependency-incomplete installed-tree specimen. Wait for CLI selection saved. and a completed probe; close and reopen Preferences to confirm the persisted Selection mode and Custom path for this workspace. Compare Installed version (not Available version), Detected source and the full Custom path with the pinned artifact identity. Installed version must match the exact lane version; Detected source must read Custom path. This UI does NOT show npm/native distribution in Custom path mode: verify npm/native from the selected path's pinned artifact provenance and SHA-256 (including the npm shim's backing package/entry script, not merely a same-version shim). Match the displayed executable path and locally inspected file hashes to that identity; a lane label, extension or version alone is insufficient. Do not use Re-probe / check for updates, update, install or download actions. If the artifact is not provisioned, selection is unavailable, the probe fails, or any version, distribution, executable path or hash mismatches or cannot be verified: STOP this lane and record cli-identity as blocked, never pass; skip its observations. Record successful local identity observations as cli-identity-selected only after all comparisons pass. Selection persists per workspace in the isolated account, not in --app-root or the specimen profile; never edit selection persistence by hand. The embedded SDK stays independently pinned at 0.9.5-insider.1; changing CLI selection does not change or qualify that SDK.

Only after this gate passes, record lane startup observations in the disposition. For passive opening, select each layout and reopen it without prompts or repair/upgrade actions; repeat the CLI selection gate for every workspace/layout change BEFORE its observations, and the reopen identity gate below after every reopen. Inspect local/main/linked/external roots and absent paths before continuing. Expect no migration, automatic repair, unexpected roster/casting writes or Personal fallback. 2.x reading legacy must retain legacy classification. Unsupported/malformed layouts may correctly block sessions; record that diagnostic outcome, not a session pass. Preserve failures without editing original config to make a lane appear compatible.

In this item's notes, record lane/layout, build/health/identity result or blocking prerequisite, safe passive-opening symptoms, and local identity/event/snapshot filenames. Missing or mismatched identity blocks lane observations; failed health stops app launch. Keep hashes and the full non-secret build commit in local evidence, never raw profile paths, account values or provider output in notes.
Expected observation (Build and CLI identity): the fixed build, CLI-independent bridge health and selected lane CLI identity are separately evidenced, or explicitly failed/BLOCKED, with safe passive-opening results and the SDK pin unchanged.
{{approval-check:sdk-live-build-identity}}

## Model list

8. In the isolated app's Preferences model selector, explicitly refresh the actual provider model list, choose an available model, and record the observed model-list event. A prompt asking the model what it is, an offline fixture list or a cached dropdown is insufficient. No real list or no authenticated model means BLOCKED. Do not force an invented model ID. This action and all prompts below are billable opt-in actions, not part of Prepare.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario models -Event models-listed -Status passed -Correlation 1
```
Expected: the provider's real list and selected model are visible in the isolated UI. `passed` on an event means only an operator-observed event, never lane certification. Use numeric local aliases for correlation; never paste model/account/session identifiers, tokens, endpoints or raw logs into these events.

If refresh fails, record its safe symptom; missing consent, authentication or verified lane state means BLOCKED, not a cached-list pass. In this item's notes, record lane/layout, refresh/selection outcome or blocking prerequisite and local event filenames, without model/account identifiers.
Expected observation (Model list): an actual provider refresh and available model selection are observed, or the failure/BLOCKED reason is explicit.
{{approval-check:sdk-live-models}}

## Session streaming

9. In the Coordinator composer, send this ordinary-session/streaming prompt. Observe incremental output before completion, the same session/turn identity in the isolated UI, and no unsolicited tools:
```text
This is an explicitly authorized disposable SDK qualification session. Do not modify files, delegate, access credentials, or use the network. Reply with ten short numbered lines, each starting SDK-LIVE-STREAM, then end with SDK-LIVE-DONE.
```
Expected: a real coordinator answer streams and completes once. Record first delta and session start as separate events; retain only local correlation aliases.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario coordinator-stream -Event session-start -Status passed -Correlation 2
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario coordinator-stream -Event delta -Status passed -Correlation 2
```

If creation, streaming or completion fails, record that failure; missing approved model access or lane prerequisites means BLOCKED and no prompt is sent. In this item's notes, record lane/layout, safe streaming/completion symptom or blocking prerequisite, numeric local correlation alias and local event filenames, never provider session IDs.
Expected observation (Session streaming): authentic coordinator creation, incremental output and one completion occur in the same turn, or the failure/BLOCKED reason is recorded; a completed answer alone does not prove streaming.
{{approval-check:sdk-live-streaming}}

## Tool lifecycle

10. In the same disposable project's Coordinator composer, send the tool-lifecycle prompt. Approve only the exact fixture-local read/write if the UI requests permission; reject paths outside this project:
```text
Read only fixture-input.txt in this disposable project using a file tool. Create sdk-live-tool.txt in this project containing exactly SDK-LIVE-TOOL, then read it back and report that marker. Do not read any .env, credential, profile or other workspace file. Do not invoke shell, network, package install, upgrade, casting or roster tools.
```
Expected: tool start and completion correlate in the UI and the only intended workspace mutation is `sdk-live-tool.txt`. A tool error is failed, not a missing successful event. Capture enum-only events, then snapshot:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario tool-lifecycle -Event tool-start -Status passed -Correlation 3
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario tool-lifecycle -Event tool-end -Status passed -Correlation 3
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```

On unexpected writes, stop owned test activity; a tool error is failed and missing prerequisites mean BLOCKED without execution. In this item's notes, record lane/layout, safe correlation/write symptom or blocking prerequisite and local event/snapshot filenames, not tool arguments or results.
Expected observation (Tool lifecycle): correlated tool start/completion and only the permitted marker-file mutation are evidenced, or the actual failure/BLOCKED reason and any unsafe write are recorded.
{{approval-check:sdk-live-tools}}

## Named delegation

11. In the Coordinator composer, request the existing named member. Do not launch an agent to prepare or run this kit; this delegation is solely the separately consented live scenario:
```text
Delegate one read-only task to the existing named team member Fixture Agent: read only fixture-input.txt in this disposable project and return SDK-LIVE-NAMED plus a one-sentence summary. Do not create or onboard an agent, edit roster/casting, use a temporary substitute, access credentials, or touch another workspace. If named delegation is unavailable, report it explicitly.
```
Expected: the named member, not a temporary stand-in or coordinator impersonation, receives and completes the task. No casting/roster/template initialization is allowed. Record `named-delegation`/`delegation` with correlation 4 and a snapshot; missing roster resolution on legacy-dot is a failure or block, not an invitation to repair the source fixture.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario named-delegation -Event delegation -Status passed -Correlation 4
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```

If the member cannot resolve or delegation fails, record the failure/block without onboarding, repairing or substituting. In this item's notes, record lane/layout, safe named-routing/casting symptom or blocking prerequisite and local event/snapshot filenames; retain no raw agent payloads.
Expected observation (Named delegation): the existing named member receives and completes the task without roster/casting initialization, or its failure/BLOCKED reason is explicit.
{{approval-check:sdk-live-delegation}}

## Active-turn workflow

12. Start a long ordinary coordinator response, then use the existing Edit > Steer action while that same turn is active:
```text
Without tools, writes or delegation, produce a numbered list of 200 short sentences beginning SDK-LIVE-BEFORE. This is a steering and cancellation qualification turn.
```
Immediately paste this steering message into the composer, choose Edit > Steer and select the running Coordinator:
```text
Change the remaining response to exactly SDK-LIVE-AFTER and then finish. Acknowledge this steering within the existing active turn; do not create another session.
```
If the turn finishes too quickly, record unexecuted and retry only with renewed operator intent; never infer steering from a later normal prompt. Rejected steering is a failure; missing approved active-turn prerequisites means BLOCKED. In the steering item's notes, record lane/layout, safe same-turn symptom or blocking prerequisite, numeric local correlation alias and local evidence filenames.
Expected observation (Active-turn steering): steering is accepted for the active target and visibly changes that same turn, or its failure/BLOCKED/unexecuted reason is recorded independently of cancellation.
{{approval-check:sdk-live-steering}}

Start the long prompt again, then use the existing Stop all running work (Ctrl+Break) control during output. Expect active work to stop without late tool writes. Close the owned window normally (Alt+F4 after work stops), then confirm shutdown in the same terminal BEFORE recording successful events or reopening. Record each successful event below ONLY if that specific action succeeded; a steering failure does not prevent independently recording a successful abort/shutdown:
```powershell
if (-not $app.WaitForExit(30000)) {
    throw "FAILED: owned app PID $($app.Id) still running; stop this procedure and inspect only that process"
}
if ($app.ExitCode -ne 0) { throw 'FAILED: isolated app shutdown exit code' }
$app.Dispose()
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario steering -Event steer-accepted -Status passed -Correlation 5
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario abort-shutdown -Event abort -Status passed -Correlation 6
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario abort-shutdown -Event shutdown -Status passed -Correlation 6
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```
Do not terminate unrelated processes. A force-stop is a failure observation, never evidence of graceful shutdown.

Timeouts, nonzero exit or late writes are failures; missing prerequisites leave abort/shutdown BLOCKED rather than inferred from steering. In the abort/shutdown item's notes, record lane/layout, safe cancellation/exit symptom or blocking prerequisite and local event/snapshot filenames. Dispose only an exited owned process handle.
Expected observation (Abort and shutdown): active work stops without late writes and the owned app exits cleanly, or the failure/BLOCKED reason is explicit; force-stop never counts as graceful closure.
{{approval-check:sdk-live-abort-shutdown}}

## Persistence and resume

13. Reopen/resume the SAME account, build, KnownFolder profile and workspace, without reset, reseed, rebuilding or a new session substitute. In the same terminal, recheck the executable/assembly/bridge identities, then start the exact saved command again:
```powershell
if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $exeHash -or
    (Get-FileHash -LiteralPath ([IO.Path]::ChangeExtension($exe, '.dll')) -Algorithm SHA256).Hash -cne $dllHash -or
    (Get-FileHash -LiteralPath $bridgeScript -Algorithm SHA256).Hash -cne $bridgeHash) {
    throw 'BLOCKED: artifact changed before reopen'
}
if ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value -cne $account.User.Value -or
    (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'SquadDash') -cne $hostState) {
    throw 'BLOCKED: profile changed before reopen'
}
$app = [Diagnostics.Process]::Start($appStart)
if (-not $app.WaitForInputIdle(30000)) { throw 'FAILED: reopened app did not become input-ready' }
$app.Refresh()
if ($app.HasExited -or $app.MainWindowTitle -eq 'SquadDash Startup Failed') { throw 'FAILED: isolated app reopen' }
Write-Host "Reopened owned app PID: $($app.Id)"
```
CLI reopen identity gate (before resume observations): in this reopened PID's same workspace, open Preferences > General > Squad CLI Selection again. Repeat the CLI selection gate's full comparison against the pinned artifact identity: persisted Selection mode must be Custom path, Installed version must match the exact lane version, Detected source must be Custom path, and the full Custom path, npm/native distribution provenance and SHA-256 of the executable/backing package must still match. Do not infer identity from restored history or the app/bridge hashes. If selection is unavailable or any field mismatches or cannot be verified: STOP this lane and record cli-identity as blocked, never pass; do not resume or make further lane observations. Record cli-identity-reopened only after this comparison passes; the embedded SDK stays independently pinned at 0.9.5-insider.1.

Confirm the same disposable project and persisted history in this PID's window. Select the persisted coordinator conversation and submit:
```text
Resume this persisted conversation without tools or writes. State the SDK-LIVE marker used in our prior tool-lifecycle task, then reply SDK-LIVE-RESUMED. If prior context is unavailable, say so rather than inventing it.
```
Expected: persisted history and the actual provider session identity are restored, not merely a plausible answer from fresh context. The marker answer alone is insufficient. Record `reopen-resume`/`resume`, correlation 7, and snapshot. Inspect Personal/global paths and casting after reopen: legacy Personal absence stays absent unless a separately authorized operation explicitly creates it; 2.x managed must not treat Personal as project state. SDK-global directory creation during lookup must be recorded, not hidden.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario reopen-resume -Event resume -Status passed -Correlation 7
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```

Changed build/account/profile or unverifiable reopened CLI identity blocks resume; lost history/context or unexpected writes are failure evidence, not permission to reseed. In this item's notes, record lane/layout, safe continuity/state symptom or blocking prerequisite and local identity/event/snapshot filenames, never actual provider session IDs or profile values.
Expected observation (Persistence and resume): same-state history and actual session continuity survive reopen with the CLI identity rechecked, or the failure/BLOCKED reason is recorded, including unexpected Personal/global/casting changes.
{{approval-check:sdk-live-resume}}

## Existing remote control

14. Only in the isolated app and only with separately approved existing exposure, use the existing Remote menu/UI and its current connection workflow. Do not manage an external host, change binding/firewall/authentication, expose another port or copy credentials into this kit. From the already authorized remote client, submit:
```text
Reply SDK-LIVE-REMOTE in this existing disposable coordinator conversation. Do not use tools, delegate, change files or change remote settings.
```
Expected: delivery and streamed response appear in the intended existing conversation. Reconnect through the same UI and inspect history/duplicates. Do not claim private recipient delivery: the existing bridge broadcasts. An unavailable authorized client/exposure means BLOCKED, not a configuration task. Record `remote-control`/`remote`, correlation 8, only if observed:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario remote-control -Event remote -Status passed -Correlation 8
```

Record delivery/reconnect failures or missing approved exposure/client prerequisites as failed/BLOCKED; do not expand access to continue. End only the owned test connection. In this item's notes, record lane/layout, safe delivery/duplicate symptom or blocking prerequisite and local event filenames, never URLs, credentials or recipient identities.
Expected observation (Existing remote control): the intended existing conversation receives delivery/streaming and reconnect history is inspected, or the failure/BLOCKED reason is explicit; broadcast behavior is not private delivery.
{{approval-check:sdk-live-remote}}

## Native continuation

15. Native retained-worker `write_agent` continuation is currently UNVERIFIED. Only if the separately provisioned exact native lane actually exposes both a retained worker and native `write_agent`, send the following in that native session; otherwise record `native-continuation` as BLOCKED without using a new worker or steering as a substitute:
```text
Create one read-only retained worker named sdk-live-retained in this disposable project. Ask it to remember SDK-LIVE-NATIVE-A and finish its first response. Continue that SAME retained worker using native write_agent with the message: "Recall the marker from your first turn, then reply SDK-LIVE-NATIVE-B; do not read or write files or use network." Report whether the same worker identity and prior context survived. If native write_agent or retention is unavailable, report BLOCKED and do not substitute a fresh worker or ordinary steering.
```
Expected: the native tool trace proves same-worker continuation and context, or the native row remains explicitly blocked/unverified. Record an enum-only event only after observing it:
```powershell
if ($lane -cne 'one-x-native') { throw 'BLOCKED: this is not the exact native lane' }
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario native-write-agent -Event native-write-agent -Status passed -Correlation 9
```

Missing exact native artifact, retention or native tool leaves this BLOCKED/unverified; lost identity/context is failed, never a fresh-worker pass. Finish or stop only the owned retained worker through its supported controls. In this item's notes, record lane/layout, safe continuity symptom or blocking prerequisite and sanitized local evidence filenames, not actual worker identifiers or raw traces.
Expected observation (Native continuation): genuine native same-worker continuation preserves prior context, or the failure/BLOCKED/unverified reason is recorded without a substitute worker or ordinary steering.
{{approval-check:sdk-live-native-continuation}}

## Outcome records and disposition

16. Record the disposition for each lane/layout/scenario in [append-only outcome records](app://open-path:artifacts/sdk-live-spike/records); the [base matrix](app://open-path:artifacts/sdk-live-spike/outcomes.json) is a never-overwritten template. The additive [CLI identity outcome matrix](app://open-path:artifacts/sdk-live-spike/cli-identity-outcomes.json) has a separate cli-identity row for every lane/layout without replacing any existing outcome. The six lane names are `legacy-012`, `legacy-013`, `one-x-npm`, `one-x-native`, `two-managed`, `two-reading-legacy`.

CLI lane-change identity gate (before new lane observations): close the previous owned app normally and confirm exit before changing lanes. For EVERY new lane/layout, select its manifest row and launch its workspace using step 7, then repeat the CLI selection gate in Preferences > General > Squad CLI Selection: explicitly select the new lane's exact executable using Selection mode Custom path, confirm CLI selection saved., and compare Installed version, Detected source (Custom path), full Custom path, npm/native distribution provenance and SHA-256 against THAT lane's pinned artifact identity. Never carry forward another workspace's selection, Auto resolution or prior lane's identity evidence. If the artifact is not provisioned, selection is unavailable or any field mismatches or cannot be verified: STOP this lane and record cli-identity as blocked, never pass; no lane observations may follow. Record cli-identity-lane-changed only after this comparison passes, and repeat the CLI reopen identity gate after every reopen before resume. The embedded SDK stays independently pinned at 0.9.5-insider.1.

Repeat conditional steps 7-15 independently for every provisioned supported lane/layout, selecting that row at step 7; `$lane`, `$layout` and `$workspace` label observations but do not select the CLI. Record unsupported scenarios as blocked, not passed. For 2.x reading legacy, actual 0.12.0, 0.13.1 and exact 1.x producer captures are separate prerequisites; none is supplied by the synthetic copies. Minimal/unknown/malformed states qualify only their safe diagnostic behavior, never an ordinary session that could not run. Missing authentication/exact artifacts always blocks qualification.

For a missing, unavailable or mismatched CLI identity, record the gate block using the selected row and STOP that lane:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordOutcome -Lane $lane -Layout $layout -Scenario cli-identity -Status blocked -Reason cli-identity
```
Only after an actual successful comparison, record its enum-only observation with the matching stage (cli-identity-selected, cli-identity-reopened or cli-identity-lane-changed); this is not a qualification pass:
```powershell
$identityStage = Read-Host 'Observed identity stage: cli-identity-selected, cli-identity-reopened or cli-identity-lane-changed'
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane $lane -Layout $layout -Scenario cli-identity -Event $identityStage -Status passed -Correlation 11
```

For the CURRENT unprovisioned kit, record the host gate block without launching; if a different prerequisite is missing, use the matching reason from step 4:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordOutcome -Lane legacy-012 -Layout local -Scenario startup-health -Status blocked -Reason host-isolation
```
For an attempted SDK scenario that actually fails, record failed with its lane/layout/scenario, rather than overwriting a blocked or successful observation:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordOutcome -Lane $lane -Layout $layout -Scenario coordinator-stream -Status failed -Reason observed-failure
```
Run that second command ONLY for a real attempted failure. Allowed statuses are blocked, failed and unexecuted; this blocked kit refuses qualification-passed records. Preserve all prior records. Use [event records](app://open-path:artifacts/sdk-live-spike/events) and [trace policy](app://open-path:artifacts/sdk-live-spike/trace-policy.json): enum-only observations, no raw provider trace, screenshots of secrets, prompt/tool payloads, URLs or credential/session identifiers. Failure report: reply with lane, layout, scenario, status, safe symptom and local evidence filenames only.

Reconcile every item's notes with the append-only records across all six lanes and required layouts, including skipped scenarios and contradictory observations. Missing records or recording failures leave the affected evidence incomplete; name the gap, never invent a result. In this item's notes, record affected lane/layout/scenario, safe symptom or blocking prerequisite, local evidence filenames and the evidence-backed retain/remedy/BLOCKED disposition.

The overall SDK disposition question belongs to GATE-003: retain the current SDK or apply the specifically identified smallest remedy? Recommend retention only if the complete matrix supports ordinary sessions and safety. Otherwise identify the exact failing import, request/event, filesystem, persistence or remote-control contract; compare host invocation/optional dispatch, a narrow existing-boundary adapter, a compatible patch/minor, then only a major replacement with demonstrated legacy Personal Squad equivalence. Missing evidence leaves the decision BLOCKED; no speculative upgrade is authorized.
Expected observation (Outcome records and disposition): every required lane/scenario is explicitly unexecuted, blocked, failed or independently evidenced, with notes matching records and the SDK decision input recorded. Diagnostics can support a smallest-remedy decision despite a failing SDK; evidence approval does NOT certify compatibility or authorize launch, migration, downloads, billing, exposure changes or a pin change.
{{approval-check:sdk-live-outcomes}}

## Closure and cleanup

17. After recording the disposition, stop running work and close only the owned isolated app normally with Alt+F4 if launched; repeat step 12's WaitForExit/exit-code confirmation for the reopened `$app` before disposal. Keep evidence until the coordinator has absorbed this ONE Inbox and reviewed it. Cleanup is optional and destructive only to these generated copies; never run it before evidence review. Read [the ownership identity](app://open-path:artifacts/sdk-live-spike/owner.json), then use the exact bounded cleanup command if disposal is authorized:
```powershell
$owned = Get-Content -LiteralPath '.\artifacts\sdk-live-spike\owner.json' -Raw | ConvertFrom-Json
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Cleanup -CleanupTarget (Join-Path (Get-Location) 'artifacts\sdk-live-spike') -OwnershipId $owned.ownershipId -ConfirmCleanup -Closed
```
Cleanup refuses another root, ownership mismatch or reparse/symlink traversal; it does not delete the durable Inbox source, the installed CLI, source fixtures, normal profile or any remote host. Actual isolated-account KnownFolder/credential state and the runnable build are OUTSIDE this cleanup; their disposal belongs to the environment owner, not this script. Artifact links cease resolving after intentional disposal; retain the reviewed evidence before cleanup. A later fresh kit requires a separate reviewed disposition of the retained Inbox source, not silent overwrite.

In this item's notes, record lane/layout, clean closure or never-launched state, disposal performed or deliberately deferred, and local retained evidence filenames. Record closure failures, cleanup refusals or blocking prerequisites truthfully; unresolved running work is not safe closure. Optional disposal need not run to complete this evidence item.
Expected observation (Closure and cleanup): owned activity is closed or explicitly never launched, evidence is retained for review, and bounded disposal is performed, deferred or failed/BLOCKED with its reason, without touching unrelated state.
{{approval-check:sdk-live-cleanup}}

:::detail Source evidence, provenance and immutable identities
The generated manifest contains SHA-256 identities for the installed 0.12.0 package, identity-only prepared build files, fixture contract/layout payload, script inputs, lockfiles and fixed SDK bridge. Installed-tree identity excludes nested node_modules and is not release archive integrity. All generated workspaces have null release producer; all 18 layouts reuse the immutable fixture contract. The embedded SDK remains 0.9.5-insider.1. No 0.13.1/1.x/2.0.0 distribution was downloaded or executed.

[Open host AppData source](app://open-path:SquadDash/SquadDashPaths.cs): AppData falls back to Environment.GetFolderPath(LocalApplicationData); ConfigureReviewAppData is review-only. [Open startup parser](app://open-path:SquadDash/StartupFolderParser.cs): --app-root is separate from review profile. [Open review session](app://open-path:SquadDash/WorkstreamReviewSession.cs): Open configures review AppData; ThrowIfProviderExecutionForbidden rejects real AI. [Open existing review tooling](app://open-path:tools/Open-WorkstreamReview.ps1): uses that guarded review infrastructure, not a live provider profile. [Open bridge startup](app://open-path:Squad.SDK/runPrompt.js): main initializes agent-mode telemetry before dispatch and is invoked at module load. Step 7 removes OTEL settings before dispatch and requires denied health egress; the installed fixed SDK's runtime/otel.js returns without providers when no endpoint is set. These inline commands are unexecuted human instructions, not a live-health claim from offline tests.

[Open fixture contract](app://open-path:SquadDash.Tests/Fixtures/SquadCompatibility/compatibility-fixture-contract.v1.json) and [Open layouts](app://open-path:SquadDash.Tests/Fixtures/SquadCompatibility/layouts.v1.json). The legacy teamRoot '.' resolver mismatch is not missing imports. The SDK adapter above mocked transport showed no ordinary-session casting writes, but actual CLI internals are not certified. resolvePersonalSquadDir can implicitly create the SDK global directory. Retained-worker native write_agent and authentic remote behavior remain unverified; current remote exposure is unchanged.
:::
'@

[pscustomobject]@{
    subject = 'SDK live qualification disposition - blocked gates and disposable manual fixtures'
    from = 'coordinator'
    priority = 'high'
    body = $body
    attachments = @()
}

#requires -Version 7.0
[CmdletBinding()]
param()

# A single inline Inbox procedure, not a launcher or a separate operator runbook.
$body = @'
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

4. Establish the isolation gate BEFORE any launch. The exact reserved path for the first fixture's host state is `D:\Drive\Source\SquadDash-public\artifacts\sdk-live-spike\state\legacy-012\local\profile\appdata`; [open that reserved path](app://open-path:artifacts/sdk-live-spike/state/legacy-012/local/profile/appdata). It is NOT wired to a live host. Other rows reserve their own `profile\appdata`, `profile\roaming`, `profile\local` and `profile\user`. Their Personal path is `profile\roaming\squad\personal-squad`, initially absent. Do not assume HOME, APPDATA or LOCALAPPDATA overrides Windows KnownFolder/.NET paths. `--app-root` does not isolate host AppData. Review profiles have fake/provider guards and MUST NOT be used for live sessions.

There is currently NO supported safe live-launch or startup/health command in this kit. Launch is BLOCKED even with consent. Do not import/run `runPrompt.js`, start SquadDash normally, change the normal profile, disable review guards, or add speculative production switches. The precise access prerequisite is a separately provisioned disposable Windows account/VM with verified KnownFolder, credential-store, SDK-global/Personal and telemetry isolation, plus an approved launch/health procedure and exact artifact/capture identities. Startup must disable or contain telemetry and auth startup before health; otherwise record `telemetry-startup` and do not run it. Request this prerequisite without seeking credentials or downloading here. To confirm the safe refusal, use:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Launch
```
Expected: a BLOCKED error before any process starts. This is a gate result, not an SDK failure or a live-health pass.

5. Decide whether to authorize the later authentic, potentially billable scenarios. Declining or missing consent means BLOCKED qualification and all authentic actions below stay unexecuted. Only if you explicitly consent, record the opt-in separately:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Consent -BillableOptIn
```
Expected: consent is recorded but does not override isolation, authentication, exact-artifact or producer-capture gates. Authentication must be separately provisioned inside the isolated environment by its owner; never copy normal-profile credentials or put them in this kit. If any gate is missing, skip live steps 7-15 and proceed directly to recording the blocked disposition in step 16. The conditional steps remain inline for provisioned lanes; this generator cannot unblock them.

6. Before and after each permitted stage, take a snapshot using [the snapshot folder](app://open-path:artifacts/sdk-live-spike/snapshots) and compare it with [original pre-state](app://open-path:artifacts/sdk-live-spike/snapshots/pre-state.json). All workspace/main/linked/external/profile trees, empty directories and watched absent paths are included. Snapshots never ingest operator/provider file contents. They are metadata-only after preparation; unchanged metadata does NOT prove unchanged bytes. If byte-preservation evidence is required, mark it incomplete pending an approved secret-safe capture instead of calling it passed.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```
Expected: a new uniquely named observation, never replacement of pre-state. Unrequested global/Personal creation, casting/roster/config writes or writes outside owned state block qualification; stop immediately on an escape.

7. ONLY AFTER the separately approved isolation/startup procedure exists and all gates pass, open one exact lane's disposable project in that isolated live app and record actual startup/health observations. Do not substitute the review app or the identity-only build copy. For passive opening, select each layout and reopen it without running prompts or repair/upgrade actions; inspect local/main/linked/external roots and absent paths before continuing. Expect no migration, automatic repair, unexpected roster/casting writes or Personal fallback. 2.x reading legacy must retain legacy classification. Unsupported/malformed layouts may correctly block sessions; record that diagnostic outcome, not a session pass. Preserve failures without editing the original config to make the lane appear compatible.

8. In the isolated app's Preferences model selector, explicitly refresh the actual provider model list, choose an available model, and record the observed model-list event. A prompt asking the model what it is, an offline fixture list or a cached dropdown is insufficient. No real list or no authenticated model means BLOCKED. Do not force an invented model ID. This action and all prompts below are billable opt-in actions, not part of Prepare.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario models -Event models-listed -Status passed -Correlation 1
```
Expected: the provider's real list and selected model are visible in the isolated UI. `passed` on an event means only an operator-observed event, never lane certification. Use numeric local aliases for correlation; never paste model/account/session identifiers, tokens, endpoints or raw logs into these events.

9. In the Coordinator composer, send this ordinary-session/streaming prompt. Observe incremental output before completion, the same session/turn identity in the isolated UI, and no unsolicited tools:
```text
This is an explicitly authorized disposable SDK qualification session. Do not modify files, delegate, access credentials, or use the network. Reply with ten short numbered lines, each starting SDK-LIVE-STREAM, then end with SDK-LIVE-DONE.
```
Expected: a real coordinator answer streams and completes once. Record first delta and session start as separate events; retain only local correlation aliases.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario coordinator-stream -Event session-start -Status passed -Correlation 2
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario coordinator-stream -Event delta -Status passed -Correlation 2
```

10. In the same disposable project's Coordinator composer, send the tool-lifecycle prompt. Approve only the exact fixture-local read/write if the UI requests permission; reject paths outside this project:
```text
Read only fixture-input.txt in this disposable project using a file tool. Create sdk-live-tool.txt in this project containing exactly SDK-LIVE-TOOL, then read it back and report that marker. Do not read any .env, credential, profile or other workspace file. Do not invoke shell, network, package install, upgrade, casting or roster tools.
```
Expected: tool start and completion correlate in the UI and the only intended workspace mutation is `sdk-live-tool.txt`. A tool error is failed, not a missing successful event. Capture enum-only events, then snapshot:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario tool-lifecycle -Event tool-start -Status passed -Correlation 3
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario tool-lifecycle -Event tool-end -Status passed -Correlation 3
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```

11. In the Coordinator composer, request the existing named member. Do not launch an agent to prepare or run this kit; this delegation is solely the separately consented live scenario:
```text
Delegate one read-only task to the existing named team member Fixture Agent: read only fixture-input.txt in this disposable project and return SDK-LIVE-NAMED plus a one-sentence summary. Do not create or onboard an agent, edit roster/casting, use a temporary substitute, access credentials, or touch another workspace. If named delegation is unavailable, report it explicitly.
```
Expected: the named member, not a temporary stand-in or coordinator impersonation, receives and completes the task. No casting/roster/template initialization is allowed. Record `named-delegation`/`delegation` with correlation 4 and a snapshot; missing roster resolution on legacy-dot is a failure or block, not an invitation to repair the source fixture.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario named-delegation -Event delegation -Status passed -Correlation 4
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```

12. Start a long ordinary coordinator response, then use the existing Edit > Steer action while that same turn is active:
```text
Without tools, writes or delegation, produce a numbered list of 200 short sentences beginning SDK-LIVE-BEFORE. This is a steering and cancellation qualification turn.
```
Immediately paste this steering message into the composer, choose Edit > Steer and select the running Coordinator:
```text
Change the remaining response to exactly SDK-LIVE-AFTER and then finish. Acknowledge this steering within the existing active turn; do not create another session.
```
Expected: steering is accepted for the active target and visibly changes that turn. If the turn finishes too quickly, record unexecuted and retry only with renewed operator intent; never infer steering from a later normal prompt. Record `steering`/`steer-accepted`, correlation 5. Start the long prompt again, then use the existing Stop all running work (Ctrl+Break) control during output and close the isolated app normally after work stops:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario steering -Event steer-accepted -Status passed -Correlation 5
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario abort-shutdown -Event abort -Status passed -Correlation 6
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario abort-shutdown -Event shutdown -Status passed -Correlation 6
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```
Expected: active work stops without late tool writes and shutdown releases the owned process/session. Do not terminate unrelated processes.

13. Reopen using the SAME separately verified isolated launch procedure, profile, exact artifacts and disposable project; no reset, reseed or new session substitute. Select the persisted coordinator conversation and submit:
```text
Resume this persisted conversation without tools or writes. State the SDK-LIVE marker used in our prior tool-lifecycle task, then reply SDK-LIVE-RESUMED. If prior context is unavailable, say so rather than inventing it.
```
Expected: persisted history and the actual provider session identity are restored, not merely a plausible answer from fresh context. The marker answer alone is insufficient. Record `reopen-resume`/`resume`, correlation 7, and snapshot. Inspect Personal/global paths and casting after reopen: legacy Personal absence stays absent unless a separately authorized operation explicitly creates it; 2.x managed must not treat Personal as project state. SDK-global directory creation during lookup must be recorded, not hidden.
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario reopen-resume -Event resume -Status passed -Correlation 7
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Snapshot
```

14. Only in the isolated app and only with separately approved existing exposure, use the existing Remote menu/UI and its current connection workflow. Do not manage an external host, change binding/firewall/authentication, expose another port or copy credentials into this kit. From the already authorized remote client, submit:
```text
Reply SDK-LIVE-REMOTE in this existing disposable coordinator conversation. Do not use tools, delegate, change files or change remote settings.
```
Expected: delivery and streamed response appear in the intended existing conversation. Reconnect through the same UI and inspect history/duplicates. Do not claim private recipient delivery: the existing bridge broadcasts. An unavailable authorized client/exposure means BLOCKED, not a configuration task. Record `remote-control`/`remote`, correlation 8, only if observed:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane legacy-012 -Layout local -Scenario remote-control -Event remote -Status passed -Correlation 8
```

15. Native retained-worker `write_agent` continuation is currently UNVERIFIED. Only if the separately provisioned exact native lane actually exposes both a retained worker and native `write_agent`, send the following in that native session; otherwise record `native-continuation` as BLOCKED without using a new worker or steering as a substitute:
```text
Create one read-only retained worker named sdk-live-retained in this disposable project. Ask it to remember SDK-LIVE-NATIVE-A and finish its first response. Continue that SAME retained worker using native write_agent with the message: "Recall the marker from your first turn, then reply SDK-LIVE-NATIVE-B; do not read or write files or use network." Report whether the same worker identity and prior context survived. If native write_agent or retention is unavailable, report BLOCKED and do not substitute a fresh worker or ordinary steering.
```
Expected: the native tool trace proves same-worker continuation and context, or the native row remains explicitly blocked/unverified. Record an enum-only event only after observing it:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordEvent -Lane one-x-native -Layout local -Scenario native-write-agent -Event native-write-agent -Status passed -Correlation 9
```

16. Record the disposition for each lane/layout/scenario in [append-only outcome records](app://open-path:artifacts/sdk-live-spike/records); the [base matrix](app://open-path:artifacts/sdk-live-spike/outcomes.json) is a never-overwritten template. The six lane names are `legacy-012`, `legacy-013`, `one-x-npm`, `one-x-native`, `two-managed`, `two-reading-legacy`. Repeat conditional steps 7-15 independently for every provisioned supported lane/layout and record unsupported scenarios as blocked, not passed. For 2.x reading legacy, actual 0.12.0, 0.13.1 and exact 1.x producer captures are separate prerequisites; none is supplied by the synthetic copies. Minimal/unknown/malformed states qualify only their safe diagnostic behavior, never an ordinary session that could not run. Missing authentication/exact artifacts always blocks qualification.

For the CURRENT kit, record the host gate block without launching:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordOutcome -Lane legacy-012 -Layout local -Scenario startup-health -Status blocked -Reason host-isolation
```
For an attempted SDK scenario that actually fails, record failed with its lane/layout/scenario, rather than overwriting a blocked or successful observation:
```powershell
.\tools\Invoke-SdkLiveQualification.ps1 -Mode RecordOutcome -Lane legacy-012 -Layout local -Scenario coordinator-stream -Status failed -Reason observed-failure
```
Run that second command ONLY for a real attempted failure. Allowed statuses are blocked, failed and unexecuted; this blocked kit refuses qualification-passed records. Preserve all prior records. Use [event records](app://open-path:artifacts/sdk-live-spike/events) and [trace policy](app://open-path:artifacts/sdk-live-spike/trace-policy.json): enum-only observations, no raw provider trace, screenshots of secrets, prompt/tool payloads, URLs or credential/session identifiers. Failure report: reply with lane, layout, scenario, status, safe symptom and local evidence filenames only.

17. After recording the disposition, close only the owned isolated app/session if one was independently authorized. Keep evidence until the coordinator has absorbed this ONE Inbox and reviewed it. Cleanup is optional and destructive only to these generated copies; never run it before evidence review. Read [the ownership identity](app://open-path:artifacts/sdk-live-spike/owner.json), then use the exact bounded cleanup command if disposal is authorized:
```powershell
$owned = Get-Content -LiteralPath '.\artifacts\sdk-live-spike\owner.json' -Raw | ConvertFrom-Json
.\tools\Invoke-SdkLiveQualification.ps1 -Mode Cleanup -CleanupTarget (Join-Path (Get-Location) 'artifacts\sdk-live-spike') -OwnershipId $owned.ownershipId -ConfirmCleanup -Closed
```
Cleanup refuses another root, ownership mismatch or reparse/symlink traversal; it does not delete the durable Inbox source, the installed CLI, source fixtures, normal profile or any remote host. Artifact links cease resolving after intentional disposal; retain the reviewed evidence before cleanup. A later fresh kit requires a separate reviewed disposition of the retained Inbox source, not silent overwrite.

Final expected observation: every required lane/scenario is explicitly unexecuted, blocked, failed or independently evidenced, with missing consent/authentication/exact artifacts and the current host/startup isolation gap clearly blocking qualification. Diagnostics are complete enough to choose a host-invocation change, narrow adapter, patch/minor update or major SDK replacement despite a failing SDK; approving this disposition does NOT certify release compatibility or authorize launch, migration, downloads, billing or a pin change.
{{approval-check:sdk-live-disposition}}

:::detail Source evidence, provenance and immutable identities
The generated manifest contains SHA-256 identities for the installed 0.12.0 package, identity-only prepared build files, fixture contract/layout payload, script inputs, lockfiles and fixed SDK bridge. Installed-tree identity excludes nested node_modules and is not release archive integrity. All generated workspaces have null release producer; all 18 layouts reuse the immutable fixture contract. The embedded SDK remains 0.9.5-insider.1. No 0.13.1/1.x/2.0.0 distribution was downloaded or executed.

[Open host AppData source](app://open-path:SquadDash/SquadDashPaths.cs): AppData falls back to Environment.GetFolderPath(LocalApplicationData); ConfigureReviewAppData is review-only. [Open startup parser](app://open-path:SquadDash/StartupFolderParser.cs): --app-root is separate from review profile. [Open review session](app://open-path:SquadDash/WorkstreamReviewSession.cs): Open configures review AppData; ThrowIfProviderExecutionForbidden rejects real AI. [Open existing review tooling](app://open-path:tools/Open-WorkstreamReview.ps1): uses that guarded review infrastructure, not a live provider profile. [Open bridge startup](app://open-path:Squad.SDK/runPrompt.js): main unconditionally initializes agent-mode telemetry before dispatch and is invoked at module load. No safe startup command is inferred from offline tests.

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

---
title: Installation
nav_order: 1
parent: Getting Started
---

# Installation

How to build SquadDash, understand Squad compatibility, and recover workspace updates.


---

## Prerequisites

Make sure you have:
- **Windows** (10 or 11)
- **.NET 10 SDK** — [Download from Microsoft](https://dotnet.microsoft.com/download/dotnet/10.0)
- **Node.js 22.13+ within 22.x, or 24+** for the embedded bridge — [Download from nodejs.org](https://nodejs.org/)

Verify Node.js is installed:

```bash
node --version
npm --version
npx --version
```

For source development, make all three accessible on your `PATH`. npm acquisition needs Node and npm; an existing standalone CLI uses its bundled runtime, not npm. The bridge still needs its own compatible Node executable.

The exact npm CLI **2.0.0** package declares `>=22.5.0`; the qualified dependency closure, including **@github/copilot-sdk 1.0.28**, requires **>=22.12.0**. Step 11 used **Node 22.22.1 / npm 10.9.4**. The embedded **@bradygaster/squad-sdk 0.9.5-insider.1** remains independent, with **@github/copilot-sdk 0.1.32** and retained patches. Its SDK engine and production parser dependencies intersect at Node **22.13+ within 22.x, or 24+**. Existing npm selections are assessed against their installed CLI/SDK engine metadata; Node 18 is insufficient.

---

## Clone the Repository

```bash
git clone <repo-url>
cd SquadDash
```

---

## Install Root Dependencies

The root `package.json` and lock retain **Squad CLI 0.12.0** development tooling. This is not the app's new-install default (**2.0.0**) or its embedded SDK (**0.9.5-insider.1**):

```bash
npm ci
```

---

## Build

Build the entire solution with:

```bash
dotnet build squad-dash.slnx -p:EnableRunSlotDeployment=false
```

Or open `squad-dash.slnx` in **Visual Studio 2022+** and press **F5**.

The explicit build property avoids deploying to active Run slots; ordinary Debug builds can deploy.

---

## Project Structure

| Folder | Description |
|---|---|
| `SquadDash/` | Main WPF application (`net10.0-windows`). Entry point: `App.xaml`. |
| `SquadDashLauncher/` | Thin launcher that manages hot-swappable runtime slots. Handles deploy-and-restart during Debug builds. |
| `Squad.SDK/` | TypeScript SDK project for Node.js-side Squad interaction. |
| `SquadDash.Tests/` | NUnit test suite. Run with `dotnet test`. |

---

## Run

Launch the app:

```bash
dotnet run --project SquadDash
```

Or from Visual Studio: **F5**.

On first launch, you'll be prompted to select a workspace folder.

---

## Run Tests

```bash
dotnet test SquadDash.Tests\SquadDash.Tests.csproj --no-build --no-restore --filter "FullyQualifiedName~SquadReleaseReviewInventory|FullyQualifiedName~SquadCompatibilityFixture|FullyQualifiedName~Documentation"
```

Tests use NUnit 4.4+. This is a focused documentation/fixture check, not a full-suite result. Historical broader-suite attempts stalled; see the evidence boundaries below.

## New Squad acquisition

Opening/reopening passively reads installation/team state; it does not install, repair, migrate or upgrade it, or query npm. Restoring previously authorized work and externally triggered documentation invalidation are separate opening side effects, not permission to mutate casting or upgrade files.

Choose **Install Squad** explicitly. A usable existing selected installation is preserved (Auto precedence: native, workspace npm, global npm). An explicitly selected unusable source reports its error rather than being silently replaced. Only when new acquisition is needed does the workspace path create `package.json` if absent and request:

```powershell
npm install --save-dev --save-exact --registry=https://registry.npmjs.org --@bradygaster:registry=https://registry.npmjs.org @bradygaster/squad-cli@2.0.0
```

This documents the application's acquisition command, not a recovery command. New global acquisition uses the same exact pin/registry; promotion does not trigger global installation or upgrade existing packages. Both registry flags are enforced. There is no fallback to `latest`, another version or a preview/insider dist-tag.

**npm only:** new native acquisition is blocked before WinGet execution; npm qualification does not qualify the native distribution. Existing native selections, including the historical `BradyGaster.SquadCLI` identity, remain discoverable and untouched.

After verifying the acquired CLI identity, SquadDash reports **acquired-only**. It does not claim a ready workspace, even on refresh/reopen. No vanilla 2.x `init` or host repair runs: the inspected exact artifact can rewrite `.copilot\mcp-config.json` and record CLI identity outside the workspace. Existing 2.x initialization is also unavailable before command execution. This promotion is not a fresh 2.x team-bootstrap workflow; use an existing supported workspace rather than bypassing the unavailable operation with force, migration or host file edits. npm package/lock/dependency changes from explicit acquisition are distinct from workspace initialization.

## Compatibility and evidence

The supported **Squad 0.12 through 2.x** range means capability-qualified lanes **0.12.x, 0.13.x, 1.x and 2.x**, not all 0.x minors or blanket certification of future 2.x releases. Active CLI identity, workspace producer/layout and embedded SDK identity are separate dimensions; `config.version` is a schema field, not CLI or migration provenance.

| Surface | Supported boundary |
|---|---|
| Personal Squad | Older-runtime lanes 0.12/0.13/1.x only, with a current runtime binding; unavailable for 2.x and unknown/unsupported selections. |
| Host casting/repair | Legacy writes require both an eligible runtime and safe observed state. Managed/uncertain state remains protected even with an older CLI. |
| Managed casting | Source-qualified stable **2.0.0** supports confirmed host Cast and optional Rai/Fact Checker roster operations on admitted local targets; other versions and linked/external targets are not qualified for these actions. Restoration/deactivation/retirement remain unavailable. See [casting ownership](../concepts/squad-team.md#casting-ownership). |
| Workspace update | Only the qualified **0.12.0 project-local** reference preview/apply contract, including worktree-local `.squad`; managed state can still block Apply. No live CLI preview acquisition is enabled. |
| 2.x unavailable operations | Initialization, doctor/host repair, workspace upgrade, update-check JSON and models-refresh. Unsupported upgrade preview has no approval; prepare/apply cannot mutate. Native acquisition is unavailable for every version. |
| Ordinary sessions | Independent embedded SDK **0.9.5-insider.1** with targeted casting guards; ordinary non-protected coding remains available. This is not live-provider certification for every CLI lane. |
| Unknown/out-of-range identities | Diagnostic reads; no inferred legacy mutation capability. Stable, preview, insider and build identities are not interchangeable qualifications. |

Source anchors: `SquadDash\SquadRuntimeCompatibility.cs`, `PersonalSquadPresentation.cs`, `SquadInstallerService.cs`, `SquadCastingService.cs`, `WorkspaceUpgradeService.cs`, `WorkspaceUpgradeRecoveryStore.cs`, and `SquadDash\Assets\squad-acquisition-evidence.v1.json`.

### Exact combinations and results

The current producer is **SQUADCOMPAT-20261124-011**, delivered by commits **bb8df8c** (candidate evidence) and **43d918c** (bounded promotion). The authoritative record is `SquadDash.Tests\Fixtures\SquadCompatibility\focused-default-qualification.v1.json`: use its `continuation`, `finalPackage` and `rollback` for the final disposition. Earlier `historicalBlockers` and `priorAttemptFinalPackage` remain failed/blocked history, not the current default.

| Evidence class | Exact combination and observed result | Does not establish |
|---|---|---|
| Actual npm artifact | CLI **2.0.0**, bundled Squad SDK **2.0.0**, Copilot SDK **1.0.28**, Node **22.22.1**, npm **10.9.4**; isolated install of **221 packages**, resolution/install/version/top-level help all exit **0**. Production resolution and repeated opening of representative legacy-local/minimal managed 2.x state preserve byte snapshots; unsupported preview/prepare/apply run zero mutation commands. Adopted from bb8df8c without reinstalling. | Real 2.x init, doctor, upgrade apply, authenticated sessions or every future transitive resolution. |
| Deterministic host/provider fixtures | CLI output inputs **0.12.0, 0.13.1, 1.0.0, 2.0.0 and unknown**, embedded SDK **0.9.5-insider.1**; **95** composed rows cover 18 synthetic layouts plus managed-local combinations. Real host/bridge code uses fake process/provider transport for session startup, prompts, protected direct/delegated coding, switching and repeated opening. Supported **0.12.0** upgrade apply/failure/restore/reopen is simulated. Continuation also covers acquired-only UI and zero-mutation 2.x denial. | Installed released versions for every row, authentic producer layouts, provider health or real 2.x apply. |
| Final focused results | Build **0 errors / 36 warnings**; extended NUnit **1024/1024**, no hang timeout; guarded Node **17/17** plus session/packaging **414/414**; final handoff subset **62/62**; package inspection and four mismatch controls **5/5**. Counts are separate runs, not additive distinct coverage. | Broad-suite completion or a new human attestation. |
| Actual Release package | **SquadDash-1.0.0.4859-Setup.exe** and its published inputs: compiled policy **2.0.0**, legacy baseline **0.12.0**, embedded SDK **0.9.5-insider.1**, both reviewed patches and patched runtime hashes. | Installer execution, native UI behavior, Run-slot deployment or authentication. |
| Historical authenticated smoke | Step 7 **GATE-001**, prepared build **1.0.0+667f3444def07232fd5ee3384307dcd31507827c**, global npm CLI **0.13.0**, embedded SDK **0.9.5-insider.1**: human-observed opening, coordinator response, named-agent delegation, transcript return and a new reply after relaunch. | CLI 0.13.1, 2.0.0, exact provider-session resume, retained-worker identity, full authenticated lifecycle or native CLI distribution qualification. |

The fixture row names are representative regressions, not an assertion that every release in the range was installed/tested. Step 11's continued acquisition/session checks use deterministic fixtures; only the prior isolated candidate checks used the actual installed CLI. Historical smoke remains scoped to its old build and normal profile; no historical acceptance or hash is refreshed.

### Traceable artifacts and commands

Unless stated otherwise, paths below are under `SquadDash.Tests\Fixtures\SquadCompatibility\`:

| Path | Retained evidence |
|---|---|
| `focused-default-qualification.v1.json` | Pins, exact artifact identities, commands/results, failed-attempt dispositions, final promotion and rollback. |
| `step011\candidate-package-lock.json` | Exact qualified dependency closure, tarball sources and integrities; does not freeze later users' npm resolution. |
| `step011\artifact-hashes.v1.json`, `step011\final-trx.zip`, `step011\version.log`, `step011\help.log` | Initial candidate provenance/results. |
| `step011\continuation\commands-results.v1.json`, `step011\continuation\runs.zip`, `step011\continuation\artifact-hashes.v1.json` | Final commands, logs, TRX and integrity manifest, including preserved intermediate failures. |
| `step011\continuation\final-package-inspection.json` | Release inputs, SDK/patch hashes and installer identity. |
| `release-manual-review-kit.v1.json` | Historical Step 10 inventory, representative composed coverage, accepted Step 7 smoke and residuals. Not a runnable current certification gate. |
| `sdk-offline-contract-report.v1.json` | Retained fixed-SDK characterization, including `teamRoot: "."` mismatch. |

Recorded Release installer (repository-relative, generated and **not guaranteed in a clean checkout**): `artifacts\squadcompat-011-final\SquadDash-1.0.0.4859-Setup.exe`. SHA-256: `a070b9bd384cc48fdbced2353767df576c8a52cf1c19ee8b66f7192fe370d4f3`. It was built from continuation source before commit 43d918c, using starting commit count 4859, not from this later documentation build.

Step 11 recorded `dotnet build squad-dash.slnx -p:EnableRunSlotDeployment=false --no-restore`, the NUnit filters in `continuation.commands`, `npm --prefix Squad.SDK test`, `.\installer\build-installer.ps1 -StagingName squadcompat-011-final`, and `.\tools\Test-SquadDefaultPackage.ps1 -PackageDirectory artifacts\squadcompat-011-final`. These are provenance references, not instructions to rerun qualification or overwrite retained staging. The installer was hashed, not launched; a later Debug rebuild does not replace this Release evidence.

Revision **6939b4ed09bda7b8** replaces the former **GATE-002** and **VAL-001** certification prerequisites with Step 11 task-owned focused qualification for this bounded exact-npm-default scope. The historical inventory's deferred ownership and blocked full-review rows remain history, not requirements for another qualification owner, promotion task or separate final audit. This does not turn unexecuted dimensions into passes.

### Known residuals

- **`teamRoot: "."`:** the installed SDK resolves the repository root while the host normalizes to nested `.squad`. A disposable `.squad` pointer isolated the mismatch; this is not proof of ordinary-session failure and is not advice to rewrite user state automatically.
- **Linked/external layouts:** coverage is largely store-level; it does not make unavailable MainWindow preview/Apply/Later actions available or qualify live external-target mutation.
- **Broader suite:** Step 10 attempts stalled after **11,327** completed passes (bounded retry discovered **14,025**). They were aborted/incomplete, not full-suite passes; no root cause was established. Step 11's final focused run completed independently.
- **Indirect writes:** scripts, aliases, symlinks and build steps can bypass targeted casting recognition. Guards are not a filesystem sandbox or universal mutation prevention; there is no automatic after-turn revert. Ordinary edits, reads, shells, builds and git outside protected state remain usable.
- **Uncertified dimensions:** no new native-UI, authenticated-lifecycle, remote-control, native/other-distribution, other-exact-version, external-host or experimental-backend certification. Historical smoke supplies only its listed observations. No init, force, migration or real 2.x upgrade apply was executed.

## Workspace upgrades and recovery

CLI package installation, workspace-file update and recovery are separate operations. Selecting a newer CLI does not approve a workspace update or clear its pending state.

1. For qualified **0.12.0 project-local** state, open the workspace update preview. It is a non-executing reference preview, not proof that arbitrary `upgrade --dry-run` or `upgrade --help` is safe. If **Unavailable**, stop: no approval or hidden fallback exists.
2. Review paths and changes, then choose **Approve and prepare**. Approval binds selected CLI/runtime identity and the workspace snapshot. SquadDash prepares and hash-verifies backups outside the workspace under `%LOCALAPPDATA%\SquadDash\WorkspaceUpgradeRecovery`. Drift, stale identity, unsafe scope or managed casting blocks mutation; obtain a fresh preview rather than bypassing the block.
3. Choose **Apply Workspace Update** separately. Cancellation, command/doctor failure, partial change, unverified completion and verified success remain distinct. Pending state clears only after doctor and scoped post-state checks succeed, not merely exit zero. This is path/state verification, not byte-for-byte incoming-template certification.
4. After interruption/failure, reopen normally: SquadDash displays recovery without automatically retrying or restoring. Open **Workspace upgrade recovery / backups** in the version menu, even when the selected CLI is unavailable, and review the recorded paths/outcome.
5. Choose **Restore workspace backup** explicitly. Backup hashes are rechecked; unchanged/already restored originals are safe to revisit. Restore only overwrites recorded operation-owned post-state, skipping conflicting user edits and unknown interrupted bytes. Review reported conflicts/errors, preserve copies of current edits and use the retained backup/diff for manual reconciliation; do not force-overwrite them. Repeated restore is safe but does not erase unresolved conflicts.

These backups cover the approved workspace-update scope, not arbitrary npm changes, every casting action or external writes. A CLI downgrade is not workspace rollback, and no cross-version workspace downgrade is promised. Do not use force, recasting or migration as recovery.

## Rolling back the new-install default

This is a **maintainer source/configuration rollback to exact 0.12.0**, not an end-user CLI downgrade. It follows `focused-default-qualification.v1.json: rollback.procedure`; no rollback is currently required.

1. Use **bb8df8cfa21da9d1e5b533908776113134aa86f1** as the last pre-promotion reference. Inspect the change with `git diff bb8df8c 43d918c -- SquadDash\SquadAcquisitionPolicy.cs SquadDash\Assets\squad-acquisition-evidence.v1.json SquadDash\SquadCliCommands.cs SquadDash\SquadCliResolutionService.cs SquadDash\SquadInstallerService.cs SquadDash\MainWindow.xaml.cs SquadDash\WorkspaceIssuePresentation.cs`. Do not reset the branch or discard later unrelated work.
2. In a reviewed follow-up commit restore the matching **0.12.0** acquisition policy/resource and consumer/installer expectations together, including legacy acquisition/init behavior and startup UI contracts. Update the corresponding acquisition/installer/resolution/UI/package assertions. A pin-only edit is insufficient: the resource validation, acquired-only flow and UI must agree. Preserve casting/upgrade guards, **BaselineCliVersion 0.12.0**, embedded SDK **0.9.5-insider.1** and its patches; root development dependencies need no promotion rollback.
3. Follow the record's focused qualification filters (`continuation.commands.finalFocusedFilter`, expanding `focusedFilter` and adding `WorkspaceIssueFactory`) and guarded Node checks; build with `dotnet build squad-dash.slnx -p:EnableRunSlotDeployment=false --no-restore`. Update the package inspector's expected policy consistently with the reviewed rollback, then build/inspect a **fresh**, distinctly named Release staging directory using `installer\build-installer.ps1` and `tools\Test-SquadDefaultPackage.ps1`. Record the new evidence rather than rewriting Step 11 history; do not deploy Run slots.
4. Commit the reviewed rollback and distribute its separately identified package. It changes **future acquisition only**: do not automatically downgrade existing installations, install globally, migrate workspaces or restore files. For an existing workspace incident use the conflict-safe recovery flow above; changing an installed CLI is a separate explicit operation and cannot undo workspace changes.

---

## Next

- **[First Run](first-run.md)** — What to expect when you launch SquadDash for the first time

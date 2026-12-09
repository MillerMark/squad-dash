---
title: Squad Team
nav_order: 2
parent: Concepts
---

# Squad Team

How the `.squad/team.md` and `.squad/routing.md` files define your AI team and work assignment.

## Compatibility scope

SquadDash supports capability-qualified **0.12/0.13/1.x/2.x** lanes, not every released or future version. New npm acquisition is exact **2.0.0** and reports **acquired-only**, without vanilla 2.x initialization or host repair; native acquisition is blocked. The legacy baseline/root CLI tooling stays **0.12.0**, and the independent embedded SDK stays **0.9.5-insider.1**. Existing CLI installations and workspace state are not automatically upgraded.

**Personal Squad is an older-runtime feature (0.12/0.13/1.x), unavailable for 2.x.** Legacy capability alone does not authorize writes to managed or uncertain team state. 2.x initialization, doctor and workspace upgrade remain unavailable. See [exact combinations, current qualification and residuals](../getting-started/installation.md#compatibility-and-evidence), [conflict-safe recovery](../getting-started/installation.md#workspace-upgrades-and-recovery), and [default rollback to 0.12.0](../getting-started/installation.md#rolling-back-the-new-install-default).

## Casting ownership

Opening a workspace only reads team state. SquadDash does not hand-edit casting
registry, policy or history for Squad 2.x, managed state, or uncertain ownership,
including when an older CLI is selected over a managed workspace.

For the source-qualified **Squad CLI 2.0.0**, the existing Cast action uses the
selected CLI with separate name/role arguments after explicit confirmation.
`/cast list` lists casting. Optional built-ins use `/roster add|remove rai|fact-checker|all`;
only roster supports `--dry-run`. Linked/external targets, other built-ins and
unqualified versions remain disabled for these operations.

Adding a specialist can update casting state, agent files, roster/routing,
project configuration and configured client projections. It can also expose
installed built-ins in the roster. CLI failures may leave partial changes;
SquadDash refreshes state without attempting a file-edit fallback.

Restoration, deactivation and retirement have no verified v2 lifecycle command
and remain disabled. `cast --force` is not restoration, and `cast --dry-run`
does not safely preview an addition. Qualified legacy workflows remain available
only when both the selected runtime and observed state permit legacy mutation.

Operation evidence is pinned to
[github/squad v2.0.0, commit 26654f0c](https://github.com/github/squad/blob/26654f0c4dadb2625d764c1c69ec61da6c518094/packages/squad-cli/src/cli-entry.ts#L903-L938),
not current documentation. Disabling newly enabled CLI actions must retain the
protected-state request and tool guards.

### Bridge inventory and evidence — SQUADCOMPAT-20261124-005

The inventory below records Step 5's host/bridge boundary and its evidence limits, not a pending qualification assignment. Step 11's focused qualification adds exact npm candidate and final Release package evidence; Step 7's authenticated smoke remains tied to its older build/CLI. Neither expands targeted guards into a filesystem sandbox.

#### Host mutation inventory

| Application surface | Shipped? | Applied boundary |
|---|---|---|
| `SquadInstallerService`: initialization, doctor, `EnsureSquadDashUniverseFiles`, template/fallback casting seeding and `PatchCastingPolicy` | Yes | Qualified legacy assessment plus fresh ownership/template/lifecycle preflight before host writes; install/doctor revalidate captured selection after asynchronous work and re-probe native and Node candidates. |
| `WorkspaceUpgradeService`: post-upgrade doctor/host refresh | Yes | Existing bound-runtime checks and fresh shared installer preflight; managed/unknown state cannot fall back to host repair. |
| `SquadScribeWorkspaceRepairService`, `SquadPlanningWorkspaceRepairService`, `SquadFactCheckerWorkspaceRepairService` | Yes | Same ownership gate; inactive/retired built-ins are not recreated or reactivated. |
| `SquadTeamRootRepairService`: config correction and duplicate root casting deletion | Yes | Legacy gate, resolved layout, local-target restriction and exact qualified duplicate comparison before cleanup. |
| `CastAgentWindow`, `PromptExecutionController`, existing MainWindow cast menu | Yes | Shared request admission covers cast/hire, lifecycle/restore aliases, universe/app-type hiring and roster actions. Legacy direct-edit prompts require current legacy qualification and resolved paths; managed actions use only verified argv operations. |
| `SquadBridgePromptBuilder`, named-agent charters, coordinator/host-generated instructions and `RoutingIssueWorkflow` | Yes | Fresh binding at every outgoing request and SDK pre-tool/permission enforcement; prompt wording cannot grant mutation permission. |
| `SquadCastingService`, `SquadCliCommands` | Yes | Explicit confirmation and mutation disclosure; exact stable 2.0.0, selected identity re-probe, safe separate arguments, reserved-identity checks and local-target admission. Failures invalidate state without host rollback/fallback. |
| Workspace opening/reopening and `SquadTeamRosterLoader` | Yes; readers, not casting writers | Opening remains read-only. Registry lifecycle status, including display/persistent/legacy aliases, survives roster and folder fallback. |
| Casting JSON/reference templates under `.squad\templates` | No desktop packaging; workspace CLI inputs | Installer validates a template before seeding missing legacy state. Protected bridge sessions cannot execute template mutation instructions. |
| Embedded `SquadDash\Assets` references and planning charter | Yes | Legacy hiring admission and the same outgoing-request/tool boundary. |

Automated proof **`casting-write-boundary`** is covered by
`SquadCastingWriteBoundaryTests`, `SquadCastingServiceTests`,
`PromptExecutionControllerCastingTests`, affected installer/repair/roster/opening
fixtures, bridge serialization/prompt tests and SDK tool/steering/delegation
fixtures. The restoration regression rejects inactive-member restoration under
2.0.0 without changing snapshots or constructing `cast --force`.

Paths below are repository-relative. These legacy instruction surfaces remain
present; their mutation directives are not authorization to bypass bridge guards.

| Prompt/template surface | Casting-related content |
|---|---|
| `.github\agents\squad.agent.md` | Generated/customized coordinator, stamped **0.13.0**. “Adding”/“Removing” team members and “Casting”/migration sections demand roster/routing edits, charter/history creation, registry/history updates, alumni moves, recasting and `squad upgrade`. |
| `.squad\templates\squad.agent.md.template` | Template input with parallel membership, naming, recasting and migration directives; references the init skill. |
| `.squad\templates\squad.agent.md` | Separate retained coordinator, stamped **0.0.0-source**; init, membership and migration instructions directly create/update team and casting state. Its origin is unverified; it is absent from the currently installed CLI template directory. |
| `Squad.SDK\node_modules\@bradygaster\squad-sdk\templates\squad.agent.md.template` | Shipped production dependency template, distinct from the repository coordinator copies. Line 71 directs casting policy/registry/history initialization; lines 916–933 direct name allocation, charter/history creation, registry/roster/routing edits, alumni moves and registry `status: "retired"` while reserving the name. Packaging does not establish prompt injection; protected-session guards block these direct edits regardless of instruction source. |
| `.github\skills\coordinator-init-mode\SKILL.md`; `.squad\templates\skills\init-mode\SKILL.md`; `.github\skills\coordinator-source-of-truth\SKILL.md` | Scaffolding/casting initialization and coordinator write ownership, including agent charters and histories. |
| `.squad\templates\casting-reference.md`; `.squad\templates\casting-policy.json`, `casting-history.json`, `casting-registry.json`; `.squad\templates\roster.md`, `routing.md`, `charter.md`, `history.md` | State/schema and membership/agent-file templates. The casting reference maps flat template names to nested `.squad\casting\{policy,history,registry}.json`. |
| `SquadDash\Assets\casting-reference.md`; `SquadDash\Assets\squaddash.md`; `SquadDash\Assets\planning-specialist-charter.md` | Embedded host references. `CastAgentWindow.cs` reads workspace `templates\casting-reference.md` / `universes\squaddash.md` with embedded fallbacks for character selection, not wholesale prompt injection. `PlanningSpecialistInstructions.cs` injects the planning charter into the hiring prompt. |

**Write surfaces:** `.squad\team.md` (including `## Members` and built-ins),
`.squad\routing.md`, nested casting policy/history/registry,
`.squad\agents\<handle>\charter.md` and `history.md`, membership/alumni moves,
and recasting references across `.squad`. Flat `.squad\casting-policy.json`,
`casting-history.json`, `casting-registry.json` also exist and are distinct from
the nested state. Installed CLI `dist\cli\core\cast.js` additionally synchronizes
membership into `squad.config.ts` when present; configured client projections and
generated coordinator capabilities are included in the host mutation scope
(`SquadDash\SquadCastingService.cs`). Exact client-projection filenames/writes
were not verified here.

**Packaging provenance:** root `package.json` and installed
`node_modules\@bradygaster\squad-cli\package.json` identify **0.12.0**, not the
coordinator's 0.13.0 stamp. Under that package, `dist\cli\core\templates.js`
maps `templates\squad.agent.md.template` to `.github\agents\squad.agent.md`,
casting JSON to the flat `.squad` paths, and format guides to `.squad\templates`.
`dist\cli\core\upgrade.js` refreshes templates/coordinator and separately seeds
missing nested casting state. These establish a generation mechanism, not that
every current repository copy came from this installed version.
Current `SquadDash\SquadCliCommands.cs` acquires exact npm **2.0.0**, independently of root development tooling.
`SquadInstallerService.cs` reports that new acquisition as acquired-only; initialization
and missing nested casting seeding remain restricted to qualified legacy operations.
`SquadDash\SquadDash.csproj` embeds the Assets above; no direct copy of the
repository `.github\agents` / `.squad\templates` trees was found in the desktop
packaging declarations. This does **not** exclude dependency-shipped coordinator
templates: `Squad.SDK\package.json:28–29` declares **@bradygaster/squad-sdk
0.9.5-insider.1** as a production dependency. That installed package's
`package.json:218–222` includes `templates` in `files`, and its
`templates\squad.agent.md.template` is present alongside casting and membership
templates. `installer\build-installer.ps1` compiles `Squad.SDK\*.ts` and installs
fresh patched production dependencies into the SDK payload with
`npm ci --omit=dev` (lines 162–167); `installer\SquadDash.iss:43–45` recursively
installs that payload into `{app}\Squad.SDK`, including dependency templates.
The build validates separate pins **@bradygaster/squad-sdk 0.9.5-insider.1 /
@github/copilot-sdk 0.1.32** (lines 105–117). This is packaging-source and installed
dependency evidence, not by itself inspection of a built installer or proof of live loading.
Separately, Step 11 inspected the actual Release installer inputs and retained these
pins/patches in `SquadDash.Tests\Fixtures\SquadCompatibility\step011\continuation\final-package-inspection.json`;
that package inspection does not prove template loading or installer execution.

**Explicit injection versus automatic loading:** host mutation strings remain in
`SquadDash\CastAgentWindow.cs` (cast), `PromptExecutionController.cs`
(lifecycle/universe hiring), `SquadBridgePromptBuilder.cs`
(`BuildCustomUniverseContext` references roster/casting/universe paths), and
`RoutingIssueWorkflow.cs` (routing repair). Their presence must not defeat
protection. `Squad.SDK\runPrompt.ts` explicitly reads
`.squad\agents\<handle>\charter.md` for named-agent requests;
`Squad.SDK\squadService.ts` embeds that or host-supplied charter text through
`buildNamedAgentPrompt`, and injects delegation/protection context through
`onUserPromptSubmitted.additionalContext`.
Neither `runPrompt.ts` nor `squadService.ts` explicitly reads or injects the
production SDK's `templates\squad.agent.md.template`. Their explicit charter read
and prompt/session construction (`runPrompt.ts:1400–1411`;
`squadService.ts:2800–2820,4766–4825`) do not establish whether SDK internals
automatically load that shipped template.

`squadService.ts:getOrCreateSession` supplies working directory, config directory,
tools and hooks, but does **not** supply `systemMessage`, `customAgents` or
`skillDirectories`. The local Squad adapter passes configuration through;
`Squad.SDK\node_modules\@github\copilot-sdk\dist\client.js` forwards these fields
in `session.create` / `session.resume`. Its `dist\types.d.ts` documents append/
CLI-foundation behavior as the system-message default. Installed Copilot
**1.0.45**'s `sdk\index.d.ts` declares repository/nested instruction discovery.
**Automatic loading of coordinator files (including the production SDK template),
repository instructions or skills in an actual bridge session remains unverified,
not assumed absent.** This Step 5 loading boundary is not a requirement for
another qualification task. The retained Step 6 inspection/contract reports and
bounded Step 7 smoke are indexed in the [evidence guide](../getting-started/installation.md#traceable-artifacts-and-commands).
Host source alone does not reveal the complete
effective CLI prompt; protected-session guards must block direct casting edits
regardless of whether these instructions are loaded.

**Guard boundary:** `SquadDash\SquadSdkProcess.cs:BuildRuntimeBoundRequest` calls
`SquadBridgePromptBuilder.RefreshCastingBinding` after acquiring the outgoing
write lock: it freshly validates the selected bound assessment and calls
`SquadWorkspaceMutationSafety.Observe` for each bound `prompt`, `prepare_session`,
`delegate`, `named_agent`, `steer` and `run_loop`. This is not a CLI executable
reprobe on every send. Stale generation/workspace/assessment bindings reject;
only qualified legacy runtime **and** observed state permit explicit false.
Unknown/missing runtime qualification stays protected (a null binding does not
observe, but cannot emit false); absence of casting files alone is not treated
as unknown ownership.

SDK parsing defaults missing/unknown/null protection to true. Protected sessions
use targeted pre-tool enforcement and a matching permission backstop, not a tool
allowlist. They deny direct edits and recognizable shell mutations of the resolved
team root's `team.md`, `routing.md`, casting `registry.json`, `history.json`,
`policy.json`, agent membership directories/charters, and explicit host-provided
protected paths. Literal PowerShell arrays/lists retain their command context
across comma, semicolon and newline separators; direct backtick continuations/
escapes and bracket-class path wildcards are recognized. `New-Item` checks the
effective `Path` plus `Name` destination. Copies/moves into existing or
directory-like targets check the destination plus source leaf name, so ordinary
files can be copied/moved into `.` or `.squad`. Protected move sources and
destructive directory operations remain protected. AI-tool
`squad cast --name/--role/--force`, `hire`, and `roster add/remove`
are rejected with guidance to request a confirmed, verified host CLI operation.
Reads, bare `squad cast`, quoted mentions, ordinary edits, shells, builds and git
remain available, including under unknown/null assessments.

Native `task` launches are denied by the live pre-tool guard: Copilot CLI 1.0.45
native children do not inherit SDK ad-hoc hooks, and workspace writes can bypass
SDK permission callbacks. Use `delegate_roster_agent` for available roster agents
or `delegate_temporary_agent` for temporary workers. The guarded temporary tool is
registered for coordinators and descendants, including same-profile workers and
cached legacy sessions that may later be tightened. It uses the assigned temporary
profile, or inherits the parent's model/provider/reasoning settings when none is
assigned. Host-routed children share protection; steering can tighten it before
delivery without rebuilding the tool list. Direct named-agent requests preserve
coordinator lineage; unknown
parents fail closed. Cached sessions and named-agent parents reject mismatched
workspaces, and cached sessions cannot be reparented to another protection scope.
Protected `run_loop` rejects before spawning because it bypasses session
hooks. Cached protected sessions cannot relax on explicit false; a new unrelated
explicit-false session has independent protection (`squadService.ts`,
`steeringProtocol.ts`, `runPrompt.ts`). This describes bridge-cache behavior,
not durable protection across process restarts.

This is **not a sandbox**. Indirect writes through scripts, aliases, symlinks and
build steps are explicitly accepted residual risk. There is no after-turn revert
and no protection setting. Git recovery requires a retained tracked version; do
not assume uncommitted or untracked state is recoverable. Upgrade backups cover
only their approved scope, not every casting or indirect write.

Evidence includes production-hook unit/mock coverage and an offline probe using
the installed CLI's actual `LocalSession.createSubagentSession` and
`PreToolUseHooksProcessor`. The probe confirms ad-hoc hooks are lost in native
children and the parent runner denies native launches without a permission
callback. Workspace-write autoapproval is modeled, not exercised through the
real permission service. Guarded bridge child/grandchild creation and inheritance
are covered with a fake client. That Step 5 evidence exercised no real casting
mutations, authenticated model turns or live CLI instruction-loading tests.
Later deterministic composed coverage and Step 11 qualification do not turn it
into those claims; historical authenticated smoke is reported separately in the
[exact-combination table](../getting-started/installation.md#exact-combinations-and-results).

---

## team.md — Team Roster

The **team.md** file defines all agents on your Squad team.

### Example

```markdown
# Squad Team

> ProjectName

## Coordinator

| Name | Role | Notes |
|------|------|-------|
| Squad | Coordinator | Routes work, enforces handoffs. |

## Members

| Name | Role | Charter | Status |
|------|------|---------|--------|
| Lyra Morn | WPF & UI Specialist | agents/lyra-morn/charter.md | active |
| Arjun Sen | Backend Services Specialist | agents/arjun-sen/charter.md | active |
| Vesper Knox | Testing & Quality Specialist | agents/vesper-knox/charter.md | active |
| Mira Quill | Documentation Specialist | agents/mira-quill/charter.md | active |
```

### Format

- **Name** — Agent's name (unique identifier)
- **Role** — Short description (shown on agent card)
- **Charter** — Path to charter.md file (relative to `.squad/`)
- **Status** — `active`, `inactive`, or special markers like `📋 Silent`, `🔄 Monitor`

---

## routing.md — Work Routing

The **routing.md** file defines who handles what type of work.

### Example

```markdown
# Work Routing

## Routing Table

| Work Type | Route To | Examples |
|-----------|----------|----------|
| WPF/XAML UI | Lyra Morn | MainWindow, dialogs, data binding |
| Backend services | Arjun Sen | Stores, SquadSdkProcess, persistence |
| Testing | Vesper Knox | NUnit tests, coverage, quality |
| Documentation | Mira Quill | README, decisions.md, session logs |
```

### How SquadDash Uses Routing

When you send a prompt:
1. SquadDash reads `.squad/routing.md`
2. Determines which agent(s) should handle the request
3. Routes the prompt to the appropriate agent(s)

You can also manually open any agent's transcript and send a direct prompt.

---

## Issue Label Routing

SquadDash supports GitHub issue routing:

```markdown
## Issue Routing

| Label | Action | Who |
|-------|--------|-----|
| `squad` | Triage and assign `squad:{member}` | Lead Architect |
| `squad:{name}` | Pick up and complete | Named member |
```

When a GitHub issue gets a `squad:{member}` label, that agent can pick it up automatically.

---

## How SquadDash Reads team.md

SquadDash parses the **Members** table:
1. Extracts each row
2. Loads the charter file from `.squad/agents/{name}/charter.md`
3. Creates an agent card with the name and role
4. Uses the status field to determine if the agent is active

---

## Special Agent Types

Some agents have special behavior:

| Status Marker | Behavior |
|---|---|
| `active` | Standard agent — shows in roster |
| `📋 Silent` | Scribe agents — run in background, don't show transcript |
| `🔄 Monitor` | Observer agents — watch for events |

---

## Example: SquadDash's Own Team

SquadDash is built by a Squad team. See `.squad/team.md` in the SquadDash repo for a real-world example:

- **Lyra Morn** — WPF & UI
- **Arjun Sen** — Backend services
- **Talia Rune** — TypeScript SDK
- **Jae Min Kade** — Deployment & launcher
- **Vesper Knox** — Testing
- **Mira Quill** — Documentation
- **Orion Vale** — Lead architect
- **Sorin Pyre** — Performance

Each agent handles a distinct domain, reducing conflicts and enabling parallel work.

---

## Next

- **[Routing](../reference/routing.md)** — Full routing syntax reference

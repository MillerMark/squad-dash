# SquadDash

[![CI](https://github.com/MillerMark/squad-dash/actions/workflows/ci.yml/badge.svg)](https://github.com/MillerMark/squad-dash/actions/workflows/ci.yml)

A Windows WPF dashboard for managing AI coding agents powered by the [Squad CLI](https://www.npmjs.com/package/@bradygaster/squad-cli). SquadDash lets you open any workspace, install Squad into it, run agents, and interact with your AI team — all from a native desktop application.

---

## Prerequisites

| Requirement | Notes |
|---|---|
| **Windows** | WPF app — Windows only |
| **.NET 10 SDK** | `net10.0-windows` target |
| **Node.js** | Embedded bridge: Node 22.13+ within 22.x, or 24+. npm is needed for npm acquisition, not standalone CLI execution. Download from [nodejs.org](https://nodejs.org/). |

> **Independent runtimes:** The promoted npm CLI **2.0.0** declares Node `>=22.5.0`, but its qualified closure (Copilot SDK **1.0.28**) raises acquisition's floor to **22.12.0**. Existing npm installations use their own CLI and bundled SDK engine metadata. Standalone CLI packages carry their own Node runtime, but new native acquisition is blocked. The embedded SDK remains **0.9.5-insider.1**: its `>=22.5.0` engine intersects with production parser dependencies' `^20.19.0 || ^22.13.0 || >=24` requirement, giving the bridge requirement above. Development-only ESLint requirements do not set the bridge floor. Failures identify the actual executable and whether the CLI or bridge is affected.

---

## Getting Started

```bash
# 1. Clone the repo
git clone <repo-url>
cd squad-dash

# 2. Install root-level npm dependencies (Squad CLI dev tooling)
npm ci

# 3. Build
dotnet build squad-dash.slnx

# 4. Run
dotnet run --project SquadDash
```

Or use **Visual Studio 2022+**:

1. Open `squad-dash.slnx`
2. In **Solution Explorer**, right-click the **`SquadDash`** project → **Set as Startup Project**
3. Press **F5**

> **Note:** Without setting the startup project, VS defaults to the `Squad.SDK` node project and appears to do nothing.

---

## Workspace buttons

The button editor separates **command type** from **execution mode**. PowerShell uses
PowerShell 7 (`pwsh.exe`, required on PATH); Raw command uses Windows `cmd.exe` batch
syntax. URL buttons open the default browser.

| Execution mode | Behavior |
|---|---|
| Monitor output window | Runs hidden and streams output into a batched SquadDash monitor. |
| Open shell console | Runs in the selected shell's console and leaves it open for interaction. Close the console to finish the run and release its temporary script. |
| Run hidden (no window) | Opens neither a monitor nor a shell console. SquadDash still reports execution failures. |

Existing saved buttons retain monitor mode. New PowerShell buttons default to a console;
new Raw command buttons default to a monitor. These choices are saved per button. Elevation
can still display UAC, and commands can open their own application windows.

Copy buttons display a checkmark only after a successful clipboard write. Failed or empty
copies show a temporary red X with a bold error hint. Clipboard retries run on a dedicated
STA worker; overlapping requests fail explicitly instead of queuing stale clipboard writes.

## Project Structure

| Folder | Description |
|---|---|
| `SquadDash/` | Main WPF application (`net10.0-windows`). Contains all UI, services, and Squad CLI integration logic. Entry point: `App.xaml`. |
| `SquadDashLauncher/` | Thin launcher executable that manages hot-swappable runtime slots. Handles deploy-and-restart during Debug builds so the app can update itself without a full restart. |
| `Squad.SDK/` | TypeScript SDK project (`@bradygaster/squad-sdk`). Provides the Node.js-side bridge for interacting with Squad programmatically. |
| `SquadDash.Tests/` | NUnit unit tests for `SquadDash`. Run with `dotnet test`. |
| `VoiceHeuristics/` | Standalone .NET library implementing voice-to-text insertion heuristics used by the push-to-talk feature. |
| `.squad/` | Squad AI team configuration — agent charters, decisions log, routing rules, and universe definitions. See [.squad/team.md](.squad/team.md). |
| `R&D/` | Research and design assets (not shipped). |

---

## SquadDash Architecture

`MainWindow.xaml.cs` is the application coordinator. It owns all WPF state and delegates distinct responsibilities to focused helper classes. MainWindow is **31,382 lines**; over 200 helper and service classes account for the application's logic.

The code-behind pattern is deliberately preserved — no MVVM migration. Helper classes receive `Action<>`/`Func<>` delegates from MainWindow's constructor rather than holding copies of MainWindow's fields, which keeps state ownership unambiguous. See [`decisions.md`](.squad/decisions.md) for the rationale.

### Helper classes in `SquadDash/`

| File | Lines | Responsibility |
|---|---|---|
| `AgentStatusCard.cs` | 410 | `INotifyPropertyChanged` view-model for agent cards; accent colour palette; `SidebarEntry` types |
| `ColorUtilities.cs` | 86 | Static HSL/RGB math: `RgbToHsl`, `HslToRgb`, `HueToRgb`, `CreateAccentBrush`, `CreateDarkAccentBrush` |
| `SquadCliAdapter.cs` | 179 | OS/process interaction: CLI version resolution, PowerShell window launch, Explorer open, external links |
| `PushToTalkController.cs` | 289 | Double-Ctrl PTT state machine; Azure Speech Service lifecycle; voice hint visibility |
| `MarkdownDocumentRenderer.cs` | 1,183 | Markdown → WPF `Block`/`Inline` conversion: paragraphs, code fences, tables, quick-reply blocks |
| `AgentThreadRegistry.cs` | 1,076 | Agent thread lifecycle: creation, aliasing, identity normalisation, key lookup, background thread sync |
| `TranscriptConversationManager.cs` | 1,780 | Conversation persistence: load/save/persist, turn records, history navigation, emergency save |
| `BackgroundTaskPresenter.cs` | 1,291 | Background task tracking; completion detection; delayed-promotion pipeline; display label building |
| `PromptExecutionController.cs` | 2,468 | Prompt execution: `ExecutePromptAsync`, all slash-command handlers, prompt health monitoring, universe selection, quick-reply disabling |

### Thinking Block — Tool Call Icons

The transcript view shows a **Thinking** block for every tool call an agent makes. Each entry displays an icon and a short label derived from the tool's arguments. `BackgroundTaskPresenter` builds these labels.

| Tool | Icon | Label source | Example |
|---|---|---|---|
| `grep` | 🔎 | `path` arg (relative); falls back to `pattern` | 🔎`SquadDash\MainWindow.xaml` |
| `glob` | 🔎 | `pattern` arg | 🔎`**/*.cs` |
| `view` | 👀 | `path` arg (relative) | 👀`SquadDash\Foo.cs` |
| `edit` | ✏️ | `path` arg (relative) | ✏️`SquadDash\Foo.cs` |
| `create` | 📄 | `path` arg (relative) | 📄`SquadDash\Foo.cs` |
| `web_fetch` | 🌍 | URL with scheme stripped | 🌍`example.com/page` |
| `task` | 🤖 | `description` arg | 🤖`Fix agent card image scaling quality` |
| `skill` | ⚡ | `skill` arg | ⚡`Squad` |
| `store_memory` | 💾 | `subject` arg; falls back to `fact` | 💾`naming conventions` |
| `report_intent` | 🎯 | `intent` arg | 🎯`Fixing tool display text` |
| `sql` | 🗄️ | `description` arg | 🗄️`Insert auth todos` |
| `powershell` | 💻 | `description` arg; falls back to `command` | 💻`Build SquadDash to verify zero errors` |

Paths are made relative to the open workspace root before display so labels stay short regardless of where the workspace lives on disk.

### Branch Indicator

A colored strip is always visible above the prompt input area whenever a workspace is open. It shows a dot and the current Git branch name: a **gray dot with subtle text** means you're on the workspace's designated *home branch* (normal working state), while a **red dot with highlighted text** means you're on any other branch. Branches prefixed with `maintenance/` or `hotfix/` additionally show a **⚠ warning prefix** to signal a high-alert state. Left- or right-clicking the strip opens a context menu to switch to a different local branch or to set the current branch as the home branch for that workspace — each workspace stores this preference independently. The indicator updates automatically via a file watcher on `.git/HEAD`, so no manual refresh is needed.

![Screenshot: Branch indicator strip above the prompt input area](images/branch-indicator.png)
> 📸 *Screenshot needed: The branch indicator strip above the prompt input area, showing both normal (home branch, gray dot) and off-branch (red dot) states.*

---

## Running Tests

```bash
dotnet test squad-dash.slnx
```

Tests use NUnit 4.4+. Test files live in `SquadDash.Tests/`.

---

## How Squad Installation Works

SquadDash supports capability-qualified **Squad 0.12 through 2.x** lanes: 0.12.x, 0.13.x, 1.x and 2.x, not every intervening 0.x minor or every future 2.x release. Representative regression inputs **0.12.0, 0.13.1, 1.0.0 and 2.0.0** are not a released-artifact certification matrix. Personal Squad remains an older-runtime feature (0.12/0.13/1.x); 2.x requires managed casting. See [compatibility, evidence and limitations](docs/getting-started/installation.md#compatibility-and-evidence).

Opening a workspace is read-only. Local discovery does not query the npm registry. Explicit installation preserves usable existing selections, with auto precedence native, workspace npm, then global npm.

New acquisition requests **exactly 2.0.0 from npmjs.org**: `npm install --save-dev --save-exact --registry=https://registry.npmjs.org --@bradygaster:registry=https://registry.npmjs.org @bradygaster/squad-cli@2.0.0` (new global acquisition uses the same exact version and registry). Both default and scoped registry options prevent scoped npm configuration from redirecting acquisition. Production policy consumes `SquadDash\Assets\squad-acquisition-evidence.v1.json`; Step 11's `SquadDash.Tests\Fixtures\SquadCompatibility\focused-default-qualification.v1.json` records the exact npm artifact, resolved closure and focused qualification. Exact CLI pinning does not freeze future transitive npm resolution.

Native new acquisition is explicitly blocked and **does not invoke WinGet**: no `bradygaster.Squad` version has qualified native acquisition evidence. The blocker is reported before using npm. The known 2.0.0 WinGet manifest proves identity, not native qualification. Existing native installations, including historical `BradyGaster.SquadCLI`, remain detectable and are not renamed or uninstalled. Cancellation stops acquisition; no fallback to `latest`, a dist-tag or another version is permitted.

Explicit npm installation checks Node/npm, creates a manifest only if absent, acquires the package and re-resolves its identity. A new 2.x acquisition reports **acquired-only**, not workspace readiness, including after refresh/reopen. SquadDash does not run vanilla 2.x `init`: the inspected artifact can rewrite user configuration outside the workspace. Existing 2.x init, doctor, host repair and workspace upgrade also remain unavailable without mutation. Opening never automatically upgrades the installed CLI or workspace files. The legacy baseline and root development CLI stay **0.12.0**; the independent embedded SDK stays **0.9.5-insider.1**.

Legacy compatibility repairs are version-and-shape gated, never triggered merely by discovery. The application-owned bridge bundle is checked at startup; unsafe repair fails clearly and unknown shapes are preserved. [Managed casting and targeted bridge guards](docs/concepts/squad-team.md#casting-ownership) retain ordinary non-protected coding. Scripts, aliases, symlinks and build steps can still cause indirect writes: this is not a filesystem sandbox.

Step 11 records final focused NUnit **1024/1024**, Node guard **17/17**, session/packaging **414/414**, final-package checks **5/5**, and builds with **0 errors / 36 warnings**. Deterministic session/provider fixtures, actual npm artifact checks, and inspection of Release installer **1.0.0.4859** are separate evidence. Historical authenticated smoke used CLI **0.13.0**, SDK **0.9.5-insider.1**, build **1.0.0+667f3444def07232fd5ee3384307dcd31507827c**; it is not refreshed or extended to 2.0.0. The [evidence guide](docs/getting-started/installation.md#compatibility-and-evidence) lists provenance and residuals. Revision `6939b4ed09bda7b8` replaces former GATE-002/VAL-001 certification prerequisites with Step 11 task-owned focused qualification for this scope; no extra qualification owner, promotion task or final audit is required.

### Workspace file upgrades and recovery

Explicit Apply is available only for the qualified CLI **0.12.0 project-local layout**. Review the non-executing reference preview, select **Approve and prepare**, then **Apply Workspace Update**. Approval binds the selected CLI/runtime and workspace snapshot; verified backups are stored outside the workspace, and drift blocks mutation. Other layouts/versions remain unavailable; this does not enable live CLI preview acquisition.

The panel reports cancellation, command failure, partial file changes, doctor failure, unverified completion, or verified success. Pending state clears only after doctor passes and the scoped post-state matches the approved path contract, not merely after exit zero or a CLI selection change. This is path/state verification, not byte-for-byte certification of incoming templates.

Use **Workspace upgrade recovery / backups** in the version menu even if the selected CLI is unavailable. Interrupted operations are displayed on reopen without retrying or restoring. **Restore workspace backup** is explicit and skips conflicting user edits; unknown interrupted bytes are not assumed to belong to SquadDash. Backup hashes are rechecked, and repeated restore is safe. A CLI package downgrade is **not workspace rollback**.

See [workspace recovery steps](docs/getting-started/installation.md#workspace-upgrades-and-recovery) and [maintainer default rollback to exact 0.12.0](docs/getting-started/installation.md#rolling-back-the-new-install-default). Source/default rollback does not downgrade existing CLIs or restore workspace files; neither force nor migration is a recovery procedure.

---

## AI Team

This repo is developed with a Squad AI team. Each agent has a defined role and charter:

| Agent | Role |
|---|---|
| Orion Vale | Lead Architect |
| Lyra Morn | WPF & UI Specialist |
| Arjun Sen | C# Backend Services Specialist |
| Talia Rune | TypeScript & SDK Bridge Specialist |
| Jae Min Kade | Deployment & Infrastructure Specialist |
| Vesper Knox | Testing & Quality Specialist |
| Mira Quill | Documentation & Memory Specialist |
| Sorin Pyre | Performance Engineer |
| Atlas Wren | Mac & Cross-Platform Specialist |
| Scribe | Session Logger |
| Ralph | Work Monitor |
| Argus Weld | Continuous Improvement |
| Malik Graves | Markdown Specialist |

Full team details: [.squad/team.md](.squad/team.md)

---

## Development Notes

- **Debug builds** automatically use run-slot deployment via `SquadDashLauncher` — the app hot-swaps itself on rebuild without losing open workspaces.
- **Speech features** require a valid Azure Cognitive Services Speech key (configured in app preferences).
- **Windows compatibility patching** (`SquadRuntimeCompatibility`) is limited to recognized legacy dependency versions/shapes and the application-owned bridge; acquired-only 2.x does not run host repair/init.
- Architectural decisions are tracked in [.squad/decisions.md](.squad/decisions.md).

---
title: Slash Commands
nav_order: 4
parent: Reference
---

# Slash Commands

Slash commands are shortcuts you type directly into the SquadDash prompt box. Begin any prompt with `/` to trigger IntelliSense autocomplete, then select or finish typing the command and press **Enter** or **Tab** to run it.

Some commands are handled locally by SquadDash (instant, no AI round-trip). Others are forwarded to Squad's AI coordinator, which interprets and executes them as natural-language instructions to your team.

---

## How to Use Slash Commands

1. Click the prompt box (or press any key to focus it).
2. Type `/` — the autocomplete list appears immediately.
3. Continue typing to filter, or use **↑ / ↓** to navigate, then **Tab** or **Enter** to select.
4. Commands that require a parameter (e.g., `/activate`) insert a trailing space so you can type the argument before submitting.

![Screenshot: Slash command autocomplete list in the prompt box](images/slash-command-autocomplete.png)
---

## SquadDash UI Commands

These commands are intercepted locally by SquadDash. Most are UI actions with no AI turn; qualified legacy lifecycle actions delegate to AI. Dialogs, confirmation and capability admission still apply.

Runtime/ownership admission still applies: table entries are not universal capabilities. Lifecycle commands use AI only for qualified legacy runtime **and** state; 2.x/managed/uncertain state blocks them. `/doctor` is unavailable for 2.x. Confirmed stable 2.0.0 Cast/roster operations use the selected host CLI, not direct AI edits; see [casting restrictions](../features/casting-agents.md#confirming-the-cast).

| Command | Description | Opens dialog? |
|---|---|---|
| `/activate <name>` | Qualified legacy only: restore an inactive or retired agent | No — delegates to AI |
| `/agents` | List all team members in the transcript | No |
| `/clear` | Clear the transcript (asks for confirmation) | Confirmation prompt |
| `/deactivate <name>` | Qualified legacy only: remove from active roster without deletion | No — delegates to AI |
| `/doctor` | Run admitted legacy diagnostics/repair; unavailable for 2.x | No |
| `/dropTasks` | Hide the live background-tasks popup | No |
| `/help` | Show the built-in command reference in the transcript | No |
| `/cast` | Open the visual cast-agent workflow | **Yes — Cast Agent dialog** |
| `/cast list` | List casting through an admitted source-qualified 2.0.0 CLI | No |
| `/roster add\|remove rai\|fact-checker\|all [--dry-run]` | Confirmed optional built-in operation on an admitted local 2.0.0 target | Confirmation prompt |
| `/hire` | Compatibility alias for `/cast` (shows migration hint) | **Yes — Cast Agent dialog** |
| `/maintenance` | Arm a one-shot "run-once-on-idle" flag; fires at the next true idle point regardless of the panel's mode setting | No |
| `/model` | Show the active AI model in the transcript | No |
| `/retire <name>` | Qualified legacy only: archive and remove from active roster | No — delegates to AI |
| `/screenshot` | Open the screenshot capture overlay | Yes — screenshot overlay |
| `/session` | Manage SDK sessions (sub-commands available — type `/session` for details) | No |
| `/sessions` | List saved sessions in the transcript | No |
| `/status` | Show team, session, and current turn state | No |
| `/tasks` | Show or refresh the live background-tasks popup | No |
| `/trace` | Open the live trace window | Yes — trace window |
| `/version` | Show Squad and SquadDash version in the transcript | No |

### Commands that require a parameter

The following commands accept a required `<name>` argument. When Tab-completed, SquadDash inserts the command with a trailing space and waits for you to type the argument before submitting.

| Command | Argument | Example |
|---|---|---|
| `/activate` | Agent name (partial match accepted) | `/activate lyra` |
| `/deactivate` | Agent name | `/deactivate orion` |
| `/retire` | Agent name | `/retire old-bot` |

---

## Squad AI Commands

These commands are forwarded to Squad's AI coordinator as natural-language instructions. They consume a normal AI turn and are executed by your team's agents.

| Command | Description |
|---|---|
| `/agents` | List all team members (also available as a local command) |
| `/history [N]` | Show the last N messages in context (default: 10) |
| `/nap [--deep]` | Context hygiene — compress, prune, and archive conversation history |
| `/plan <description>` | Propose a new multi-step plan. The coordinator uses the roster's Planning Architect when available, otherwise SquadDash's shipped fallback planner, then emits a TASKS_JSON proposal for approval. |
| `/resume <id>` | Restore a past session by ID prefix |
| `/session` | Manage SDK sessions |
| `/sessions` | List saved sessions |
| `/status` | Check your team and what is happening |
| `/version` | Show Squad version |

Additionally, the full IntelliSense catalog includes entries such as `/add-dir`, `/allow-all`, `/changelog`, `/context`, `/copy`, `/delegate`, `/diff`, `/experimental`, `/feedback`, `/fleet`, `/ide`, `/init`, `/instructions`, `/login`, `/logout`, `/lsp`, `/mcp`, `/new`, `/plan`, `/pr`, `/research`, `/restart`, `/resume`, `/review`, `/rewind`, `/rename`, `/share`, `/skills`, `/update`, `/usage`. Catalog presence alone does not establish a verified CLI operation.

Autocomplete or forwarding is not operation qualification and does not bypass host/bridge guards. In particular, 2.x initialization and workspace upgrade remain unavailable; use the [explicit preview/apply and recovery flow](../getting-started/installation.md#workspace-upgrades-and-recovery) for admitted legacy updates, not force or migration.

---

## Command Behaviour at a Glance

| Behaviour | Commands |
|---|---|
| **Safe while a prompt is running** | `/activate`, `/agents`, `/cast`, `/deactivate`, `/doctor`, `/dropTasks`, `/help`, `/hire`, `/maintenance`, `/model`, `/retire`, `/screenshot`, `/status`, `/tasks`, `/version` |
| **Opens a dialog or overlay** | `/cast`, `/hire`, `/screenshot`, `/trace`, `/clear` (confirmation) |
| **Requires a `<name>` argument** | `/activate`, `/deactivate`, `/retire` |
| **Forwarded to AI coordinator** | All Squad AI commands + lifecycle commands |

---

## Related

- **[Casting Agents](../features/casting-agents.md)** — Step-by-step guide to the `/cast` workflow (`/hire` alias supported)
- **[Keyboard Shortcuts](keyboard-shortcuts.md)** — Hotkeys for navigation and prompt box control
- **[Routing](routing.md)** — How the AI coordinator chooses which agent handles each prompt

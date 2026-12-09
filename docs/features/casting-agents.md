---
title: Casting Agents
nav_order: 5
parent: Features
---

# Casting Agents

**Casting** is how you add a new specialist to your workspace's Squad team. A cast agent gets a name, a role, a `charter.md` defining its responsibilities, and a `history.md` for accumulated context. Once added, the agent appears in the SquadDash sidebar and the coordinator can route prompts to it automatically.

**Availability depends on runtime and ownership.** Legacy direct-edit workflows require an eligible 0.12/0.13/1.x runtime and safe observed legacy state. Squad 2.x has no Personal Squad; managed/uncertain state stays protected even if an older CLI is selected. Source-qualified stable **2.0.0** uses confirmed host CLI operations on admitted local targets, not a coordinator file-edit prompt. Other versions and linked/external targets remain unavailable for those operations. New default acquisition of 2.0.0 is acquired-only and does not initialize a new team. See [compatibility](../getting-started/installation.md#compatibility-and-evidence).

---

## Invoking `/cast`

Type `/cast` in the prompt box and press **Enter** (or **Tab** if auto-fill is up).

![Screenshot: /cast typed in the prompt box](images/cast-command-prompt.png)

The **Cast a New Agent** dialog opens immediately — no AI turn is consumed at this point.

> **Compatibility:** `/hire` still works as an alias for `/cast` and shows a migration hint.
>
> **Tip:** `/cast` (and `/hire`) can be invoked even while a prompt is running. SquadDash will hold the cast submission until the current turn finishes.

---

## The Cast Agent Dialog

The dialog is divided into two areas: a **universe and character gallery** on the left and a **new agent** configuration form on the right.

![Screenshot: Cast Agent dialog open](images/cast-agent-dialog.png)

### Universe Tabs

At the top of the gallery, tabs represent available **universes** — curated sets of agent templates. The active tab defaults to the universe your workspace most recently used.

Selecting a tab switches the gallery to that universe's available agents.

### Template Cards

Each card in the gallery represents a pre-defined agent template with a name, role, and optional avatar image. Click a card to populate the form fields on the right.

- Right-click a card to **set a custom image** for that template.
- If you switch cards after editing the form, SquadDash asks whether to replace your changes.
- To start from scratch without picking a template, click **Create Custom Agent** (appears below the gallery).

### Agent Configuration Form

| Field | Required | Description |
|---|---|---|
| **Name** | Yes | The agent's handle (e.g., `nova-chen`). Must not conflict with an existing team member. |
| **Role** | Yes | Chosen from a dropdown of common roles (e.g., *Backend Engineer*, *Testing / QA Specialist*, *Documentation Specialist*) or typed manually. |
| **Best For** | Optional | Bulleted list — task types this agent excels at. Used to populate `charter.md`. |
| **Avoid** | Optional | Bulleted list — task types to route away from this agent. |
| **What I Own** | Optional | Bulleted list — files, modules, or domains this agent is the primary owner of. |
| **Avatar** | Optional | Click the image preview area to select a PNG/JPG/WEBP image for the agent card. |

#### Advanced Options

Click **Advanced Options** to reveal two additional fields:

| Field | Description |
|---|---|
| **Model Preference** | Suggest a specific AI model for this agent (e.g., `claude-sonnet-4`). The coordinator honors this as a preference, not a hard constraint. |
| **Extra Guidance** | Free-form instructions appended to the cast prompt — use this for anything not covered by the structured fields. |

---

## Confirming the Cast

For admitted **2.0.0**, **Cast Agent** requires explicit confirmation and disclosure: the selected CLI can change casting, agent files, roster/routing, project configuration and configured client projections, and expose installed built-ins. SquadDash re-probes selected identity and passes separate name/role arguments. A failure may leave partial changes; it refreshes state without a direct-edit fallback or automatic rollback. Names reserved by inactive/retired agents cannot be reclaimed with force.

`/cast list` lists casting. Optional built-ins use `/roster add|remove rai|fact-checker|all`; only roster supports `--dry-run`. `cast --dry-run` is not a safe addition preview, and `cast --force` is not restoration. Other built-ins and unsupported lifecycle operations remain disabled.

For **qualified legacy state only**, SquadDash constructs a coordinator prompt from your inputs:

```
Cast a new team member for this workspace.

Preferred universe: SquadDash
Preferred name: nova-chen
Role: Backend Engineer

Best For:
- REST API design
- Database migrations

Use Squad's standard add-member workflow so the new cast member is created correctly.
Generate or refine a high-quality charter.md and history.md for the new agent.
Update .squad/team.md, .squad/routing.md, and .squad/casting/registry.json.
```

In that legacy workflow, the coordinator (or a guarded delegated agent) then:

1. Creates `.squad/agents/<name>/charter.md` and `history.md`.
2. Adds the agent to `.squad/team.md` and `.squad/routing.md`.
3. Registers the agent in `.squad/casting/registry.json`.

If the requested name conflicts with an existing team member, the coordinator stops and asks for direction before making any changes.

---

## After Casting

After a successful admitted cast and roster refresh, the new agent card appears in the SquadDash sidebar. The coordinator can route prompts to the specialist.

> 📸 *Screenshot needed: The SquadDash main window after casting completes — show the new agent card in the sidebar with its name and role visible. If an avatar was set, show the card with the image.*

You can then:

- **Send a prompt directly** — prefix with `@<name>` to address the new agent.
- **Let the coordinator route** — just describe a task; Squad will route to the new specialist when appropriate.
- **Review the charter** — open `.squad/agents/<name>/charter.md`; protected sessions do not authorize direct charter/membership edits.

---

## Agent Lifecycle Commands

These are **qualified legacy-only** lifecycle commands. For 2.x, managed or uncertain state, restoration, deactivation and retirement have no verified lifecycle command and remain disabled:

| Command | Effect |
|---|---|
| `/deactivate <name>` | Removes agent from the active roster; knowledge is preserved |
| `/activate <name>` | Restores an inactive agent to the active roster |
| `/retire <name>` | Archives the agent to `.squad/agents/_alumni/`; preserves name reservation |

See **[Slash Commands](../reference/slash-commands.md#squaddash-ui-commands)** for full details on these lifecycle commands.

Targeted bridge guards reject direct protected edits and recognizable casting shell mutations, including through guarded children. Ordinary non-protected coding remains available. **This is not a sandbox:** scripts, aliases, symlinks and build steps remain indirect-write risks; no automatic after-turn revert exists. Workspace-upgrade backups are not a universal casting undo facility. Preserve existing edits and reconcile partial casting changes explicitly; never use force or migration as recovery. See the [host/bridge boundary and evidence](../concepts/squad-team.md#casting-ownership).

---

## Related

- **[Slash Commands](../reference/slash-commands.md)** — Complete reference for all `/` commands
- **[Agents](../concepts/agents.md)** — What agents are, how they're structured, and how SquadDash renders them
- **[Squad Team](../concepts/squad-team.md)** — How `team.md` and routing work together

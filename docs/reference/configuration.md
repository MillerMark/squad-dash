---
title: Configuration
nav_order: 1
parent: Reference
---

# Configuration

How to configure Squad workspaces and SquadDash application settings.

---

## Squad Workspace Configuration

Workspace configuration depends on the resolved layout; it may be absent in legacy state. A minimal `.squad/config.json` example is:

```json
{
  "version": 1
}
```

Its `version` is a schema version, not the CLI version or evidence of migration. Layout pointers and ownership metadata must be interpreted rather than rewritten on opening. In particular, `teamRoot: "."` has a retained host/SDK resolution difference; see [known residuals](../getting-started/installation.md#known-residuals).

---

## SquadDash Application Settings

SquadDash stores its own settings in:

```
%APPDATA%\SquadDash\ApplicationSettings.json
```

### Example

```json
{
  "AzureSpeechKey": "your-key-here",
  "AzureSpeechRegion": "eastus",
  "Theme": "dark",
  "LastWorkspacePath": "D:\\Projects\\MyRepo"
}
```

### Fields

| Field | Description |
|---|---|
| `AzureSpeechKey` | Azure Cognitive Services Speech API key (for PTT) |
| `AzureSpeechRegion` | Azure region (e.g., `eastus`, `westus`) |
| `Theme` | UI theme (`dark` or `light`) |
| `LastWorkspacePath` | Most recently opened workspace |

---

## Environment Variables

SquadDash does not require environment variables, but respects:

| Variable | Purpose |
|---|---|
| `PATH` | Compatible Node for the bridge; Node/npm for npm acquisition and source tooling. Standalone CLI execution does not require npm. |

---

## Workspace Paths

SquadDash uses an `IWorkspacePaths` interface to locate key folders:

| Property | Path |
|---|---|
| `WorkspaceRoot` | Root folder of the workspace |
| `SquadFolder` | `.squad/` directory |
| `AgentsFolder` | `.squad/agents/` directory |
| `SessionsFolder` | `.squad/sessions/` directory |

These are auto-discovered when you open a workspace.

---

## Node.js and Squad CLI Installation

Opening a workspace performs local discovery and read-only assessment, not installation, repair or upgrade. Auto selection prefers native, then workspace npm, then global npm; existing selected installations are preserved.

Explicit new acquisition uses exact npm **2.0.0**; native acquisition is blocked before WinGet. It can create a missing manifest and change npm dependencies, but reports **acquired-only** without vanilla 2.x init or host repair. CLI presence is not workspace readiness. 2.x initialization, doctor and workspace upgrade remain unavailable, including after refresh/reopen.

The embedded SDK stays **0.9.5-insider.1**, independent of the acquisition default and legacy baseline/root tooling **0.12.0**. Bridge Node requires **22.13+ within 22.x, or 24+**; qualified npm CLI acquisition requires **>=22.12.0**. Existing npm selections use installed engine metadata.

See [capabilities and evidence](../getting-started/installation.md#compatibility-and-evidence), [explicit workspace update/recovery](../getting-started/installation.md#workspace-upgrades-and-recovery), and [maintainer default rollback](../getting-started/installation.md#rolling-back-the-new-install-default). Changing a default or selecting a CLI does not restore workspace files.

---

## Azure Speech Configuration

To enable push-to-talk (PTT):
1. Open **Preferences** from the top menu
2. Enter your Azure Cognitive Services Speech key and region
3. Save

![Screenshot: Preferences dialog showing speech configuration](images/preferences-dialog-speech-config.png)
> 📸 *Screenshot needed: The Preferences dialog — show the Azure Speech Key and Region input fields.*

SquadDash validates the key on save. Invalid keys show an error.

---

## Debug vs. Release Builds

### Debug

- Uses `SquadDashLauncher` for hot-swappable runtime slots
- Automatically deploys to `Run\SquadDash-A\` or `Run\SquadDash-B\`
- Allows in-place updates without losing open workspaces

### Release

- Runs directly without launcher
- No slot deployment

---

## Next

- **[Routing](routing.md)** — How routing tables work
- **[Keyboard Shortcuts](keyboard-shortcuts.md)** — Hotkeys and shortcuts

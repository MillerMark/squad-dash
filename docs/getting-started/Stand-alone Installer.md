---
nav_exclude: true
search_exclude: true
---

# Installing SquadDash

SquadDash ships as a standard Windows installer (`.exe`). The steps below walk you through downloading and running it for the first time.

---

## System Requirements

| Requirement | Minimum |
|---|---|
| **OS** | Windows 10 (21H2) or Windows 11 |
| **.NET Runtime** | [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) |
| **Node.js** | Embedded bridge: 22.13+ within 22.x, or 24+ |
| **Architecture** | x64 |

> **Note:** The installer checks for the .NET 10 Desktop Runtime at launch and will warn you if it is missing. You can install the runtime from [https://dotnet.microsoft.com/download/dotnet/10.0](https://dotnet.microsoft.com/download/dotnet/10.0) before or after running the SquadDash installer — the app will not start without it.

The embedded SDK **0.9.5-insider.1** needs Node independently of the selected CLI. New npm CLI **2.0.0** acquisition requires Node **>=22.12.0** for its qualified closure and npm; an existing standalone CLI uses its bundled runtime. New native CLI acquisition is blocked. See [compatibility and prerequisites](installation.md).

---

## Download

Head to the [GitHub Releases page](https://github.com/MillerMark/squad-dash/releases) and download the latest `SquadDash-Setup-x.x.x.exe` asset from the most recent release.

### WinGet (experimental)

WinGet support is in progress. Once published you will be able to install with:

```powershell
winget install SquadDash
```

This is not yet available in the stable WinGet repository — check the Releases page in the meantime.

---

## Running the Installer

### 1. Launch

Double-click the downloaded `.exe` to start the installer. Windows SmartScreen may show an "Unknown publisher" warning on first run — click **More info → Run anyway** to proceed.

The welcome screen confirms the version you are installing.

![SquadDash installer welcome screen](images/installer-launch.png)

Click **Next** to continue.

---

### 2. Choose Install Location

The installer defaults to `%LOCALAPPDATA%\Programs\SquadDash`. You can change this to any location where your user account has write permission.

![Choose install directory](images/installer-pick-location.png)

Click **Next** when you are happy with the location.

---

### 3. Select Additional Tasks

This screen lets you opt in to shell integration extras:

- **Add "Open SquadDash Here" to folder context menu** — Adds an entry to the right-click menu on folders in File Explorer, letting you open SquadDash directly in that workspace.
- **Create a Start menu shortcut** — Checked by default.
- **Create a Desktop shortcut** — Optional.

![Select additional tasks](images/installer-select-additional.png)

Choose the options you want and click **Next**.

---

### 4. Ready to Install

The installer summarises your choices. Click **Install** to begin copying files.

![Ready to install](images/installer-ready.png)

Installation typically completes in under 30 seconds. A progress bar tracks the file-copy step.

When the final screen appears, click **Finish**. SquadDash will launch automatically unless you uncheck the "Launch SquadDash" option on that screen.

---

## After Installation

- **Start menu** — SquadDash appears under *All apps* as **SquadDash**.
- **Context menu** — If you selected the shell integration option, right-clicking any folder in File Explorer shows **Open SquadDash Here**. This opens SquadDash with that folder as the active workspace.
- **First launch** — On the very first run, SquadDash opens a folder picker so you can choose (or confirm) your workspace directory. This is the root of the repository where your `.squad/` team configuration lives.

---

## Updating

To update to a newer version, download the latest installer from the [Releases page](https://github.com/MillerMark/squad-dash/releases) and run it over your existing installation. The installer detects the previous version and upgrades in place.

**Your settings and workspaces are preserved.** The upgrade does not touch `%APPDATA%\SquadDash` (where preferences and session data are stored) or any `.squad/` directories inside your repositories.

Updating SquadDash is not a CLI package upgrade or a workspace-file update. Its promoted new-install default is exact npm **2.0.0**, while the embedded SDK remains **0.9.5-insider.1**. New 2.x acquisition is **acquired-only**; initialization, doctor and workspace upgrade remain unavailable. Existing CLI selections are not automatically replaced. For explicit workspace updates, backups and conflict-safe restore, see [workspace recovery](installation.md#workspace-upgrades-and-recovery).

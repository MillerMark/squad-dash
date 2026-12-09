---
title: Getting Started
nav_order: 2
has_children: true
---

# Getting Started

This section covers installation, building, and first run of SquadDash.

---

## What You'll Learn

- How to install prerequisites
- How to build SquadDash from source
- What happens on first launch
- How to set up your first workspace

---

## Prerequisites

| Requirement | Notes |
|---|---|
| **Windows** | WPF app — Windows only |
| **.NET 10 SDK** | `net10.0-windows` target |
| **Node.js** | Embedded bridge: 22.13+ within 22.x, or 24+; source development also needs npm tooling on `PATH` |

### Why Node.js?

SquadDash's embedded SDK bridge uses Node independently of the selected CLI. Explicit new npm acquisition selects **Squad CLI 2.0.0** with a closure floor of Node **22.12.0**; the bridge remains **SDK 0.9.5-insider.1** and needs the higher floor above. Existing standalone CLI selections use their bundled runtime; new native acquisition is blocked.

Source/SDK builds also use Node/npm. Opening a workspace does not install or upgrade anything; new 2.x acquisition reports **acquired-only**, without initialization. See [installation, compatibility and recovery](installation.md).

---

## Next Steps

- **[Installation](installation.md)** — Clone the repo and build SquadDash
- **[First Run](first-run.md)** — Launch the app and connect to a workspace
- **[Visual Studio - External Tool](VS Tooling.md)** Setting up an External Tool menu item in  Visual Studio

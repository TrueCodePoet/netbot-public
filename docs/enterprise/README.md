# Netbot Enterprise — Planning Documents

This folder contains the architecture, specifications, and implementation plan for the Netbot Enterprise build-out.

## Documents

| Document | Description |
|---|---|
| [PRODUCT-VISION.md](PRODUCT-VISION.md) | What we're building, who it's for, guiding principles |
| [ARCHITECTURE.md](ARCHITECTURE.md) | Technical architecture: current baseline + target enterprise design |
| [RBAC.md](RBAC.md) | Full role-based access control specification |
| [REMOTE-AGENTS.md](REMOTE-AGENTS.md) | Remote agent node architecture (Phase B, with Phase C hooks) |
| [SKILL-CATALOG.md](SKILL-CATALOG.md) | Shared skill library: discovery, publish, install |
| [CUSTOM-CHANNELS.md](CUSTOM-CHANNELS.md) | Custom channel plugin system: manifest, IPC protocol, lifecycle |
| [INSTALLATION.md](INSTALLATION.md) | How to install, configure, upgrade, and support |
| [WEB-UI-SPEC.md](WEB-UI-SPEC.md) | Full enterprise web UI specification (all pages, SignalR design) |
| [IMPLEMENTATION-CHECKLIST.md](IMPLEMENTATION-CHECKLIST.md) | Phase-by-phase implementation checklist |

## Build Order

```
Phase 0  Foundation          DB migrations, RBAC middleware, SignalR hub, auth changes
Phase 1  RBAC & Users        User management, permission enforcement, audit log
Phase 2  Process Lifecycle   Start/stop/restart from UI, live status, log streaming
Phase 3  Channel & Bindings  Endpoint config UI, route binding editor, topology graph
Phase 4  File Editor         Agent workspace browser + Monaco editor + version history
Phase 5  Skill Catalog       Shared skill library, publish/install, hot-apply
Phase 6  Task Creation UI    Create + manage scheduled tasks from browser
Phase 7  Remote Nodes        Agents on other machines, node registration, affinity
Phase 8  Observability       Metrics, audit log viewer, enhanced dashboard
Phase 9  Installation        Docker Compose path, setup wizard, doctor command
Phase 10 Polish              Security hardening, performance, UX, dark mode, docs
```

## Key Design Decisions

- **Stay .NET**: All backend is C# / .NET 10. No second backend language.
- **Stay Blazor**: Web UI remains Blazor Server + SignalR. Pivot to SPA is possible later.
- **Extend, don't replace**: Every phase builds on existing code. No big-bang rewrites.
- **Remote agents Phase B**: Agents on other machines register with the central control plane. Phase C (federation) has design hooks but is not implemented.
- **Cross-platform**: Runs on Linux, Windows, and macOS. Docker Compose is first-class.
- **SQLite**: No migration to Postgres/MySQL. Extend the existing single-file store.

## Open Questions

See the "Open Questions / Decisions Needed" section at the bottom of `IMPLEMENTATION-CHECKLIST.md` for items requiring a decision before implementation begins.

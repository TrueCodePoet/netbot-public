# Netbot Enterprise — Product Vision

## What We Are Building

Netbot Enterprise is a production-grade, self-hosted agent orchestration platform. It turns AI agents into reliable team members — accessible through the messaging channels your team already uses, governed by enterprise-grade access controls, and fully manageable through a web interface without touching configuration files or the command line.

The platform is built for teams that need:
- Multiple AI agents with distinct personas, skills, and runtimes
- Centralized management without developer intervention for day-to-day operations
- Full auditability of what agents do, who configured them, and what changed
- The ability to grow — new agents, new channels, new skills — without redeployment

---

## Target Users

### Technical Operators
Developers and DevOps engineers who install, configure, and maintain the platform. They need:
- A clean installation path (native or Docker Compose)
- Full CLI and API access alongside the web UI
- Deep observability: logs, metrics, audit trails, container health
- Infrastructure-as-config (JSON/file-based) as an escape hatch

### Business Operators
Team leads and managers who manage agents day-to-day without engineering support. They need:
- A web interface that requires no knowledge of JSON, JIDs, or container images
- Clear wizard flows to add a new agent or connect a new channel
- Visibility into what agents are doing and whether they are healthy
- Ability to edit agent personas and skills without a deployment cycle

### End Users
People who interact with agents through channels (Discord, Webhook, etc.). They are not primary UI users but their experience is shaped by how well operators have configured the platform.

---

## Guiding Principles

**Stay .NET.** The core platform is C# / .NET 10. New infrastructure, APIs, and web UI remain in the .NET ecosystem. We do not introduce a second backend language.

**Cross-platform first.** Everything must run on Linux (server), Windows (dev), and macOS (dev). Docker Compose is a first-class deployment path. PowerShell scripts are a convenience layer, not a dependency.

**Operator-first UX.** Every feature available in the CLI or API must be reachable from the web UI. The web UI is the primary surface for day-to-day operations.

**Extensible by design.** Channels and skills are plugins. New ones are added by dropping files into a folder — no forking the core, no recompiling.

**Agent isolation is not optional.** Each agent runs in its own container context. The management layer cannot bypass the security model.

**Remote agents are a first-class concept.** An agent can run on a different machine and register with the control plane. The management UI treats local and remote agents uniformly.

**Audit everything.** Every configuration change, agent action, and access event is logged with identity, timestamp, and diff. Operators can roll back.

---

## Feature Pillars

### 1. Installation & Onboarding
- Single-command install (Docker Compose or native dotnet)
- Guided setup wizard: credentials, first agent, first channel
- Doctor / health check command
- Upgrade path with schema migrations

### 2. Enterprise Web Management UI
- Full CRUD for agents, channels, skills, tasks, and route bindings
- Process lifecycle: start, stop, restart individual agents and channels without full plane restart
- Live log streaming per process
- Routing topology visualizer
- Real-time status via SignalR

### 3. Full RBAC
- Roles: SuperAdmin, Operator, Developer, Viewer, AgentKey
- Per-agent and per-channel permission scoping
- Audit log tied to authenticated identity
- API key management per role

### 4. Agent File Editor
- Browser-based editor for agent workspace files (SOUL.md, skills, memory)
- Draft/apply model — changes staged before taking effect
- File version history and rollback

### 5. Skill Catalog
- Shared catalog of skills across agents
- Skills are discoverable, installable, and publishable by any agent workspace
- Load-time gating by environment, binary presence, and permissions
- Catalog entries are versioned

### 6. Custom Channel System
- Plugin architecture: drop a channel folder in, it is discovered and registered
- Channel manifest defines image, settings schema, and secrets schema
- UI generates configuration forms from the manifest schema
- Channels can be TypeScript (Node), Python, or any language that implements the IPC protocol

### 7. Remote Agents (Phase B)
- Agents running on other machines register with the central control plane
- Registration via signed token, heartbeat-based liveness
- Management UI treats remote agents identically to local agents
- Designed with future agent federation (Phase C) in mind

### 8. Observability
- Per-agent and per-channel metrics (message volume, turn latency, error rate)
- Live log tail per process
- Session conversation viewer
- Scheduled task run history

---

## What We Are Explicitly Not Building (Yet)

- A public cloud service or SaaS offering
- A new agent runtime (we build on Copilot SDK and Claude Agent SDK)
- A mobile app
- Agent-to-agent marketplace / monetization
- A new LLM provider integration layer (we use what the runtimes provide)

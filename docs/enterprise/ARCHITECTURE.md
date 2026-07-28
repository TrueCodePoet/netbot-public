# Netbot Enterprise — Technical Architecture

## Current Architecture (Baseline)

```
┌─────────────────────────────────────────────────────────────────┐
│  Local Machine                                                  │
│                                                                 │
│  ┌──────────────┐   REST/JWT   ┌──────────────┐                │
│  │ netbot.App   │◄────────────►│ netbot.Api   │ :5225          │
│  │ (Orchestrator│              │ (Control     │                │
│  │  + Engine)   │              │  Plane)      │                │
│  └──────┬───────┘              └──────────────┘                │
│         │                             ▲                         │
│         │ IPC (filesystem)            │ REST                    │
│         ▼                             │                         │
│  ┌──────────────┐              ┌──────────────┐                │
│  │ Channel      │              │ netbot.Web   │ :5256          │
│  │ Containers   │              │ (Blazor UI)  │                │
│  │ (Docker)     │              └──────────────┘                │
│  └──────────────┘                                              │
│                                                                 │
│  ┌──────────────────────────────────────────────────────────┐  │
│  │ Bot Container (per agent turn)                           │  │
│  │  agent-runtime (C#) → copilot-sdk | claude-cli adapter   │  │
│  └──────────────────────────────────────────────────────────┘  │
└─────────────────────────────────────────────────────────────────┘
```

Data: SQLite (`store/messages.db`) — single file, local
IPC: Filesystem JSON under `data/ipc/`
Config: `server-plane.local.json` + env files

---

## Target Architecture (Enterprise)

### Overview

```
┌─────────────────────────────────────────────────────────────────────────────┐
│  Control Plane Host                                                         │
│                                                                             │
│  ┌──────────────┐   REST/JWT    ┌───────────────────────────────────────┐  │
│  │ netbot.App   │◄─────────────►│ netbot.Api (Control Plane)            │  │
│  │ (Orchestrator│               │                                       │  │
│  │  + Engine)   │               │  /api/agents          /api/channels   │  │
│  └──────┬───────┘               │  /api/sessions        /api/tasks      │  │
│         │                       │  /api/skills          /api/bindings   │  │
│         │ IPC                   │  /api/audit           /api/rbac       │  │
│         ▼                       │  /agent-api/* (remote agent reg.)     │  │
│  ┌──────────────┐               └───────────────────────────────────────┘  │
│  │ Local Channel│                            ▲ SignalR hub                 │
│  │ Containers   │                            │                             │
│  └──────────────┘               ┌────────────┴──────────────────────────┐  │
│                                 │ netbot.Web (Blazor + SignalR)         │  │
│  ┌──────────────────────────┐   │                                       │  │
│  │ Skill Catalog Store      │   │  Dashboard   Agents    Channels       │  │
│  │ (SQLite + file index)    │   │  Sessions    Tasks      Skills        │  │
│  └──────────────────────────┘   │  Logs        Audit      RBAC         │  │
│                                 └───────────────────────────────────────┘  │
└──────────────────────────┬──────────────────────────────────────────────────┘
                           │ HTTPS / mTLS
          ┌────────────────┼────────────────┐
          ▼                ▼                ▼
   ┌─────────────┐  ┌─────────────┐  ┌─────────────┐
   │ Remote      │  │ Remote      │  │ Remote      │
   │ Agent Node  │  │ Agent Node  │  │ Agent Node  │
   │ (Machine B) │  │ (Machine C) │  │ (Machine D) │
   └─────────────┘  └─────────────┘  └─────────────┘
```

---

## Component Responsibilities (Enterprise)

### netbot.Api — Extended Control Plane
Remains the single source of truth. New responsibilities:
- RBAC: role assignment, permission checks on every endpoint
- Audit log: every mutating operation persisted with actor identity + diff
- Remote agent registration: `/agent-api/register`, `/agent-api/heartbeat`
- Process lifecycle commands: start/stop/restart agent containers and channels
- Skill catalog API: browse, install, publish
- Config versioning: every settings write creates a versioned snapshot

### netbot.Web — Enterprise Management UI
Extended from read-only monitor to full management surface. See `WEB-UI-SPEC.md`.

### netbot.App — Orchestrator
Minimal changes. Gains:
- SignalR client to push process lifecycle events to Web
- Hot-apply: watch for API-initiated config changes and reconcile without full restart
- Remote agent proxy: route messages to/from remote agent nodes

### Remote Agent Node (New)
A lightweight agent runner that can live on any machine:
- Runs one or more agent containers
- Registers with the central control plane on startup
- Maintains a heartbeat; deregisters cleanly on shutdown
- Receives turn requests from the orchestrator via HTTPS
- Reports turn results and events back
- Does not require direct DB access — all state lives on the control plane

### Skill Catalog Store (New)
- SQLite table: `skill_catalog` (id, name, version, author_agent, description, file_hash, created_at)
- Files: `data/skills/catalog/{skillId}/{version}/` — versioned skill file store
- Index rebuilt on startup; watched for new drops
- API: list, get, install-to-agent, publish-from-agent

---

## Database Schema Extensions

### New Tables (appended to existing `store/messages.db`)

```sql
-- RBAC
CREATE TABLE roles (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    description TEXT
);

CREATE TABLE users (
    id TEXT PRIMARY KEY,
    display_name TEXT NOT NULL,
    email TEXT,
    role_id TEXT NOT NULL REFERENCES roles(id),
    api_key_hash TEXT,
    created_at INTEGER NOT NULL,
    last_seen_at INTEGER
);

CREATE TABLE permissions (
    role_id TEXT NOT NULL REFERENCES roles(id),
    resource TEXT NOT NULL,   -- e.g. "agents", "channels", "rbac"
    action TEXT NOT NULL,     -- e.g. "read", "write", "delete", "restart"
    scope TEXT,               -- NULL = all, or specific agentId/channelId
    PRIMARY KEY (role_id, resource, action, scope)
);

-- Audit Log
CREATE TABLE audit_log (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    actor_id TEXT NOT NULL,
    actor_display_name TEXT NOT NULL,
    action TEXT NOT NULL,       -- e.g. "agent.config.update"
    resource_type TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    before_json TEXT,           -- JSON snapshot before change
    after_json TEXT,            -- JSON snapshot after change
    ip_address TEXT,
    created_at INTEGER NOT NULL
);

-- Config Versioning
CREATE TABLE config_versions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    resource_type TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    version INTEGER NOT NULL,
    config_json TEXT NOT NULL,
    actor_id TEXT NOT NULL,
    created_at INTEGER NOT NULL
);

-- Skill Catalog
CREATE TABLE skill_catalog (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    version TEXT NOT NULL,
    author_agent_id TEXT,
    description TEXT,
    tags TEXT,              -- JSON array
    file_path TEXT NOT NULL,
    file_hash TEXT NOT NULL,
    gating_json TEXT,       -- JSON: required env vars, binaries
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE TABLE agent_skill_installs (
    agent_id TEXT NOT NULL,
    skill_id TEXT NOT NULL,
    installed_at INTEGER NOT NULL,
    enabled INTEGER NOT NULL DEFAULT 1,
    PRIMARY KEY (agent_id, skill_id)
);

-- Remote Agents
CREATE TABLE remote_agent_nodes (
    node_id TEXT PRIMARY KEY,
    display_name TEXT NOT NULL,
    base_url TEXT NOT NULL,
    registration_token_hash TEXT NOT NULL,
    capabilities_json TEXT,     -- JSON: supported engines, models, resources
    last_heartbeat_at INTEGER,
    status TEXT NOT NULL DEFAULT 'registered',  -- registered, connected, disconnected, degraded
    created_at INTEGER NOT NULL
);

-- Process Events (for SignalR push)
CREATE TABLE process_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source_type TEXT NOT NULL,  -- agent, channel, orchestrator
    source_id TEXT NOT NULL,
    event_type TEXT NOT NULL,   -- started, stopped, crashed, restarting
    details_json TEXT,
    created_at INTEGER NOT NULL
);
```

---

## RBAC Model

See `RBAC.md` for full specification.

### Role Hierarchy (high to low)

| Role | Scope |
|---|---|
| SuperAdmin | Full platform access including RBAC management |
| Operator | All agents and channels, no RBAC management |
| Developer | Assigned agents only — edit files, config, skills |
| Viewer | Read-only across assigned scope |
| AgentKey | Machine identity for agent-to-API calls only |

---

## Remote Agent Architecture (Phase B)

See `REMOTE-AGENTS.md` for full specification.

### Registration Flow

```
Remote Node Startup
       │
       ▼
POST /agent-api/nodes/register
  { nodeId, displayName, baseUrl, registrationToken, capabilities }
       │
       ▼
Control Plane validates token
  → stores node record
  → returns signed nodeToken (JWT, 24h expiry)
       │
       ▼
Node begins heartbeat loop
  POST /agent-api/nodes/{nodeId}/heartbeat  (every 30s)
  { status, runningAgents, resourceUsage }
       │
       ▼
Orchestrator routes turn requests to node
  POST {baseUrl}/turns  (signed with nodeToken)
  { agentId, turnRequest }
       │
       ▼
Node executes turn in local bot container
  → streams events back to control plane
  POST {controlPlaneUrl}/agent-api/nodes/{nodeId}/events
```

### Future Federation (Phase C — Design Hooks)
- Each control plane exposes `/api/federation/manifest` — describes its agents and capabilities
- A federated agent pool maintains a registry of known control planes
- Cross-plane turn routing via signed inter-plane tokens
- Shared skill catalog across planes via manifest sync
- These hooks are stubbed in the data model now; not implemented in Phase B

---

## Custom Channel Plugin System

See `CUSTOM-CHANNELS.md` for full specification.

### Discovery
1. On startup, `netbot.App` scans `channels/` directory for `channel.json` manifest files
2. Each manifest defines: `id`, `image`, `settingsSchema`, `secretsSchema`, `capabilities`
3. Channel is registered in the API automatically if not already known
4. Web UI generates configuration forms from the JSON Schema in the manifest

### Lifecycle
```
Channel folder dropped in channels/
       │
       ▼
App detects via FileSystemWatcher
       │
       ▼
Validates channel.json manifest
       │
       ▼
Registers channel type in API
       │
       ▼
Web UI shows channel in "Add Channel" picker
       │
       ▼
Operator fills in settings/secrets form (generated from schema)
       │
       ▼
App builds Docker image if buildImage: true
       │
       ▼
Container started, IPC bridge established
```

---

## Skill Plugin System

See `SKILL-CATALOG.md` for full specification.

### Drop-in Discovery
1. Skills placed in `skills/` (global) or `groups/{agentFolder}/skills/` (per-agent)
2. Each skill is a `SKILL.md` (instruction-only) or `SKILL.md` + executable (TypeScript/Python/binary)
3. Load-time gating: skill declares required env vars, binaries, permissions
4. Available skills injected into agent's capability prompt at turn start

### Catalog Flow
1. Any agent can publish a skill to the catalog via MCP tool or UI
2. Catalog stores a versioned copy with metadata
3. Other agents browse and install from catalog
4. Installed skills copied to agent's skill directory and activated

---

## Installation Paths

See `INSTALLATION.md` for full specification.

### Path 1: Docker Compose (Recommended)
```bash
curl -fsSL https://netbot.example.com/install.sh | bash
# or
docker compose up -d
```
Single `docker-compose.yml` starts: api, web, app, sqlite volume.

### Path 2: Native .NET
```bash
dotnet tool install -g netbot
netbot setup
netbot run
```

### Path 3: Development
```bash
git clone ...
cd netbot
scripts/restart-local-plane.ps1
```

---

## Technology Decisions

| Concern | Decision | Rationale |
|---|---|---|
| Web framework | Blazor Server + SignalR | Consistent with existing; real-time push via SignalR |
| Database | SQLite (extend existing) | Zero ops, single file, already in use; migration runner added |
| Real-time | SignalR hub in netbot.Api | Native .NET, Blazor first-class support; replaces polling |
| Auth | JWT + refresh tokens + `IIdentityProvider` | Extend existing; pluggable SSO (OIDC first, SAML/LDAP later) |
| RBAC | Fully DB-driven roles + permissions | No hardcoded enums; custom roles supported from day one |
| Secret encryption | ASP.NET Core Data Protection API (`ISecretStore`) | Built-in, cross-platform, auto key rotation; `ISecretStore` abstraction allows external KMS later |
| TLS (node transport) | Always TLS; certificate fingerprint pinning | No CA needed; fingerprint exchanged at registration time |
| TLS (web UI) | `dotnet dev-certs` for local; cert path env vars for production | Standard Kestrel config; `netbot certs generate` utility for self-signed |
| File editor | Monaco Editor (JS) via JS interop | Industry standard, free, Blazor-compatible |
| Config format | JSON (extend existing) | Already in use, schema-validatable |
| Skill files | Markdown + executable sidecar | Already established pattern; hot-apply via FileSystemWatcher |
| Channel plugins | Docker + channel.json manifest | Already established; manifest schema drives UI form generation |
| Channel image builds | App process builds (Docker socket on App only) | Keeps Docker access isolated from API; auto-build on drop + Rebuild button |
| Remote agents | HTTPS + signed JWT + cert fingerprint pinning | Consistent with auth model; no external CA dependency |
| Scripts | Bash primary (`*.sh`); `.ps1` kept as Windows convenience | Git Bash makes .sh work on Windows; Docker Compose path needs no scripts |
| Cross-platform | .NET 10 + Docker | Already cross-platform; Docker Compose is first-class deployment |
| Federation stub | `GET /api/federation/manifest` stub in Phase 0 | Low-cost hook for Phase C; signals intent without committing to implementation |
| Versioning | Semver (`MAJOR.MINOR.PATCH`), starting `1.0.0` | Industry standard; communicates breaking changes to remote node operators; pre-enterprise work is `0.x.x` |

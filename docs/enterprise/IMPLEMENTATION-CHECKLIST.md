# Netbot Enterprise — Implementation Checklist

This checklist is the source of truth for the enterprise build-out. Work is organized into phases. Each phase should be fully functional and testable before the next begins.

Reference documents:
- Architecture: `ARCHITECTURE.md`
- RBAC: `RBAC.md`
- Remote Agents: `REMOTE-AGENTS.md`
- Skill Catalog: `SKILL-CATALOG.md`
- Custom Channels: `CUSTOM-CHANNELS.md`
- Installation: `INSTALLATION.md`
- Web UI: `WEB-UI-SPEC.md`

---

## Phase 0 — Foundation & Housekeeping
*Get the codebase ready for enterprise work. No user-visible features.*

### Database
- [ ] Add migration runner to `SqliteNetbotStore` (sequential SQL files, idempotent, tracked in `schema_version` table)
- [ ] Write `001_initial.sql` capturing current schema
- [ ] Write `002_rbac.sql` (roles, users, permissions tables)
- [ ] Write `003_audit_log.sql`
- [ ] Write `004_config_versions.sql`
- [ ] Write `005_skill_catalog.sql`
- [ ] Write `006_remote_nodes.sql`
- [ ] Write `007_process_events.sql`

### API Foundations
- [ ] Add RBAC middleware: `RequirePermission(resource, action)` attribute — queries DB, no hardcoded enums
- [ ] Load role/permission records from DB on startup (cached, refreshed every 60s)
- [ ] Extract actor identity from JWT claims on every request
- [ ] Add scope check (scopedAgentIds) to all agent-scoped endpoints
- [ ] Return structured 403 responses `{ error, required, actorRole }`
- [ ] Add audit log service: auto-record every mutating API call with before/after JSON
- [ ] Add `X-Request-ID` header propagation for tracing

### Secret Store (Data Protection API)
- [ ] Add `ISecretStore` abstraction: `Protect(value)`, `Unprotect(value)`, `Exists(key)`
- [ ] Implement `DataProtectionSecretStore` using `IDataProtector` (ASP.NET Core built-in)
- [ ] Key storage path: `{NETBOT_DATA_DIR}/keys/` — configurable via `NETBOT_DATA_PROTECTION_PATH`
- [ ] In Docker Compose: map keys path to the same volume as the DB
- [ ] All channel endpoint secret values written/read through `ISecretStore` only
- [ ] Secret values are never returned in any API response (existence indicator only)
- [ ] Design note: `ISecretStore` is the extension point for future external KMS (Option D)

### TLS & Certificate Utilities
- [ ] `netbot certs generate` CLI command: generates self-signed cert + key to `certs/` directory, prints env vars to set
- [ ] `netbot certs info` CLI command: shows cert expiry, fingerprint, issuer for configured cert
- [ ] Doctor check: warn if `ASPNETCORE_URLS` contains `https://` but cert path is missing
- [ ] Doctor check: warn if Web UI bound to non-loopback without TLS
- [ ] Development: document `dotnet dev-certs https --trust` in setup wizard and README

### Bootstrap / Auth Changes
- [ ] One-time install token: generated on first startup, written to console + `build/install-token.txt`, invalidated after use
- [ ] User model: `id`, `displayName`, `email`, `roleId`, `scopedAgentIds`, `apiKeyHash`, `ssoProvider`, `ssoSubjectId`
- [ ] API key generation: `nb_{random_256bit_hex}`, store SHA-256 hash only, shown once at creation
- [ ] JWT claims: `userId`, `displayName`, `roleId`, `scopedAgentIds`
- [ ] Refresh token (7d, HttpOnly cookie for Web UI)
- [ ] Keep existing bootstrap token flow as fallback for headless/script use
- [ ] `IIdentityProvider` abstraction: `LocalApiKeyProvider` is first implementation (see Phase 1 for OIDC)

### SignalR Hub
- [ ] Add `IManagementHub` interface with all server→client event signatures (see `WEB-UI-SPEC.md`)
- [ ] Implement `ManagementHub` in `netbot.Api`
- [ ] Register hub at `/hubs/management`
- [ ] Implement `HubPublisher` service (injected into API services to push events)
- [ ] Add SignalR JS client in Blazor layout — replaces all existing polling
- [ ] Base Blazor component class: `ManagementPageBase` handles hub subscription/disposal

### Federation Stub
- [ ] `GET /api/federation/manifest` — returns `{ planeId, version, agentCount, capabilities: [] }` (stub, no sensitive data)
- [ ] Endpoint requires no auth (discoverable by other planes)
- [ ] Reserved for Phase C (federation) — do not implement logic beyond the stub

### Versioning
- [ ] Set platform version to `0.1.0` now (pre-enterprise baseline); bump to `1.0.0` at Phase 9 release
- [ ] Version string sourced from a single location: `src/netbot.Core/PlatformVersion.cs`
- [ ] `GET /api/version` → `{ version, schemaVersion, buildDate }`
- [ ] `X-Netbot-Version` response header on all API responses
- [ ] Docker image tagged with semver + `latest` alias on release
- [ ] Remote node heartbeat includes `nodeVersion`; control plane logs warning if MINOR differs

### Cross-Cutting
- [ ] Structured logging with `X-Request-ID` correlation
- [ ] `GET /healthz` extended with `schemaVersion`, per-component checks

---

## Phase 1 — RBAC, User Management & SSO
*Custom roles, user management, permission enforcement on all endpoints, and OIDC SSO.*

### Custom Roles (DB-driven)
- [ ] Seed default roles into DB on first migration: SuperAdmin, Operator, Developer, Viewer, AgentKey
- [ ] Default roles are protected (cannot be deleted, can be cloned)
- [ ] `GET /api/roles` — list all roles (built-in + custom)
- [ ] `POST /api/roles` — create custom role (SuperAdmin only)
- [ ] `GET /api/roles/{roleId}` — get role with full permission set
- [ ] `PUT /api/roles/{roleId}` — update custom role name/description (SuperAdmin only)
- [ ] `PUT /api/roles/{roleId}/permissions` — replace full permission set for a custom role
- [ ] `DELETE /api/roles/{roleId}` — delete custom role (cannot delete built-in; error if role has users)
- [ ] `GET /api/roles/{roleId}/permissions` — list `(resource, action)` pairs for role
- [ ] All permission checks query DB (via cached `IPermissionCache`) — no hardcoded switch statements

### User Management API
- [ ] `GET /api/users` — list users (SuperAdmin only)
- [ ] `POST /api/users` — create user, return API key (shown once), set role + optional scopedAgentIds
- [ ] `GET /api/users/{userId}` — get user detail
- [ ] `PUT /api/users/{userId}` — update role, scopedAgentIds, displayName, email
- [ ] `POST /api/users/{userId}/deactivate` / `activate`
- [ ] `POST /api/users/{userId}/rotate-key` — generate new API key, invalidate old
- [ ] `GET /api/users/me` — current actor's own profile
- [ ] Apply `RequirePermission` to all existing and new API endpoints (see matrix in `RBAC.md`)
- [ ] Audit log all user, role, and permission mutations

### SSO — OIDC/OAuth2
- [ ] `IIdentityProvider` abstraction with `LocalApiKeyProvider` (already built in Phase 0) as first impl
- [ ] `OidcIdentityProvider` implementation: configure via env vars or settings
  - `NETBOT_OIDC_AUTHORITY` — issuer URL (e.g. `https://accounts.google.com`)
  - `NETBOT_OIDC_CLIENT_ID`
  - `NETBOT_OIDC_CLIENT_SECRET`
  - `NETBOT_OIDC_SCOPES` (default: `openid profile email`)
- [ ] OIDC callback: `/api/auth/oidc/callback` — exchange code for token, create/link local user
- [ ] On first OIDC login: create local user record with `ssoProvider` + `ssoSubjectId`, assign default role (`Viewer` unless claim mapping says otherwise)
- [ ] Role claim mapping: `NETBOT_OIDC_ROLE_CLAIM` — map an OIDC claim value to a netbot role
- [ ] `GET /api/auth/providers` — list available auth providers (for login page to show SSO button)
- [ ] SSO users can have an API key too (for CLI use) — set independently of SSO session
- [ ] Design note: SAML provider is the next `IIdentityProvider` impl (Phase 10 or later)

### Web UI: Settings → Users & Roles
- [ ] Users list: name, email, role badge, auth method (local/SSO), last seen, active toggle
- [ ] "Invite User" flow: fill name/email/role → API key generated → show-once modal with copy button
- [ ] User detail: edit role, scopedAgentIds multi-select, view API key status, deactivate, rotate key
- [ ] **Roles list**: built-in roles (read-only) + custom roles (editable)
- [ ] **Create Role wizard**: name, description, then permission matrix checkboxes (resource → actions)
- [ ] **Edit Role**: same permission matrix, save updates DB immediately
- [ ] **Clone Role**: copy a built-in role as a starting point for a custom role
- [ ] Delete Role: only for custom roles, blocked if role has active users
- [ ] SSO configuration panel: enter OIDC authority/client ID/secret, test connection, save
- [ ] Role claim mapping editor: OIDC claim value → netbot role

### Web UI: Auth Changes
- [ ] Login page: show "Sign in with {provider}" button if OIDC is configured, alongside API key login
- [ ] Refresh token handling in Blazor auth service
- [ ] Role badge in sidebar header (role name + color)
- [ ] Permission-based show/hide for all action buttons (edit, restart, delete, create)
- [ ] 403 error handling: inline message with role requirement
- [ ] SSO callback handling page: `/auth/callback`

### Tests
- [ ] Unit tests: permission DB queries return correct results for all built-in roles × resources × actions
- [ ] Unit tests: custom role with custom permission set is enforced correctly
- [ ] Unit tests: scope enforcement (Developer with scopedAgentIds cannot read other agents)
- [ ] Unit tests: default role is seeded only once (re-running migration does not duplicate)
- [ ] Integration tests: 403 on unauthorized endpoints for every role
- [ ] Integration tests: OIDC flow creates local user on first login
- [ ] Integration tests: audit log written on user/role mutations
- [ ] Integration tests: deleting a role with active users returns 409 Conflict

---

## Phase 2 — Process Lifecycle & Real-Time UI
*Start, stop, restart agents and channels from the web UI. Live status everywhere.*

### API
- [ ] `POST /api/agents/{agentId}/restart` — kill + relaunch agent bot container
- [ ] `POST /api/agents/{agentId}/stop`
- [ ] `POST /api/agents/{agentId}/start`
- [ ] `POST /api/channels/{instanceKey}/restart`
- [ ] `POST /api/channels/{instanceKey}/stop`
- [ ] `POST /api/channels/{instanceKey}/start`
- [ ] `GET /api/processes/status` — all process statuses in one response
- [ ] Lifecycle endpoints publish `AgentStatusChanged` / `ChannelStatusChanged` via SignalR
- [ ] `GET /api/logs/{processId}/stream` — SSE endpoint (log lines from in-memory ring buffer)
- [ ] Log buffer: last 5000 lines per process, populated by orchestrator + API + channels

### netbot.App Changes
- [ ] On startup: register as SignalR client to push process lifecycle events to Hub
- [ ] Implement `IProcessLifecycleCommands`: receive start/stop/restart from API
- [ ] Hot-apply: watch for runtime config changes (engine, model) and apply on next turn without restart
- [ ] Write process log lines to in-memory buffer accessible by API log stream

### Web UI: Dashboard
- [ ] Replace all polling with SignalR subscriptions
- [ ] Real-time agent health grid (status, last turn, error count)
- [ ] Real-time channel health grid
- [ ] Metrics row with 24h turn count, avg latency, error rate
- [ ] Mini sparkline charts (turns/hour)

### Web UI: Agent List + Detail
- [ ] Status badge (live via SignalR)
- [ ] Start / Stop / Restart buttons with confirmation modal
- [ ] Restart confirmation: "This will interrupt any active conversation. Continue?"
- [ ] Last turn metadata: time, duration, success/error

### Web UI: Channels Status
- [ ] SignalR live status (remove polling)
- [ ] Restart button per channel (confirmation modal)
- [ ] "View Logs" button → Logs page filtered to this channel

### Web UI: Logs Page (NEW)
- [ ] Process selector (sidebar list)
- [ ] SSE log stream consumer (JS interop)
- [ ] Color-coded by level: Info/Warn/Error
- [ ] Level filter, text search
- [ ] Pause / Resume stream
- [ ] Clear button
- [ ] Export last N lines as .txt
- [ ] Auto-scroll toggle

### Tests
- [ ] Integration tests: restart agent → status changes to restarting → running
- [ ] Integration tests: SSE log stream delivers lines
- [ ] Manual test: restart channel container without interrupting other channels

---

## Phase 3 — Channel & Binding Management UI
*Configure channels and route bindings entirely from the web UI.*

### API
- [ ] `GET /api/channel-manifests` — list all discovered channel types with their schemas
- [ ] Channel manifest auto-discovery: scan `channels/` on startup + FileSystemWatcher
- [ ] Validate manifest against JSON Schema on discovery
- [ ] Channel endpoints: existing CRUD endpoints already exist (verify all work)
- [ ] `POST /api/channel-endpoints/{endpointId}/test` — spin up briefly, test connection
- [ ] Route bindings: existing CRUD already exists (verify all work)
- [ ] Agent links: `GET/POST/DELETE /api/agent-links` — already exists (verify)

### Web UI: Channels → Endpoints (NEW)
- [ ] Endpoint list: ID, channel type icon + name, display name, enabled toggle, edit/delete
- [ ] Add/Edit Endpoint wizard:
  - [ ] Channel type picker (cards with icon + description)
  - [ ] Settings form auto-generated from `settingsSchema`
  - [ ] Secrets form auto-generated from `secretsSchema` (masked, replace semantics)
  - [ ] "Test Connection" button (calls test endpoint)
  - [ ] Save + redirect to bindings

### Web UI: Channels → Bindings (NEW)
- [ ] Bindings table: agent, channel, JID, priority, enabled toggle, edit/delete
- [ ] Add Binding form: agent dropdown, channel dropdown, JID input, priority slider
- [ ] Topology visualizer:
  - [ ] SVG force-directed graph (agents + channels as nodes, bindings as edges)
  - [ ] Click node → highlight connections
  - [ ] Click edge → show binding detail tooltip
  - [ ] Live update via SignalR `BindingChanged` event

### Tests
- [ ] Integration tests: create endpoint → create binding → message routes correctly
- [ ] Unit tests: schema-to-form generation for all JSON Schema field types
- [ ] Manual test: add a new channel type via manifest drop, configure in UI

---

## Phase 4 — Agent File Editor
*Edit agent workspace files from the browser.*

### API
- [ ] `GET /api/agents/{agentId}/files` — list files in agent workspace (recursive)
- [ ] `GET /api/agents/{agentId}/files/{path}` — read file content
- [ ] `PUT /api/agents/{agentId}/files/{path}` — write file content (creates version snapshot)
- [ ] `DELETE /api/agents/{agentId}/files/{path}` — delete file (not SOUL.md)
- [ ] `POST /api/agents/{agentId}/files/upload` — multipart file upload
- [ ] `GET /api/agents/{agentId}/files/{path}/history` — list version snapshots
- [ ] `GET /api/agents/{agentId}/files/{path}/history/{snapshotId}` — get snapshot content
- [ ] `POST /api/agents/{agentId}/files/{path}/restore/{snapshotId}` — restore snapshot
- [ ] All file operations: `Developer` role + scoped to agent, audit logged
- [ ] FileSystemWatcher: invalidate skill cache on skill file changes (hot-apply)

### Web UI: Agent → Files (NEW)
- [ ] Split pane: file tree (left) + editor (right)
- [ ] File tree:
  - [ ] Recursive folder/file listing
  - [ ] Icons: markdown (SOUL.md highlighted), json, ts, py, other
  - [ ] New file button (prompt for name)
  - [ ] Upload file button
  - [ ] Delete file button (confirmation, cannot delete SOUL.md)
  - [ ] Click to open in editor
- [ ] Monaco editor integration (JS interop):
  - [ ] Language detection from file extension
  - [ ] Syntax highlighting, line numbers, word wrap toggle
  - [ ] Unsaved changes indicator
  - [ ] Save button (Ctrl+S shortcut)
  - [ ] Discard button
  - [ ] Auto-save toggle (30s debounce)
- [ ] Version history drawer:
  - [ ] List of last 20 snapshots (timestamp, actor, size diff)
  - [ ] Click → diff view (before/after, side by side)
  - [ ] Restore button (confirmation modal)
- [ ] "Changes take effect on next turn" notice banner

### Tests
- [ ] Unit tests: file path validation (prevent path traversal: no `..`)
- [ ] Integration tests: write SOUL.md → next agent turn uses new content
- [ ] Integration tests: restore snapshot → content reverted
- [ ] Manual test: edit SOUL.md mid-conversation, see behavior change on next turn

---

## Phase 5 — Skill Catalog
*Shared skill library with publish, install, and management.*

### API
- [ ] `GET /api/skills/catalog` — list with search, tag filter, pagination
- [ ] `GET /api/skills/catalog/{skillId}` — detail + version history
- [ ] `POST /api/skills/catalog/publish` — publish from agent workspace
- [ ] `POST /api/skills/catalog/{skillId}/install` — install to agent
- [ ] `GET /api/agents/{agentId}/skills` — list (local + installed + built-in)
- [ ] `POST /api/agents/{agentId}/skills/{skillId}/enable`
- [ ] `POST /api/agents/{agentId}/skills/{skillId}/disable`
- [ ] `DELETE /api/agents/{agentId}/skills/{skillId}` — uninstall (installed only)
- [ ] Skill file watcher: on change, invalidate agent capability cache
- [ ] Skill gating evaluation service: check env, bins, permissions at query time
- [ ] Catalog integrity check: verify file hashes on startup

### Web UI: Skills Catalog (NEW)
- [ ] Search + tag filter + sort
- [ ] Skill card grid: name, description, tags, author, version, install count
- [ ] Install button → pick agent(s) → confirm
- [ ] Skill detail drawer: rendered SKILL.md, requirements, versions, installed agents
- [ ] Raw files view (read-only)

### Web UI: Agent → Skills (NEW)
- [ ] Three sections: Local, Installed (catalog), Built-in
- [ ] Enable/disable toggle per skill
- [ ] Gate status chip: Active / Requirements not met (tooltip) / Disabled
- [ ] "Edit" → opens file editor at skill path
- [ ] "Publish to catalog" for local skills → opens publish dialog
- [ ] "Uninstall" for installed skills (confirmation)
- [ ] "Add from catalog" → inline catalog browser side panel

### Tests
- [ ] Unit tests: skill gating logic (env var missing → excluded, env var present → included)
- [ ] Integration tests: publish skill → appears in catalog → install to another agent → active
- [ ] Integration tests: disable skill → not included in capability prompt
- [ ] Integration tests: edit skill file → capability prompt updated on next turn (no restart)

---

## Phase 6 — Task Creation UI & Enhanced Task Management
*Create and manage scheduled tasks from the web UI.*

### API
- [ ] `POST /api/tasks` — create task (once, interval, or cron)
- [ ] `GET /api/tasks/{taskId}/runs` — run history (last 50)
- [ ] Task run records written to DB on each execution

### Web UI: Tasks (Enhanced)
- [ ] "Create Task" button → wizard:
  - [ ] Target agent selector
  - [ ] Prompt textarea
  - [ ] Schedule type: once / interval / cron
  - [ ] Cron expression input with next-run preview
  - [ ] Context mode: isolated / group session
  - [ ] Optional target JID
  - [ ] Review + Create
- [ ] Run history per task: last 10 runs (time, duration, result)
- [ ] Error details on failed runs
- [ ] Bulk cancel (checkbox selection)

### Tests
- [ ] Integration tests: create cron task → fires on schedule → appears in run history
- [ ] Unit tests: cron expression validation and next-run calculation

---

## Phase 7 — Remote Agent Nodes
*Agents can run on separate machines and connect to the central control plane.*

### API
- [ ] `GET /api/nodes` — list remote nodes (Operator+)
- [ ] `GET /api/nodes/{nodeId}` — node detail
- [ ] `POST /api/nodes` — generate registration token, store pending node
- [ ] `DELETE /api/nodes/{nodeId}` — deregister node
- [ ] `POST /agent-api/nodes/register` — node self-registers with token
- [ ] `POST /agent-api/nodes/{nodeId}/heartbeat` — heartbeat + token refresh
- [ ] `POST /agent-api/nodes/{nodeId}/events` — node streams turn events back
- [ ] Liveness monitor: degrade at 60s, disconnect at 120s, alert via SignalR

### netbot-node (NEW Executable)
- [ ] New project: `src/netbot.Node` (or mode flag on netbot.App: `run --mode=node`)
- [ ] On first startup with no cert: auto-generate self-signed cert, persist to `node-data/certs/`
- [ ] Print cert fingerprint to console on startup — operator pastes into control plane registration
- [ ] Registration flow: call `/agent-api/nodes/register` with `certFingerprint`, persist `nodeToken`
- [ ] Control plane stores fingerprint; all future connections validated by fingerprint (not CA chain)
- [ ] HTTPS listener (Kestrel): `POST /turns`, `GET /health` — TLS always, no HTTP fallback
- [ ] Outbound calls to control plane: validate control plane cert (standard CA or self-signed fingerprint stored at registration)
- [ ] Heartbeat loop (every 30s) — refreshes `nodeToken` when within 1h of expiry
- [ ] Credential bundle decryption using node private key (bundles encrypted with node public key by control plane)
- [ ] Execute turn via bot container (same flow as local)
- [ ] Stream events back to control plane
- [ ] Graceful shutdown: deregister on SIGTERM, wait for in-flight turns to complete (timeout: 60s)
- [ ] Config via `node.json` or env vars
- [ ] `install-service` subcommand: installs systemd unit (Linux) or Windows service
- [ ] `netbot-node certs show` — prints current cert fingerprint for re-registration

### Agent Affinity
- [ ] `affinity` field added to agent config (local / node:{nodeId} / any)
- [ ] Orchestrator resolves affinity before each turn
- [ ] Route turn to remote node via HTTPS if affinity is remote
- [ ] UI: affinity picker on Agent Overview page

### Web UI: Remote Nodes (NEW)
- [ ] Node list: name, status, load, last heartbeat
- [ ] Status badge: Connected / Degraded / Disconnected
- [ ] Node detail: capabilities, running agents, recent events
- [ ] Add Node wizard: enter name + URL → generate token → show install command → wait for connect
- [ ] Remove node (confirmation: shows affected agents)
- [ ] Agent affinity picker on Agent detail page

### Tests
- [ ] Integration tests: node registers → appears in list → heartbeat keeps it connected
- [ ] Integration tests: agent with remote affinity → turn routed to node → result returned
- [ ] Integration tests: node goes offline → status degrades → agents fall back if affinity=any
- [ ] Manual test: run netbot-node on a separate Windows/Linux machine

---

## Phase 8 — Observability & Audit
*Metrics, audit log viewer, and system health dashboard.*

### API
- [ ] `GET /api/metrics/summary` — 24h turns, error rate, avg latency, by agent
- [ ] `GET /api/metrics/timeseries` — turns per hour (last 24h), per agent or total
- [ ] `GET /api/audit` — paginated audit log with filter (actor, resource, date range, action)
- [ ] `GET /api/audit/export` — CSV or JSON export (SuperAdmin only)
- [ ] Metrics written to new `turn_metrics` table on every turn completion

### Web UI: Dashboard (Final)
- [ ] Metrics row: 24h turns, avg latency, error rate, active sessions
- [ ] Sparkline charts: turns/hour, errors/hour
- [ ] Per-agent error rate table

### Web UI: Audit Log (NEW)
- [ ] Filter bar: date range, actor, resource type, action verb, free text
- [ ] Log table: timestamp, actor, action, resource
- [ ] Detail drawer: before/after diff (side by side, syntax highlighted)
- [ ] Export button (SuperAdmin only)
- [ ] Live new-event badge (SignalR)

### Tests
- [ ] Integration tests: every mutating API call creates an audit record
- [ ] Integration tests: audit filter by actor + date range returns correct subset
- [ ] Integration tests: export audit log to CSV

---

## Phase 9 — Installation & Deployment
*Docker Compose path, cross-platform scripts, and setup wizard.*

### Docker Compose
- [ ] `docker-compose.yml` with api, web, app services + netbot-data volume
- [ ] `.env.example` for compose (all required variables with descriptions)
- [ ] Multi-stage Dockerfile: SDK build → runtime-only image
- [ ] Health check in compose: depends_on with `healthz` endpoint
- [ ] `install.sh` — downloads compose file, copies .env.example, prints next steps

### Setup Wizard (Web UI: `/setup`)
- [ ] Step 1: Enter install token → create first SuperAdmin → show API key (once)
- [ ] Step 2: Configure credentials (Anthropic / Copilot / OpenAI) with live validation
- [ ] Step 3: Create first agent (name, runtime, model, starter SOUL.md)
- [ ] Step 4: Connect first channel (type picker → settings form → test)
- [ ] Step 5: Done screen with links and quick start tips
- [ ] Wizard only accessible if `NeedsBootstrap = true`

### Doctor (Enhanced)
- [ ] `netbot doctor` checks all items listed in `INSTALLATION.md`
- [ ] Web UI: System Health page running same checks
- [ ] `netbot doctor --export` generates redacted diagnostic bundle

### Bash Scripts (Primary Cross-Platform)
- [ ] `scripts/restart-local-plane.sh` — full Bash equivalent of `restart-local-plane.ps1`
  - [ ] Env file loading (`export $(grep -v '^#' .env.local | xargs)` pattern)
  - [ ] Template string resolution (`${VAR:default}`)
  - [ ] Process kill by pattern (using `pgrep`/`pkill`)
  - [ ] Docker container stop/remove
  - [ ] `dotnet publish` + background process start with log redirection
  - [ ] HTTP health wait (using `curl` with retry loop)
  - [ ] Channel status file wait
  - [ ] Agent register + runtime config via `dotnet run`
  - [ ] API calls via `curl` + `jq` for JSON
- [ ] `scripts/stop-local-plane.sh` — stop all netbot processes and containers
- [ ] `scripts/rebuild-bot-image.sh` — rebuild the bot container image
- [ ] `scripts/rebuild-channel-image.sh {channelId}` — rebuild a specific channel image
- [ ] All scripts: shebang `#!/usr/bin/env bash`, `set -euo pipefail`
- [ ] All scripts: Git Bash compatible (avoid `readlink -f`, use `$( cd ... && pwd )` for paths)
- [ ] Windows note added to `docs/local-development.md`: "Install Git for Windows to use .sh scripts"
- [ ] Existing `.ps1` scripts kept — they call through to the same dotnet commands and remain valid
- [ ] `scripts/README.md` — which script to use when, Git Bash setup note for Windows

### Tests
- [ ] Manual test: fresh Docker Compose startup → setup wizard → first agent chatting
- [ ] Manual test: upgrade from previous version → migrations run → data intact
- [ ] Manual test: `netbot doctor` on a healthy + degraded installation

---

## Phase 10 — Polish & Hardening
*Performance, security, and UX improvements.*

### Security
- [ ] File path traversal protection on all file API endpoints
- [ ] Secret values never returned in any API response
- [ ] Rate limiting on auth endpoints (prevent brute force on API keys)
- [ ] Content Security Policy headers on Web UI
- [ ] Audit log retention enforcement (purge old records per `NETBOT_AUDIT_RETENTION_DAYS`)
- [ ] Node credential bundles: encrypt with node public key, short TTL

### Performance
- [ ] Paginate all list endpoints (agents, sessions, audit log, skill catalog)
- [ ] Agent skill cache: rebuild only when skill files change (not every request)
- [ ] SignalR group membership: only push events to clients that have the relevant page open

### UX
- [ ] Toast notification system (success, warn, error)
- [ ] Keyboard shortcuts: Ctrl+S in file editor, Escape closes modals
- [ ] Empty states: helpful messages + action buttons when lists are empty
- [ ] Loading skeletons on all data-fetching components
- [ ] Responsive breakpoints: tablet (collapsible sidebar), mobile (bottom nav, no editors)
- [ ] Dark mode toggle (persisted in localStorage)

### Documentation
- [ ] Update `docs/local-development.md` for enterprise setup
- [ ] Write `docs/enterprise/UPGRADE-GUIDE.md` for migration from current to enterprise
- [ ] Write `docs/enterprise/API-REFERENCE.md` (all new endpoints)
- [ ] Inline help tooltips on complex UI controls

---

## Decisions Log

All open questions resolved. Recorded here for reference.

| # | Decision | Notes |
|---|---|---|
| 1 | **Custom roles from Phase 1** | Roles + permissions fully DB-driven. Default roles (SuperAdmin/Operator/Developer/Viewer/AgentKey) are seed data. Flat `(resource, action)` permission model. No hardcoded enums in middleware. |
| 2 | **TLS always for node transport** | Certificate fingerprint pinning (no CA needed). `netbot certs generate` utility for self-signed. Dev certs via `dotnet dev-certs` for local Web UI. Doctor warns if Web UI bound to `0.0.0.0` without TLS. |
| 3 | **ASP.NET Core Data Protection API** | Secrets encrypted via `IDataProtector`. Keys stored in `data/keys/`. Abstracted behind `ISecretStore` so external KMS (Option D) can be plugged in later without touching other code. |
| 4 | **Auto-build on drop + Rebuild button** | App process builds images (Docker socket stays on App, not API). FileSystemWatcher triggers auto-build on new channel folder. "Rebuild" button signals API → App → Docker. Build logs streamed via SignalR. |
| 5 | **Bash primary scripts** | `scripts/*.sh` are the primary cross-platform scripts. Git Bash makes them work on Windows dev machines. Existing `.ps1` scripts kept as Windows convenience layer. Docker Compose path needs no scripts. |
| 6 | **Federation stub in Phase 0 + OIDC SSO in Phase 1** | `GET /api/federation/manifest` stub added in Phase 0. SSO via `IIdentityProvider` abstraction in Phase 1 alongside RBAC. OIDC/OAuth2 first provider. SAML and LDAP as later providers. |
| 7 | **Semver (`MAJOR.MINOR.PATCH`)** | Starting at `1.0.0` on first enterprise release. MAJOR = breaking API/schema changes. MINOR = each phase shipped. PATCH = hotfixes. Pre-enterprise work is `0.x.x`. Docker image tags, `/api/version` endpoint, and `X-Netbot-Version` header all use the same semver string. Remote nodes warn on MINOR version mismatch with control plane. |

## Remaining Open Questions

None. All decisions locked. ✓

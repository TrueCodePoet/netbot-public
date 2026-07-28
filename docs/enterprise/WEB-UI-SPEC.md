# Netbot Enterprise — Web UI Specification

## Tech Stack

- **Framework**: ASP.NET Blazor Server (extend existing)
- **Real-time**: SignalR hub (replace polling)
- **Code editor**: Monaco Editor via JS interop
- **Charts**: Lightweight charting via JS interop (e.g., Chart.js)
- **Topology graph**: Simple SVG-based force graph (custom Blazor component)
- **Design system**: Extend existing custom CSS (surface-card, metric-card, stack-list, etc.)

---

## Navigation Structure

```
Sidebar
├── Dashboard
├── Agents
│   ├── [Agent Name]
│   │   ├── Overview
│   │   ├── Files
│   │   ├── Skills
│   │   └── Sessions
├── Channels
│   ├── Status
│   ├── Endpoints
│   └── Bindings
├── Skills (Catalog)
├── Tasks
├── Remote Nodes
├── Logs
├── Audit
└── Settings
    ├── General
    ├── Users & Roles
    └── Tokens
```

---

## Pages

---

### Dashboard (Enhanced)

**Already exists — extend with:**

- Real-time status via SignalR (no more polling)
- Agent health grid: name, status badge, last turn time, error count (24h)
- Channel health grid: name, state, last message, restart count
- Metrics row: total turns (24h), average latency, error rate, active sessions
- Mini charts: turns per hour (sparkline), errors per hour (sparkline)
- Attention items: channels in failed state, nodes disconnected, credentials expiring

**SignalR events consumed:**
- `AgentStatusChanged`
- `ChannelStatusChanged`
- `NodeStatusChanged`
- `MetricsUpdated` (every 30s)

---

### Agents List

**Already exists — extend with:**

- Runtime badge: engine icon + model name
- Status badge: running / stopped / unknown
- Affinity badge: local / node-name / any
- Start / Stop / Restart buttons (with confirmation modal)
- "Add Agent" button → wizard

**Add Agent Wizard:**
1. Name + folder name (auto-suggested, validated unique)
2. Runtime: pick engine (Claude / Copilot / OpenAI) + model
3. Persona: textarea with starter template for SOUL.md
4. Affinity: local / specific node / any
5. Review + Create

---

### Agent Detail: Overview

**Already exists — extend with:**

- Status + uptime indicator (SignalR live)
- Last turn: time, duration, result (success/error)
- Recent errors: last 5 with timestamp and message
- Restart button (with confirmation)
- Edit runtime config inline: engine, model, thinking, bot image
- Agent links: which agents can this agent talk to (link to edit)
- Allowlist: JID allowlist management inline

---

### Agent Detail: Files (NEW)

**Purpose:** Browse and edit the agent's workspace files.

**Layout:** Split pane — file tree on left, editor on right.

**File tree:**
- Shows `groups/{agentFolder}/` contents
- Supported files highlighted: SOUL.md, SKILLS.md, memory files
- New file button (with name prompt)
- Delete file button (with confirmation, cannot delete SOUL.md)
- Upload file button

**Editor (Monaco):**
- Markdown mode for .md files
- JSON mode for .json files
- Plain text for others
- Syntax highlighting, line numbers, word wrap toggle
- "Unsaved changes" indicator in tab title
- Save button → writes to disk
- Discard button → reverts to last saved
- Auto-save toggle (30s debounce)

**Version history drawer:**
- Lists last 20 snapshots (timestamp, actor, size diff)
- Click snapshot → shows diff view (before/after)
- "Restore" button → replaces current content with snapshot
- Confirmation modal: "This will overwrite the current file. Active conversations will use the restored version on their next turn."

**Hot-apply notice:**
A persistent banner: "File changes take effect on the next agent turn. No restart required."

---

### Agent Detail: Skills

**Purpose:** Manage which skills are active for this agent.

**Sections:**
1. **Local skills** — files in `groups/{folder}/skills/`, authored by or specific to this agent
2. **Installed from catalog** — skills installed from the shared catalog
3. **Built-in** — platform-bundled skills

**Per skill:**
- Name, description, version
- Enable/disable toggle
- Gate status: green (active), amber (requirements not met + tooltip showing what's missing), red (disabled by operator)
- "Edit" → opens file editor
- "Publish to catalog" (Local skills only) → opens publish dialog
- "Uninstall" (Installed skills only) → removes from agent folder

**Publish to Catalog Dialog:**
- Pre-fills name, version (auto-incremented), description from SKILL.md
- Tags input (multi-select + free type)
- Version notes textarea
- Confirm → publishes, shows success with link to catalog entry

**Add from Catalog button** → opens catalog browser in a side panel, install directly from there.

---

### Agent Detail: Sessions

**Already exists — extend with:**

- Full conversation viewer: click a session → shows full turn-by-turn history
- Per-turn detail: prompt sent, response text, tools called, duration, token usage
- Search within session (text filter)
- Export session as JSON or markdown
- Reset session button (with confirmation)

---

### Channels: Status

**Already exists — extend with:**

- SignalR live status (no polling)
- "Restart" button per channel (replaces container, preserves config)
- "View Logs" button → opens Logs page filtered to this channel
- Last heartbeat age indicator (green < 30s, amber 30–60s, red > 60s)

---

### Channels: Endpoints (NEW)

**Purpose:** Manage channel endpoint configurations (credentials, settings).

**List view:**
- Endpoint ID, channel type icon + name, display name, account ID, enabled/disabled toggle
- Last tested indicator
- Edit button, Delete button (with confirmation)
- "Add Endpoint" button → wizard

**Add/Edit Endpoint:**
- Pick channel type (dropdown populated from registered manifests)
- Display name and account ID fields
- Settings form: auto-generated from `settingsSchema` in channel manifest
- Secrets form: auto-generated from `secretsSchema`, masked inputs, "replace" semantics
- "Test Connection" button → spins up channel briefly, reports pass/fail
- Save

**Secret handling:**
- If a secret already exists: field shows `••••••••` and placeholder "Leave blank to keep existing"
- If operator types a new value: it replaces the existing one on save
- Secrets are never returned to the browser — only existence is indicated

---

### Channels: Bindings (NEW)

**Purpose:** Manage route bindings — which agent handles messages from which channel source.

**Split layout:**
- Left: bindings table
- Right: topology visualizer

**Bindings table:**
- Binding ID, agent name, channel name, chat JID, priority, enabled toggle
- Edit button, Delete button

**Add Binding:**
- Pick agent (dropdown)
- Pick channel (dropdown)
- Enter chat JID (or "any" for sources like webhook)
- Set priority (default 10)
- Enable/disable

**Topology Visualizer:**
- SVG-based force graph
- Nodes: agents (person icon), channels (plug icon)
- Edges: bindings (labeled with priority)
- Click a node → highlights its connections
- Click an edge → shows binding details in a tooltip
- Auto-updates via SignalR when bindings change

---

### Skills: Catalog (NEW)

**Purpose:** Browse the shared skill catalog, install to agents, publish from agents.

**Layout:** Search + filter bar, skill card grid.

**Filter bar:**
- Search by name/description
- Filter by tag (multi-select)
- Sort: newest, most installed, alphabetical

**Skill card:**
- Name, description, tags (chips), author agent, version, install count
- "Install" button → pick target agent(s) → confirm
- Click card → skill detail drawer

**Skill Detail Drawer:**
- Full SKILL.md rendered as markdown
- Requirements: env vars (names only, not values), binaries, skill dependencies
- Version history: list of published versions with dates and notes
- Installed by: list of agents with install dates
- Raw files view: read-only file tree
- Install button

---

### Tasks (Enhanced)

**Already exists — extend with:**

- "Create Task" button → wizard (currently CLI-only)
- Task run history: last 10 runs per task (time, duration, result)
- Error details on failed runs

**Create Task Wizard:**
1. Target agent (dropdown)
2. Prompt text (textarea)
3. Schedule type:
   - Once: pick datetime
   - Interval: enter duration (e.g., "30m", "2h")
   - Cron: cron expression input with next-run preview
4. Context mode: isolated (fresh session) or group (add to agent's session)
5. Optional: different target JID
6. Review + Create

---

### Remote Nodes (NEW)

See `REMOTE-AGENTS.md` for full specification. Summary:

- Node list: name, status, load, last heartbeat
- Node detail: capabilities, running agents, recent events
- Add Node wizard: generates one-time token, shows install command, waits for connection
- Remove node: with confirmation (shows affected agents)

---

### Logs (NEW)

**Purpose:** Live log tailing per process.

**Layout:** Process selector on left, log stream on right.

**Process list:**
- netbot.Api
- netbot.Web
- netbot.App
- Each active channel container
- Each remote node (streams via control plane relay)

**Log stream:**
- Color-coded by level: Info (white), Warn (yellow), Error (red)
- Timestamp + level + message
- Filter bar: level filter, text search
- "Pause" button (freeze stream for review)
- "Clear" button
- "Export" button (download last N lines as .txt)
- Scroll-to-bottom auto-scroll toggle

**Implementation:**
- LogStream controller endpoint: `GET /api/logs/{processId}/stream` → Server-Sent Events
- Blazor component consumes SSE via JS interop
- Logs buffered in-memory (last 5000 lines per process)

---

### Audit Log (NEW)

**Purpose:** View a complete, searchable history of all configuration changes and operations.

**Filter bar:**
- Date range picker
- Actor filter (user dropdown)
- Resource type filter (agents, channels, skills, rbac, ...)
- Action verb filter (create, update, delete, restart, ...)
- Free text search

**Log table:**
- Timestamp, actor name, action, resource type, resource ID
- Click row → detail drawer

**Detail Drawer:**
- Full before/after JSON diff (syntax-highlighted, side by side)
- Actor, IP address, timestamp
- Link to the affected resource (if still exists)

**Export:**
- Export filtered results as CSV or JSON
- SuperAdmin only

---

### Settings: Users & Roles (NEW)

**Purpose:** Manage users and RBAC.

**Users list:**
- Name, email, role, last seen, active/inactive toggle
- "Invite User" → enter name, email, role → generates API key → shows key once
- Click user → edit role, view API key status, deactivate, rotate key

**Roles view (read-only for built-in roles):**
- SuperAdmin, Operator, Developer, Viewer, AgentKey
- Permission matrix displayed per role
- Future: custom roles (Phase 2)

**Per-user scope (Developer / Viewer):**
- "Scoped Agents" multi-select → limits which agents the user can see/edit

---

## SignalR Hub Design

Hub endpoint: `/hubs/management`

### Server → Client Events

| Event | Payload | Consumers |
|---|---|---|
| `AgentStatusChanged` | `{ agentId, status, lastError }` | Dashboard, Agent list, Agent detail |
| `ChannelStatusChanged` | `{ channelId, endpointId, state, lastError }` | Dashboard, Channels status |
| `NodeStatusChanged` | `{ nodeId, status, activeTurns }` | Dashboard, Remote Nodes |
| `TaskCompleted` | `{ taskId, success, durationMs }` | Tasks list |
| `AuditEventCreated` | `{ action, resourceType, actorName }` | Audit log (live row) |
| `MetricsSnapshot` | `{ turnsPerHour, errorRate, avgLatencyMs }` | Dashboard metrics |
| `LogLine` | `{ processId, level, message, timestamp }` | Logs page |
| `BindingChanged` | `{ bindingId, operation }` | Topology visualizer |
| `SkillCatalogUpdated` | `{ skillId, operation }` | Skills catalog |

### Client → Server Messages

| Message | Description |
|---|---|
| `SubscribeToLogs(processId)` | Start streaming logs for a process |
| `UnsubscribeFromLogs(processId)` | Stop streaming logs |
| `PingAlive` | Keep connection alive on idle pages |

---

## Process Lifecycle API (New Endpoints)

These endpoints are needed to power the start/stop/restart buttons:

```
POST /api/agents/{agentId}/start
POST /api/agents/{agentId}/stop
POST /api/agents/{agentId}/restart

POST /api/channels/{instanceKey}/start
POST /api/channels/{instanceKey}/stop
POST /api/channels/{instanceKey}/restart

GET  /api/processes/status        → All process statuses
GET  /api/logs/{processId}/stream → SSE log stream
```

All lifecycle endpoints:
- Require `Operator` role minimum
- Audit logged with action `agent.restart` / `channel.restart`
- Return immediately with `202 Accepted` + a `processEventId`
- Completion reported via SignalR `AgentStatusChanged` / `ChannelStatusChanged`

---

## Responsive Design

Target breakpoints:
- **Desktop (>1200px)**: Full sidebar + multi-column layouts
- **Tablet (768–1200px)**: Collapsible sidebar, single-column detail panes
- **Mobile (<768px)**: Bottom nav, simplified views (status only, no editors)

File editor and topology graph are desktop-only features (gracefully hidden on mobile with a notice).

# Netbot Enterprise — Remote Agent Architecture

## Overview

A remote agent node is a lightweight runner that lives on a separate machine and connects back to the central control plane. From the management UI's perspective, remote agents look and behave identically to local agents — they appear in the same roster, support the same start/stop/restart operations, and their sessions, logs, and metrics flow through the same interfaces.

This document covers Phase B (remote agents registering with a central plane). Phase C (multi-plane federation) hooks are noted where the current design leaves room for them.

---

## Concepts

### Control Plane
The central netbot installation. Hosts `netbot.Api`, `netbot.Web`, `netbot.App`, and the SQLite store. All routing decisions, session state, and configuration live here.

### Remote Agent Node
A separate machine running a stripped-down netbot agent runner. It has no web UI, no API — only a lightweight node process that:
- Registers with the control plane on startup
- Executes agent turns in local bot containers
- Streams events back to the control plane
- Reports health via heartbeat

### Agent Affinity
Each registered agent has an `affinity` setting:
- `local` — always runs on the control plane host (default)
- `node:{nodeId}` — always runs on a specific remote node
- `any` — control plane selects the least-loaded available node (future: scheduling)

---

## Registration Flow

```
┌─────────────────────────────────────────────────────────────┐
│ SuperAdmin / Operator                                        │
│  1. Opens Web UI → Remote Nodes → Add Node                  │
│  2. Fills in: display name, base URL, optional description  │
│  3. Platform generates a one-time registrationToken         │
│  4. Operator copies token to target machine                 │
└──────────────────────────┬──────────────────────────────────┘
                           │
                           ▼
┌─────────────────────────────────────────────────────────────┐
│ Target Machine                                               │
│  netbot-node --control-plane https://control.example.com \  │
│              --token <registrationToken>                    │
└──────────────────────────┬──────────────────────────────────┘
                           │ POST /agent-api/nodes/register
                           ▼
┌─────────────────────────────────────────────────────────────┐
│ Control Plane                                                │
│  - Validates registrationToken (single-use, 24h TTL)        │
│  - Stores node record (nodeId, baseUrl, capabilities)       │
│  - Returns nodeToken (JWT, 24h, auto-refreshed via hb)      │
└─────────────────────────────────────────────────────────────┘
```

### Registration Request
```json
POST /agent-api/nodes/register
{
  "nodeId": "node_abc123",
  "displayName": "GPU Server B",
  "baseUrl": "https://node-b.internal:8443",
  "registrationToken": "reg_...",
  "capabilities": {
    "engines": ["claude-cli", "copilot-sdk"],
    "maxConcurrentTurns": 4,
    "botImages": ["netbot-bot:local"],
    "platform": "linux/amd64",
    "resources": {
      "cpuCores": 8,
      "memoryGb": 16,
      "gpuPresent": false
    }
  }
}
```

### Registration Response
```json
{
  "nodeToken": "eyJ...",
  "nodeTokenExpiresAt": 1710136800,
  "controlPlaneVersion": "2025.03.17"
}
```

---

## Heartbeat

Every 30 seconds, the node posts a heartbeat:

```json
POST /agent-api/nodes/{nodeId}/heartbeat
Authorization: Bearer {nodeToken}
{
  "status": "connected",
  "runningAgents": ["JarvisAgent"],
  "activeTurnCount": 1,
  "resourceUsage": {
    "cpuPercent": 12.4,
    "memoryUsedGb": 4.2
  },
  "nodeTokenExpiresAt": 1710136800
}
```

Response includes a fresh `nodeToken` if the current one is within 1 hour of expiry.

**Liveness rules:**
- No heartbeat for 60s → node status: `degraded` (UI shows warning)
- No heartbeat for 120s → node status: `disconnected` (agents on node marked unavailable)
- Node reconnects → status returns to `connected`, agents resume

---

## Turn Execution Flow

```
Inbound message → Orchestrator (control plane)
       │
       ▼
Resolve agent affinity
  - local: run locally as today
  - node:{nodeId}: proxy to remote node
       │
       ▼
POST {node.baseUrl}/turns
Authorization: Bearer {nodeToken}
{
  "turnId": "turn_xyz",
  "agentId": "JarvisAgent",
  "agentFolder": "JarvisAgent",
  "request": { ...AgentRunRequest... },
  "credentials": { ...encrypted credential bundle... },
  "callbackUrl": "https://control.example.com/agent-api/nodes/{nodeId}/events"
}
       │
       ▼
Node executes turn in local bot container
       │
       ├── Streams events to callbackUrl:
       │   POST {callbackUrl}
       │   { "turnId": "turn_xyz", "event": { ...AgentRunEvent... } }
       │
       └── Final result:
           POST {callbackUrl}
           { "turnId": "turn_xyz", "result": { ...AgentRunResult... } }
```

### Credential Security
- The control plane never sends raw credential values to nodes
- Credentials are encrypted with the node's public key (registered during setup)
- Node decrypts credentials in-process; they are never written to disk
- Credential bundles have a TTL matching the turn timeout (default 5 minutes)

---

## Node Process (netbot-node)

A new lightweight executable: `netbot-node` (or `netbot run --mode=node`).

### Responsibilities
- Register with control plane on startup (or re-register if nodeToken expired)
- Maintain heartbeat loop
- Accept turn requests over HTTPS
- Spawn bot containers for turns (identical to how netbot.App does it today)
- Stream events back to control plane
- Report its own health and resource usage

### Does NOT need
- netbot.Api
- netbot.Web
- SQLite store (all state lives on control plane)
- Channel containers (channels always run on control plane)

### Configuration (node.json or env vars)
```json
{
  "controlPlaneUrl": "https://control.example.com",
  "nodeId": "node_abc123",
  "nodeToken": "eyJ...",           // persisted after registration
  "listenPort": 8443,
  "tlsCertPath": "/certs/node.pem",
  "tlsKeyPath": "/certs/node-key.pem",
  "botImage": "netbot-bot:local",
  "maxConcurrentTurns": 4,
  "dataDir": "/var/netbot-node"
}
```

---

## Web UI: Remote Nodes Page

### Node List View
- Node name, status badge (connected / degraded / disconnected)
- Base URL, platform, registered date
- Current load: active turns / max turns
- Resource bars: CPU%, memory%
- Last heartbeat timestamp
- Actions: view detail, remove node

### Node Detail View
- All above + full capabilities JSON
- Running agents (with link to each agent's page)
- Recent events log (last 50 turn starts/completions/errors)
- Token management: view expiry, force re-registration

### Add Node Wizard
1. Enter display name and base URL
2. (Optional) set max concurrent turns
3. Platform generates one-time registration token
4. Shows copy-ready command: `netbot-node --control-plane ... --token ...`
5. Waits for node to connect (live status indicator)
6. Success: node appears in list

---

## Agent Affinity Configuration (Web UI)

On the Agent detail page, under Runtime settings:

```
Execution Location
  ○ Local (this machine)
  ○ Remote Node: [dropdown: GPU Server B, Server C, ...]
  ○ Any available node (auto-assign)
```

Changing affinity takes effect on the next turn — in-flight turns complete on their current node.

---

## Phase C Hooks (Federation — Future)

The current design intentionally leaves these extension points:

1. **`/api/federation/manifest`** endpoint stub — returns a description of this plane's agents and capabilities. Not implemented in Phase B, but reserved as a path.

2. **`remote_agent_nodes` table** `capabilities_json` field — designed to accommodate a `federatedFrom` property so nodes from another plane can be identified distinctly.

3. **Agent JID namespace** — agent JIDs already use `{name}@{namespace}` format. Cross-plane routing can be expressed as `{name}@{planeId}.federation` without changing the routing model.

4. **Shared skill catalog** — the catalog API is designed to accept `sourceNodeId` on skill entries, making cross-plane skill sharing a query rather than a schema change.

These hooks cost nothing now and prevent a painful migration later.

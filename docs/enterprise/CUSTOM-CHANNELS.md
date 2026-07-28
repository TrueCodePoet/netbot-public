# Netbot Enterprise — Custom Channel System

## Overview

Channels are the bridges between the outside world and netbot agents. The custom channel system allows anyone to add a new channel type by dropping a folder into the `channels/` directory. No changes to the core platform are required. The platform discovers the channel, reads its manifest, and the web UI immediately offers it as an option when configuring channel endpoints.

---

## Channel Plugin Structure

```
channels/
  discord-ts/
    channel.json          ← manifest (required)
    Dockerfile            ← container definition (required if containerized)
    src/
      index.ts            ← channel implementation
      ...
    package.json

  my-custom-channel/
    channel.json
    Dockerfile
    src/
      ...
```

### channel.json Manifest

```json
{
  "id": "my-custom-channel",
  "displayName": "My Custom Channel",
  "description": "Connects netbot agents to My Custom Platform",
  "version": "1.0.0",
  "image": "netbot-channel-my-custom:latest",
  "capabilities": {
    "supportsMedia": false,
    "supportsTypingIndicators": false,
    "supportsThreads": false,
    "supportsMultiAccount": false,
    "requiresQrAuth": false
  },
  "settingsSchema": {
    "type": "object",
    "properties": {
      "WEBHOOK_PORT": {
        "type": "string",
        "title": "Webhook Port",
        "description": "Port to listen on for inbound webhooks",
        "default": "3979"
      },
      "PLATFORM_API_URL": {
        "type": "string",
        "title": "Platform API URL",
        "description": "Base URL of the custom platform API"
      }
    },
    "required": ["PLATFORM_API_URL"]
  },
  "secretsSchema": {
    "type": "object",
    "properties": {
      "BOT_TOKEN": {
        "type": "string",
        "title": "Bot Token",
        "description": "Authentication token for the bot account",
        "sensitive": true
      }
    },
    "required": ["BOT_TOKEN"]
  },
  "ipcProtocol": "netbot-channel-v1",
  "docs": "https://example.com/my-custom-channel/setup"
}
```

### Field Reference

| Field | Required | Description |
|---|---|---|
| `id` | Yes | Unique slug, must match folder name |
| `displayName` | Yes | Human-readable name shown in UI |
| `description` | Yes | Short description for channel picker |
| `version` | Yes | Semver |
| `image` | Yes | Docker image name (built locally or pulled) |
| `capabilities` | No | Feature flags the UI uses to show/hide options |
| `settingsSchema` | No | JSON Schema for non-secret settings |
| `secretsSchema` | No | JSON Schema for secrets (values never logged) |
| `ipcProtocol` | Yes | IPC protocol version (`netbot-channel-v1`) |
| `buildImage` | No | If `true`, the platform builds the image on startup |
| `docs` | No | Link to setup documentation shown in UI |

---

## IPC Protocol (netbot-channel-v1)

All channels communicate with the platform orchestrator via a filesystem-based IPC protocol. This is language-agnostic — any language that can read/write JSON files can implement a channel.

### Directory Layout (per endpoint instance)

```
data/ipc/channels/{channelId}--{endpointId}/
  inbound/          ← platform writes here; channel reads
    {messageId}.json
  outbound/         ← channel writes here; platform reads
    {messageId}.json
  status/
    current.json    ← channel writes its own status here
    delivered-outbound.json   ← platform writes delivery receipts
```

### Status File (channel → platform)

```json
{
  "state": "connected",    // connected | connecting | failed | stopped
  "lastError": null,
  "restartCount": 2,
  "lastMessageAt": 1710050000,
  "lastHeartbeatAt": 1710050030
}
```

Channel must update `status/current.json` at least every 30 seconds.

### Inbound Message (platform → channel)

```json
{
  "messageId": "msg_abc123",
  "chatJid": "my-group@my-custom-channel",
  "text": "Hello, please summarize this document.",
  "attachments": [],
  "replyToMessageId": null,
  "senderName": "Alice",
  "senderId": "user_alice",
  "issuedAt": 1710050000
}
```

### Outbound Message (channel → platform)

```json
{
  "messageId": "out_xyz789",
  "chatJid": "my-group@my-custom-channel",
  "senderName": "My Platform User",
  "senderId": "user_bob",
  "text": "What can you do?",
  "attachments": [],
  "issuedAt": 1710050100
}
```

---

## Channel Lifecycle

### Discovery (on startup or file drop)

1. Platform scans `channels/` directory for `channel.json` files
2. Manifest validated against schema
3. Channel registered/updated in control plane API
4. If `buildImage: true` in manifest or stack config, image is built
5. Channel type is now available for endpoint configuration

### Endpoint Creation (UI flow)

1. Operator opens Web UI → Channels → Add Endpoint
2. Picks channel type from dropdown (populated from registered manifests)
3. Platform generates a settings form from `settingsSchema` and `secretsSchema`
4. Required fields enforced by form validation
5. Operator fills in settings and secrets, clicks Save
6. Platform stores endpoint config (settings in DB, secrets encrypted in secret store)
7. Operator creates a route binding (agent ↔ this endpoint ↔ chatJid)

### Runtime Start

1. Orchestrator starts channel container (Docker or Podman)
2. Container environment: settings as env vars, secrets as env vars (never written to disk)
3. Container mounts: `data/ipc/channels/{instanceKey}/` as read/write
4. Platform monitors `status/current.json` for liveness
5. Outbound message poller picks up files from `outbound/` and routes to agents

### Restart (on demand or on crash)

1. Operator clicks "Restart" in Web UI, or container exits unexpectedly
2. Platform waits 2 seconds (brief backoff)
3. Container removed and re-created with same config
4. Status file cleared
5. Platform waits for `state: connected` before declaring healthy
6. Restart count incremented in status; shown in UI

---

## Implementing a Custom Channel

### Minimum viable channel (Node.js / TypeScript)

```typescript
// src/index.ts
import fs from 'fs';
import path from 'path';

const ipcRoot = process.env.NETBOT_IPC_ROOT!;
const statusPath = path.join(ipcRoot, 'status', 'current.json');
const outboundDir = path.join(ipcRoot, 'outbound');
const inboundDir = path.join(ipcRoot, 'inbound');

// Write status
function writeStatus(state: string, error?: string) {
  fs.mkdirSync(path.dirname(statusPath), { recursive: true });
  fs.writeFileSync(statusPath, JSON.stringify({
    state,
    lastError: error ?? null,
    lastHeartbeatAt: Math.floor(Date.now() / 1000)
  }));
}

// Watch for inbound messages (platform → channel → external platform)
fs.watch(inboundDir, (event, filename) => {
  if (!filename?.endsWith('.json')) return;
  const filePath = path.join(inboundDir, filename);
  const message = JSON.parse(fs.readFileSync(filePath, 'utf-8'));

  // Send message to your external platform
  sendToPlatform(message.text, message.chatJid);

  // Remove processed file
  fs.unlinkSync(filePath);
});

// Write outbound messages (external platform → channel → netbot)
function onIncomingFromPlatform(senderId: string, text: string, chatJid: string) {
  const messageId = `out_${Date.now()}`;
  const message = {
    messageId,
    chatJid,
    senderId,
    senderName: senderId,
    text,
    issuedAt: Math.floor(Date.now() / 1000)
  };
  fs.mkdirSync(outboundDir, { recursive: true });
  fs.writeFileSync(path.join(outboundDir, `${messageId}.json`), JSON.stringify(message));
}

// Heartbeat
setInterval(() => writeStatus('connected'), 20000);

// Start
writeStatus('connecting');
// ... connect to your external platform ...
writeStatus('connected');
```

### Environment Variables Available to Channel Container

| Variable | Description |
|---|---|
| `NETBOT_IPC_ROOT` | Absolute path to the IPC directory for this endpoint |
| `NETBOT_CHANNEL_ID` | The channel type ID (e.g., `my-custom-channel`) |
| `NETBOT_ENDPOINT_ID` | The specific endpoint ID |
| `NETBOT_CONTROL_API_BASE_URL` | Control plane API URL (for channels that need to call the API) |
| + all `settingsSchema` keys | From endpoint configuration |
| + all `secretsSchema` keys | From endpoint secrets (sensitive, never logged) |

---

## Channel Configuration Form Generation

The Web UI automatically generates a configuration form from `settingsSchema` and `secretsSchema` using a schema-to-form renderer:

| JSON Schema type | UI Component |
|---|---|
| `string` | Text input |
| `string` + `enum` | Select dropdown |
| `string` + `sensitive: true` | Password input (masked, write-only) |
| `integer` / `number` | Number input with min/max |
| `boolean` | Toggle switch |
| `string` + `format: uri` | URL input with validation |
| `string` + `format: textarea` | Multi-line textarea |

Secrets (`secretsSchema` fields) are:
- Displayed as password inputs
- Shown as `••••••••` if already set (never sent back to the browser)
- Only replaced if the operator types a new value (empty = keep existing)

---

## Built-in Channels

These channels ship with the platform and do not need to be dropped in:

| Channel ID | Description | Status |
|---|---|---|
| `discord-ts` | Discord bot via discord.js | Stable |
| `webhook-ts` | HTTP webhook receiver | Stable |
| `slack-ts` | Slack bot via Bolt | Planned |
| `teams-ts` | Microsoft Teams via Bot Framework | Planned |
| `telegram-ts` | Telegram via grammY | Planned |

---

## Channel Validation (Doctor)

The `doctor` command and a dedicated Web UI panel validate channel health:

- Manifest present and schema-valid
- Docker image exists (or can be built)
- Required env vars are set in endpoint config
- IPC directories are writable
- Channel container is running and reporting `connected`
- Last heartbeat within 60 seconds

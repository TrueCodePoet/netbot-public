# Channel Skill Architecture

Last Updated: 2026-03-13

## Overview

Channels in netbot are skills, not built-in code. Each channel (WhatsApp, Telegram, Discord, Signal, etc.) is described by a manifest file and packaged as a container image. When a channel skill is enabled, netbot starts the channel container as a long-running sidecar service alongside the main run loop. The container communicates with netbot's orchestrator through the existing `data/ipc/` file bus using a normalized JSON protocol.

This design means:

- Adding a new channel = ship a `channel.json` manifest + a container image. No netbot core changes for basic integration.
- Multiple channels can connect to the same bot simultaneously. Each writes to its own IPC namespace; the orchestrator reads from all of them.
- Multiple instances of the same channel type are supported. You can run two WhatsApp numbers or three Telegram bots against the same agent by declaring named instances.
- Channel implementations can be written in any language.
- Secrets live only inside the channel container environment. They are never written to disk by the manifest system.
- The channel container is isolated from the agent runtime container. They share no filesystem namespace except the explicitly mounted IPC bus and approved mounts.

## Status

The current codebase now implements a mixed Version 1 and Version 2 channel stack:

- Version 1 compatibility remains in place for inbound `message` envelopes and outbound `send`, `typing`, `reaction`, and `progress` actions.
- `netbot.Core` now defines Version 2 capability constants plus the canonical `ChannelLiveActivity`, `ChannelOutboundAsset`, `ChannelDeliveryReceipt`, and related envelope types.
- `ChannelIpcBridge` now reads Version 1 and Version 2 inbound envelopes, writes outbound files by manifest `ipcProtocolVersion`, stages outbound assets, drains delivery receipts, and removes staged assets after delivery or retention timeout.
- `ChannelServiceManager` now mounts the full channel IPC root at `/ipc` and injects receipt and asset path environment variables.
- `channels/discord-ts` is the first Version 2 channel. It advertises namespaced capabilities and supports `message.create`, `typing.set`, `message.react`, `live.begin|update|end`, `asset.publish`, delivery receipts, and Version 2 connection status files.
- `MessageOrchestrator` and `TaskSchedulerRunner` now map runtime stream phases onto Version 2 live activity when the channel supports it, and they publish newly-created runtime session artifacts as outbound channel assets with Version 1-safe fallback behavior.
- Other channel sidecars remain on Version 1 until they are upgraded individually.

This document is therefore both the current implementation reference and the forward contract for the remaining channel upgrades.

---

## Directory Layout

```
netbot/
  channels/
    whatsapp/
      channel.json
      Dockerfile
      README.md
    telegram/
      channel.json
      Dockerfile
    discord/
      channel.json
      Dockerfile
  data/
    ipc/
      channels/
        whatsapp/
          inbound/                       # channel -> orchestrator: inbound message envelopes
          outbound/                      # orchestrator -> channel: outbound action envelopes
          receipts/                      # channel -> orchestrator: delivery/update receipts
          status/                        # channel -> orchestrator: current health heartbeat
          assets/
            inbound/                     # channel-staged inbound media
            outbound/                    # orchestrator-staged outbound media
        telegram/
          inbound/
          outbound/
          receipts/
          status/
          assets/
```

Channel IPC namespaces are separate from group IPC namespaces under `data/ipc/<group>/`. They never collide.

---

## Channel Manifest Schema (`channel.json`)

```json
{
  "id": "whatsapp",
  "name": "WhatsApp",
  "description": "WhatsApp channel adapter using Baileys.",
  "version": "1.0.0",
  "image": "ghcr.io/netbot/channel-whatsapp:latest",
  "dockerfile": "./Dockerfile",
  "autoBuild": false,
  "autoPull": true,
  "restartPolicy": "on-failure",
  "maxRestarts": 5,
  "ipcProtocolVersion": "2",
  "env": [
    {
      "name": "CHANNEL_WA_WEBHOOK_TOKEN",
      "description": "Bearer token for authenticating inbound webhook calls.",
      "required": true,
      "secret": true
    },
    {
      "name": "CHANNEL_WA_PHONE_NUMBER",
      "description": "Phone number associated with the WhatsApp account.",
      "required": false,
      "secret": false
    }
  ],
  "mounts": [],
  "ownsJidPatterns": ["@g.us", "@s.whatsapp.net"],
  "capabilities": [
    "outbound.text",
    "outbound.typing",
    "outbound.reaction",
    "outbound.live.replace",
    "outbound.asset.image",
    "outbound.asset.file",
    "inbound.media.image",
    "inbound.media.document"
  ]
}
```

### Manifest Fields

| Field | Type | Description |
|---|---|---|
| `id` | `string` | Unique channel identifier. Used as the IPC namespace folder name. |
| `name` | `string` | Human-readable display name. |
| `version` | `string` | Manifest schema version. |
| `image` | `string` | Fully-qualified container image to run. Used when `autoPull=true` or no Dockerfile. |
| `dockerfile` | `string?` | Relative path to a Dockerfile. Used when `autoBuild=true`. |
| `autoBuild` | `bool` | Build the image from `dockerfile` before starting if the image is absent. |
| `autoPull` | `bool` | Pull the image from the registry before starting if the image is absent. |
| `restartPolicy` | `"always" \| "on-failure" \| "never"` | Restart behavior when the container exits unexpectedly. |
| `maxRestarts` | `int` | Maximum consecutive restart attempts before the channel is marked failed. |
| `ipcProtocolVersion` | `string` | Highest protocol version the channel understands. Version 1 and Version 2 must both be supported by the host bridge during migration. |
| `env` | `EnvSpec[]` | Environment variable declarations. Values are read from the host environment at container start and are never stored in the manifest. |
| `mounts` | `MountSpec[]` | Optional host-to-container bind mounts. Subject to the host mount allowlist policy. |
| `ownsJidPatterns` | `string[]` | JID suffix patterns this channel is responsible for. |
| `capabilities` | `string[]` | Namespaced capability hints used for downgrade decisions and diagnostics. |

### Capability Taxonomy

Version 2 standardizes capabilities so the orchestrator can degrade behavior predictably.

| Capability | Meaning |
|---|---|
| `outbound.text` | Channel can send plain text messages. |
| `outbound.typing` | Channel can surface an ephemeral typing indicator. |
| `outbound.reaction` | Channel can react to an existing message. |
| `outbound.live.replace` | Channel can create and later edit or delete a live activity surface. |
| `outbound.live.append` | Channel can append activity updates as discrete messages when replace-in-place is unavailable. |
| `outbound.asset.image` | Channel can upload inline images. |
| `outbound.asset.audio` | Channel can upload playable audio. |
| `outbound.asset.video` | Channel can upload video. |
| `outbound.asset.file` | Channel can upload generic files/documents. |
| `outbound.asset.external-url` | Channel can safely send external asset URLs when native upload is unavailable. |
| `inbound.media.image` / `audio` / `video` / `document` | Channel can receive inbound media of the given kind and stage it for the runtime. |
| `channel.groupMetadata` | Channel can return group metadata. |
| `channel.slashCommands` | Channel supports slash or command-style invocations. |
| `channel.voice` | Channel supports voice channel operations. |

---

## IPC Protocol

All messages are JSON objects written as individual files. File names are `<timestamp-ms>-<uuid>.json` to ensure unique, time-ordered names. The writing side must create the file atomically using a temp-file rename to prevent partial reads.

### Design Goals For Version 2

1. Keep the protocol semantic, not UI-specific. The orchestrator emits `thinking`, `tool`, `progress`, `success`, and `error` intents; the channel chooses the best render surface it supports.
2. Keep asset delivery staged and symmetric. Inbound and outbound media both use staged asset descriptors, not ad-hoc host paths.
3. Keep the file bus append-only and restart-safe. Commands, receipts, and assets must survive process restarts without requiring an always-on socket.
4. Support per-channel downgrade rules so a file-capable or live-capable orchestrator can still talk to a text-only channel.

### Version Negotiation

- `ipcProtocolVersion` in `channel.json` declares the highest protocol version the channel understands.
- The orchestrator writes Version 2 envelopes only when the channel manifest declares `ipcProtocolVersion: "2"`.
- Version 1 channels continue to receive the current `send`, `typing`, `reaction`, and `progress` shape.

### Common Envelope Fields (Version 2)

All Version 2 files share this common envelope shape:

```json
{
  "protocol": "2",
  "kind": "action",
  "type": "message.create",
  "id": "out-1739123456789-def456",
  "channelId": "discord-ts",
  "instanceId": "discord-ts",
  "chatJid": "1234567890-group@g.us",
  "dedupeKey": "sha256:...",
  "timestamp": "2026-03-13T12:34:57.100Z"
}
```

| Field | Description |
|---|---|
| `protocol` | Protocol version. Version 2 uses `"2"`. |
| `kind` | Envelope family. One of `action`, `receipt`, `message`, `status`. |
| `type` | Fully-qualified operation type such as `message.create`, `live.update`, or `asset.publish`. |
| `id` | Unique ID for this envelope. |
| `channelId` | Channel manifest `id`. |
| `instanceId` | Optional channel instance identifier. Usually the manifest `id` for multi-instance routing. |
| `chatJid` | Chat identifier when the envelope targets a chat. Not required for connection-level status. |
| `dedupeKey` | Optional stable dedupe key for safe replay. |
| `timestamp` | ISO 8601 UTC timestamp. |

### Inbound: Channel -> Orchestrator

**Path:** `data/ipc/channels/<id>/inbound/<timestamp>-<uuid>.json`

The channel container writes one file per inbound user event.

```json
{
  "protocol": "2",
  "kind": "message",
  "type": "message.create",
  "id": "msg-1739123456789-abc123",
  "channelId": "whatsapp",
  "instanceId": "whatsapp-work",
  "chatJid": "1234567890-group@g.us",
  "chatName": "My Group",
  "sender": "15551234567@s.whatsapp.net",
  "senderName": "Alice",
  "body": {
    "text": "hey bot can you help me with this?"
  },
  "timestamp": "2026-03-13T12:34:56.789Z",
  "isGroup": true,
  "replyTo": null,
  "assets": []
}
```

| Field | Description |
|---|---|
| `kind` | `"message"` for channel-originated user content. |
| `type` | `"message.create"` for new inbound messages. |
| `sender` | Fully-qualified sender identifier. |
| `senderName` | Display name of the sender. |
| `body.text` | Plaintext message content. For media, this may be a caption or empty. |
| `isGroup` | `true` if the chat is a group. |
| `replyTo` | Optional normalized reply target with fields such as `messageId`, `sender`, and `excerpt`. |
| `assets` | Zero or more staged inbound assets. |

#### Inbound Asset Descriptor

Version 2 replaces the ad-hoc `mediaType` and `mediaRef` pair with a normalized asset descriptor:

```json
{
  "assetId": "asset-in-01jpd...",
  "kind": "image",
  "name": "diagram.png",
  "contentType": "image/png",
  "sizeBytes": 183221,
  "stagedPath": "assets/inbound/asset-in-01jpd/original.bin",
  "previewText": "Uploaded image",
  "sha256": "..."
}
```

Rules:

- `stagedPath` is always IPC-relative, never an absolute host path.
- The channel container is responsible for writing the file before publishing the inbound envelope.
- The orchestrator or runtime may copy the asset into the agent workspace, but the IPC asset path remains the source of truth until retention cleanup.

**After processing:** The orchestrator deletes the inbound envelope. Files that fail to parse are moved to `data/ipc/channels/<id>/inbound/.quarantine/`.

### Outbound: Orchestrator -> Channel

**Path:** `data/ipc/channels/<id>/outbound/<timestamp>-<uuid>.json`

The orchestrator writes one file per outbound action.

#### Text Message

```json
{
  "protocol": "2",
  "kind": "action",
  "type": "message.create",
  "id": "out-1739123456789-def456",
  "channelId": "discord-ts",
  "chatJid": "1234567890-group@g.us",
  "body": {
    "text": "Sure, I can help with that. Here's what I found..."
  },
  "presentation": {
    "replyToMessageId": null,
    "preferEphemeral": false
  },
  "timestamp": "2026-03-13T12:34:57.100Z"
}
```

#### Live Activity Update

```json
{
  "protocol": "2",
  "kind": "action",
  "type": "live.update",
  "id": "out-1739123456789-ghi789",
  "channelId": "discord-ts",
  "chatJid": "1234567890-group@g.us",
  "live": {
    "liveId": "turn-msg-main-01",
    "surface": "thinking",
    "mode": "replace",
    "state": "running",
    "text": "Thinking...",
    "iconHint": "thinking",
    "progress": null,
    "fallbackText": "Thinking..."
  },
  "timestamp": "2026-03-13T12:34:57.000Z"
}
```

#### Reaction

```json
{
  "protocol": "2",
  "kind": "action",
  "type": "message.react",
  "id": "out-1739123456789-jkl012",
  "channelId": "discord-ts",
  "chatJid": "1234567890-group@g.us",
  "targetMessageId": "msg-1739123456789-abc123",
  "emoji": "✅",
  "timestamp": "2026-03-13T12:34:57.050Z"
}
```

#### Asset Publish

```json
{
  "protocol": "2",
  "kind": "action",
  "type": "asset.publish",
  "id": "out-1739123456789-mno345",
  "channelId": "discord-ts",
  "chatJid": "1234567890-group@g.us",
  "body": {
    "text": "Generated preview"
  },
  "asset": {
    "assetId": "asset-out-01jpd...",
    "kind": "image",
    "name": "preview.png",
    "contentType": "image/png",
    "sizeBytes": 244100,
    "stagedPath": "assets/outbound/asset-out-01jpd/original.bin",
    "sha256": "..."
  },
  "fallback": {
    "allowExternalUrl": true,
    "allowTextOnly": true,
    "textTemplate": "Generated file: {name}"
  },
  "timestamp": "2026-03-13T12:34:57.200Z"
}
```

### Outbound Action Types

| `type` | Description |
|---|---|
| `message.create` | Send a text message, optionally with reply metadata. |
| `message.react` | React to a specific inbound message with an emoji. |
| `typing.set` | Set or clear typing state for channels that support it. |
| `live.begin` / `live.update` / `live.end` | Start, update, or finish a live activity surface. |
| `asset.publish` | Upload and send a staged asset, optionally with caption text. |

#### Live Activity Model

Version 2 separates semantic live activity from plain text messaging. The orchestrator publishes a live stream with a stable `liveId`; the channel decides how to render it.

| Field | Description |
|---|---|
| `live.liveId` | Stable identifier for one activity surface, usually one turn or one tool invocation. |
| `live.surface` | Semantic category: `thinking`, `tool`, `progress`, `notice`, `error`. |
| `live.mode` | Preferred render mode: `replace`, `append`, `ephemeral`. |
| `live.state` | `pending`, `running`, `completed`, `failed`, `cancelled`. |
| `live.text` | Current human-readable status string. |
| `live.iconHint` | Optional semantic hint such as `thinking`, `tool`, `download`, `upload`, `success`, or `error`. Channels may ignore it. |
| `live.progress` | Optional numeric progress object `{ current, total, unit, percent }`. |
| `live.fallbackText` | Text to send if the channel cannot render a live surface. |

Examples:

- Discord may render `replace` by editing a single progress message.
- Telegram may degrade `replace` to `append` if message editing is unavailable in a particular surface.
- A minimal webhook channel may ignore live updates entirely except for a final `live.end` with `fallbackText`.

#### Asset Publish Model

`asset.publish` is the normalized outbound file, image, video, audio, or document command.

Rules:

- The orchestrator stages the payload under `assets/outbound/<assetId>/` before writing the outbound JSON file.
- The `asset.kind` values are `image`, `audio`, `video`, `document`, `file`, or `binary`.
- Channels should prefer native upload when they advertise a matching `outbound.asset.*` capability.
- If native upload is unavailable and `fallback.allowExternalUrl` is true, the channel may send a durable URL instead.
- If neither native upload nor external URL fallback is possible and `fallback.allowTextOnly` is true, the channel may send `fallback.textTemplate` as a text notice.

The orchestrator must not assume every channel can upload every asset kind. That choice is delegated to capability checks plus the fallback policy in the envelope.

**After delivery:** The channel container deletes the outbound envelope. Files that cannot be delivered are moved to `data/ipc/channels/<id>/outbound/.quarantine/`.

### Receipts: Channel -> Orchestrator

**Path:** `data/ipc/channels/<id>/receipts/<timestamp>-<uuid>.json`

Receipts let the orchestrator correlate command delivery with channel-native IDs, retries, and fallbacks.

```json
{
  "protocol": "2",
  "kind": "receipt",
  "type": "delivery.result",
  "id": "rcpt-1739123456789-pqr678",
  "channelId": "discord-ts",
  "chatJid": "1234567890-group@g.us",
  "actionId": "out-1739123456789-mno345",
  "result": "delivered",
  "channelMessageId": "1357908642",
  "fallbackMode": null,
  "timestamp": "2026-03-13T12:34:58.100Z"
}
```

| Field | Description |
|---|---|
| `actionId` | The outbound action this receipt acknowledges. |
| `result` | `accepted`, `delivered`, `replaced`, `completed`, `failed`, or `skipped`. |
| `channelMessageId` | Optional native message ID created or updated by the channel. |
| `fallbackMode` | Optional value such as `external-url` or `text-only` when the channel had to degrade the request. |

Receipts are especially important for:

- Mapping `liveId` to one or more channel-native message IDs.
- Recording whether `asset.publish` was uploaded natively or downgraded.
- Exposing real delivery state in `status`, `doctor`, and future UI surfaces.

### Status: Channel -> Orchestrator

**Path:** `data/ipc/channels/<id>/status/current.json`

The channel container overwrites this file periodically to report health.

```json
{
  "protocol": "2",
  "kind": "status",
  "type": "connection.state",
  "channelId": "whatsapp",
  "state": "connected",
  "since": "2026-03-13T12:00:00.000Z",
  "details": "Connected as +1 555 000 0001",
  "lastMessageAt": "2026-03-13T12:34:56.789Z",
  "errorCount": 0,
  "lastError": null
}
```

`state` values: `"starting" | "connected" | "reconnecting" | "failed" | "stopped"`

Version 2 keeps the status heartbeat but allows `details` to evolve into structured JSON later for connection identity, slash-command registration state, or recent delivery health.

### Downgrade Rules

The orchestrator should choose the richest action a channel claims to support, but each Version 2 envelope also carries enough information for the channel to degrade safely.

1. If a channel lacks `outbound.live.replace` but has `outbound.live.append`, `live.update` may append new activity messages instead of editing the previous one.
2. If a channel lacks all live capabilities but supports `outbound.typing`, `live.begin` may map to typing and `live.end` may no-op.
3. If a channel lacks native upload for a requested asset kind but supports `outbound.asset.external-url`, it may send a URL instead of an upload.
4. If a channel supports neither native upload nor external URLs, it may send a text notice only when the envelope allows `fallback.allowTextOnly`.
5. The channel must emit a receipt that tells the orchestrator which downgrade path was used.

---

## ChannelServiceManager

`ChannelServiceManager` in `netbot.Infrastructure` is responsible for channel container lifecycle. It is started by `Program.cs` as part of the `run` command, alongside the existing orchestrator, IPC watcher, and scheduler.

### Responsibilities

1. Discovery. Scan `channels/` for `channel.json` manifests on startup and when a reload is requested.
2. Activation check. Determine which channels are enabled. A channel is enabled when all required env vars declared in its manifest are present in the host environment.
3. Image preparation. Pull or build the channel image if absent.
4. Container start. Launch the container with:
   - `data/ipc/channels/<id>/` mounted at `/ipc` read-write
   - any declared `mounts` from the manifest
   - declared env vars injected from the host environment
   - IPC path env vars injected automatically
5. Liveness monitoring. Poll container status every N seconds and restart on unexpected exit up to `maxRestarts`.
6. Graceful shutdown. SIGTERM to all channel containers on cancellation, with a grace period before SIGKILL.

### `IChannelServiceManager` contract (in `netbot.Core`)

```csharp
public interface IChannelServiceManager
{
  IReadOnlyList<ChannelManifest> Manifests { get; }
    Task StartAllAsync(CancellationToken cancellationToken = default);
  Task MonitorAsync(CancellationToken cancellationToken = default);
    Task StopAllAsync(CancellationToken cancellationToken = default);
    IReadOnlyList<ChannelServiceStatus> GetStatuses();
  Task<ChannelStatusReport?> ReadChannelStatusReportAsync(string channelId, CancellationToken cancellationToken = default);
  Task RefreshStatusesAsync(CancellationToken cancellationToken = default);
  Task StartAsync(string channelId, CancellationToken cancellationToken = default);
  Task StopAsync(string channelId, CancellationToken cancellationToken = default);
}

public record ChannelServiceStatus(
    string ChannelId,
    string ChannelName,
    ChannelServiceState State,
    int RestartCount,
  string? LastError,
  string? Detail);

public enum ChannelServiceState { Disabled, Starting, Running, Restarting, Failed, Stopped }
```

---

## Channel IPC Adapter (Orchestrator Side)

`ChannelIpcBridge` in `netbot.Infrastructure` adapts the file bus into orchestrator-side contracts. Version 1 can continue to project everything into `IChannel` and `IProgressAwareChannel`. Version 2 should add richer abstractions without baking channel-specific logic into `MessageOrchestrator`.

```
MessageOrchestrator
  └─ IChannel.SendMessageAsync("123@g.us", "Hello")
       └─ ChannelIpcBridge
            └─ resolves channel by ownsJidPatterns -> "whatsapp"
            └─ writes data/ipc/channels/whatsapp/outbound/<id>.json
```

Recommended orchestrator-side contracts for Version 2:

```csharp
public interface ILiveActivityAwareChannel : IChannel
{
    Task PublishLiveAsync(string jid, ChannelLiveActivity live, CancellationToken cancellationToken = default);
}

public interface IAssetAwareChannel : IChannel
{
    Task PublishAssetAsync(
        string jid,
        ChannelOutboundAsset asset,
        string? caption,
        ChannelFallbackPolicy fallback,
        CancellationToken cancellationToken = default);
}
```

`ChannelIpcBridge` remains the adapter that turns those contracts into Version 2 file envelopes and maps receipts back into persistence and observability.

`IpcWatcher` should consume three channel-side paths:

- `inbound/` for user-originated envelopes
- `receipts/` for delivery/update acknowledgements
- `status/current.json` for health

---

## Security Model

| Concern | Mitigation |
|---|---|
| Secret exposure | Env var values are resolved from the host environment at container start and injected directly into the container. They are never written to any file, logged, or mounted as a file. |
| Cross-channel IPC | Each channel has its own isolated IPC namespace. Containers are started without access to other channels' IPC folders. |
| Cross-channel container access | No shared network namespace unless explicitly required by the manifest. |
| Inbound message forgery | The host validates `channelId`, protocol version, and envelope shape before processing. Malformed files go to quarantine. |
| Mount scope | Channel containers only receive mounts declared in the manifest. All mounts are validated against the host allowlist policy. |
| Container escape | Existing `ContainerGuardMode` policies apply to channel containers. Images should run as non-root where practical. |
| Asset path leakage | Version 2 asset descriptors use IPC-relative staged paths, never raw host filesystem paths. |

---

## How To Add A New Channel

1. Create `channels/<name>/channel.json` with the manifest.
2. Create `channels/<name>/Dockerfile` or reference a published image via `image`.
3. Implement the channel adapter inside the container. Requirements:
   - On startup: connect to the channel service.
   - On inbound message: write a Version 1 or Version 2 inbound envelope to `$NETBOT_IPC_INBOUND/`.
   - If inbound media exists, stage it under `$NETBOT_IPC_ROOT/assets/inbound/` before publishing the envelope.
   - Poll `$NETBOT_IPC_OUTBOUND/` for outbound files, deliver them, then delete the envelope file.
   - Write delivery receipts to `$NETBOT_IPC_RECEIPTS/` for Version 2 commands.
   - Write `$NETBOT_IPC_STATUS/current.json` on every state change and on a heartbeat interval.
4. Set the required env vars in the host environment before running `netbot run`.
5. Run `netbot channels list` to verify the channel is discovered and active.

No channel-specific core changes should be required for basic integration.

---

## CLI Surface

### `netbot channels list`

Lists all discovered channel manifests and runtime state.

```
CHANNEL              STATE          RESTARTS   DETAIL/ERROR
whatsapp-ts          running        0          -
telegram-ts          disabled       0          missing env vars: BOT_TOKEN
discord-ts           failed         5          max restarts (5) exceeded
```

Current CLI behavior:

- `list` probes container state without starting containers.
- The displayed state is the service-manager state: `disabled`, `starting`, `running`, `restarting`, `failed`, or `stopped`.
- Detail comes from the last startup failure or missing-environment validation, not from the channel heartbeat payload.

### `netbot channels enable --id <id>`

Validates that all required env vars for the channel are set and starts the channel container.

### `netbot channels disable --id <id>`

Stops the channel container gracefully.

### `netbot channels restart --id <id>`

Stops and restarts a channel container.

### `netbot channels logs --id <id>`

Tails the channel container stdout and stderr.

---

## Migration: Current WhatsApp Webhook Adapter

The current `WhatsAppChannel` in-process webhook client is replaced by a `channel-whatsapp` container image. The webhook relay logic moves into the container. The orchestrator-side changes are:

1. Remove `WhatsAppChannel` direct instantiation from `Program.cs`.
2. Replace it with `ChannelIpcBridge` wired to `ChannelServiceManager`.
3. Ship `channels/whatsapp/channel.json` plus a container image wrapping the existing webhook relay behavior.

During transition, `WhatsAppChannel` can remain as a reference implementation but it should not be the primary deployment path once the channel skill pattern is in place.

---

## Multi-Channel And Multi-Instance Routing

### Multiple Different Channel Types

Running WhatsApp, Telegram, and Discord simultaneously against the same bot requires no special configuration. Each channel container writes to its own IPC namespace. `ChannelIpcBridge` reads from all active namespaces and presents a unified inbound message stream to `MessageOrchestrator`.

```
whatsapp container  ->  data/ipc/channels/whatsapp/inbound/  -┐
telegram container  ->  data/ipc/channels/telegram/inbound/  --┤->  ChannelIpcBridge  ->  MessageOrchestrator  ->  Agent
discord  container  ->  data/ipc/channels/discord/inbound/   -┘
```

Outbound routing works symmetrically. `ChannelIpcBridge` resolves which channel owns the outbound `chatJid` using the `ownsJidPatterns` declared in each manifest, then writes the outbound envelope to that channel's `outbound/` folder.

If two active channels declare overlapping `ownsJidPatterns`, the first match wins in manifest resolution order. Avoid overlap in practice by using distinct JID formats per channel.

### Multiple Instances Of The Same Channel Type

You can run any number of instances of the same channel type against the same bot. Each instance gets its own instance ID, which becomes the IPC namespace folder name.

#### Declaring Instances

```
channels/
  whatsapp-personal/
    channel.json       <- id: "whatsapp-personal"
  whatsapp-work/
    channel.json       <- id: "whatsapp-work"
  telegram-english/
    channel.json       <- id: "telegram-english"
  telegram-spanish/
    channel.json       <- id: "telegram-spanish"
```

Each `id` must be unique across the `channels/` directory. The `id` is used as:

- The IPC namespace path: `data/ipc/channels/<id>/`
- The env var name prefix for that instance
- The value written into the `channelId` and `instanceId` fields of every inbound envelope

#### Per-Instance Env Var Naming

Each instance resolves its env vars using the `id` as a prefix, uppercased and with hyphens replaced by underscores. If the prefixed variable is not set, `ChannelServiceManager` falls back to the unprefixed name.

#### IPC Namespace Isolation

Each instance writes and reads its own isolated IPC path:

```
data/ipc/channels/whatsapp-personal/inbound/
data/ipc/channels/whatsapp-personal/outbound/
data/ipc/channels/whatsapp-personal/receipts/
data/ipc/channels/whatsapp-personal/status/

data/ipc/channels/whatsapp-work/inbound/
data/ipc/channels/whatsapp-work/outbound/
data/ipc/channels/whatsapp-work/receipts/
data/ipc/channels/whatsapp-work/status/
```

The container receives its instance path via automatically injected IPC env vars and does not need to infer its own instance ID from the filesystem.

#### JID Disambiguation Across Instances

When the same channel type runs as multiple instances, their JID formats will often be identical. To avoid outbound routing ambiguity, inbound messages include an `instanceId`. The orchestrator stores that on the chat record. On outbound, `ChannelIpcBridge` routes by stored `instanceId` rather than JID pattern alone.

### Routing To Different Agents Per Channel

By default, all channels route to the same agent registered for a group. If needed, bind channels to agents in the group's registered config.

```json
{
  "jid": "1234567890-group@g.us",
  "folder": "my-group",
  "triggerPattern": "hey bot",
  "channelBindings": {
    "whatsapp-personal": "agent-general",
    "telegram-english": "agent-support"
  }
}
```

If `channelBindings` is absent, all channels use the group's default agent.

---

## Migration Strategy

- [x] Freeze Version 1 as compatibility mode. Existing channels keep their current envelope shapes and continue to work through the compatibility bridge.
- [x] Add Version 2 core types such as `ChannelLiveActivity`, `ChannelOutboundAsset`, `ChannelDeliveryReceipt`, and namespaced capability constants in `netbot.Core`.
- [x] Teach `ChannelIpcBridge` dual-write behavior by protocol version. Version 1 channels keep receiving `send`, `typing`, `reaction`, and `progress`; Version 2 channels receive the new envelopes.
- [x] Implement Discord first. Discord now runs as the first Version 2 sidecar and exercises receipts, replace-in-place live updates, and staged outbound asset delivery.
- [ ] Add retention and cleanup for staged assets. Assets should be cleaned after successful delivery or after a bounded retention window if abandoned.
- [ ] Only then expose richer agent features. Agent-created files, images, and semantic thinking or tool events should be emitted only after at least one channel and the bridge support them end to end.

Current boundary:

- The transport path for Version 2 live activity and outbound assets is implemented.
- Retention cleanup and orchestrator-level call sites for richer asset and live events are still pending.

## Future Enhancements

- `CHANNEL.md` text format alongside `channel.json` for documentation-friendly channel descriptions.
- Channel SDK packages that hide Version 1 and Version 2 IPC details from channel authors.
- Channel hot-reload for newly added manifests.
- Live activity persistence so channel restarts can re-bind or clean up stale `liveId` surfaces.
- Multi-account channels with explicit `multiInstance: true` hints if we want extra operator validation.

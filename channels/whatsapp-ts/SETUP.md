# WhatsApp Channel Setup (whatsapp-ts)

This guide walks you through registering your WhatsApp account with netbot using the `whatsapp-ts` channel skill. The skill uses the [Baileys](https://github.com/WhiskeySockets/Baileys) library — the same protocol used by WhatsApp Web — so no phone number API or Meta Cloud API key is required.

## Overview

| Property | Value |
|---|---|
| Protocol | WhatsApp Web (Baileys) |
| Authentication | QR code scan (first run) |
| Port required | None |
| Auth persistence | `data/whatsapp-auth/` (host bind-mount) |
| JID format (DM) | `{e164-phone}@whatsapp-ts` |
| JID format (group) | `{group-id}@whatsapp-ts.group` |

---

## Prerequisites

- Docker installed and running
- A WhatsApp account connected to a phone (iOS or Android)
- netbot configured with a bot container image and runtime credentials (`NETBOT_BOT_CONTAINER_IMAGE` plus `COPILOT_GITHUB_TOKEN` or one BYOK provider key)

---

## Step 1 — Understand QR pairing

WhatsApp Web uses a QR-code-based pairing flow:

1. On first start, the container prints a QR code in the terminal.
2. You scan it with the WhatsApp app on your phone (**Linked Devices → Link a Device**).
3. After pairing, Baileys stores multi-file session credentials in `/ipc/auth` inside the container (mapped to `data/whatsapp-auth/` on the host).
4. Subsequent starts reuse stored credentials — no rescan required until the session expires or the device is unlinked.

> **Session lifetime**: WhatsApp Web sessions expire if the phone is offline for an extended period, or if the linked device is manually removed from the phone. If the session expires, delete `data/whatsapp-auth/` and restart to re-pair.

---

## Step 2 — Create the auth directory

The channel skill reads and writes session files to a bind-mounted directory. Create it before first launch:

```powershell
New-Item -ItemType Directory -Force -Path "data\whatsapp-auth"
```

This path is configured in `channel.json` as:
```json
{
  "hostPath": "./data/whatsapp-auth",
  "containerPath": "/ipc/auth",
  "readOnly": false
}
```

---

## Step 3 — Register the channel

Add `whatsapp-ts` to your `store/channels.json`:

```json
{
  "channels": [
    {
      "id": "whatsapp-ts",
      "enabled": true,
      "env": {}
    }
  ]
}
```

All credentials come from the QR pairing — no tokens required in `env`.

Optionally, configure a trigger pattern for group chats (the bot will only respond to group messages matching this regex):

```json
{
  "id": "whatsapp-ts",
  "enabled": true,
  "env": {
    "WHATSAPP_TRIGGER_PATTERN": "^hey bot"
  }
}
```

---

## Step 4 — Register groups (chat routing)

netbot routes messages to agent groups by matching the inbound JID against group registrations in the SQLite store.

**Find your chat JID:**

- **1:1 DM**: the other person's phone number in E.164 format without the `+`, followed by `@whatsapp-ts`. Example: `15551234567@whatsapp-ts`.
- **Group**: group IDs are long numeric strings. Baileys logs them to the console; look for `chat-update` lines or print them from the inbound IPC JSON files in `data/ipc/channels/whatsapp-ts/inbound/`.

**Register a group:**

```powershell
dotnet run --project src/netbot.App -- groups register `
  --jid    "15551234567@whatsapp-ts" `
  --name   "personal-wa" `
  --folder "personal-wa" `
  --trigger ".*" `
  --requires-trigger false
```

For group chats:

```powershell
dotnet run --project src/netbot.App -- groups register `
  --jid    "120363123456789012@whatsapp-ts.group" `
  --name   "team-wa" `
  --folder "team-wa" `
  --trigger ".*" `
  --requires-trigger false
```

---

## Step 5 — Start netbot and scan the QR

```powershell
dotnet run --project src/netbot.App -- run
```

Then, in a separate terminal, watch the WhatsApp container logs for the QR code:

```powershell
docker logs -f netbot-channel-whatsapp-ts
```

You will see something like:

```
[whatsapp-ts] state → starting
[whatsapp-ts] Initializing auth state at /ipc/auth
▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄
█ ▄▄▄▄▄ █▀ █▀▀██▀▄█ ▄▄▄▄▄ █
...QR code...
```

On your phone:

1. Open **WhatsApp** → tap the three-dot menu → **Linked Devices**.
2. Tap **Link a Device**.
3. Point your camera at the QR code.
4. Wait for the pairing confirmation.

After successful pairing:

```
[whatsapp-ts] state → connected
```

---

## Step 6 — Send a test message

Send a WhatsApp message from **the other person's account** (or from the group). The bot will process it through the matched group folder and respond via the agent runtime.

> In 1:1 chats, **any** message triggers the bot by default.  
> In groups, only messages matching `WHATSAPP_TRIGGER_PATTERN` trigger the bot (if the pattern is set), or all messages if not set.

---

## Group / DM routing behaviour

| Chat type | Default behaviour | With `WHATSAPP_TRIGGER_PATTERN` |
|---|---|---|
| **1:1 (DM)** | Always responds | Pattern ignored |
| **Group** | Responds to all messages | Only responds when message matches pattern |

---

## Config reference

| Env var | Required | Description |
|---|---|---|
| `WHATSAPP_TRIGGER_PATTERN` | No | Regex to gate group responses. Omit to respond to all group messages. |
| `IPC_POLL_INTERVAL_MS` | No | Outbound IPC poll interval (ms). Default: `500`. |
| `STATUS_INTERVAL_MS` | No | How often the status file is written (ms). Default: `30000`. |

---

## IPC status file

The channel writes its connection state to:

```
data/ipc/channels/whatsapp-ts/status/current.json
```

States: `starting` → `connected` → (on disconnect) `reconnecting` → `connected` or `failed`.

```json
{
  "protocol": "1",
  "channelId": "whatsapp-ts",
  "state": "connected",
  "since": "2025-01-01T00:00:00Z",
  "details": null,
  "lastMessageAt": "2025-01-01T00:05:00Z",
  "errorCount": 0,
  "lastError": null
}
```

---

## Auth persistence and session management

The auth directory `data/whatsapp-auth/` contains multi-file state written by Baileys:

```
data/whatsapp-auth/
  creds.json          # Main session credentials
  app-state-*.json    # App state sync hashes
  sender-key-*.json   # Group message keys
  ...
```

**Backup** this directory to preserve your session across machine moves. **Do not** commit it to version control.

To **force re-pairing**, stop netbot and delete the directory:

```powershell
Stop-Process -Name dotnet -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force data\whatsapp-auth
dotnet run --project src/netbot.App -- run
```

---

## Reconnect behaviour

The channel automatically reconnects after temporary disconnects (network loss, phone offline briefly). It will not reconnect if:

- WhatsApp reports `DisconnectReason.loggedOut` — the session has been revoked from the phone. Delete auth and re-pair.
- The `maxRestarts` limit (5) in `channel.json` is reached.

Check `lastError` in the IPC status file for the disconnect reason.

---

## Troubleshooting

| Symptom | Solution |
|---|---|
| QR code never appears | Run `docker logs -f netbot-channel-whatsapp-ts` and wait ~15–20 seconds for startup |
| `Session expired` error | Delete `data/whatsapp-auth/` and re-scan QR |
| Container exits with native addon error | Image was built without native build tools. Rebuild: `docker build --no-cache -t netbot-channel-whatsapp-ts:local .` |
| Bot responds to nothing | Check group JID registration and `WHATSAPP_TRIGGER_PATTERN` |
| Bot responds to DMs but not groups | Verify group JID format ends in `@whatsapp-ts.group`; re-register with the correct JID |
| `DisconnectReason.loggedOut` in logs | Phone removed the linked device. Delete auth and re-pair. |
| `boom` / connection errors on startup | Transient; the channel retries automatically. If persistent, check your internet connection. |

---

## Ephemeral message note

Baileys receives both regular and ephemeral (disappearing) messages. The `whatsapp-ts` skill processes both. Ephemeral message timer configuration is not exposed — it follows whatever timer the sender has set.

---

## Security considerations

- Anyone who knows the bot's phone number can message it. Use `WHATSAPP_TRIGGER_PATTERN` to require a keyword before the bot responds in group chats.
- The `data/whatsapp-auth/` directory contains your full WhatsApp session. Protect it as you would a password — if stolen, the thief can impersonate you on WhatsApp Web.
- Consider running netbot on a dedicated secondary phone number for isolation.

# Webhook / HTTP Channel Setup (webhook-ts)

This guide walks you through using the `webhook-ts` channel skill to receive messages from any external system that can make HTTP requests — IFTTT, Zapier, custom scripts, IoT devices, or other services that do not have a dedicated netbot integration.

## Overview

| Property | Value |
|---|---|
| Protocol | HTTP (Express) |
| Authentication | Optional `X-Webhook-Secret` header |
| Port | 3979 (configurable) |
| JID format | `{source-name}@webhook-ts` |
| Reply delivery | Push (callback URL) or pull (GET /replies/:source) |

---

## Prerequisites

- Docker installed and running
- Docker port 3979 accessible from wherever messages will originate (or use a reverse proxy)
- netbot configured with a bot container image and runtime credentials (`NETBOT_BOT_CONTAINER_IMAGE` plus `COPILOT_GITHUB_TOKEN` or one BYOK provider key)

---

## Concept: source names

Unlike chat-based channels, the webhook channel does not have "users" or "chats" as first-class concepts. Instead, every inbound POST request carries a `source` field — a string you choose to identify the sender or conversation context. The source becomes the JID prefix:

```
source = "home-automation" → JID = "home-automation@webhook-ts"
source = "zapier-zap-123"  → JID = "zapier-zap-123@webhook-ts"
```

Each distinct source is routed to the group registered for that JID.

---

## Step 1 — Register the channel

Add `webhook-ts` to your `store/channels.json`:

```json
{
  "channels": [
    {
      "id": "webhook-ts",
      "enabled": true,
      "env": {}
    }
  ]
}
```

### With authentication (recommended for public-facing endpoints)

```json
{
  "id": "webhook-ts",
  "enabled": true,
  "env": {
    "WEBHOOK_SECRET": "your-secret-token-here"
  }
}
```

All inbound requests must then include the header `X-Webhook-Secret: your-secret-token-here`.

### With push reply delivery

```json
{
  "id": "webhook-ts",
  "enabled": true,
  "env": {
    "WEBHOOK_SECRET": "your-secret-token-here",
    "WEBHOOK_CALLBACK_URL": "https://your-service.example.com/bot-replies"
  }
}
```

When set, agent replies are POSTed to this URL instead of buffered for polling.

---

## Step 2 — Register sources as groups

Each distinct webhook source needs a group registration so netbot knows which agent folder to route it to.

```powershell
dotnet run --project src/netbot.App -- groups register `
  --jid    "home-automation@webhook-ts" `
  --name   "home-automation" `
  --folder "home-automation" `
  --trigger ".*" `
  --requires-trigger false
```

You can register as many sources as you need — one registration per source name.

---

## Step 3 — Start netbot

```powershell
dotnet run --project src/netbot.App -- run
```

Verify the server is running:

```powershell
Invoke-RestMethod -Uri "http://localhost:3979/health"
```

Expected:

```json
{
  "status": "ok",
  "channelId": "webhook-ts",
  "state": "connected",
  "since": "2025-01-01T00:00:00Z",
  "lastMessageAt": null,
  "errorCount": 0,
  "lastError": null,
  "timestamp": "2025-01-01T00:00:01Z"
}
```

---

## Step 4 — Send a message

### PowerShell

```powershell
$body = @{
    source     = "home-automation"
    text       = "The front door was opened 3 minutes ago. Should I lock it?"
    senderName = "Home Hub"
} | ConvertTo-Json

Invoke-RestMethod `
  -Uri         "http://localhost:3979/message" `
  -Method      POST `
  -ContentType "application/json" `
  -Headers     @{ "X-Webhook-Secret" = "your-secret-token-here" } `
  -Body        $body
```

### curl

```bash
curl -X POST http://localhost:3979/message \
  -H "Content-Type: application/json" \
  -H "X-Webhook-Secret: your-secret-token-here" \
  -d '{"source":"home-automation","text":"Front door opened. Lock it?"}'
```

Response:

```json
{ "queued": true, "chatJid": "home-automation@webhook-ts" }
```

---

## Step 5 — Receive replies

### Pull mode (no callback URL set)

Poll for replies using `GET /replies/:source`. Replies are consumed on read (cleared from the buffer after retrieval):

```powershell
Invoke-RestMethod -Uri "http://localhost:3979/replies/home-automation" `
  -Headers @{ "X-Webhook-Secret" = "your-secret-token-here" }
```

Response:

```json
{
  "source": "home-automation",
  "replies": ["I'll lock the front door now. Done!"],
  "count": 1
}
```

### Push mode (WEBHOOK_CALLBACK_URL set)

When `WEBHOOK_CALLBACK_URL` is configured, the channel will `POST` to that URL whenever the agent produces a reply:

```json
{
  "source": "home-automation",
  "chatJid": "home-automation@webhook-ts",
  "text": "I'll lock the front door now. Done!",
  "timestamp": "2025-01-01T00:01:00Z"
}
```

The `X-Webhook-Secret` header (if configured) is included in push requests so your service can validate them.

If the push request fails (network error or non-2xx response), the reply is stored in the pull buffer as a fallback.

---

## API reference

### POST /message

Deliver an inbound message to the agent.

**Headers:**
- `Content-Type: application/json`
- `X-Webhook-Secret: {secret}` *(required if `WEBHOOK_SECRET` is set)*

**Body:**

```json
{
  "source":     "string",    // required — identifies the sender/conversation
  "text":       "string",    // required — message text
  "senderName": "string",    // optional — display name
  "chatName":   "string",    // optional — conversation label
  "isGroup":    false,       // optional — treat as group context
  "mediaType":  null,        // optional — reserved for future use
  "mediaRef":   null         // optional — reserved for future use
}
```

**Responses:**
- `202 Accepted` — `{ "queued": true, "chatJid": "..." }`
- `400 Bad Request` — missing `source` or `text`
- `401 Unauthorized` — missing or incorrect secret

---

### GET /replies/:source

Fetch (and clear) buffered replies for a source.

**Parameters:**
- `:source` — the source name (not the JID, just the prefix)

**Response:**
```json
{
  "source":  "home-automation",
  "replies": ["Reply text 1", "Reply text 2"],
  "count":   2
}
```

---

### GET /health

Server health and current state.

**Response:**
```json
{
  "status":        "ok",
  "channelId":     "webhook-ts",
  "state":         "connected",
  "since":         "...",
  "lastMessageAt": "...",
  "errorCount":    0,
  "lastError":     null,
  "timestamp":     "..."
}
```

---

## Config reference

| Env var | Required | Description |
|---|---|---|
| `WEBHOOK_SECRET` | No | Shared secret; if set, all requests must include `X-Webhook-Secret` header. |
| `WEBHOOK_PORT` | No | HTTP listen port. Default: `3979`. |
| `WEBHOOK_CALLBACK_URL` | No | URL for push reply delivery. |
| `IPC_POLL_INTERVAL_MS` | No | Outbound IPC poll interval (ms). Default: `500`. |
| `STATUS_INTERVAL_MS` | No | How often the status file is written (ms). Default: `30000`. |

---

## Reply buffer

When push delivery is not configured, replies are stored in an in-process ring buffer per source (maximum 50 per source). Replies are dropped when the buffer is full. For high-volume use cases, configure `WEBHOOK_CALLBACK_URL` for push delivery instead.

---

## IPC status file

```
data/ipc/channels/webhook-ts/status/current.json
```

States: `starting` → `connected` or `failed`.

---

## Exposing the webhook externally

If messages originate from outside your local network, you need to expose port 3979 publicly.

### Reverse proxy (recommended for production)

**Caddy** (automatic HTTPS):

```caddyfile
webhook.example.com {
    reverse_proxy localhost:3979
}
```

**nginx**:

```nginx
server {
    listen 443 ssl;
    server_name webhook.example.com;
    location / {
        proxy_pass http://localhost:3979;
    }
}
```

### Temporary tunnel with ngrok (useful for testing)

```powershell
ngrok http 3979
```

ngrok will print a public HTTPS URL (e.g. `https://abc123.ngrok.io/`). Use `https://abc123.ngrok.io/message` as your external webhook endpoint.

> ngrok URLs change on restart unless you have a paid ngrok account. Use a persistent domain for production.

---

## Integration examples

### IFTTT (If This Then That)

1. Create an applet with a **trigger** (e.g. "New email from...").
2. Set the **action** to **Webhooks → Make a web request**:
   - URL: `https://your-webhook-host/message`
   - Method: `POST`
   - Content Type: `application/json`
   - Body: `{"source":"ifttt","text":"{{Subject}}: {{Body}}"}`
   - Add header `X-Webhook-Secret: your-secret` if configured.

### Zapier

1. Add a **Code by Zapier** step (JavaScript).
2. POST to `https://your-webhook-host/message` with `fetch`.
3. Poll `GET /replies/zapier` in a subsequent step to retrieve the response.

### Custom script

```bash
#!/bin/bash
response=$(curl -s -X POST https://your-webhook-host/message \
  -H "Content-Type: application/json" \
  -H "X-Webhook-Secret: ${WEBHOOK_SECRET}" \
  -d "{\"source\":\"cron-job\",\"text\":\"Daily summary: $(date)\"}")
echo "$response"
```

---

## Troubleshooting

| Symptom | Solution |
|---|---|
| `Connection refused` on port 3979 | Container not running or port mapping missing. Check `docker ps`. |
| `401 Unauthorized` | Missing or incorrect `X-Webhook-Secret` header. |
| `400 Bad Request` | Missing `source` or `text` in POST body. |
| Push delivery fails | Check `WEBHOOK_CALLBACK_URL` is reachable from inside the container (use `host.docker.internal` for Docker Desktop). |
| Replies buffer full | Increase polling frequency or switch to push delivery. |
| No agent response | Verify `NETBOT_BOT_CONTAINER_IMAGE` points at a runnable bot image and that runtime credentials are set. Check group JID registration for the source name. |

---

## Security considerations

- Always set `WEBHOOK_SECRET` for any endpoint reachable from the internet. The secret is validated with a constant-time comparison to prevent timing attacks.
- When using `WEBHOOK_CALLBACK_URL`, the push request includes the secret so your callback endpoint can validate inbound replies.
- The webhook channel does not authenticate the `source` field — any caller who knows the secret can impersonate any source. Use distinct secrets or separate netbot instances if isolation between callers is required.

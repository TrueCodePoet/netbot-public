# Signal Channel Setup (signal-ts)

This guide walks you through connecting netbot to Signal via the `signal-ts` channel skill. The skill communicates with a [signal-cli-rest-api](https://github.com/bbernhard/signal-cli-rest-api) sidecar container — no proprietary APIs, no Meta account, and no Twilio number required.

## Overview

| Property | Value |
|---|---|
| Protocol | Signal (via signal-cli REST API) |
| Authentication | Phone number registration (SMS/voice) |
| Port required | None (polls signal-cli-rest-api) |
| Sidecar required | `bbernhard/signal-cli-rest-api` |
| JID format (DM) | `{e164-phone}@signal-ts` |
| JID format (group) | `{group-id-base64}@signal-ts.group` |

---

## Prerequisites

- Docker installed and running
- A phone number that can receive SMS or voice calls (for registration)
- netbot configured with a bot container image and runtime credentials (`NETBOT_BOT_CONTAINER_IMAGE` plus `COPILOT_GITHUB_TOKEN` or one BYOK provider key)

> **Important**: Signal does not allow the same phone number to be registered on multiple devices simultaneously (one primary device + max 5 linked devices). Running `signal-cli` counts as a linked device.

---

## Step 1 — Start signal-cli-rest-api

The `signal-ts` skill is a thin client that talks HTTP to the `signal-cli-rest-api` container. Start it first:

### Simple Docker run

```powershell
# Create a data directory for Signal state
New-Item -ItemType Directory -Force -Path "data\signal-data"

docker run -d `
  --name signal-cli-rest-api `
  -p 8080:8080 `
  -e MODE=api `
  -v "${PWD}\data\signal-data:/home/.local/share/signal-cli" `
  bbernhard/signal-cli-rest-api
```

### docker-compose (recommended)

Add to your `docker-compose.yml`:

```yaml
services:
  signal-cli-rest-api:
    image: bbernhard/signal-cli-rest-api
    container_name: signal-cli-rest-api
    environment:
      - MODE=api
    volumes:
      - ./data/signal-data:/home/.local/share/signal-cli
    ports:
      - "8080:8080"
    restart: unless-stopped
```

---

## Step 2 — Register your phone number

> Skip this step if you are linking as a secondary device instead (see Step 3 alternative).

### SMS verification

```powershell
# Request verification code (SMS)
Invoke-WebRequest -Method POST -Uri "http://localhost:8080/v1/register/+15551234567"
```

For voice verification:

```powershell
Invoke-WebRequest -Method POST -Uri "http://localhost:8080/v1/register/+15551234567?voice=true"
```

### Confirm with code

```powershell
# Replace 123456 with the code you received
Invoke-WebRequest -Method POST -Uri "http://localhost:8080/v1/register/+15551234567/verify/123456"
```

If successful, you should see a `201` or `204` response.

### Verify registration

```powershell
Invoke-RestMethod -Uri "http://localhost:8080/v1/accounts"
```

Your phone number should appear in the list.

---

## Step 3 (alternative) — Link as a secondary device

If your phone number is already registered on a Signal device and you want to add `signal-cli` as a **linked device** (not the primary):

```powershell
# Generate a link URI
$link = Invoke-RestMethod -Method POST -Uri "http://localhost:8080/v1/devices/link"
Write-Host $link.deviceLinkUri
```

Open the Signal app on your phone → **Settings → Linked Devices → Link New Device**, then scan the QR code for the `deviceLinkUri`.

---

## Step 4 — Register the channel

Add `signal-ts` to your `store/channels.json`:

```json
{
  "channels": [
    {
      "id": "signal-ts",
      "enabled": true,
      "env": {
        "SIGNAL_PHONE_NUMBER": "+15551234567",
        "SIGNAL_API_URL": "http://signal-cli-rest-api:8080"
      }
    }
  ]
}
```

> **Container networking**: If signal-cli-rest-api is on the same Docker network as netbot's channel containers, use the service name (`signal-cli-rest-api`) as the hostname. If running separately and exposed on the host, use `http://host.docker.internal:8080` (Docker Desktop) or the host's LAN IP.

Optional — restrict group responses:

```json
"env": {
  "SIGNAL_PHONE_NUMBER": "+15551234567",
  "SIGNAL_API_URL": "http://signal-cli-rest-api:8080",
  "TRIGGER_PATTERN": "^hey bot"
}
```

---

## Step 5 — Find chat JIDs

### Direct message JID

Phone numbers in E.164 format, `@signal-ts` suffix:

```
+15559876543@signal-ts
```

### Group JID

Signal group IDs are base64-encoded strings. After messaging in a group, check the inbound IPC files:

```powershell
Get-ChildItem data\ipc\channels\signal-ts\inbound\ | Select-Object -Last 1 |
  Get-Content | ConvertFrom-Json | Select-Object chatJid
```

The `chatJid` for a group looks like: `aGVsbG93b3JsZA==@signal-ts.group`

---

## Step 6 — Register groups in netbot

```powershell
# Direct message
dotnet run --project src/netbot.App -- groups register `
  --jid    "+15559876543@signal-ts" `
  --name   "signal-dm" `
  --folder "signal-dm" `
  --trigger ".*" `
  --requires-trigger false

# Group
dotnet run --project src/netbot.App -- groups register `
  --jid    "aGVsbG93b3JsZA==@signal-ts.group" `
  --name   "signal-team" `
  --folder "signal-team" `
  --trigger ".*" `
  --requires-trigger false
```

---

## Step 7 — Start netbot

```powershell
dotnet run --project src/netbot.App -- run
```

Watch the channel:

```powershell
docker logs -f netbot-channel-signal-ts
```

Expected:

```
[signal-ts] Health check passed: +15551234567
[signal-ts] Polling started (interval: 2000ms)
[signal-ts] state → connected
```

---

## Config reference

| Env var | Required | Description |
|---|---|---|
| `SIGNAL_PHONE_NUMBER` | **Yes** | E.164 number registered with signal-cli. |
| `SIGNAL_API_URL` | **Yes** | Base URL of signal-cli-rest-api (no trailing slash). |
| `TRIGGER_PATTERN` | No | Regex to gate group responses. |
| `POLL_INTERVAL_MS` | No | How often to poll signal-cli for new messages (ms). Default: `2000`. |
| `IPC_POLL_INTERVAL_MS` | No | Outbound IPC poll interval (ms). Default: `500`. |
| `STATUS_INTERVAL_MS` | No | How often the status file is written (ms). Default: `30000`. |

---

## IPC status file

```
data/ipc/channels/signal-ts/status/current.json
```

States: `starting` → `connected` → `reconnecting` or `failed`.

---

## Polling behaviour

The skill polls `GET /v1/receive/{phone}` every `POLL_INTERVAL_MS` milliseconds. After receiving messages it doesn't long-wait — each poll either returns messages or an empty array. This keeps latency predictable at the cost of a small constant HTTP overhead.

For outbound, the skill posts to `POST /v2/send`.

---

## Troubleshooting

| Symptom | Solution |
|---|---|
| `Health check failed` on startup | signal-cli-rest-api is not reachable. Check `SIGNAL_API_URL`. |
| `403 Forbidden` during registration | Signal may require a captcha. See [signal-cli captcha docs](https://github.com/AsamK/signal-cli/wiki/Registration-with-captcha). |
| `number not registered` | Complete Step 2 (register your number) first. |
| No inbound messages | Confirm MODE=api in the sidecar (not `json-rpc`). |
| Container networking issues | Use `http://host.docker.internal:8080` if signal-cli-rest-api is not on the same Docker network. |
| Bot responds to DMs but not groups | Verify group JID ends in `@signal-ts.group`; check `TRIGGER_PATTERN`. |
| `consecutive errors` in logs | signal-cli-rest-api is down or returning errors; the skill enters `reconnecting` state and retries. |

---

## Security considerations

- The signal-cli-rest-api endpoint is unauthenticated by default. **Do not expose port 8080 publicly.** Run it on an internal network or use a reverse proxy with authentication.
- The `data/signal-data/` volume contains your Signal identity key. Protect it as carefully as a private SSH key — if compromised, the attacker can impersonate your Signal identity.
- Consider using a dedicated secondary phone number for the bot to isolate it from your personal Signal account.

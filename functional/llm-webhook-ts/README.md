````markdown
# Webhook-TS Functional LLM Test

End-to-end test that wires up the `webhook-ts` channel skill to the netbot agent
runtime and verifies real message exchange via HTTP webhook.

## Prerequisites

No channel-specific external account is required. The webhook channel exposes a
plain HTTP endpoint, but netbot still needs one supported runtime credential
path such as `COPILOT_GITHUB_TOKEN` or a BYOK provider key to generate replies.

### 1. Configure the test environment

```powershell
Copy-Item .env.example .env.local
# Edit .env.local with your values
notepad .env.local
```

| Variable | Value |
|---|---|
| `NETBOT_BOT_CONTAINER_IMAGE` | Bot image to run for agent turns, e.g. `netbot-bot:local` |
| `COPILOT_GITHUB_TOKEN` | Valid GitHub token for Copilot runtime, or use one BYOK provider key instead |
| `WEBHOOK_SECRET` | *(optional)* Shared secret sent in `X-Webhook-Secret` header |
| `WEBHOOK_CALLBACK_URL` | *(optional)* URL to push replies to; omit to use pull mode |
| `WEBHOOK_TEST_SOURCE_JID` | `{source-name}@webhook-ts` e.g. `test-client@webhook-ts` |

### 2. Run the functional test

```powershell
./run.ps1
```

The script will:
1. Load `.env.local`
2. Build the `webhook-ts` container image (`netbot-channel-webhook-ts:local`)
3. Auto-register the test group folder in the netbot SQLite store
4. Start `netbot run`
5. Poll `data/ipc/channels/webhook-ts/status/current.json` until the server reports `connected`
6. Print **"Ready — POST a message to http://localhost:3979/message"**

### 3. Send a test message

```powershell
$body = @{
    source  = "test-client"
    text    = "Hello, agent!"
} | ConvertTo-Json

Invoke-RestMethod -Uri "http://localhost:3979/message" `
    -Method POST `
    -ContentType "application/json" `
    -Body $body
```

If `WEBHOOK_SECRET` is set, add `-Headers @{ "X-Webhook-Secret" = $env:WEBHOOK_SECRET }`.

### 4. Poll for replies (pull mode)

```powershell
Invoke-RestMethod -Uri "http://localhost:3979/replies/test-client"
```

Returns `{ source, replies: string[], count }`. Replies are consumed on read.

## API reference

| Method | Path | Description |
|---|---|---|
| `POST` | `/message` | Deliver an inbound message to the agent |
| `GET` | `/replies/:source` | Fetch and consume buffered replies for a source |
| `GET` | `/health` | Server health and connection state |

**POST /message body fields:**

| Field | Type | Required | Description |
|---|---|---|---|
| `source` | string | ✅ | Identifier for the sender/source (becomes the JID prefix) |
| `text` | string | ✅ | Message text |
| `senderName` | string | | Display name for the sender |
| `chatName` | string | | Display name for the chat/conversation |
| `isGroup` | boolean | | Whether this is a group conversation |

## Troubleshooting

| Symptom | Fix |
|---|---|
| `Connection refused` on port 3979 | Container not running or port not mapped; check `docker ps` |
| `401 Unauthorized` | Missing or incorrect `X-Webhook-Secret` header |
| `400 Bad Request` | Missing `source` or `text` field in POST body |
| No agent response | Verify `NETBOT_BOT_CONTAINER_IMAGE` is runnable, runtime credentials are set, and the group is registered |
````

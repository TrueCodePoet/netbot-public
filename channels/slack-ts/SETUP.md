# Slack Channel Setup (slack-ts)

This guide walks you through creating a Slack app and connecting it to netbot via the `slack-ts` channel skill. The skill uses [Slack Bolt](https://slack.dev/bolt-js/) in **Socket Mode** — no public HTTPS endpoint or port mapping required.

## Overview

| Property | Value |
|---|---|
| Protocol | Slack Events API via Socket Mode |
| Authentication | Bot OAuth token + App-Level Token |
| Port required | None (WebSocket, outbound only) |
| JID format (channel) | `{channel-id}@slack-ts` |
| JID format (DM) | `{user-id}@slack-ts.dm` |

---

## Prerequisites

- Docker installed and running
- A Slack workspace where you have permission to install apps
- netbot configured with a bot container image and runtime credentials (`NETBOT_BOT_CONTAINER_IMAGE` plus `COPILOT_GITHUB_TOKEN` or one BYOK provider key)

---

## Step 1 — Create a Slack App

1. Go to [api.slack.com/apps](https://api.slack.com/apps) and click **Create New App**.
2. Select **From scratch**.
3. Enter an **App Name** (e.g. "NetBot") and pick your development **workspace**.
4. Click **Create App**.

---

## Step 2 — Enable Socket Mode

Socket Mode lets the bot receive events via a persistent WebSocket connection — no public URL needed.

1. In the left sidebar, go to **Settings → Socket Mode**.
2. Toggle **Enable Socket Mode** to **On**.
3. You will be prompted to create an **App-Level Token**. Click **Generate an app-level token and scopes**.
   - Give it a name (e.g. "socket-token").
   - Add the scope: `connections:write`.
   - Click **Generate** and copy the token (starts with `xapp-`). This is `SLACK_APP_TOKEN`.

---

## Step 3 — Add Bot OAuth Scopes

1. Go to **OAuth & Permissions** in the left sidebar.
2. Under **Scopes → Bot Token Scopes**, click **Add an OAuth Scope** and add:

| Scope | Purpose |
|---|---|
| `app_mentions:read` | Receive @mention events in channels |
| `channels:history` | Read messages in public channels |
| `groups:history` | Read messages in private channels |
| `im:history` | Read direct messages |
| `mpim:history` | Read multi-party DMs |
| `channels:read` | Get channel metadata |
| `users:read` | Resolve user display names |
| `chat:write` | Post messages |

---

## Step 4 — Subscribe to Bot Events

1. Go to **Event Subscriptions** in the left sidebar.
2. Toggle **Enable Events** to **On**.
3. Under **Subscribe to bot events**, click **Add Bot User Event** and add:

| Event | Description |
|---|---|
| `message.channels` | Messages in public channels |
| `message.groups` | Messages in private channels |
| `message.im` | Direct messages |
| `message.mpim` | Group DMs |

4. Click **Save Changes**.

---

## Step 5 — Install the App to Your Workspace

1. Go to **OAuth & Permissions**.
2. Click **Install to Workspace** at the top of the page.
3. Review permissions and click **Allow**.
4. Copy the **Bot User OAuth Token** (starts with `xoxb-`). This is `SLACK_BOT_TOKEN`.

---

## Step 6 — Get the Signing Secret

1. Go to **Basic Information** in the left sidebar.
2. Under **App Credentials**, find the **Signing Secret** and click **Show**.
3. Copy it. This is `SLACK_SIGNING_SECRET`.

---

## Step 7 — Find your channel or user ID

### Channel ID

1. In Slack, open the channel you want the bot to monitor.
2. Click the channel name at the top to open **Channel Details**.
3. Scroll to the bottom — the Channel ID is shown (starts with `C` for public, `G` for private).

### User ID (for DM routing)

1. Click any user's profile.
2. Click the three-dot menu → **Copy member ID**. Starts with `U`.

---

## Step 8 — Register the channel

Add `slack-ts` to your `store/channels.json`:

```json
{
  "channels": [
    {
      "id": "slack-ts",
      "enabled": true,
      "env": {
        "SLACK_BOT_TOKEN": "xoxb-...",
        "SLACK_SIGNING_SECRET": "...",
        "SLACK_APP_TOKEN": "xapp-..."
      }
    }
  ]
}
```

Optional trigger pattern (responds to channel messages matching this even without @mention):

```json
"env": {
  "SLACK_BOT_TOKEN": "xoxb-...",
  "SLACK_SIGNING_SECRET": "...",
  "SLACK_APP_TOKEN": "xapp-...",
  "TRIGGER_PATTERN": "^!bot"
}
```

---

## Step 9 — Register groups in netbot

```powershell
# Public/private channel
dotnet run --project src/netbot.App -- groups register `
  --jid    "C01234ABCDE@slack-ts" `
  --name   "slack-general" `
  --folder "slack-general" `
  --trigger ".*" `
  --requires-trigger false

# Direct message from a specific user
dotnet run --project src/netbot.App -- groups register `
  --jid    "U01234ABCDE@slack-ts.dm" `
  --name   "slack-dm-alice" `
  --folder "slack-dm-alice" `
  --trigger ".*" `
  --requires-trigger false
```

---

## Step 10 — Start netbot

```powershell
dotnet run --project src/netbot.App -- run
```

Watch the channel container:

```powershell
docker logs -f netbot-channel-slack-ts
```

Expected:

```
[slack-ts] Connected as netbot (U01234ABCDE) to Your Workspace
[slack-ts] state → connected
```

---

## Step 11 — Test the bot

- In a channel: **@mention** the bot with `@NetBot hello`  
- In a DM: send any message directly to the bot  
- If `TRIGGER_PATTERN` is set: messages matching the pattern in channels also trigger the bot

---

## Group / DM routing behaviour

| Chat type | Default behaviour | With `TRIGGER_PATTERN` |
|---|---|---|
| **Channel (public/private)** | Responds only to @mentions | Responds to @mentions **OR** pattern match |
| **Direct message (im)** | Always responds | Pattern ignored |

---

## Config reference

| Env var | Required | Description |
|---|---|---|
| `SLACK_BOT_TOKEN` | **Yes** | Bot OAuth token (starts with `xoxb-`). |
| `SLACK_SIGNING_SECRET` | **Yes** | App signing secret from Basic Information. |
| `SLACK_APP_TOKEN` | **Yes** | App-Level Token for Socket Mode (starts with `xapp-`). |
| `TRIGGER_PATTERN` | No | Regex to match channel messages without @mention. |
| `IPC_POLL_INTERVAL_MS` | No | Outbound IPC poll interval (ms). Default: `500`. |
| `STATUS_INTERVAL_MS` | No | How often the status file is written (ms). Default: `30000`. |
| `SLACK_LOG_LEVEL` | No | Bolt log level (`debug`, `info`, `warn`, `error`). Default: `error`. |

---

## IPC status file

```
data/ipc/channels/slack-ts/status/current.json
```

States: `starting` → `connected` or `failed`.

---

## Message formatting

Replies are sent with `mrkdwn: true`. Slack's mrkdwn syntax:

- `*bold*`, `_italic_`, `~strikethrough~`, `` `code` ``
- ` ```code block``` `
- `<https://example.com|link text>`

Messages longer than 4000 characters are chunked automatically.

> **Note**: Slack does not expose a typing indicator API for bots. Typing state is silently skipped.

---

## Troubleshooting

| Symptom | Solution |
|---|---|
| `invalid_auth` | Token wrong or expired. Reinstall app to workspace and copy new `xoxb-` token. |
| `no_token` | `SLACK_APP_TOKEN` missing or not set to `xapp-...` token. |
| `socket mode not enabled` | Go to Settings → Socket Mode and enable it. |
| `missing_scope` | Add the missing scope under OAuth & Permissions and reinstall the app. |
| Bot not in channel | Invite the bot to the channel with `/invite @NetBot`. |
| Bot does not respond to @mention | Check that `message.channels` event is subscribed and the app is reinstalled after adding it. |
| `409 Conflict` | App-Level Token reused in two running instances — stop the duplicate. |
| No agent response | Check `NETBOT_BOT_CONTAINER_IMAGE` and runtime credentials; verify group JID registration. |

---

## Re-installing after scope changes

Any time you add or remove Bot Token Scopes or Events, you must reinstall the app to the workspace (**OAuth & Permissions → Install to Workspace**). The `xoxb-` token remains the same unless you explicitly regenerate it.

---

## Security considerations

- `SLACK_BOT_TOKEN` and `SLACK_SIGNING_SECRET` grant app-level access to your workspace. Store them only in `channels.json` or environment variables — never commit to version control.
- Socket Mode uses an outbound WebSocket so no inbound port is exposed — this is safer than webhook mode in most network environments.
- Use `TRIGGER_PATTERN` (e.g. `^!bot`) to limit who can activate the agent in busy channels.

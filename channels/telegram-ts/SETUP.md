# Telegram Channel Setup (telegram-ts)

This guide walks you through creating a Telegram bot and connecting it to netbot via the `telegram-ts` channel skill. The skill uses [Telegraf](https://telegraf.js.org/) with long polling — no public webhook URL or port forwarding required.

## Overview

| Property | Value |
|---|---|
| Protocol | Telegram Bot API (long polling) |
| Authentication | Bot token from @BotFather |
| Port required | None |
| JID format | `{telegram-chat-id}@telegram-ts` |

---

## Prerequisites

- Docker installed and running
- A Telegram account
- netbot configured with a bot-container runtime image plus runtime credentials

---

## Step 1 — Create a Telegram bot with @BotFather

1. Open Telegram and search for **@BotFather** (the official bot creation account — blue checkmark).
2. Send `/start` to begin, then `/newbot`.
3. Choose a **name** (human-readable, e.g. "My NetBot") and a **username** (must end in `bot`, e.g. `mynetbot_bot`).
4. BotFather responds with your **HTTP API token**, which looks like:
   ```
   1234567890:ABCDEFghijklmnopqrstuvwxyz1234567
   ```
   This is your `TELEGRAM_BOT_TOKEN`. **Keep it secret.**
5. To retrieve the token later: `/mybots` → select your bot → **API Token**.

---

## Step 2 — Configure bot permissions for groups

By default, bots can only receive messages they are @mentioned in or direct messages. To receive **all** group messages (required if `TRIGGER_PATTERN` is set):

1. In BotFather, send `/mybots` → select your bot → **Bot Settings** → **Group Privacy**.
2. Set it to **Disabled** (the bot can read all group messages).

> If you only want the bot to respond when @mentioned, leave Group Privacy **Enabled**.

---

## Step 3 — Register the channel

Add `telegram-ts` to your `store/channels.json`:

```json
{
  "channels": [
    {
      "id": "telegram-ts",
      "enabled": true,
      "env": {
        "TELEGRAM_BOT_TOKEN": "1234567890:ABCDEFghijklmnopqrstuvwxyz1234567"
      }
    }
  ]
}
```

Optional — restrict group responses to a keyword:

```json
"env": {
  "TELEGRAM_BOT_TOKEN": "...",
  "TRIGGER_PATTERN": "^@mynetbot_bot|^hey bot"
}
```

---

## Step 4 — Find the chat ID

You need the Telegram **chat ID** to register groups.

### For a direct message chat

1. Start a conversation with your bot: `https://t.me/your_bot_username`.
2. Send any message.
3. Open in a browser:
   ```
   https://api.telegram.org/bot<YOUR_TOKEN>/getUpdates
   ```
4. Look for `"chat": { "id": 123456789 }` in the response — this is the DM chat ID (positive integer).

### For a group or supergroup

1. Add the bot to the group (search for it by username).
2. If Group Privacy is **Enabled**, make the bot an admin so it can read messages.
3. Send a message in the group.
4. Check `/getUpdates` — group IDs are **negative integers** (e.g. `-1001234567890`).

---

## Step 5 — Register groups in netbot

```powershell
# DM chat
dotnet run --project src/netbot.App -- groups register `
  --jid    "123456789@telegram-ts" `
  --name   "telegram-dm" `
  --folder "telegram-dm" `
  --trigger ".*" `
  --requires-trigger false

# Group chat
dotnet run --project src/netbot.App -- groups register `
  --jid    "-1001234567890@telegram-ts" `
  --name   "telegram-team" `
  --folder "telegram-team" `
  --trigger ".*" `
  --requires-trigger false
```

---

## Step 6 — Start netbot

```powershell
dotnet run --project src/netbot.App -- run
```

Watch the channel come up:

```powershell
# Check container logs
docker logs -f netbot-channel-telegram-ts

# Check IPC status
Get-Content data\ipc\channels\telegram-ts\status\current.json | ConvertFrom-Json
```

Expected output once connected:

```
[telegram-ts] state → connected as @mynetbot_bot in team "Your Workspace"
```

---

## Step 7 — Test the bot

- **DM**: Send a message directly to your bot.
- **Group**: @mention the bot in the group, or write a message matching `TRIGGER_PATTERN`.

---

## Group / DM routing behaviour

| Chat type | Default behaviour | With `TRIGGER_PATTERN` |
|---|---|---|
| **Private (DM)** | Always responds | Pattern ignored |
| **Group / Supergroup** | Responds only to @mentions | Responds to @mentions **OR** pattern match |

---

## Config reference

| Env var | Required | Description |
|---|---|---|
| `TELEGRAM_BOT_TOKEN` | **Yes** | Bot token from @BotFather. |
| `TRIGGER_PATTERN` | No | Regex to match group messages (in addition to @mentions). |
| `IPC_POLL_INTERVAL_MS` | No | Outbound IPC poll interval (ms). Default: `500`. |
| `STATUS_INTERVAL_MS` | No | How often the status file is written (ms). Default: `30000`. |

---

## IPC status file

```
data/ipc/channels/telegram-ts/status/current.json
```

States: `starting` → `connected` or `failed`.

```json
{
  "protocol": "1",
  "channelId": "telegram-ts",
  "state": "connected",
  "since": "2025-01-01T00:00:00Z",
  "details": null,
  "lastMessageAt": "2025-01-01T00:05:00Z",
  "errorCount": 0,
  "lastError": null
}
```

---

## Message formatting

The bot sends replies with `parse_mode: "Markdown"`. Telegraf handles basic Markdown:

- `*bold*`, `_italic_`, `` `code` ``, `[link](url)`
- Code blocks: `` ```language\ncode\n``` ``

Long replies are chunked at 4000 characters to stay within Telegram's API limits.

---

## Troubleshooting

| Symptom | Solution |
|---|---|
| `401 Unauthorized` | Token is wrong or has been revoked. Use `/mybots` in BotFather to regenerate. |
| `409 Conflict` | Another process is running with the same token. Stop the duplicate. |
| Bot does not respond in groups | Check Group Privacy setting in BotFather; ensure bot can read messages. |
| `403 Forbidden: bot was kicked` | Re-add the bot to the group. |
| Bot responds to @mentions but not `TRIGGER_PATTERN` | The pattern is case-sensitive by default; use `(?i)` prefix for case-insensitive matching. |
| No agent response | Check `NETBOT_BOT_CONTAINER_IMAGE` exists locally, runtime credentials are configured, and group JID registration is correct. |
| Container stays `starting` | `docker logs netbot-channel-telegram-ts` — look for connection errors. |

---

## Webhook vs long polling

The `telegram-ts` skill uses **long polling** (`bot.launch()`). This means:

- No public IP or HTTPS endpoint needed.
- Works behind NAT/firewalls.
- One bot token can only run one poller at a time (409 Conflict if started twice).

If you need webhook mode (e.g. for high-throughput production), consider switching to a Telegraf webhook configuration — though long polling is sufficient for most personal/team use cases.

---

## Security considerations

- The bot token grants full control over your bot. Store it only in `channels.json` or environment variables — never commit it to version control.
- Anyone who can find/message your bot can send messages. Use `TRIGGER_PATTERN` in public groups to require a keyword.
- Consider setting `bot.setMyCommands([])` to hide command hints from the Telegram UI if the bot should be invisible.

# Discord Channel Skill — Setup Guide

Everything you need to go from zero to a working Discord bot connected to the netbot agent.

---

## Discord Naming vs. netbot Naming

Discord uses different names for things than what netbot (and most bot tutorials) call them.
This table is your cheat sheet — refer back to it when filling in any config file.

| What it is | Discord calls it | netbot calls it | Where to find it |
|---|---|---|---|
| Your bot's ID | **Application ID** | `CLIENT_ID` | Developer Portal → General Information |
| Your bot's secret | **Token** (under Bot tab) | `BOT_TOKEN` | Developer Portal → Bot → Reset Token |
| A Discord server | **Server** (in the app) / **Guild** (in the API) | `GUILD_ID` | Right-click server name → Copy Server ID |
| A text channel's ID | **Channel ID** | used in `DISCORD_TEST_CHANNEL_JID` | Right-click channel → Copy Channel ID |

> **Why the confusion?** Discord's app shows "Server" everywhere, but their API calls it a "Guild".
> Bot documentation and libraries (including discord.js) always use "guild". The Developer Portal
> uses "Application ID" for what every bot tutorial calls "Client ID". They mean the same thing.

---

## Part 1: Create a Discord Account and Test Server

1. Go to [discord.com](https://discord.com) and create an account if you don't have one.
2. Download the Discord desktop app or use the web version (both work).
3. Create a test server:
   - Click the **+** button at the very bottom of the server list on the left sidebar
   - Choose **Create My Own** → **For me and my friends**
   - Give it a name (e.g. `netbot-test`) → **Create**

---

## Part 2: Enable Developer Mode

Developer Mode unlocks right-click menus that let you copy IDs. Without it you cannot get
the Channel ID or Server ID you need later.

1. Click the **gear icon** (⚙) in the bottom-left corner next to your username — this opens **User Settings**
2. Scroll down the left sidebar to **App Settings → Advanced**
3. Toggle **Developer Mode** to ON
4. Close settings (press Esc)

You will now see **Copy Server ID** and **Copy Channel ID** options when you right-click.

---

## Part 3: Create a Discord Bot Application

1. Go to [discord.com/developers/applications](https://discord.com/developers/applications)
   - Sign in with the same Discord account
2. Click **New Application** (top right) → give it a name → **Create**
3. You land on the **General Information** page. Copy the **Application ID**.
   - Discord calls this "Application ID". Everywhere else (including `.env.local`) it is called `CLIENT_ID`. They are the same thing.
4. Click **Bot** in the left sidebar
5. Click **Reset Token** → **Yes, do it!** → copy the token shown.
   - Discord calls this the "Token". In `.env.local` it is called `BOT_TOKEN`.
   - **This is the only time you can see this token.** Save it in a password manager now.
   - If you lose it, click Reset Token again to generate a new one (the old one stops working immediately).
6. On the same Bot page, scroll down to **Privileged Gateway Intents**. Enable both:
   - **Server Members Intent** — needed so the bot can see who is in the server
   - **Message Content Intent** — required to read message text (without this the bot sees empty messages)
7. Click **Save Changes** at the bottom

---

## Part 4: Invite the Bot to Your Test Server

The bot application exists but is not in any server yet. You need to invite it.

**Option A — Use the URL Generator (recommended)**

1. In the Developer Portal left sidebar, click **OAuth2** → **URL Generator**
2. Under **Scopes**, check: `bot` and `applications.commands`
3. Under **Bot Permissions** (appears after checking `bot`), check:
   - Read Messages / View Channels
   - Send Messages
   - Read Message History
   - Use Slash Commands
   - Connect *(voice)*
   - Speak *(voice)*
4. Scroll to the bottom — copy the generated URL
5. Open that URL in your browser → pick your test server → **Authorize** → complete the CAPTCHA

**Option B — Quick URL**

Replace `YOUR_CLIENT_ID` with your Application ID and open this in a browser:
```
https://discord.com/oauth2/authorize?client_id=YOUR_CLIENT_ID&scope=bot+applications.commands&permissions=522320
```

After authorizing, your bot will appear in your test server's member list (shown as offline until you run it).

---

## Part 5: Get Your IDs

You need two IDs. Both require Developer Mode from Part 2.

**Server ID (GUILD_ID)**
- In Discord, right-click the server name at the very top of the channel list
- Click **Copy Server ID**
- Discord calls this "Server ID" in the menu. In `.env.local` it is called `GUILD_ID` because that is what the Discord API calls it.

**Channel ID**
- In Discord, right-click any text channel name (e.g. `#general`)
- Click **Copy Channel ID**
- This is a number like `1234567890123456789`
- Your `DISCORD_TEST_CHANNEL_JID` will be this number followed by `@discord-ts`, e.g.:
  `1234567890123456789@discord-ts`

---

## Part 6: Choose a Runtime Credential Path

The bot-container bridge needs one supported runtime credential path to generate replies. The simplest options are:

1. Use GitHub Copilot auth for the bot container:
   ```powershell
   $env:COPILOT_GITHUB_TOKEN = "<github-token>"
   ```
2. Or use a direct BYOK provider credential such as:
   ```powershell
   $env:OPENAI_API_KEY = "<openai-key>"
   # or: $env:AZURE_OPENAI_API_KEY = "..."
   # or: $env:ANTHROPIC_API_KEY = "..."
   ```
3. Optional: if you want a repeatable local OpenAI-compatible BYOK endpoint for testing, configure and run the local harness:
   ```powershell
   cd x:\Projects\netbot\netbot
   Copy-Item .\functional\runtime-service-openai\.env.example .\functional\runtime-service-openai\.env.local
   notepad .\functional\runtime-service-openai\.env.local
   powershell -ExecutionPolicy Bypass -File .\functional\runtime-service-openai\run.ps1
   ```
   Then set `OPENAI_BASE_URL=http://127.0.0.1:5057/v1` alongside matching BYOK settings.

The local runtime service is optional. Use it only when you want a local OpenAI-compatible test harness.

---

## Part 7: Configure the Discord Test Environment

```powershell
cd x:\Projects\netbot\netbot\functional\llm-discord-ts
Copy-Item .env.example .env.local
notepad .env.local
```

Fill in these values using the IDs you collected above:

| Variable | What to put | Where it came from |
|---|---|---|
| `BOT_TOKEN` | Your bot token | Part 3, step 5 — Discord calls it "Token" under the Bot tab |
| `CLIENT_ID` | Your application ID | Part 3, step 3 — Discord calls it "Application ID" on General Information |
| `GUILD_ID` | Your server ID | Part 5 — Discord calls it "Server ID" in the right-click menu |
| `NETBOT_BOT_CONTAINER_IMAGE` | `netbot-bot:local` | Bot runtime image built locally |
| `COPILOT_GITHUB_TOKEN` or `GITHUB_TOKEN_FILE` | `<github-token>` or path to a token file | GitHub token for Copilot auth, or use BYOK provider vars in the shell instead |
| `DISCORD_TEST_CHANNEL_JID` | `<channel-id>@discord-ts` | Channel ID from Part 5 + `@discord-ts` suffix |

Leave `DISCORD_TEST_GROUP_FOLDER` as `discord-main`.

---

## Part 8: Register the Group

This is a one-time step that tells netbot which conversation folder handles messages from your Discord channel.

```powershell
cd x:\Projects\netbot\netbot
dotnet run --project src/netbot.App -- groups register `
    --jid    "<channel-id>@discord-ts" `
    --name   "discord-main" `
    --folder "discord-main" `
    --trigger ".*" `
    --requires-trigger false
```

Replace `<channel-id>` with the Channel ID from Part 5.

Verify it worked:
```powershell
dotnet run --project src/netbot.App -- groups list
```

You should see your JID (`<channel-id>@discord-ts`) in the output. If the list is empty, the bot will not respond to messages.

---

## Part 9: Run the Functional Test

Make sure the runtime from Part 6 is still running, then open a new terminal:

```powershell
cd x:\Projects\netbot\netbot\functional\llm-discord-ts
powershell -ExecutionPolicy Bypass -File .\run.ps1
```

The script will:
1. Build the `discord-ts` Docker container image (first run takes ~2 minutes; cached after that)
2. Register the group if not already registered
3. Start netbot with the discord channel skill
4. Poll until the bot reports `connected`
5. Print **"Ready - send a message in Discord to test the agent"**

---

## Part 10: Send a Test Message

In your Discord test server, go to the text channel you configured and either:

- **Mention the bot by name**: `@YourBotName what is 2 + 2?`
- **Use a slash command**: type `/` and pick one from the list (e.g. `/status`)

> To mention the bot: type `@` then start typing the bot's name as it appears in the member list.
> The bot's name is whatever you named the application in Part 3, step 2.

The agent should respond within a few seconds.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| Bot appears offline in the server | The container is not running. Check `docker logs netbot-channel-discord-ts` |
| Container stays in `starting` state | Same — run `docker logs netbot-channel-discord-ts` for the error |
| `TOKEN_INVALID` in container logs | Regenerate the token in Developer Portal → Bot → Reset Token; update `BOT_TOKEN` in `.env.local` |
| Slash commands do not appear | With `GUILD_ID` set they appear instantly. Without it, global commands take up to 1 hour. |
| Bot is online but no reply | Run `dotnet run --project src/netbot.App -- groups list` — if the list is empty, re-run Part 8 |
| `Missing Access` error | Re-invite the bot using the URL in Part 4 — you may have missed a permission |
| Messages reach the bot but no agent reply | Check that one supported runtime credential path is configured for the test process and that the bot container can authenticate |
| Local BYOK provider not responding | If you chose the optional local provider path, check `Invoke-RestMethod -Uri http://127.0.0.1:5057/health` and verify `OPENAI_BASE_URL` points to `http://127.0.0.1:5057/v1` |
| `Message Content Intent` missing | Go to Developer Portal → Bot → Privileged Gateway Intents → enable Message Content Intent → Save |

---

## Architecture Overview

```
Discord app (you type a message)
    |
    v
discord-ts container  (discord.js bot running in Docker)
    |   writes  data/ipc/channels/discord-ts/inbound/{ts}-{uuid}.json
    v
netbot run loop  (ChannelIpcBridge reads inbound files every 3 seconds)
    |   stores message, looks up registered group, calls agent runtime
    v
Agent Runtime  (bot-container bridge using Copilot or a supported BYOK provider)
    |   returns reply text
    v
netbot  (writes data/ipc/channels/discord-ts/outbound/{ts}-{uuid}.json)
    |
    v
discord-ts container  (polls outbound folder every 500 ms, sends to Discord)
    |
    v
Discord app  (bot reply appears in the channel)
```


1. Go to [discord.com](https://discord.com) and create an account if you don't have one.
2. Download the Discord desktop app or use the web version.
3. Create a test server:
   - Click the **+** button at the bottom of the server list on the left sidebar
   - Choose **Create My Own** → **For me and my friends**
   - Give it a name (e.g. `netbot-test`) → **Create**

---

## Part 2: Enable Developer Mode

You need this to copy IDs.

1. Open **User Settings** (gear icon bottom-left)
2. Go to **App Settings → Advanced**
3. Toggle **Developer Mode** ON

---

## Part 3: Create a Discord Bot Application

1. Go to [discord.com/developers/applications](https://discord.com/developers/applications)
2. Click **New Application** → give it a name (e.g. `netbot`) → **Create**
3. On the **General Information** page, copy the **Application ID** — this is your `CLIENT_ID`
4. Click **Bot** in the left sidebar
5. Click **Reset Token** → confirm → copy the token — this is your `BOT_TOKEN`
   - **Save this token somewhere safe. You cannot see it again.**
6. On the same Bot page, scroll down to **Privileged Gateway Intents** and enable:
   - **Server Members Intent**
   - **Message Content Intent**
7. Click **Save Changes**

---

## Part 4: Invite the Bot to Your Test Server

1. In the Developer Portal, click **OAuth2** in the left sidebar → **URL Generator**
2. Under **Scopes**, check: `bot` and `applications.commands`
3. Under **Bot Permissions**, check:
   - Send Messages
   - Read Messages / View Channels
   - Read Message History
   - Use Slash Commands
   - Connect (voice)
   - Speak (voice)
4. Copy the generated URL at the bottom and open it in your browser
5. Select your test server from the dropdown → **Authorize**

Alternatively, use this URL directly (replace `CLIENT_ID`):
```
https://discord.com/oauth2/authorize?client_id=<CLIENT_ID>&scope=bot+applications.commands&permissions=522320
```

---

## Part 5: Get Your IDs

In Discord with Developer Mode enabled:

| What | How |
|---|---|
| **Server ID** (GUILD_ID) | Right-click the server name → **Copy Server ID** |
| **Channel ID** | Right-click a text channel → **Copy Channel ID** |

---

## Part 6: Choose a Runtime Credential Path

The bot-container bridge needs one supported runtime credential path to send replies.

1. Use GitHub Copilot auth:
   ```powershell
   $env:COPILOT_GITHUB_TOKEN = "<github-token>"
   ```
2. Or use a direct BYOK provider credential:
   ```powershell
   $env:OPENAI_API_KEY = "<openai-key>"
   # or: $env:AZURE_OPENAI_API_KEY = "..."
   # or: $env:ANTHROPIC_API_KEY = "..."
   ```
3. Optional: if you want a repeatable local OpenAI-compatible BYOK endpoint for testing, configure and run the local harness:
   ```powershell
   cd x:\Projects\netbot\netbot
   Copy-Item .\functional\runtime-service-openai\.env.example .\functional\runtime-service-openai\.env.local
   notepad .\functional\runtime-service-openai\.env.local
   powershell -ExecutionPolicy Bypass -File .\functional\runtime-service-openai\run.ps1
   ```
   Then set `OPENAI_BASE_URL=http://127.0.0.1:5057/v1` alongside matching BYOK settings.

The local runtime service is optional. Use it only when you want a local OpenAI-compatible test harness.

---

## Part 7: Configure the Discord Test Environment

```powershell
cd x:\Projects\netbot\netbot\functional\llm-discord-ts
Copy-Item .env.example .env.local
notepad .env.local
```

Fill in these values:

| Variable | Value |
|---|---|
| `BOT_TOKEN` | From Part 3, step 5 |
| `CLIENT_ID` | From Part 3, step 3 |
| `GUILD_ID` | From Part 5 |
| `NETBOT_BOT_CONTAINER_IMAGE` | `netbot-bot:local` |
| `COPILOT_GITHUB_TOKEN` | Valid GitHub token for Copilot auth, or use BYOK provider variables in the shell instead |
| `DISCORD_TEST_CHANNEL_JID` | `<channel-id>@discord-ts` (channel ID from Part 5) |

Leave `DISCORD_TEST_GROUP_FOLDER` as `discord-main`.

---

## Part 8: Register the Group

This maps the Discord channel to a netbot conversation folder. Run once:

```powershell
cd x:\Projects\netbot\netbot
dotnet run --project src/netbot.App -- groups register `
    --jid    "<channel-id>@discord-ts" `
    --name   "discord-main" `
    --folder "discord-main" `
    --trigger ".*" `
    --requires-trigger false
```

Replace `<channel-id>` with your Discord channel ID from Part 5.

Verify it worked:
```powershell
dotnet run --project src/netbot.App -- groups list
```

You should see your JID listed.

---

## Part 9: Run the Functional Test

Make sure the runtime service from Part 6 is still running, then:

```powershell
cd x:\Projects\netbot\netbot\functional\llm-discord-ts
powershell -ExecutionPolicy Bypass -File .\run.ps1
```

The script will:
1. Build the `discord-ts` Docker container image
2. Start netbot with the discord channel skill
3. Wait until the bot reports `connected`
4. Print **"Ready - send a message in Discord to test the agent"**

---

## Part 10: Send a Test Message

In your Discord test server, in the text channel you configured:

- **Mention the bot**: `@YourBotName what is 2 + 2?`
- Or use a **slash command**: `/status`

The bot will respond within a few seconds.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| Container stays in `starting` state | Run `docker logs netbot-channel-discord-ts` |
| `TOKEN_INVALID` error in container logs | Regenerate the bot token in the Developer Portal; update `.env.local` |
| Slash commands don't appear | Wait up to 1 hour for global registration, or set `GUILD_ID` in `.env.local` for instant guild-scoped registration |
| Bot is online but no response | Run `dotnet run --project src/netbot.App -- groups list` and confirm the JID is registered |
| `Missing Access` error | Re-invite the bot using the URL in Part 4 with correct permissions |
| Runtime health check fails | Make sure the OpenAI runtime is running (`.\functional\runtime-service-openai\run.ps1`) |
| `OPENAI_API_KEY` error | Check your key in `functional\runtime-service-openai\.env.local` |

---

## Architecture Overview

```
Discord (user message)
    |
    v
discord-ts container (discord.js bot)
    |  writes JSON to data/ipc/channels/discord-ts/inbound/
    v
netbot run loop (ChannelIpcBridge)
    |  reads inbound files, stores message, calls agent runtime
    v
Agent Runtime (OpenAI / http://127.0.0.1:5057/run)
    |  returns response
    v
netbot (writes JSON to data/ipc/channels/discord-ts/outbound/)
    |
    v
discord-ts container (polls outbound, sends to Discord)
    |
    v
Discord (bot reply)
```

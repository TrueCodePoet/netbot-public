# Discord-TS Functional LLM Test

End-to-end test that wires up the `discord-ts` channel skill to the netbot agent runtime and verifies real message exchange via Discord.

## Prerequisites

### 1. Create a Discord bot application

1. Go to the [Discord Developer Portal](https://discord.com/developers/applications) and click **New Application**.
2. Name it (e.g. "netbot-test") and open the **Bot** tab.
3. Click **Reset Token** and copy the bot token — this is `BOT_TOKEN`.
4. The **Application ID** on the *General Information* tab is `CLIENT_ID`.
5. Under **Bot → Privileged Gateway Intents**, enable:
   - **Message Content Intent**
   - **Server Members Intent** (for voice member lookups)

### 2. Invite the bot to a test server

Replace `CLIENT_ID` in the URL below and open it in a browser:

```
https://discord.com/oauth2/authorize?client_id=<CLIENT_ID>&scope=bot+applications.commands&permissions=522320
```

The permissions integer `522320` grants: Send Messages, Read Messages/View Channels, Read Message History, Use Slash Commands, Connect (voice), Speak (voice).

### 3. Get the test channel ID

In Discord, enable **User Settings → Advanced → Developer Mode**, then right-click the text channel you want to test with and copy the **Channel ID**.

### 4. Configure the test environment

```powershell
Copy-Item .env.example .env.local
# Edit .env.local with your values
notepad .env.local
```

| Variable | Where to find it |
|---|---|
| `BOT_TOKEN` | Discord Developer Portal → Bot → Reset Token |
| `CLIENT_ID` | Discord Developer Portal → General Information → Application ID |
| `GUILD_ID` | Right-click the server name → Copy Server ID |
| `NETBOT_BOT_CONTAINER_IMAGE` | Bot runtime container image (for example `netbot-bot:local`) |
| `COPILOT_GITHUB_TOKEN` or `GITHUB_TOKEN_FILE` | GitHub token for Copilot SDK auth, or use BYOK vars instead |
| `DISCORD_TEST_CHANNEL_JID` | `<channel-id>@discord-ts` |

### 5. Run the functional test

```powershell
./run.ps1
```

The script will:
1. Load `.env.local`
2. Build the `discord-ts` container image (`netbot-channel-discord-ts:local`)
3. Auto-register the test group folder in the netbot SQLite store
4. Start `netbot run`
5. Poll `data/ipc/channels/discord-ts/status/current.json` until the bot reports `connected`
6. Print **"Ready — send a message in Discord to test"**

Send a message mentioning the bot (or any message in a DM) and verify the agent responds.

## Troubleshooting

| Symptom | Fix |
|---|---|
| `DISCORD_JS_ERROR: Missing Access` | Re-invite bot with correct permissions |
| Container stays in `starting` state | Check `docker logs netbot-channel-discord-ts` |
| Slash commands don't appear | Wait up to 1h for global commands. Set `GUILD_ID` for instant registration. |
| `TOKEN_INVALID` | Regenerate bot token; ensure no leading/trailing spaces in `.env.local` |
| No response from agent | Check `NETBOT_BOT_CONTAINER_IMAGE` exists locally, runtime credentials are configured, and the group is registered |

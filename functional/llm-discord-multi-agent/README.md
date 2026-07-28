# Discord Multi-Agent Functional Test

End-to-end functional test for the autonomous multi-agent spawning flow over Discord:

1. **You** send a message in Discord asking the bot to run two parallel tasks.
2. **Parent agent** spawns two sub-agents (`worker-1`, `worker-2`) via `spawn-agent.ts`.
3. **Worker agents** complete their tasks and call `notify-parent.ts` to report back.
4. **Parent agent** relays each update to you in Discord as it arrives.
5. **You** can ask "what's the status?" at any point; the parent checks `check-agent-status.ts` for each worker.

This test validates the complete multi-agent IPC pipeline:
- `spawn_agent` task → sub-agent registration → queue wake
- `notify_parent` task → parent queue wake → Discord reply
- `check-agent-status.ts` → `status.json` polling → Discord status report

## Prerequisites

### Same as the basic Discord test

See [`../llm-discord-ts/README.md`](../llm-discord-ts/README.md) for full Discord bot setup instructions. You need:

- A Discord bot with Message Content Intent enabled
- The bot invited to a test server
- A test channel ID

### Additional requirements

- **Bot container image** — the parallel agent tools require the bot container runtime.
  Set `NETBOT_BOT_CONTAINER_IMAGE` in `.env.local`.
- **Runtime credentials** — set either `COPILOT_GITHUB_TOKEN` or a BYOK combination such as
  `OPENAI_API_KEY` + `OPENAI_MODEL` (and `OPENAI_BASE_URL` if you are using a local provider).

## Setup

```powershell
Copy-Item .env.example .env.local
notepad .env.local
```

| Variable | Value |
|---|---|
| `BOT_TOKEN` | Discord bot token |
| `CLIENT_ID` | Discord application ID |
| `GUILD_ID` | Optional, for instant slash command registration |
| `DISCORD_TEST_CHANNEL_JID` | `<channel-id>@discord-ts` |
| `NETBOT_BOT_CONTAINER_IMAGE` | Bot runtime container image (e.g. `netbot-bot:local`) |
| `COPILOT_GITHUB_TOKEN` | GitHub token for Copilot SDK auth, or leave unset when using BYOK |
| `OPENAI_API_KEY` | Optional BYOK credential for OpenAI-compatible providers |
| `OPENAI_MODEL` | Optional BYOK model name |
| `OPENAI_BASE_URL` | Optional base URL for a local OpenAI-compatible provider |

## Run

```powershell
./run.ps1
```

Once connected, send one of these test messages in Discord:

```
Spawn two agents: have agent-1 summarise the top 3 benefits of TypeScript and 
agent-2 summarise the top 3 drawbacks. Report back when both are done.
```

Expected sequence:
1. Bot replies: "spawning two agents..."
2. Bot replies again when worker-1 finishes (TypeScript benefits)
3. Bot replies again when worker-2 finishes (TypeScript drawbacks)

Then try a status query:
```
What is the current status of the two worker agents?
```

Expected: bot calls `check-agent-status.ts` for each worker and reports `idle` (done) or `running` (still busy).

## Automated validation mode

Pass `-Auto` to run a scripted sequence without manual Discord interaction:

```powershell
./run.ps1 -Auto
```

Requires `DISCORD_TEST_CHANNEL_ID` (raw channel ID, not the `@discord-ts` JID) to be set so
the script can post messages via the Discord REST API and poll for replies.

## Troubleshooting

| Symptom | Likely cause |
|---|---|
| Workers spawn but never report back | `NETBOT_DATA_DIR` / `NETBOT_GROUP_FOLDER` not passed to container — run `./run.ps1 -DiagnoseEnv` to print resolved container env |
| Parent gets no notification | `data/ipc/<subFolder>/tasks/` not mounted — check container mount list in logs |
| `check-agent-status.ts` returns `ok:false` | Sub-agent never started a turn (no `status.json`); check `groups/<subFolder>/status.json` on host |
| Bot never responds to discord trigger | Check `NETBOT_BOT_CONTAINER_IMAGE` is set and the image exists locally |

# Local Development Guide

This guide covers the supported local development flows for netbot: the JSON-driven local server plane, direct `dotnet run` inner-loop work, Docker-based deployment checks, and focused functional tests.

---

## Prerequisites

- .NET 10 SDK (`dotnet --version` ≥ 10.0)
- Node.js 22+ and `tsx` (for TypeScript skills and MCP tools): `npm install -g tsx`
- Docker Desktop (for containerized modes and functional tests)
- One supported runtime credential path:
  - `COPILOT_GITHUB_TOKEN`, or
  - a BYOK provider key such as `OPENAI_API_KEY`, `AZURE_OPENAI_API_KEY`, or `ANTHROPIC_API_KEY`, or
  - a local OpenAI-compatible endpoint with matching BYOK settings

---

## Preferred operator path — JSON-driven local server plane

This is the primary local operator path for the current product. `server-plane.local.json` is the source of truth for the local API, web UI, channel endpoints, route bindings, registered agents, and per-agent runtime overrides.

The checked-in stack demonstrates the mixed-runtime baseline directly:

- `JarvisAgent` on `claude-cli` with `claude-opus-4-1`
- `SteveJobsAgent` on `copilot-sdk` with `gpt-5.4`

Start or recycle the full plane from repo root:

```powershell
docker build -f .\containers\bot\Dockerfile -t netbot-bot:local .
powershell -ExecutionPolicy Bypass -File .\scripts\restart-local-plane.ps1
```

What the script does:

- loads `server-plane.local.json` plus any `envFiles`
- publishes and starts `netbot.Api`, `netbot.Web`, and `netbot.App` from `build/runtime-bin/`
- reconciles channel endpoints, route bindings, and group runtime overrides
- exports `GITHUB_TOKEN_FILE` into the host/runtime environment when `runtime.githubTokenFile` is configured
- waits for API, web, and channel health before returning

Use the runtime page at `http://127.0.0.1:5256/runtime` to confirm effective engine/model selection after startup. The page is driven by `/api/runtime`, so it is the fastest way to verify that Jarvis and Steve are both live on separate runtimes at the same time.

The stack file is intentionally operator-editable. Common changes:

- update host defaults under `runtime`
- pin per-agent `engine`, `model`, or `botRuntimeImage` under each `agents[*].runtime`
- add or remove channel endpoints and webhook sources under `communications`

Use this flow instead of the older persona-specific Discord launchers. Those one-off harnesses have been consolidated into the server-plane pattern to keep the repo surface smaller and the runtime configuration visible in one place.

## Option 1 — dotnet run (fastest iteration)

Use this for inner-loop code iteration when you do not need the full API/web/channel topology.

Everything is stored under the repo root by default:

```powershell
# Configure the bot-container runtime image and one supported credential path.
$env:NETBOT_BOT_CONTAINER_IMAGE = "netbot-bot:local"
$env:COPILOT_GITHUB_TOKEN = "ghp_..."

# Or resolve the same runtime credential from a mounted or local file.
# $env:COPILOT_GITHUB_TOKEN_FILE = "C:\secrets\copilot-github-token.txt"
# $env:GITHUB_TOKEN_FILE = "C:\secrets\github-token.txt"

# Or use BYOK against an OpenAI-compatible endpoint.
# $env:OPENAI_API_KEY = "sk-..."
# $env:OPENAI_API_KEY_FILE = "C:\secrets\openai-api-key.txt"
# $env:OPENAI_BASE_URL = "http://localhost:5057/v1"
# $env:OPENAI_MODEL = "gpt-4.1-mini"

dotnet run --project src/netbot.App -- run
```

Runtime credentials support both direct environment variables and companion `*_FILE` variables. Use the file-backed form in container deployments so the control plane can read from a mounted secret file and inject the resolved value into the bot container without storing secret material in SQLite.

To isolate data from the repo directory, set `NETBOT_DATA_DIR`:

```powershell
$env:NETBOT_DATA_DIR = "$env:TEMP\netbot-dev"
dotnet run --project src/netbot.App -- run
```

All runtime files (`groups/`, `store/`, `data/`) are created under `NETBOT_DATA_DIR`.

### Quick commands

```powershell
# Check configuration
dotnet run --project src/netbot.App -- doctor --json

# Check runtime readiness and credential state
dotnet run --project src/netbot.App -- runtime status --json

# Run a single agent turn without inbound traffic
dotnet run --project src/netbot.App -- runtime turn --prompt "hello" --json

# Inspect and reset the persisted runtime session for a group
dotnet run --project src/netbot.App -- runtime session status --group-folder main --json
dotnet run --project src/netbot.App -- runtime session reset --group-folder main --json

# Register a group
dotnet run --project src/netbot.App -- groups register \
  --jid "group@example.com" --name "dev" --folder "dev" \
  --trigger ".*" --requires-trigger false

# List registered groups
dotnet run --project src/netbot.App -- groups list --json
```

### Control plane API and web

For the current secure baseline, start the API with explicit bootstrap and signing secrets:

```powershell
$env:NETBOT_DATA_DIR = "$env:TEMP\netbot-dev"
$env:NETBOT_CONTROL_BOOTSTRAP_TOKEN = "replace-with-a-long-random-bootstrap-token"
$env:NETBOT_CONTROL_JWT_SIGNING_KEY = "replace-with-a-long-random-signing-key-at-least-32-chars"

dotnet run --project src/netbot.Api
dotnet run --project src/netbot.Web
```

Current behavior:

- the install bootstrap token and JWT signing key still live in deployment secrets
- first run should call `GET /api/setup/status` and then `POST /api/setup/bootstrap-admin`
- the persisted admin bootstrap token is stored hashed in SQLite
- JWT access tokens are then minted from the persisted admin bootstrap token
- runtime credentials should stay in environment variables or mounted secret files such as `COPILOT_GITHUB_TOKEN_FILE`, `GITHUB_TOKEN_FILE`, `OPENAI_API_KEY_FILE`, `AZURE_OPENAI_API_KEY_FILE`, or `ANTHROPIC_API_KEY_FILE`

Agent clients:

- issue agent access keys from the admin API
- agents call `/agent-api/agents/{agentId}/config` to pull hub-managed configuration
- agents call `/agent-api/agents/{agentId}/heartbeat` to report liveness and runtime session state

### Public local hosting behind a reverse proxy

For a local-but-public deployment behind Traefik or another reverse proxy, keep the API private and expose only the web app on the LAN:

```powershell
# Private control API on loopback only
$secretPath = Join-Path $PWD 'build\review-secrets\github-token.txt'
$env:NETBOT_DATA_DIR = $PWD.Path
$env:NETBOT_CONTROL_BOOTSTRAP_TOKEN = 'replace-with-a-long-random-bootstrap-token'
$env:NETBOT_CONTROL_JWT_SIGNING_KEY = 'replace-with-a-long-random-signing-key-at-least-32-chars'
$env:NETBOT_CONTROL_BIND = '127.0.0.1'
$env:NETBOT_CONTROL_PORT = '5225'
$env:NETBOT_BOT_CONTAINER_IMAGE = 'netbot-bot:local'
$env:GITHUB_TOKEN_FILE = $secretPath
dotnet run --no-launch-profile --project .\src\netbot.Api\netbot.Api.csproj

# Public web frontend on the LAN IP / all interfaces
$env:NETBOT_CONTROL_API_BASE_URL = 'http://127.0.0.1:5225/'
$env:NETBOT_WEB_BOOTSTRAP_TOKEN = 'replace-with-a-long-random-admin-bootstrap-token'
$env:ASPNETCORE_URLS = 'http://0.0.0.0:5256'
dotnet run -c Release --no-launch-profile --project .\src\netbot.Web\netbot.Web.csproj

# Runtime / channels host
$env:NETBOT_DATA_DIR = $PWD.Path
$env:NETBOT_BOT_CONTAINER_IMAGE = 'netbot-bot:local'
$env:NETBOT_CONTAINER_IMAGE = 'netbot:latest'
$env:GITHUB_TOKEN_FILE = $secretPath
dotnet run --no-launch-profile --project .\src\netbot.App\netbot.App.csproj -- run
```

Recommended shape:

- `netbot.Api` stays on `127.0.0.1:5225`
- `netbot.Web` listens on `0.0.0.0:5256` or the machine LAN IP
- the reverse proxy targets `http://<lan-ip>:5256`
- do not expose the control API directly through the reverse proxy

To restart that exact stack without manually hunting down stale `dotnet` processes, use:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\restart-local-public.ps1
```

The script:

- stops existing `netbot.Api`, `netbot.Web`, and `netbot.App` processes launched from this repo
- restarts them in the known-good local public hosting shape
- writes logs to `build/runtime-logs/`
- waits for the API and web frontend to respond before returning

If the public page renders unstyled or the browser console shows `500` for hashed assets such as `netbot.Web.styles.css`, `_framework/blazor.web.js`, or `ReconnectModal.razor.js`, the web host was started without static web assets enabled for that runtime mode. The current host enables static web assets in `Program.cs`, but you still need to restart the web app after pulling the fix.

If you start the web app from a shell whose working directory is not `src/netbot.Web`, prefer an absolute `--project` path or change into the project directory first. This avoids drift between shells that are currently sitting in unrelated folders such as a reverse-proxy repo.

### Application pool lifecycle

For the local public hosting shape, treat these long-running processes as the application pools:

- `netbot.Api`
- `netbot.Web`
- `netbot.App`

Preferred lifecycle commands:

```powershell
# Start the full local public stack in the known-good shape.
powershell -ExecutionPolicy Bypass -File .\scripts\start-local-public.ps1

# Stop the full local public stack and remove any detached channel containers.
powershell -ExecutionPolicy Bypass -File .\scripts\stop-local-public.ps1

# Recycle all three processes and restart channel sidecars from a clean state.
powershell -ExecutionPolicy Bypass -File .\scripts\restart-local-public.ps1
```

Operational notes:

- `start-local-public.ps1` is safe to use as the default operator entrypoint. It delegates to the same known-good startup path as the restart script.
- `stop-local-public.ps1` stops the three local application pools, shuts down `dotnet` build servers, removes `netbot-channel-*` containers, and clears stale channel status files.
- `restart-local-public.ps1` additionally rebuilds the Discord channel image when Discord credentials are configured and waits for the API and web health endpoints unless `-SkipHealthChecks` is supplied.

The three scripts accept the same core parameters as the restart flow, including `-DataDir`, `-SecretPath`, `-BotImage`, `-ContainerImage`, `-ApiBind`, `-ApiPort`, and `-WebPort`.

Channel-side lifecycle is managed separately through the `channels` CLI once `netbot.App` is running:

```powershell
dotnet run --project .\src\netbot.App -- channels list
dotnet run --project .\src\netbot.App -- channels enable --id discord-ts
dotnet run --project .\src\netbot.App -- channels restart --id discord-ts
dotnet run --project .\src\netbot.App -- channels disable --id discord-ts
dotnet run --project .\src\netbot.App -- channels logs --id discord-ts
```

### Latency and streaming tuning

The runtime now defaults to a lower-latency shape than the original demo configuration:

- `NETBOT_RUN_LOOP_DELAY_MS=350` by default for the main app loop
- `NETBOT_MESSAGE_DEBOUNCE_MS=250` by default for burst coalescing per group
- `IPC_POLL_INTERVAL_MS=150` by default inside channel sidecars

You can override those when a channel needs different behavior:

```powershell
$env:NETBOT_RUN_LOOP_DELAY_MS = '200'
$env:NETBOT_MESSAGE_DEBOUNCE_MS = '150'
$env:IPC_POLL_INTERVAL_MS = '100'
```

Be conservative with those values. Lower numbers reduce perceived latency but increase CPU wakeups and can fragment multi-message bursts into separate turns.

For richer progress updates during slow turns, netbot can emit lightweight status messages derived from agent stream events:

```powershell
$env:NETBOT_STREAMING_STATUS_MODE = 'basic'   # default unless explicitly disabled
# $env:NETBOT_STREAMING_STATUS_MODE = 'off'
$env:NETBOT_STREAMING_STATUS_DELAY_MS = '1200'
$env:NETBOT_STREAMING_STATUS_MIN_INTERVAL_MS = '1800'
$env:NETBOT_STREAMING_STATUS_MAX_MESSAGES = '2'
```

Current behavior is intentionally conservative:

- it does not stream token-by-token partial text across channels
- it sends at most a small number of progress updates such as `netbot is thinking...` or `netbot is using tools...`
- the final answer still arrives as a normal single reply

That model adds value on messaging channels because most of them do not support reliable message editing. Status updates improve perceived responsiveness without turning the chat transcript into a stream of partial fragments.

### Runtime operator workflow

Use the runtime commands in this order when you are debugging session continuity or validating credentials:

```powershell
# 1. Confirm the runtime is actually ready.
dotnet run --project src/netbot.App -- runtime status --json

# 2. Inspect any persisted session state for the group you care about.
dotnet run --project src/netbot.App -- runtime session status --group-folder main --json

# 3. Start a clean turn if you suspect session drift.
dotnet run --project src/netbot.App -- runtime session reset --group-folder main --json
dotnet run --project src/netbot.App -- runtime turn --group-folder main --chat-jid main@g.us --prompt "hello" --json

# 4. Force a fresh session without clearing the on-disk workspace.
dotnet run --project src/netbot.App -- runtime turn --group-folder main --chat-jid main@g.us --new-session --prompt "hello again" --json
```

`runtime turn` reuses the stored session for the target group by default. Use `--new-session` when you want a fresh conversation and `--no-persist-session` when you want an ephemeral probe that does not update stored session state.

If `runtime turn` or the operator chat surface reports `Session not found`, the stored session id is stale relative to the runtime backend. Reset it with `runtime session reset` or retry with `--new-session`.

---

## Option 2 — dotnet run with NETBOT_DATA_DIR + BYOK runtime service

This is the recommended focused functional path when you want a real LLM response without the full local server plane.

1. Copy and fill in environment files:

```powershell
Copy-Item functional\.env.example functional\.env.local
Copy-Item functional\runtime-service-openai\.env.example functional\runtime-service-openai\.env.local
```

2. Run the one-command local workflow:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1
```

This starts a local OpenAI-compatible provider, runs netbot against the bot-container Copilot SDK bridge, and writes verification artifacts to `build/functional-llm/`.

For deterministic reruns:

```powershell
# Clear sessions before run
.\functional\run-local.ps1 -ClearSessions

# Cleanup residual listeners from a prior run
.\functional\run-local.ps1 -Cleanup
```

---

## Option 3 — Docker Compose (production-equivalent)

Build and run all three images locally:

```powershell
# Build images
scripts/deploy.ps1

# Run with a local data volume
docker compose -f dist/docker-compose.yml \
  -e OPENAI_API_KEY_FILE=/run/secrets/openai_api_key \
  up -d

# Verify health
Invoke-RestMethod http://localhost:5057/health

# Stop
docker compose -f dist/docker-compose.yml down
```

### Environment

Create a `.env` next to `docker-compose.yml`:

```
OPENAI_API_KEY_FILE=/run/secrets/openai_api_key
ANTHROPIC_API_KEY_FILE=     # optional
NETBOT_GATEWAY_PORT=5057
NETBOT_BOT_EXECUTION_MODE=container
NETBOT_CONTAINER_GUARD_MODE=non-main
NETBOT_SUBAGENT_MEMORY_LIMIT=512m
NETBOT_SUBAGENT_CPU_LIMIT=0.5
```

Then: `docker compose --env-file .env -f dist/docker-compose.yml up -d`

When you use Docker secrets or bind-mounted secret files, prefer the `*_FILE` variables over plain env values. The control plane resolves the file contents once and passes the secret into the runtime container without writing it to the database.

---

## Option 4 — Containerized bot (DinD)

Runs the bot itself inside a container for isolation parity with production.

```powershell
$env:NETBOT_BOT_EXECUTION_MODE = "container"
$env:NETBOT_DIND_MODE = "socket"           # uses Docker Desktop daemon
$env:NETBOT_SKILL_EXECUTION_MODE = "container"

dotnet run --project src/netbot.App -- run
```

> On Windows, Docker DinD uses the named pipe `//./pipe/docker_engine` by default.
> If the pipe is unreachable from inside the container, use TCP:
> `$env:NETBOT_DIND_SOCKET = "tcp://host.docker.internal:2375"`

---

## Running tests

```powershell
# Unit + integration (all projects)
dotnet test

# Infrastructure only (fast)
dotnet test tests/netbot.Infrastructure.Tests/

# With coverage
dotnet test --collect:"XPlat Code Coverage"
```

Functional workflow tests (requires Docker + OpenAI key):

```powershell
# Standard LLM flow
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1

# Multi-turn
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1

# Skills
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions
```

Full test documentation: `docs/functional-tests.md`

---

## Folder structure (data)

```
$NETBOT_DATA_DIR/         ← root (defaults to cwd)
  groups/
    main/
      CLAUDE.md           ← agent instructions
    sub-main-researcher/  ← ephemeral sub-agent (created by spawn_agent IPC)
  store/
    messages.db           ← SQLite: messages + registered groups + tasks + sessions
  data/
    ipc/
      main/
        messages/         ← inbound IPC messages
        tasks/            ← IPC task requests (spawn_agent, schedule_task, etc.)
  channels/               ← channel manifests
  skills/                 ← user-provided skills
```

---

## Debugging IPC

Drop a JSON file into `$NETBOT_DATA_DIR/data/ipc/{groupFolder}/tasks/` to inject a task without a running channel:

```json
{
  "type": "schedule_task",
  "taskId": "debug-task-1",
  "cron": "* * * * *",
  "prompt": "print the time"
}
```

The file is picked up on the next IPC watcher tick (default: 2 s interval).

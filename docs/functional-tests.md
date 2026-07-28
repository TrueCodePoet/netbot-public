# Functional Tests

This guide summarizes the functional test scripts in `functional/` and when to use them.

## Quick map

- `server-plane.local.json` + `scripts/restart-local-plane.ps1`: primary local multi-runtime validation flow with API, web UI, channels, and per-agent runtime overrides.
- `functional/run-local.ps1`: one-command local orchestrator that starts the local runtime service if needed and runs the LLM workflow.
- `functional/llm/run.ps1`: single-turn LLM validation (runtime-backed, artifact output).
- `functional/llm/run-true-workflow.ps1`: true multi-turn validation (session continuity).
- `functional/llm/run-skills-llm-workflow.ps1`: LLM + skills validation (markdown skills plus .NET/Python/TypeScript executable skills).
- `functional/smoke/run.ps1`: build-first smoke harness with CLI command checks.
- `functional/runtime-service-openai`: local runtime service used for LLM workflows.
- `functional/llm-webhook-ts`: lowest-friction real inbound channel wrapper.
- `functional/llm-discord-ts`: primary external chat-channel wrapper.
- `functional/llm-discord-multi-agent`: Discord wrapper for IPC and sub-agent orchestration coverage.

Legacy cleanup:

- the old `functional/llm-discord-jarvis`, `functional/llm-discord-steve-jobs`, and `functional/llm-discord-dual-persona` harnesses have been removed
- use the local server plane for Jarvis + Steve mixed-runtime validation instead of persona-specific Discord launchers
- channel-specific wrappers for Teams, Signal, Slack, Telegram, and WhatsApp have also been removed to keep the functional surface focused on distinct coverage paths

## Common setup

Create a local env file once (optional but recommended):

```powershell
Copy-Item .\functional\.env.example .\functional\.env.local
```

The functional scripts auto-load `functional/.env.local` when present. Shell environment variables still take precedence.

## Local runtime service

Use the local OpenAI-compatible runtime service only when you want a repeatable BYOK endpoint for local experimentation or deterministic harness runs. It is an optional test harness, not the primary product runtime model.

```powershell
Copy-Item .\functional\runtime-service-openai\.env.example .\functional\runtime-service-openai\.env.local
powershell -ExecutionPolicy Bypass -File .\functional\runtime-service-openai\run.ps1
```

See the full instructions in `functional/runtime-service-openai/README.md`.

## Local multi-runtime server plane

Use this when you want to validate the real local operator shape: API, web control hub, Discord/webhook channels, and per-agent runtime overrides all at once.

From repo root:

```powershell
docker build -f .\containers\bot\Dockerfile -t netbot-bot:local .
powershell -ExecutionPolicy Bypass -File .\scripts\restart-local-plane.ps1
```

Primary validation points:

- `http://127.0.0.1:5256/runtime` shows effective per-agent runtime projections
- `GET /api/runtime` returns the same data for automation
- `POST /api/sessions/JarvisAgent/chat` and `POST /api/sessions/SteveJobsAgent/chat` are the direct control-plane probes for the two named agents

Current checked-in expectation:

- Jarvis resolves to `claude-cli` + `claude-opus-4-1`
- Steve resolves to `copilot-sdk` + `gpt-5.4`

This is now the canonical validation path for the mixed-runtime Discord personas.

## LLM workflow scripts

Single-turn validation (produces `build/functional-llm/` artifacts):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run.ps1
```

True multi-turn validation:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1
```

LLM + skills validation:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions
```

See the detailed workflow doc in `functional/llm/README.md`.

## Smoke workflow

Build-first smoke checks that validate core CLI commands:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\smoke\run.ps1
```

See the full details in `functional/smoke/README.md`.

## Live runtime CLI E2E

Use this when you want to verify the real bot-container runtime path with actual credentials instead of the stubbed integration tests.

Preferred credential path for current product validation:

- `COPILOT_GITHUB_TOKEN`

Supported alternatives remain valid for BYOK validation:

- `OPENAI_API_KEY`
- `AZURE_OPENAI_API_KEY`
- `ANTHROPIC_API_KEY`

Required environment:

```powershell
$env:NETBOT_LIVE_RUNTIME_E2E = "1"
$env:NETBOT_BOT_CONTAINER_IMAGE = "netbot-bot:local"
$env:NETBOT_CONTAINER_IMAGE = "netbot-runtime:local"

# Choose one supported credential path.
$env:COPILOT_GITHUB_TOKEN = "github_pat_..."
# or: $env:OPENAI_API_KEY = "sk-..."
# or: $env:AZURE_OPENAI_API_KEY = "..."
# or: $env:ANTHROPIC_API_KEY = "..."
```

Run only the live test:

```powershell
dotnet test .\tests\netbot.Integration.Tests\ --filter "FullyQualifiedName~RuntimeCliLiveTests"
```

The live test validates that a real `runtime turn` persists a session and that a second `runtime turn` reuses that session from store-backed state.

## Containerized modes

You can run the bot in a container and/or run skills in containers. These modes are useful for isolation testing:

```powershell
$env:NETBOT_SKILL_EXECUTION_MODE = "container"
$env:NETBOT_BOT_EXECUTION_MODE = "container"
$env:NETBOT_DIND_MODE = "socket"
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions -ContainerizedBot
```

When you validate against the local OpenAI-compatible provider, set:

```powershell
$env:NETBOT_RUNTIME_ENGINE = "openai-compat"
```

Keep `OPENAI_BASE_URL` pointed at `http://127.0.0.1:5057/v1`; the bot container rewrites loopback URLs to `host.docker.internal` automatically on Docker Desktop.

On Windows, if the named pipe socket is not reachable inside the bot container,
enable Docker Desktop's TCP daemon and set:

```powershell
$env:NETBOT_DIND_SOCKET = "tcp://host.docker.internal:2375"
```

Quick checks:

```powershell
Test-NetConnection -ComputerName localhost -Port 2375
docker run --rm netbot-bot:local python3 -c "import socket; s=socket.socket(); s.settimeout(2); s.connect(('host.docker.internal',2375)); print('ok'); s.close()"
```

Validated functional combinations:

- Host bot + host skills
- Host bot + containerized skills
- Containerized bot + host skills
- Containerized bot + containerized skills (DIND with `NETBOT_DIND_SOCKET=tcp://host.docker.internal:2375`)

## Output locations

- LLM workflows: `build/functional-llm/` and `build/functional-llm-skills/`
- Smoke workflow: `build/functional-smoke/`

Each run produces a `SUMMARY.md` plus JSON outputs under `output/` for inspection or automation.

# Netbot

> **Project status: early-stage prototype**
>
> Netbot is experimental software. Core orchestration, runtime bridging, skills,
> scheduling, channel integrations, and container isolation are implemented and
> tested, but APIs, configuration formats, and deployment workflows may change.
> Do not expose an installation to untrusted users without independent security
> review and operational hardening.

Netbot is a self-hosted, agent-runtime-driven automation platform for group
messaging and workflow automation.

It combines:

- a .NET host for orchestration and reliability,
- an external LLM runtime (required),
- container-isolated execution safeguards,
- optional executable skills (.NET, Python, TypeScript), and
- markdown-first instruction skills for lightweight capability injection.

## What netbot is for

netbot is designed for operators who want an AI assistant that can:

- process inbound group requests,
- run scheduled prompts and reminders,
- use reusable skills to perform consistent tasks,
- preserve conversation/session continuity across turns, and
- keep runtime controls explicit and auditable.

In short: it is an operations-focused agent host, not a direct model SDK.

## Before you start

Netbot does not include an LLM. You must provide one supported runtime and its
credentials:

- GitHub Copilot via `COPILOT_GITHUB_TOKEN`
- Claude via `ANTHROPIC_AUTH_TOKEN` or `ANTHROPIC_API_KEY`
- OpenAI-compatible BYOK via `OPENAI_API_KEY` and, when needed, `OPENAI_BASE_URL`

Install these prerequisites before running the examples:

- .NET 10 SDK
- Docker Desktop or another Docker-compatible runtime
- Node.js 22+ and `tsx` for TypeScript skills and container tools
- PowerShell on Windows; Bash can be used for Docker commands on Linux/macOS

The first run should use a disposable data directory. Never put real keys in
`server-plane.local.json`, `functional/.env.example`, source files, or committed
documentation. Use `functional/.env.local` or environment variables, and keep
those files untracked.

## Quick start

The functional workflow is the simplest way to verify a local installation.

From the repository root on Windows PowerShell:

```powershell
Copy-Item .\functional\.env.example .\functional\.env.local
notepad .\functional\.env.local
```

Set exactly one runtime credential in `functional/.env.local` and leave the
other provider values empty. For an initial local smoke run, use host execution
and disable the container guard unless you already have a guard image:

```dotenv
NETBOT_BOT_EXECUTION_MODE=host
NETBOT_SKILL_EXECUTION_MODE=host
NETBOT_CONTAINER_GUARD_MODE=off
COPILOT_GITHUB_TOKEN=<your-token>
```

Use `ANTHROPIC_AUTH_TOKEN` or `OPENAI_API_KEY` instead when those are your
selected providers. The angle-bracket values are examples, not credentials.

Then run the workflow:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1
```

The script builds or uses the configured runtime, runs a functional turn, and
writes diagnostic output under the ignored `build/` directory. For a clean
rerun:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1 -ClearSessions -Cleanup
```

If the command fails, run the configuration checks directly:

```powershell
dotnet run --project .\src\netbot.App -- doctor --json
dotnet run --project .\src\netbot.App -- runtime status --json
```

## Local server plane

Use the server plane when you want the API, web UI, channel sidecars, route
bindings, and multiple configured agents running together. It is more involved
than the functional quick start.

1. Copy `functional/.env.example` to `functional/.env.local` and set the
	credentials and channel values needed by your environment.
2. Edit `server-plane.local.json`. Replace the sample agent names, models, JIDs,
	and endpoint settings with your own values. Set the bootstrap and JWT values
	through environment variables, not directly in the JSON file.
3. Build the bot image:

```powershell
docker build -f .\containers\bot\Dockerfile -t netbot-bot:local .
```

4. Start the plane:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\restart-local-plane.ps1
```

5. Open `http://127.0.0.1:5256/runtime` and check the configured agent runtime
	state. The API listens on `127.0.0.1:5225` by default.

Stop the local plane with:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\stop-local-plane.ps1
```

Use `docs/local-development.md` for channel setup, API bootstrap, runtime
overrides, and troubleshooting.

## Documentation map

Use these docs as the current source of truth:

- `README.md` for product overview and operator entry points
- `docs/local-development.md` for local run and debugging workflows
- `docs/functional-tests.md` for validation workflows
- `docs/control-plane-architecture.md` for current control-plane shape
- `docs/claude-runtime-integration-plan.md` for the Claude runtime implementation plan and per-agent engine selection direction
- `docs/zero-trust-product-architecture.md` for future distributed and enterprise zero-trust direction
- `docs/threat-model.md` for security boundaries and mitigations
- `docs/documentation-maintenance.md` for canonical vs historical doc ownership

Historical design and migration notes are intentionally retained, but should not override the canonical documents above.

## Primary local pattern

The current operator baseline is the JSON-driven local server plane:

- `server-plane.local.json` is the source of truth for the local API, web UI, channels, agents, and per-agent runtime overrides.
- `scripts/restart-local-plane.ps1` reconciles that file into a running local topology.
- the runtime page at `http://127.0.0.1:5256/runtime` is the fastest way to verify effective runtime selection and heartbeat state.

The checked-in local stack demonstrates the mixed-runtime pattern with multiple
independently configured agents. Replace the sample agent and model settings with
your own runtime configuration before starting it.

Use the older one-off functional harnesses only when you need a narrow channel-only scenario that is not already covered by the local server plane.

## What netbot can do

- **Run a continuous bot loop** with inbound processing, queueing, IPC handling, and scheduler ticks (`run`).
- **Run manifest-driven channel sidecars** and manage them with `channels list|enable|disable|restart|logs`.
- **Require and validate runtime config** before agent turns (`doctor`, `setup`, `runtime turn`).
- **Run direct runtime turns** without waiting for inbound channel traffic (`runtime turn`).
- **Manage registered groups** with trigger behavior (`groups list`, `groups register`).
- **Manage named persistent agents** — create, list, and delete long-lived agent identities (`agents add|list|delete`).
- **Spawn ephemeral sub-agents** from within a group turn via IPC (`spawn_agent`) and collect their results (`report_result`).
- **Send messages between agents** bidirectionally without destroying either agent (`send_to_agent`, `notify_parent`).
- **Poll agent task lifecycle** from inside a container turn (`check-agent-status.ts`, `status.json`).
- **Inject per-agent workspace context** automatically each turn (`SOUL.md`, `AGENTS.md`, `IDENTITY.md`, `USER.md`, `TOOLS.md`, `BOOTSTRAP.md`, `HEARTBEAT.md`, daily memory files).
- **Schedule and manage tasks** (`schedule`, `tasks list|pause|resume|cancel`).
- **Send outbound messages** (`send`).
- **Load skills from JSON or markdown** (`skills/**/*.json`, `skills/**/SKILL.md`).
- **Execute script skills** in .NET, Python, and TypeScript (`skills run`).
- **Inject instruction-only skills** (markdown-only `SKILL.md`) into prompts automatically.
- **Explain skill selection** for a user prompt (`skills explain`).
- **Run reproducible functional workflows** for single-turn, multi-turn, skills-integrated, webhook, Discord, and Discord multi-agent validation.

## Runtime model (important)

netbot does **not** call OpenAI (or other providers) directly.

netbot executes agent turns through the bot-container bridge:

- `NETBOT_BOT_CONTAINER_IMAGE` (required for containerized agent turns)
- runtime credentials supplied to the bridge:
	- `COPILOT_GITHUB_TOKEN`, or
	- one BYOK provider key such as `OPENAI_API_KEY`, `AZURE_OPENAI_API_KEY`, or `ANTHROPIC_API_KEY`
- `NETBOT_CONTAINER_IMAGE` (required for container-isolation guard)

Container execution flags:

- `NETBOT_CONTAINER_GUARD_MODE` = `on`|`off` (default: `on`)
- `NETBOT_SKILL_EXECUTION_MODE` = `host`|`container` (default: `host`)
- `NETBOT_BOT_EXECUTION_MODE` = `host`|`container` (default: `host`)
- `NETBOT_BOT_CONTAINER_IMAGE` (default: `netbot-bot:local`)
- `NETBOT_BOT_CONTAINER_DOCKERFILE` (default: `containers/bot/Dockerfile`)
- `NETBOT_BOT_CONTAINER_CONTEXT` (default: repo root)
- `NETBOT_SKILL_CONTAINER_IMAGE` (default: `netbot-skill-runner:local`)
- `NETBOT_SKILL_CONTAINER_IMAGE_DOTNET`, `NETBOT_SKILL_CONTAINER_IMAGE_PYTHON`, `NETBOT_SKILL_CONTAINER_IMAGE_TYPESCRIPT`
- `NETBOT_CONTAINER_AUTO_BUILD` (default: `true`)
- `NETBOT_CONTAINER_AUTO_PULL` (default: `true`)
- `NETBOT_CONTAINER_FORCE_REBUILD` (default: `false`)
- `NETBOT_CONTAINER_ALLOWLIST_AUTOADD` (default: `true` when bot is containerized)
- `NETBOT_DIND_MODE` = `off`|`socket` (default: `off`)
- `NETBOT_DIND_SOCKET` (optional override for socket path)

If these are missing/invalid, runtime-backed operations fail fast by design.

## Containerized bot + skills

netbot can run the entire bot process in a container, while also running skills
in their own containers. This is useful for isolating skills and validating
container-only deployments.

Common patterns:

- Bot on host, skills in containers:

```powershell
$env:NETBOT_SKILL_EXECUTION_MODE = "container"
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions
```

- Bot in container, skills in containers (DIND socket):

```powershell
$env:NETBOT_BOT_EXECUTION_MODE = "container"
$env:NETBOT_DIND_MODE = "socket"
$env:NETBOT_SKILL_EXECUTION_MODE = "container"
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions -ContainerizedBot
```

Notes:

- The bot container uses Docker-in-Docker via a host socket when `NETBOT_DIND_MODE=socket`.
- On Windows, Docker uses a named pipe (`//./pipe/docker_engine`). netbot mounts the pipe
	into the container automatically when DIND socket mode is enabled.
- If the named pipe socket is unavailable in the container, enable Docker Desktop's TCP
	daemon and set `NETBOT_DIND_SOCKET=tcp://host.docker.internal:2375`.

Validated combinations:

- Host bot + host skills
- Host bot + containerized skills
- Containerized bot + host skills
- Containerized bot + containerized skills (DIND over TCP)

Windows DIND quick verification:

```powershell
Test-NetConnection -ComputerName localhost -Port 2375
docker run --rm netbot-bot:local python3 -c "import socket; s=socket.socket(); s.settimeout(2); s.connect(('host.docker.internal',2375)); print('ok'); s.close()"
```

If `localhost:2375` is open but `host.docker.internal` is unreachable from your shell, keep using:

```powershell
$env:NETBOT_DIND_SOCKET = "tcp://host.docker.internal:2375"
```

The bot container resolves `host.docker.internal` internally for nested skill container execution.

For an optional local OpenAI-compatible BYOK provider, see:

- `functional/runtime-service-openai/README.md`

## Local application pools

For the local public hosting shape, the long-running application pools are `netbot.Api`, `netbot.Web`, and `netbot.App`.

Use the lifecycle scripts in `scripts/`:

```powershell
# Start the local public stack
powershell -ExecutionPolicy Bypass -File .\scripts\start-local-public.ps1

# Stop the local public stack
powershell -ExecutionPolicy Bypass -File .\scripts\stop-local-public.ps1

# Restart the local public stack
powershell -ExecutionPolicy Bypass -File .\scripts\restart-local-public.ps1
```

While the app host is running, manage channel containers independently:

```powershell
dotnet run --project .\src\netbot.App -- channels list
dotnet run --project .\src\netbot.App -- channels restart --id discord-ts
```

The full operator workflow and parameter details live in `docs/local-development.md`.

For a full breakdown of functional workflows (smoke, LLM, true multi-turn, skills, containerized modes), see:

- `docs/functional-tests.md`

## Cleanup and clean-memory workflows

When you want deterministic reruns or to ensure no leftover local listener remains:

- Run + cleanup local listener:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1 -Cleanup
```

- Cleanup only (no workflow execution):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1 -CleanupOnly
```

- Clear persisted runtime sessions before run:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1 -ClearSessions
```

- Multi-turn validation (with optional cleanup-only):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1 -CleanupOnly
```

- Skills + LLM validation (with optional cleanup-only):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -CleanupOnly
```

## Core CLI commands

From repo root:

```powershell
dotnet run --project .\src\netbot.App -- <command>
```

Top-level commands:

- `run`
- `status`
- `setup`
- `doctor`
- `groups`
- `agents`
- `tasks`
- `send`
- `schedule`
- `skills`
- `runtime`

Useful examples:

```powershell
dotnet run --project .\src\netbot.App -- doctor --json
dotnet run --project .\src\netbot.App -- runtime turn --prompt "Draft a one-line status update" --json
dotnet run --project .\src\netbot.App -- skills list --json
dotnet run --project .\src\netbot.App -- skills validate --json
dotnet run --project .\src\netbot.App -- skills explain --input "create a release checklist" --json
dotnet run --project .\src\netbot.App -- skills run --name echo-python --input "hello" --json
dotnet run --project .\src\netbot.App -- agents list --json
dotnet run --project .\src\netbot.App -- agents add --folder researcher --persona "You are a research assistant."
dotnet run --project .\src\netbot.App -- agents delete --folder researcher
```

## Multi-agent execution

netbot supports orchestrated multi-agent workflows where a main agent can spawn, message, and monitor sub-agents — all via IPC file tasks. This works from within both host and containerized bot turns.

### Named persistent agents

Register long-lived agents that survive across bot restarts:

```powershell
# Create a named agent with a custom persona
dotnet run --project .\src\netbot.App -- agents add --folder analyst --persona "You are a data analyst."

# List all named agents
dotnet run --project .\src\netbot.App -- agents list --json

# Remove a named agent (workspace files are retained)
dotnet run --project .\src\netbot.App -- agents delete --folder analyst
```

### Ephemeral sub-agents (spawned by the LLM)

From inside a container turn the agent can write IPC tasks:

| Tool | Effect |
|---|---|
| `tsx /agent-tools/spawn-agent.ts` | Spawns a new ephemeral sub-agent, posts a seed prompt |
| `tsx /agent-tools/send-to-agent.ts` | Sends a follow-up message to any registered agent |
| `tsx /agent-tools/notify-parent.ts` | Posts a status update to the parent without self-destructing |
| `tsx /agent-tools/report-result.ts` | Delivers final result to parent and removes the sub-agent |
| `tsx /agent-tools/check-agent-status.ts` | Reads `status.json` to check if an agent is busy or idle |

Sub-agents write `status.json` to their group folder at turn start (`busy: true`) and turn end (`busy: false`), enabling the orchestrator to poll task lifecycle without blocking.

### Container env vars for bot containers

| Variable | Description |
|---|---|
| `NETBOT_DATA_DIR` | Root data path inside the container (main: `/workspace`; sub-agent: `/workspace/groups/<folder>`) |
| `NETBOT_GROUP_FOLDER` | Folder name of this agent's group |
| `NETBOT_SKILLS_DIR` | Path to the skills directory inside the container |
| `NETBOT_RUNTIME_SESSION_DIR` | Session persistence directory used by the Copilot SDK bridge |
| `COPILOT_CLI_PATH` | Optional override for the `copilot` CLI binary inside the container |

### Discord multi-agent functional test

A complete manual + automated functional test for the Discord channel multi-agent scenario is at:

```
functional/llm-discord-multi-agent/
  README.md          — setup, env vars, modes
  .env.example       — copy to .env.local and fill in
  run.ps1            — manual, -Auto, and -DiagnoseEnv modes
```

Quick start:

```powershell
Copy-Item functional\llm-discord-multi-agent\.env.example functional\llm-discord-multi-agent\.env.local
# edit .env.local, then:
powershell -ExecutionPolicy Bypass -File functional\llm-discord-multi-agent\run.ps1
# or for fully automated validation:
powershell -ExecutionPolicy Bypass -File functional\llm-discord-multi-agent\run.ps1 -Auto
# or to inspect resolved mounts/env without starting netbot:
powershell -ExecutionPolicy Bypass -File functional\llm-discord-multi-agent\run.ps1 -DiagnoseEnv
```

## Agent workspace files

Each group has a workspace folder (`groups/<folder>/`) with markdown files that are injected as context at the start of every turn:

| File | Purpose |
|---|---|
| `AGENTS.md` | Repo-level agent instructions (read-only reference) |
| `SOUL.md` | Agent persona, behavior, and operating constraints |
| `IDENTITY.md` | Identity claims (name, role, affiliation) |
| `USER.md` | Notes about the user/operator of this group |
| `TOOLS.md` | Documentation for available IPC tools and skills |
| `BOOTSTRAP.md` | One-shot instructions consumed and deleted on first turn |
| `HEARTBEAT.md` | Scheduled-task-only instructions (ignored on inbound messages) |
| `memory/YYYY-MM-DD.md` | Daily memory files accumulated over time |

All files are truncated at 20 000 characters per file before injection. Missing files are silently skipped.

## Skills model

netbot supports two skill styles:

1) **Instruction-only skills** (markdown-first):

- file: `skills/**/SKILL.md`
- no executable runtime required
- content is injected as instruction context when selected

2) **Executable skills**:

- JSON or frontmatter-defined runtime + entry point
- supported runtimes: .NET, Python, TypeScript
- executed via the .NET host with timeout and structured result handling

For detailed skill schema and examples, see:

- `docs/skills-runtime.md`

## Repository structure (high-level)

- `src/netbot.App` — CLI host / composition root
- `src/netbot.Core` — runtime and skill contracts
- `src/netbot.Infrastructure` — storage, orchestration, scheduling, skill runtimes, IPC processor
- `containers/bot/agent-runtime` — Copilot SDK bridge executable used inside bot containers
- `containers/bot/` — Dockerfile and `mcp-tools/` for containerized agent turns (`spawn-agent.ts`, `send-to-agent.ts`, `notify-parent.ts`, `report-result.ts`, `check-agent-status.ts`, task-management tools, and workspace file helpers)
- `containers/skills/` — Dockerfile for containerized skill execution
- `functional/` — local and CI-friendly functional workflows (LLM, multi-turn, skills, Discord multi-agent)
- `skills/` — built-in example skills and manifests
- `groups/` — runtime group workspaces (created at registration; each contains `SOUL.md`, `TOOLS.md`, `memory/`, etc.)

## Self-hosting with Docker Compose

netbot ships with a three-image Docker Compose stack. You can build locally and deploy anywhere that runs Docker.

### Build images

```powershell
# Produces dist/docker-compose.yml + dist/version.txt
scripts/deploy.ps1

# Build and push to a registry
$env:NETBOT_REGISTRY = "ghcr.io/yourorg/"
scripts/deploy.ps1 -Env prod -Push
```

### Run on a server

```bash
# Copy docker-compose.yml to the server, then:
cd /opt/netbot

# Set secrets
echo "OPENAI_API_KEY=<provider-key>" > .env

# Pull images and start
docker compose --env-file .env up -d

# Verify health
curl http://localhost:5057/health
```

### Key environment variables

| Variable | Default | Purpose |
|---|---|---|
| `NETBOT_DATA_DIR` | `/data` (in container) | All persistent data — mount a named volume here |
| `NETBOT_BOT_EXECUTION_MODE` | `container` | `container` for per-group isolation; `host` for dev |
| `NETBOT_BOT_CONTAINER_IMAGE` | `netbot-bot:latest` | Image used for agent containers |
| `NETBOT_CONTAINER_IMAGE` | – | Guard image for per-group isolation checks |
| `NETBOT_SUBAGENT_MEMORY_LIMIT` | `512m` | Memory cap per ephemeral sub-agent container |
| `NETBOT_SUBAGENT_CPU_LIMIT` | – | CPU fraction cap per sub-agent (e.g. `0.5`) |
| `COPILOT_GITHUB_TOKEN` | – | GitHub token for Copilot SDK auth |
| `OPENAI_API_KEY` | – | BYOK credential for an OpenAI-compatible provider |
| `ANTHROPIC_API_KEY` | – | Alternative LLM provider key |

### Version scheme

`YYYY.MM.DD[-rN]` — same-day re-releases append `-r2`, `-r3`, etc.  
Dirty/untagged builds emit `YYYY.MM.DD-dev` and should never be deployed to production.

### Full release checklist

See `docs/release-checklist.md` for the complete operator workflow including rollback steps.

---

## Notes for operators

- Runtime-backed bot behavior is intentionally fail-fast when runtime env is misconfigured.
- OpenAI credentials/model live in your runtime service, not directly in netbot.
- Functional workflows produce machine-readable artifacts under `build/` for troubleshooting and verification.
- Per-group container overrides can be provided via `ContainerConfigJson` on group registration (used to override guard or skill execution modes).

Example `ContainerConfigJson` override:

```json
{
	"containerGuard": { "mode": "off" },
	"skillExecution": {
		"mode": "container",
		"image": "netbot-skill-runner:local",
		"imageByRuntime": {
			"python": "netbot-skill-python:local"
		}
	},
	"container": { "autoBuild": true, "autoPull": true }
}
```

# Functional LLM Workflow

This workflow validates a real agent runtime call with required runtime guardrails enabled.

## Required configuration

You can configure once in a local env file:

```powershell
Copy-Item .\functional\.env.example .\functional\.env.local
```

Then update values in `.\functional\.env.local`.

The script loads `.\functional\.env.local` automatically. Shell environment variables still take precedence.
The script also auto-updates the local host mount allowlist at `~/.config/netbot/mount-allowlist.json`
to include its generated workspace mount path.

Set these environment variables in the shell before running:

```powershell
$env:NETBOT_BOT_CONTAINER_IMAGE = "netbot-bot:local"
$env:NETBOT_CONTAINER_IMAGE = "ghcr.io/<your-org>/<your-runtime-image>:latest"
$env:COPILOT_GITHUB_TOKEN = "ghp_..."
```

Container runtime must also be running (`docker info` or `podman info` succeeds).
If `NETBOT_CONTAINER_IMAGE` is missing locally, the script auto-pulls it.

Optional BYOK path:

```powershell
$env:OPENAI_API_KEY = "sk-..."
$env:OPENAI_MODEL = "gpt-4.1-mini"
# Optional for a local OpenAI-compatible provider:
# $env:OPENAI_BASE_URL = "http://127.0.0.1:5057/v1"
```

For the local OpenAI-compatible provider with a containerized bot, set:

```powershell
$env:NETBOT_RUNTIME_ENGINE = "openai-compat"
```

The host workflow can keep `OPENAI_BASE_URL` on `127.0.0.1`; the container runtime rewrites loopback URLs to `host.docker.internal` automatically on Docker Desktop.

## Run

From repository root:

One-command local run (starts runtime service if needed, runs workflow, prints summary):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1
```

Run with the bot inside a container (auto-builds bot image on first run):

```powershell
$env:NETBOT_BOT_EXECUTION_MODE = "container"
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1
```

Run and then force local runtime cleanup at the end (for localhost/127.0.0.1 BYOK provider URLs):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1 -Cleanup
```

Cleanup-only mode (does not run workflow; only stops the optional local BYOK provider):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1 -CleanupOnly
```

Clean-memory run (clears persisted runtime sessions before execution):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1 -ClearSessions
```

When `OPENAI_BASE_URL` is local (`localhost`/`127.0.0.1`), this also restarts the local provider so in-memory sessions are cleared too.
You can combine this with `-Cleanup` to ensure the local provider listener is stopped after the run.

Or run this workflow directly:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run.ps1
```

Direct run with containerized bot:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run.ps1 -ContainerizedBot
```

True multi-turn LLM workflow (mirrors NanoClaw-style session continuity checks):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1
```

True workflow with containerized bot:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1 -ContainerizedBot
```

Clean-memory true workflow:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1 -ClearSessions
```

Cleanup-enabled true workflow:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1 -ClearSessions -Cleanup
```

Cleanup-only true workflow wrapper (does not execute workflow steps):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1 -CleanupOnly
```

LLM + skills workflow (imports 13 OpenClaw markdown skills for instruction-mode parity, validates skill set, executes .NET/Python/TypeScript skills, runs LLM turns with instruction + executable skills, validates per-group skill merging, `skills explain` auto-selection, and agents CLI lifecycle):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions
```

LLM + skills workflow with containerized bot:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions -ContainerizedBot
```

LLM + skills workflow with containerized bot and TCP DIND (Windows Docker Desktop):

```powershell
$env:NETBOT_BOT_EXECUTION_MODE = "container"
$env:NETBOT_DIND_MODE = "socket"
$env:NETBOT_DIND_SOCKET = "tcp://host.docker.internal:2375"
$env:NETBOT_SKILL_EXECUTION_MODE = "container"
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions -ContainerizedBot
```

Cleanup-enabled LLM + skills workflow:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -ClearSessions -Cleanup
```

Cleanup-only LLM + skills workflow wrapper (does not execute workflow steps):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-skills-llm-workflow.ps1 -CleanupOnly
```

Optional OpenClaw skills source override:

```powershell
$env:OPENCLAW_SKILLS_ROOT = "X:\Projects\openclaw\openclaw\skills"
```

## What each workflow validates

### `run.ps1` — baseline LLM turn with workspace context

| Step | What is tested |
|---|---|
| `doctor` | Runtime config, container guard, agent runtime reachability |
| Workspace file seeding | `SOUL.md`, `AGENTS.md`, `USER.md`, `IDENTITY.md`, `TOOLS.md` written into `groups/main/` |
| `runtime turn --group-folder main --chat-jid main@g.us` | Live LLM round-trip with workspace context loaded via `WorkspaceContextLoader` |

### `run-true-workflow.ps1` — multi-turn session continuity + agents CLI

| Step | What is tested |
|---|---|
| Workspace file seeding | Full workspace file set for `main` group before any turn |
| Turn 1 | LLM echoes a unique session token |
| Turn 2 (same session) | LLM recalls the token — validates session persistence |
| `agents add` | Named persistent agent created; workspace seeded with persona |
| `agents list` | New agent appears in listing |
| `agents delete` | Agent registration removed; workspace files retained |

### `run-skills-llm-workflow.ps1` — OpenClaw parity: skills + agents + per-group skills

| Step | What is tested |
|---|---|
| Workspace file seeding | Full workspace file set for `main` group |
| Per-group skill seed | `groups/main/skills/local-info/SKILL.md` — validates §19 per-folder skill merge |
| OpenClaw skill import | 13 OpenClaw `SKILL.md` files imported for instruction-only parity |
| `skills validate` | All imported skills parse without error |
| `skills list` | Correct count including OpenClaw skills |
| `skills run echo-dotnet/python/typescript` | Script execution via all three runtimes |
| `runtime turn` (instruction skill `github`) | OpenClaw GitHub skill context injected |
| `runtime turn` (executable skill `echo-python`) | Script runs, result injected as `AUTO_SKILL_RESULT` |
| `skills explain "audit server security"` | `healthcheck` OpenClaw skill should be selected — auto-selection parity |
| `skills list --group-folder main` | `local-info` per-group skill present — group-folder merge parity |
| `agents add / list / delete` | Full named-agent lifecycle validated |

#### OpenClaw skills imported

`github`, `slack`, `weather`, `trello`, `tmux`, `session-logs`, `himalaya`, `coding-agent`, `model-usage`, `healthcheck`, `summarize`, `gog`, `oracle`

Skills with binary or config requirements are imported as instruction-only — validates frontmatter parsing, eligibility gating, and skill injection even when the binary is absent.

## Output

```text
build/
  functional-llm/
    bin/
    logs/
    output/
      01-doctor.json
      02-runtime-turn.json
      03-workflow-turn-1.json
      04-workflow-turn-2.json
      05-agents-add.json
      06-agents-list.json
      07-agents-delete.json
    SUMMARY.md
    TRUE_WORKFLOW_SUMMARY.md

build/
  functional-llm-skills/
    output/
      01-doctor.json
      02-skills-validate.json
      03-skills-list.json
      04-skills-run-dotnet.json
      05-skills-run-python.json
      06-skills-run-typescript.json
      07-runtime-turn-instruction-skill.json
      08-runtime-turn-script-skill.json
      09-skills-explain-openclaw.json
      10-skills-list-with-group.json
      11-agents-add.json
      12-agents-list.json
      13-agents-delete.json
    SUMMARY.md
```

All workflows use `runtime turn`, so they exercise the agent runtime directly without depending on inbound channel events.

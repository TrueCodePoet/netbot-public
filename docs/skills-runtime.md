# netbot Skills Runtime (.NET host)

`netbot` executes skills under a .NET-orchestrated runtime dispatcher.

Supported runtimes:

- `dotnet`
- `python`
- `typescript`

All execution is initiated by the .NET host (`netbot.App`) through `ISkillExecutionEngine`.

When netbot runs the main orchestrator (`run` command), it also applies automatic skill selection:

- inbound message intent is matched against loaded skill names/descriptions,
- when a strong match is found, netbot prepends an `AUTO_SKILL_HINT` block to the runtime prompt,
- the agent runtime can use that hint to prioritize the selected skill.

## Manifest location

Place manifests under:

```text
skills/**/*.json
skills/**/SKILL.md
```

Each file is loaded recursively.

`SKILL.md` files are text-first skill definitions using frontmatter.

## Manifest schema

```json
{
  "name": "echo-dotnet",
  "description": "Echoes stdin from .NET",
  "runtime": "dotnet",
  "entryPoint": "examples/dotnet-echo/dotnet-echo.csproj",
  "workingDirectory": "examples/dotnet-echo",
  "arguments": [],
  "environment": {
    "NETBOT_SKILL_SAMPLE": "1"
  },
  "timeoutSeconds": 30
}
```

Runtime values:

- `dotnet` or `csharp`
- `python` or `py`
- `typescript` or `ts`

## Text-first `SKILL.md` format

Example:

```md
---
name: text-echo
description: Echo stdin via TypeScript
runtime: typescript
entryPoint: ../examples/ts-echo/echo.ts
workingDirectory: ../examples/ts-echo
timeoutSeconds: 30
---

# Text Echo Skill
```

Notes:

- `name` is optional for `SKILL.md`; if omitted, folder name is used.
- `description` is optional; if omitted, first markdown heading is used.
- `entryPoint` is required and resolved relative to the `SKILL.md` folder.
- You can define env vars with `env.KEY: value` or `environment.KEY: value` in frontmatter.

## CLI usage

List loaded manifests:

```bash
dotnet run --project src/netbot.App -- skills list
```

Check runtime availability:

```bash
dotnet run --project src/netbot.App -- skills doctor
```

Validate all manifests:

```bash
dotnet run --project src/netbot.App -- skills validate
```

Explain automatic skill selection for an input:

```bash
dotnet run --project src/netbot.App -- skills explain --input "build a weekly digest report"
```

Run a skill:

```bash
dotnet run --project src/netbot.App -- skills run --name echo-dotnet --input "hello"
```

JSON output modes:

```bash
dotnet run --project src/netbot.App -- skills list --json
dotnet run --project src/netbot.App -- skills doctor --json
dotnet run --project src/netbot.App -- skills validate --json
dotnet run --project src/netbot.App -- skills explain --input "build a weekly digest report" --json
dotnet run --project src/netbot.App -- skills run --name echo-python --input "hello" --json
```

## Functional smoke harness

To run a build-first functional smoke workflow against the published executable:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\smoke\run.ps1
```

Artifacts are written to `build/functional-smoke/`.

## Agent runtime requirement

Runtime-backed agent operations require `NETBOT_BOT_CONTAINER_IMAGE` plus runtime credentials.

Example:

```powershell
$env:NETBOT_BOT_CONTAINER_IMAGE = "netbot-bot:local"
$env:COPILOT_GITHUB_TOKEN = "ghp_..."
```

File-backed runtime credentials use the same names with a `_FILE` suffix:

```powershell
$env:NETBOT_BOT_CONTAINER_IMAGE = "netbot-bot:local"
$env:GITHUB_TOKEN_FILE = "C:\secrets\github-token.txt"
```

Supported runtime credential pairs include:

- `COPILOT_GITHUB_TOKEN` / `COPILOT_GITHUB_TOKEN_FILE`
- `GH_TOKEN` / `GH_TOKEN_FILE`
- `GITHUB_TOKEN` / `GITHUB_TOKEN_FILE`
- `OPENAI_API_KEY` / `OPENAI_API_KEY_FILE`
- `AZURE_OPENAI_API_KEY` / `AZURE_OPENAI_API_KEY_FILE`
- `ANTHROPIC_API_KEY` / `ANTHROPIC_API_KEY_FILE`

If both forms are set, the direct environment variable wins. Use the `_FILE` form for Docker, Kubernetes, or any deployment that mounts secrets as files.

Container-isolated runtime execution also requires `NETBOT_CONTAINER_IMAGE`:

```powershell
$env:NETBOT_CONTAINER_IMAGE = "ghcr.io/<your-org>/<your-runtime-image>:latest"
```

Optional BYOK path:

```powershell
$env:OPENAI_API_KEY = "sk-..."
$env:OPENAI_MODEL = "gpt-4.1-mini"
# Optional for a local OpenAI-compatible provider:
# $env:OPENAI_BASE_URL = "http://127.0.0.1:5057/v1"
```

You can run a direct functional agent turn (without waiting for inbound channel traffic):

```powershell
dotnet run --project src/netbot.App -- runtime turn --prompt "Draft a short status update" --json
```

If the runtime returns `Session not found`, the stored session id is stale. Start a fresh conversation with `--new-session` or clear the stored id first:

```powershell
dotnet run --project src/netbot.App -- runtime session reset --group-folder main --json
dotnet run --project src/netbot.App -- runtime turn --group-folder main --new-session --prompt "Draft a short status update" --json
```

## Containerized skill execution

By default, skills run on the host. You can opt into containerized skill execution:

```powershell
$env:NETBOT_SKILL_EXECUTION_MODE = "container"
$env:NETBOT_SKILL_CONTAINER_IMAGE = "netbot-skill-runner:local"
$env:NETBOT_SKILL_CONTAINER_DOCKERFILE = "containers/skills/Dockerfile"
$env:NETBOT_SKILL_CONTAINER_CONTEXT = "."
```

Optional per-runtime overrides:

```powershell
$env:NETBOT_SKILL_CONTAINER_IMAGE_DOTNET = "netbot-skill-dotnet:local"
$env:NETBOT_SKILL_CONTAINER_IMAGE_PYTHON = "netbot-skill-python:local"
$env:NETBOT_SKILL_CONTAINER_IMAGE_TYPESCRIPT = "netbot-skill-typescript:local"
```

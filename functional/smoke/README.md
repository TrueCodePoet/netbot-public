# Functional Smoke Workflow

This folder provides a runnable, build-first functional smoke harness for `netbot`.

## What it does

`run.ps1` performs a best-practice smoke sequence:

1. Publishes `netbot.App` in `Release` mode to a dedicated artifact folder.
2. Executes command-level functional checks against the published executable.
3. Captures structured JSON outputs and a markdown summary for review.

## Run

Optional one-time local configuration file for functional scripts:

```powershell
Copy-Item .\functional\.env.example .\functional\.env.local
```

Both smoke and llm scripts auto-load `.\functional\.env.local` when present. Shell environment variables still take precedence.

From repository root:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\smoke\run.ps1
```

## Output structure

After a successful run:

```text
build/
  functional-smoke/
    bin/                # published netbot.App executable
    logs/               # publish/build logs
    output/             # command outputs (JSON)
    SUMMARY.md          # top-level smoke result summary
```

## Commands covered

- `doctor --json`
- `skills validate --json`
- `skills list --json`
- `skills explain --input ... --json`
- `skills run --name echo-dotnet --input ... --json`

This is intentionally minimal and deterministic so it can be run repeatedly as an operator smoke check.

## LLM-backed functional test configuration

Bot-container runtime configuration is required for real runtime operations.

Set the bot runtime image and one supported credential path before LLM-backed functional testing:

```powershell
$env:NETBOT_BOT_CONTAINER_IMAGE = "netbot-bot:local"
$env:COPILOT_GITHUB_TOKEN = "ghp_..."
```

Set the required container isolation image:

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

Run an explicit functional LLM turn (no WhatsApp traffic required):

```powershell
dotnet run --project src/netbot.App -- runtime turn --prompt "Summarize this build status" --json
```

Expected: the command fails fast when `NETBOT_BOT_CONTAINER_IMAGE` or runtime credentials are missing, and succeeds when the bot container can authenticate and complete a turn.

For a full artifact-producing LLM workflow runner, see `functional/llm/README.md`.

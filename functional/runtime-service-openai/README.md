# OpenAI Runtime Service (Local)

This is a minimal local OpenAI-compatible provider for BYOK testing with the bot-container bridge.

## 1) Configure service env

You can configure once in a local file:

```powershell
Copy-Item .\functional\runtime-service-openai\.env.example .\functional\runtime-service-openai\.env.local
```

Then edit `.\functional\runtime-service-openai\.env.local`.

The launcher script auto-loads `.env.local`; shell environment variables still take precedence.

In your shell:

```powershell
$env:OPENAI_API_KEY = "<your-openai-api-key>"
$env:OPENAI_MODEL = "gpt-4.1-mini"
$env:OPENAI_BASE_URL = "https://api.openai.com/v1"
$env:OPENAI_TEMPERATURE = ""
$env:PORT = "5057"
$env:SESSION_STORE_PATH = "./data/sessions.json"
```

`OPENAI_TEMPERATURE` is optional. Leave it unset/empty to use the model default (recommended for models that do not accept custom temperature values).

Session history is persisted to disk (default: `functional/runtime-service-openai/data/sessions.json`) and reused when `sessionId` is provided.

## 2) Start the local provider

From repo root:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\runtime-service-openai\run.ps1
```

Health check:

```powershell
Invoke-RestMethod -Uri http://127.0.0.1:5057/health
```

Clear persisted sessions (optional, for clean test runs):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\runtime-service-openai\clear-sessions.ps1
```

## 3) Point netbot to this provider

In another shell:

```powershell
$env:NETBOT_BOT_CONTAINER_IMAGE = "netbot-bot:local"
$env:NETBOT_CONTAINER_IMAGE = "alpine:3.20"
$env:OPENAI_API_KEY = "local-test-key"
$env:OPENAI_MODEL = "gpt-4.1-mini"
$env:OPENAI_BASE_URL = "http://127.0.0.1:5057/v1"
```

## 4) Functional LLM run (no WhatsApp needed)

One-command local orchestrator (starts this provider when needed, runs the LLM workflow, prints summary):

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\run-local.ps1
```

Manual commands:

```powershell
dotnet run --project .\src\netbot.App -- runtime turn --prompt "Give a one-line readiness summary" --json
```

Or run the full artifact workflow:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run.ps1
```

Or run the true multi-turn workflow validation:

```powershell
powershell -ExecutionPolicy Bypass -File .\functional\llm\run-true-workflow.ps1
```

## Notes

- The bot-container bridge talks to this service through OpenAI-compatible BYOK settings.
- Session state is persisted locally by this service; use `clear-sessions.ps1` to reset memory.
- If Docker/Podman is unavailable, container isolation checks will fail before runtime call.

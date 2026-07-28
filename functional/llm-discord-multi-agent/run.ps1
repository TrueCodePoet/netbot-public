#!/usr/bin/env pwsh
# Functional LLM test — multi-agent orchestration over Discord.
#
# Validates the full pipeline:
#   Discord inbound → orchestrator → spawn two sub-agents → parallel work
#   → notify-parent → Discord update (twice) → status query → Discord reply
#
# Usage:
#   ./run.ps1                  # Manual: start stack, print instructions, wait for Ctrl+C
#   ./run.ps1 -Auto            # Automated: post a test message via REST API, watch responses
#   ./run.ps1 -DiagnoseEnv     # Print resolved container env/mounts without starting netbot

param(
    [switch]$Auto,
    [switch]$DiagnoseEnv,
    [switch]$ClearSessions
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Root = Resolve-Path (Join-Path $PSScriptRoot "../..")

# ── Load .env.local ───────────────────────────────────────────────────────────
$EnvFile = Join-Path $PSScriptRoot ".env.local"
if (-not (Test-Path $EnvFile)) {
    Write-Error ".env.local not found. Copy .env.example and fill in your values."
}
Get-Content $EnvFile | ForEach-Object {
    $line = $_.Trim()
    if ($line -and -not $line.StartsWith("#")) {
        $parts = $line -split "=", 2
        if ($parts.Count -eq 2) {
            $key   = $parts[0].Trim()
            $value = $parts[1].Trim()
            Set-Item -Path "env:$key" -Value $value
        }
    }
}

# ── Validate required vars ────────────────────────────────────────────────────
$Required = @("BOT_TOKEN", "CLIENT_ID", "NETBOT_BOT_CONTAINER_IMAGE", "DISCORD_TEST_CHANNEL_JID")
foreach ($v in $Required) {
    if (-not (Get-Item "env:$v" -ErrorAction SilentlyContinue)) {
        Write-Error "Missing required env var: $v (check .env.local)"
    }
}
if (-not $env:COPILOT_GITHUB_TOKEN -and -not $env:OPENAI_API_KEY -and -not $env:AZURE_OPENAI_API_KEY -and -not $env:ANTHROPIC_API_KEY) {
    Write-Error "Missing runtime credentials. Set COPILOT_GITHUB_TOKEN or one BYOK provider API key."
}
if ($Auto -and -not $env:DISCORD_TEST_CHANNEL_ID) {
    Write-Error "DISCORD_TEST_CHANNEL_ID is required for -Auto mode (set raw channel ID, not the @discord-ts JID)"
}

$TestJid         = $env:DISCORD_TEST_CHANNEL_JID
$TestGroupFolder = if ($env:DISCORD_TEST_GROUP_FOLDER) { $env:DISCORD_TEST_GROUP_FOLDER } else { "discord-main" }
$BotRuntimeImage = $env:NETBOT_BOT_CONTAINER_IMAGE

# ── DiagnoseEnv mode: print container-level env that mcp-tools will see ───────
if ($DiagnoseEnv) {
    Write-Host ""
    Write-Host "=== Container env diagnosis (main group) ===" -ForegroundColor Cyan
    Write-Host "  NETBOT_DATA_DIR     : /workspace" -ForegroundColor White
    Write-Host "  NETBOT_GROUP_FOLDER : $TestGroupFolder" -ForegroundColor White
    Write-Host "  NETBOT_SKILLS_DIR   : /workspace/skills" -ForegroundColor White
    Write-Host "  NETBOT_RUNTIME_ENGINE      : copilot-sdk" -ForegroundColor White
    Write-Host "  COPILOT_CLI_PATH           : /usr/local/bin/copilot" -ForegroundColor White
    Write-Host "  NETBOT_RUNTIME_SESSION_DIR : /workspace/groups/$TestGroupFolder/.netbot-runtime/sessions" -ForegroundColor White
    Write-Host ""
    Write-Host "=== Expected mounts ===" -ForegroundColor Cyan
    Write-Host "  /workspace/groups/          ← $Root\groups      (ro — all groups / status.json reads)" -ForegroundColor Gray
    Write-Host "  /workspace/groups/$TestGroupFolder/  ← $Root\groups\$TestGroupFolder  (rw — own group folder)" -ForegroundColor Gray
    Write-Host "  /workspace/skills/          ← $Root\skills      (ro — global skills)" -ForegroundColor Gray
    Write-Host "  /workspace/data/ipc/$TestGroupFolder/tasks/ ← $Root\data\ipc\$TestGroupFolder\tasks (rw — IPC writes)" -ForegroundColor Gray
    Write-Host ""
    Write-Host "=== Tool paths inside container ===" -ForegroundColor Cyan
    Write-Host "  spawn-agent.ts tasks  : /workspace/data/ipc/$TestGroupFolder/tasks/" -ForegroundColor Gray
    Write-Host "  check-agent-status.ts : /workspace/groups/<subFolder>/status.json" -ForegroundColor Gray
    Write-Host ""
    return
}

# ── Build Discord container image ─────────────────────────────────────────────
$ChannelDir = Join-Path $Root "channels/discord-ts"
$ImageName  = "netbot-channel-discord-ts:local"

Write-Host ""
Write-Host "==> Building Discord channel image: $ImageName" -ForegroundColor Cyan
Push-Location $ChannelDir
try {
    docker build -t $ImageName . 2>&1 | ForEach-Object { Write-Host "  $_" }
    if ($LASTEXITCODE -ne 0) { throw "docker build failed (exit $LASTEXITCODE)" }
}
finally { Pop-Location }
Write-Host "    Image built OK." -ForegroundColor Green

# ── Optionally build bot container image ──────────────────────────────────────
if ($BotRuntimeImage -and $BotRuntimeImage -like "*:local") {
    Write-Host ""
    Write-Host "==> Building bot runtime image: $BotRuntimeImage" -ForegroundColor Cyan
    Push-Location $Root
    try {
        docker build -f containers/bot/Dockerfile -t $BotRuntimeImage . 2>&1 | ForEach-Object { Write-Host "  $_" }
        if ($LASTEXITCODE -ne 0) { throw "docker build failed for bot runtime (exit $LASTEXITCODE)" }
    }
    finally { Pop-Location }
    Write-Host "    Bot image built OK." -ForegroundColor Green
}

# ── Clear sessions if requested ───────────────────────────────────────────────
if ($ClearSessions) {
    $SessionsDir = Join-Path $Root "data/sessions/$TestGroupFolder"
    if (Test-Path $SessionsDir) {
        Remove-Item $SessionsDir -Recurse -Force
        Write-Host "==> Cleared sessions for $TestGroupFolder" -ForegroundColor Yellow
    }
}

# ── Register main orchestrator group ─────────────────────────────────────────
Write-Host ""
Write-Host "==> Registering main group '$TestGroupFolder' → $TestJid" -ForegroundColor Cyan
Push-Location $Root
$prev = $ErrorActionPreference
$ErrorActionPreference = "Continue"
dotnet run --project src/netbot.App -- groups register `
    --jid     $TestJid `
    --name    "Discord Multi-Agent Test" `
    --folder  $TestGroupFolder `
    --trigger ".*" `
    --requires-trigger false 2>&1 | ForEach-Object { Write-Host "    $_" }
$ErrorActionPreference = $prev
Pop-Location

# ── Seed orchestrator SOUL.md ─────────────────────────────────────────────────
$SoulPath = Join-Path $Root "groups/$TestGroupFolder/SOUL.md"
if (-not (Test-Path $SoulPath)) {
    $SoulDir = Split-Path $SoulPath
    $null = New-Item -ItemType Directory -Path $SoulDir -Force
    @"
# SOUL.md — Multi-Agent Orchestrator

You are a multi-agent orchestrator. When asked to run parallel tasks:

1. Use `tsx /agent-tools/spawn-agent.ts` to create sub-agents for each task.
2. Tell the user you have spawned the agents and what each is doing.
3. As sub-agents notify you via the [Agent '...' notification] messages, relay
   their updates to the user immediately.
4. When the user asks for status, use `tsx /agent-tools/check-agent-status.ts`
   to check each worker's `busy` state and `lastUpdated` timestamp.

Always keep the user informed. Be concise and proactive.
"@ | Set-Content -Path $SoulPath -Encoding UTF8
    Write-Host "    Created SOUL.md for orchestrator." -ForegroundColor Gray
}

# ── Configure Discord channel vars ────────────────────────────────────────────
$env:DISCORD_TS_BOT_TOKEN = $env:BOT_TOKEN
$env:DISCORD_TS_CLIENT_ID = $env:CLIENT_ID
if ($env:GUILD_ID) { $env:DISCORD_TS_GUILD_ID = $env:GUILD_ID }
if ($BotRuntimeImage) { $env:NETBOT_BOT_CONTAINER_IMAGE = $BotRuntimeImage }

# ── Start netbot ──────────────────────────────────────────────────────────────
Write-Host ""
Write-Host "==> Starting netbot..." -ForegroundColor Cyan
$NetbotLog    = Join-Path $Root "data/netbot-discord-multi-agent.log"
$NetbotLogErr = "$NetbotLog.err"
$null = New-Item -ItemType File -Path $NetbotLog    -Force
$null = New-Item -ItemType File -Path $NetbotLogErr -Force

$Proc = Start-Process -FilePath "dotnet" `
    -ArgumentList @("run", "--project", "src/netbot.App", "--", "run") `
    -WorkingDirectory $Root `
    -RedirectStandardOutput $NetbotLog `
    -RedirectStandardError  $NetbotLogErr `
    -PassThru -NoNewWindow

# ── Wait for discord-ts to connect ────────────────────────────────────────────
$StatusFile  = Join-Path $Root "data/ipc/channels/discord-ts/status/current.json"
$MaxAttempts = 60      # 60 × 2 s = 2 min
$Attempt     = 0
$Connected   = $false

Write-Host ""
Write-Host "==> Waiting for discord-ts to report 'connected' (up to 2 min)..." -ForegroundColor Cyan

while ($Attempt -lt $MaxAttempts -and -not $Connected) {
    Start-Sleep -Seconds 2
    $Attempt++

    if (Test-Path $NetbotLog) {
        Get-Content $NetbotLog -Tail 3 -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Host "  [netbot] $_" }
    }

    if (Test-Path $StatusFile) {
        try {
            $Status = Get-Content $StatusFile -Raw | ConvertFrom-Json
            Write-Host "  [status] state=$($Status.state)" -ForegroundColor Gray

            if ($Status.state -eq "connected") { $Connected = $true; break }
            if ($Status.state -eq "failed") {
                $Proc.Kill()
                Write-Error "Discord bot reported failed. Error: $($Status.lastError)"
            }
        }
        catch { }   # partial file; retry
    }
}

if (-not $Connected) {
    $Proc.Kill()
    Write-Error "Timed out waiting for discord-ts to connect. Check: docker logs netbot-channel-discord-ts"
}

Write-Host ""
Write-Host "Discord bot is connected!" -ForegroundColor Green

# ── Automated test mode ───────────────────────────────────────────────────────
if ($Auto) {
    Write-Host ""
    Write-Host "==> Running automated scenario..." -ForegroundColor Cyan

    $ChannelId  = $env:DISCORD_TEST_CHANNEL_ID
    $Headers    = @{ "Authorization" = "Bot $env:BOT_TOKEN"; "Content-Type" = "application/json" }
    $ApiBase    = "https://discord.com/api/v10"

    function Send-DiscordMessage([string]$Text) {
        $body = @{ content = $Text } | ConvertTo-Json -Compress
        $resp = Invoke-RestMethod -Uri "$ApiBase/channels/$ChannelId/messages" `
            -Method Post -Headers $Headers -Body $body
        Write-Host "    [sent] $Text" -ForegroundColor DarkGray
        return $resp.id
    }

    function Get-RecentMessages([string]$After) {
        $uri = "$ApiBase/channels/$ChannelId/messages?after=$After&limit=10"
        return Invoke-RestMethod -Uri $uri -Headers $Headers
    }

    function Wait-BotReply([string]$AfterMessageId, [int]$TimeoutSec = 120, [string]$ExpectContains = "") {
        $Deadline = (Get-Date).AddSeconds($TimeoutSec)
        while ((Get-Date) -lt $Deadline) {
            Start-Sleep -Seconds 3
            try {
                $msgs = Get-RecentMessages -After $AfterMessageId
                $botMsgs = $msgs | Where-Object { $_.author.bot -eq $true }
                if ($botMsgs) {
                    $joined = ($botMsgs | ForEach-Object { $_.content }) -join " | "
                    Write-Host "    [bot reply] $joined" -ForegroundColor Cyan
                    if (-not $ExpectContains -or $joined -match [regex]::Escape($ExpectContains)) {
                        return $botMsgs[-1].id  # return last bot message id as new cursor
                    }
                }
            }
            catch { }
        }
        throw "Timed out ($TimeoutSec s) waiting for bot reply after message $AfterMessageId"
    }

    # Step 1: Ask bot to spawn two agents
    Write-Host ""
    Write-Host "  1. Sending spawn request..." -ForegroundColor White
    $MsgId1 = Send-DiscordMessage "Spawn two agents: agent-1 should list 3 benefits of TypeScript, agent-2 should list 3 drawbacks. Report back with updates as each finishes."

    # Step 2: Wait for acknowledgement ("spawning" / "agents" / similar)
    Write-Host "  2. Waiting for spawn acknowledgement..." -ForegroundColor White
    $CursorId = Wait-BotReply -AfterMessageId $MsgId1 -TimeoutSec 60

    # Step 3: Wait for at least one worker notification relayed back
    Write-Host "  3. Waiting for first worker result relayed to Discord (up to 3 min)..." -ForegroundColor White
    $CursorId = Wait-BotReply -AfterMessageId $CursorId -TimeoutSec 180

    # Step 4: Ask for status
    Write-Host "  4. Querying agent status..." -ForegroundColor White
    $MsgId2 = Send-DiscordMessage "What is the status of the two worker agents right now?"
    $CursorId = Wait-BotReply -AfterMessageId $MsgId2 -TimeoutSec 60

    Write-Host ""
    Write-Host "Automated scenario completed successfully." -ForegroundColor Green
    $Proc.Kill()
    return
}

# ── Manual test mode ──────────────────────────────────────────────────────────
Write-Host ""
Write-Host "────────────────────────────────────────────────────────────" -ForegroundColor Cyan
Write-Host "  READY — send a message in Discord to test multi-agent flow" -ForegroundColor White
Write-Host ""
Write-Host "  Suggested message:" -ForegroundColor Gray
Write-Host "    Spawn two agents: agent-1 lists 3 benefits of TypeScript," -ForegroundColor Yellow
Write-Host "    agent-2 lists 3 drawbacks. Update me as each finishes." -ForegroundColor Yellow
Write-Host ""
Write-Host "  Follow-up (after agents respond):" -ForegroundColor Gray
Write-Host "    What is the current status of the two worker agents?" -ForegroundColor Yellow
Write-Host ""
Write-Host "  Channel JID : $TestJid" -ForegroundColor Gray
Write-Host "  Group folder: $TestGroupFolder" -ForegroundColor Gray
Write-Host "  Log file    : $NetbotLog" -ForegroundColor Gray
Write-Host "  Press Ctrl+C to stop." -ForegroundColor Gray
Write-Host "────────────────────────────────────────────────────────────" -ForegroundColor Cyan
Write-Host ""

# Tail log until user Ctrl+C
try {
    while (-not $Proc.HasExited) {
        Start-Sleep -Seconds 1
        Get-Content $NetbotLog -Tail 5 -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Host "  [netbot] $_" }
    }
}
finally {
    if (-not $Proc.HasExited) { $Proc.Kill() }
}

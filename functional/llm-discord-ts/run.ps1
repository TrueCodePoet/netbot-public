#!/usr/bin/env pwsh
# Functional LLM test for the discord-ts channel skill.
# Loads .env.local, builds container, registers group, starts netbot,
# and waits for the bot to report connected via the IPC status file.

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Root = Resolve-Path (Join-Path $PSScriptRoot "../..")

# Load .env.local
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

# Validate required vars
$Required = @("BOT_TOKEN", "CLIENT_ID", "NETBOT_BOT_CONTAINER_IMAGE", "DISCORD_TEST_CHANNEL_JID")
foreach ($v in $Required) {
    if (-not (Get-Item "env:$v" -ErrorAction SilentlyContinue)) {
        Write-Error "Missing required env var: $v (check .env.local)"
    }
}

if (-not $env:COPILOT_GITHUB_TOKEN -and -not $env:GITHUB_TOKEN_FILE -and -not $env:OPENAI_API_KEY -and -not $env:AZURE_OPENAI_API_KEY -and -not $env:ANTHROPIC_API_KEY) {
    Write-Error "Missing runtime credentials. Set COPILOT_GITHUB_TOKEN, GITHUB_TOKEN_FILE, or one BYOK provider API key."
}

$TestJid         = $env:DISCORD_TEST_CHANNEL_JID
$TestGroupFolder = if ($env:DISCORD_TEST_GROUP_FOLDER) { $env:DISCORD_TEST_GROUP_FOLDER } else { "discord-main" }

function Stop-ConflictingNetbotProcesses {
    param([string]$RepoRoot)

    $escapedRoot = [Regex]::Escape($RepoRoot)
    $processes = Get-CimInstance Win32_Process |
        Where-Object {
            ($_.Name -eq "dotnet.exe" -or $_.Name -like "netbot*.exe") -and
            -not [string]::IsNullOrWhiteSpace($_.CommandLine) -and
            $_.CommandLine -match $escapedRoot -and
            $_.CommandLine -match "netbot\.App|src\\netbot\.App|-- run"
        } |
        Sort-Object ProcessId -Unique

    foreach ($process in $processes) {
        Write-Host ("    stopping conflicting netbot process {0}" -f $process.ProcessId) -ForegroundColor Yellow
        Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
    }

    $lockPath = Join-Path $RepoRoot "data\netbot.pid"
    if (Test-Path $lockPath) {
        Remove-Item $lockPath -Force
    }

    $statusPath = Join-Path $RepoRoot "data\ipc\channels\discord-ts\status\current.json"
    if (Test-Path $statusPath) {
        Remove-Item $statusPath -Force
    }

    Start-Sleep -Seconds 2
}

function Write-NewLogLines {
    param(
        [string]$Path,
        [ref]$LastLineCount
    )

    if (-not (Test-Path $Path)) {
        return
    }

    $allLines = @(Get-Content $Path -ErrorAction SilentlyContinue)
    if ($allLines.Count -eq 0) {
        return
    }

    if ($allLines.Count -lt $LastLineCount.Value) {
        $LastLineCount.Value = 0
    }

    $newLines = $allLines | Select-Object -Skip $LastLineCount.Value
    foreach ($line in $newLines) {
        Write-Host "  [netbot] $line"
    }

    $LastLineCount.Value = $allLines.Count
}

# Build discord-ts container image
$ChannelDir  = Join-Path $Root "channels/discord-ts"
$ImageName   = "netbot-channel-discord-ts:local"

Write-Host ""
Write-Host "==> Building container image: $ImageName" -ForegroundColor Cyan
Push-Location $ChannelDir
try {
    docker build -t $ImageName .
    if ($LASTEXITCODE -ne 0) { throw "docker build failed (exit $LASTEXITCODE)" }
}
finally {
    Pop-Location
}
Write-Host "    Image built OK." -ForegroundColor Green

# Register test group in the store
Write-Host ""
Write-Host "==> Registering group folder '$TestGroupFolder' for JID $TestJid" -ForegroundColor Cyan
Push-Location $Root
# Use Continue so dotnet stderr (JSON log lines) does not throw a terminating error
$prev = $ErrorActionPreference
$ErrorActionPreference = "Continue"
$regExit = 0
dotnet run --project src/netbot.App -- groups register `
    --jid     $TestJid `
    --name    $TestGroupFolder `
    --folder  $TestGroupFolder `
    --trigger ".*" `
    --requires-trigger false 2>&1 | ForEach-Object { Write-Host "    $_" }
$regExit = $LASTEXITCODE
$ErrorActionPreference = $prev
if ($regExit -ne 0) {
    Write-Host "    (non-zero exit $regExit - group may already be registered, continuing)" -ForegroundColor Yellow
}
Pop-Location

# IPC status file path
$StatusFile = Join-Path $Root "data/ipc/channels/discord-ts/status/current.json"

# Start netbot run
Write-Host ""
Write-Host "==> Starting netbot run (Ctrl+C to stop)..." -ForegroundColor Cyan

Stop-ConflictingNetbotProcesses -RepoRoot $Root

$env:DISCORD_TS_BOT_TOKEN  = $env:BOT_TOKEN
$env:DISCORD_TS_CLIENT_ID  = $env:CLIENT_ID
if ($env:GUILD_ID) {
    $env:DISCORD_TS_GUILD_ID = $env:GUILD_ID
}

$NetbotLog = Join-Path $Root "data/netbot-discord-test.log"
$null = New-Item -ItemType File -Path $NetbotLog -Force
Clear-Content -Path $NetbotLog -ErrorAction SilentlyContinue
Clear-Content -Path "$NetbotLog.err" -ErrorAction SilentlyContinue
$lastPrintedLogLine = 0

# Start netbot as a detached process; output goes to log file
$ProcArgs = @("run", "--project", "src/netbot.App", "--", "run", "--force")
$Proc = Start-Process -FilePath "dotnet" `
    -ArgumentList $ProcArgs `
    -WorkingDirectory $Root `
    -RedirectStandardOutput $NetbotLog `
    -RedirectStandardError  "$NetbotLog.err" `
    -PassThru `
    -NoNewWindow
# Wait for connected status
Write-Host ""
Write-Host "==> Waiting for discord-ts to report 'connected'..." -ForegroundColor Cyan

$MaxAttempts = 60  # 60 * 2s = 2 minutes
$Attempt = 0

while ($Attempt -lt $MaxAttempts) {
    Start-Sleep -Seconds 2
    $Attempt++

    # Echo recent netbot log output
    Write-NewLogLines -Path $NetbotLog -LastLineCount ([ref]$lastPrintedLogLine)

    # Check the IPC status file
    if (Test-Path $StatusFile) {
        try {
            $Status = Get-Content $StatusFile -Raw | ConvertFrom-Json
            Write-Host "  [status] state=$($Status.state)" -ForegroundColor Gray

            if ($Status.state -eq "connected") {
                Write-Host ""
                Write-Host "Bot is connected!" -ForegroundColor Green
                Write-Host ""
                Write-Host "-------------------------------------------------------" -ForegroundColor Cyan
                Write-Host "  Ready - send a message in Discord to test the agent." -ForegroundColor White
                Write-Host "  Channel JID : $TestJid" -ForegroundColor Gray
                Write-Host "  Group folder: $TestGroupFolder" -ForegroundColor Gray
                Write-Host "  Press Ctrl+C to stop." -ForegroundColor Gray
                Write-Host "-------------------------------------------------------" -ForegroundColor Cyan
                Write-Host ""

                # Keep tailing log until process exits or user Ctrl+C
                while (-not $Proc.HasExited) {
                    Start-Sleep -Seconds 1
                    Write-NewLogLines -Path $NetbotLog -LastLineCount ([ref]$lastPrintedLogLine)
                }
                Write-Host "[discord-ts test] netbot exited." -ForegroundColor Yellow
                break
            }

            if ($Status.state -eq "failed") {
                Write-Host ""
                $Proc.Kill()
                Write-Error "Bot reported failed state. Last error: $($Status.lastError)"
            }
        }
        catch {
            # Status file may be partially written; retry
        }
    }

    if ($Attempt -eq $MaxAttempts) {
        $Proc.Kill()
        Write-Error "Timed out waiting for discord-ts to connect. Check docker logs netbot-channel-discord-ts"
    }
}

if (-not $Proc.HasExited) { $Proc.Kill() }

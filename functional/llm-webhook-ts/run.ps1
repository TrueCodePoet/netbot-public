#!/usr/bin/env pwsh
# Functional LLM test for the webhook-ts channel skill.
# Loads .env.local, builds container, registers group, starts netbot,
# and waits for the server to report connected via the IPC status file.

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
$Required = @("NETBOT_BOT_CONTAINER_IMAGE", "WEBHOOK_TEST_SOURCE_JID")
foreach ($v in $Required) {
    if (-not (Get-Item "env:$v" -ErrorAction SilentlyContinue)) {
        Write-Error "Missing required env var: $v (check .env.local)"
    }
}

if (-not $env:COPILOT_GITHUB_TOKEN -and -not $env:OPENAI_API_KEY -and -not $env:AZURE_OPENAI_API_KEY -and -not $env:ANTHROPIC_API_KEY) {
    Write-Error "Missing runtime credentials. Set COPILOT_GITHUB_TOKEN or one BYOK provider API key."
}

$TestJid         = $env:WEBHOOK_TEST_SOURCE_JID
$TestGroupFolder = if ($env:WEBHOOK_TEST_GROUP_FOLDER) { $env:WEBHOOK_TEST_GROUP_FOLDER } else { "webhook-main" }
$WebhookPort     = if ($env:WEBHOOK_PORT) { $env:WEBHOOK_PORT } else { "3979" }

# Derive source name from JID for reply polling
$TestSource = ($TestJid -split "@")[0]

# Build webhook-ts container image
$ChannelDir = Join-Path $Root "channels/webhook-ts"
$ImageName  = "netbot-channel-webhook-ts:local"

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
$prev = $ErrorActionPreference
$ErrorActionPreference = "Continue"
dotnet run --project src/netbot.App -- groups register `
    --jid     $TestJid `
    --name    $TestGroupFolder `
    --folder  $TestGroupFolder `
    --trigger ".*" `
    --requires-trigger false 2>&1 | ForEach-Object { Write-Host "    $_" }
$regExit = $LASTEXITCODE
$ErrorActionPreference = $prev
if ($regExit -ne 0) {
    Write-Host "    (non-zero exit $regExit — group may already be registered, continuing)" -ForegroundColor Yellow
}
Pop-Location

# IPC status file path
$StatusFile = Join-Path $Root "data/ipc/channels/webhook-ts/status/current.json"

# Start netbot run
Write-Host ""
Write-Host "==> Starting netbot run (Ctrl+C to stop)..." -ForegroundColor Cyan

$NetbotLog = Join-Path $Root "data/netbot-webhook-test.log"
$null = New-Item -ItemType File -Path $NetbotLog -Force

$ProcArgs = @("run", "--project", "src/netbot.App", "--", "run")
$Proc = Start-Process -FilePath "dotnet" `
    -ArgumentList $ProcArgs `
    -WorkingDirectory $Root `
    -RedirectStandardOutput $NetbotLog `
    -RedirectStandardError  "$NetbotLog.err" `
    -PassThru `
    -NoNewWindow

Write-Host ""
Write-Host "==> Waiting for webhook-ts to report 'connected'..." -ForegroundColor Cyan

$MaxAttempts = 60  # 60 * 2s = 2 minutes
$Attempt = 0

while ($Attempt -lt $MaxAttempts) {
    Start-Sleep -Seconds 2
    $Attempt++

    if (Test-Path $NetbotLog) {
        $Lines = Get-Content $NetbotLog -Tail 5 -ErrorAction SilentlyContinue
        if ($Lines) { $Lines | ForEach-Object { Write-Host "  [netbot] $_" } }
    }

    if (Test-Path $StatusFile) {
        try {
            $Status = Get-Content $StatusFile -Raw | ConvertFrom-Json
            Write-Host "  [status] state=$($Status.state)" -ForegroundColor Gray

            if ($Status.state -eq "connected") {
                Write-Host ""
                Write-Host "Server is connected!" -ForegroundColor Green
                Write-Host ""
                Write-Host "-------------------------------------------------------" -ForegroundColor Cyan
                Write-Host "  Ready - POST a message to test the agent." -ForegroundColor White
                Write-Host ""
                Write-Host "  Send a message:" -ForegroundColor Gray
                if ($env:WEBHOOK_SECRET) {
                    Write-Host '  Invoke-RestMethod -Uri "http://localhost:' + $WebhookPort + '/message" -Method POST -ContentType "application/json" -Headers @{ "X-Webhook-Secret" = "' + $env:WEBHOOK_SECRET + '" } -Body (''{"source":"' + $TestSource + '","text":"Hello!"}'' | ConvertTo-Json -Compress)' -ForegroundColor DarkGray
                } else {
                    Write-Host '  Invoke-RestMethod -Uri "http://localhost:' + $WebhookPort + '/message" -Method POST -ContentType "application/json" -Body (''{"source":"' + $TestSource + '","text":"Hello!"}'' | ConvertTo-Json -Compress)' -ForegroundColor DarkGray
                }
                Write-Host ""
                Write-Host "  Poll for replies:" -ForegroundColor Gray
                Write-Host "  Invoke-RestMethod -Uri ""http://localhost:$WebhookPort/replies/$TestSource""" -ForegroundColor DarkGray
                Write-Host ""
                Write-Host "  Source JID  : $TestJid" -ForegroundColor Gray
                Write-Host "  Group folder: $TestGroupFolder" -ForegroundColor Gray
                Write-Host "  Press Ctrl+C to stop." -ForegroundColor Gray
                Write-Host "-------------------------------------------------------" -ForegroundColor Cyan
                Write-Host ""

                while (-not $Proc.HasExited) {
                    Start-Sleep -Seconds 1
                    $More = Get-Content $NetbotLog -Tail 5 -ErrorAction SilentlyContinue
                    if ($More) { $More | ForEach-Object { Write-Host "  [netbot] $_" } }
                }
                Write-Host "[webhook-ts test] netbot exited." -ForegroundColor Yellow
                break
            }

            if ($Status.state -eq "failed") {
                $Proc.Kill()
                Write-Error "Server reported failed state. Last error: $($Status.lastError)"
            }
        }
        catch {
            # Status file may be partially written; retry
        }
    }

    if ($Attempt -eq $MaxAttempts) {
        $Proc.Kill()
        Write-Error "Timed out waiting for webhook-ts to connect. Check docker logs netbot-channel-webhook-ts"
    }
}

if (-not $Proc.HasExited) { $Proc.Kill() }

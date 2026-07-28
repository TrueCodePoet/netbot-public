#!/usr/bin/env pwsh
# Launcher: loads .env.local from the discord-ts functional test and starts netbot run.
# Usage: .\run-netbot.ps1

$Root = $PSScriptRoot
$EnvFile = Join-Path $Root "functional\llm-discord-ts\.env.local"

if (-not (Test-Path $EnvFile)) {
    Write-Error "Missing $EnvFile — copy .env.example and fill in your values."
    exit 1
}

Get-Content $EnvFile | ForEach-Object {
    $line = $_.Trim()
    if ($line -and -not $line.StartsWith("#")) {
        $parts = $line -split "=", 2
        if ($parts.Count -eq 2) {
            $key = $parts[0].Trim(); $value = $parts[1].Trim()
            [System.Environment]::SetEnvironmentVariable($key, $value)
        }
    }
}

# Map discord-ts specific vars
$env:DISCORD_TS_BOT_TOKEN = $env:BOT_TOKEN
$env:DISCORD_TS_CLIENT_ID = $env:CLIENT_ID
if ($env:GUILD_ID) { $env:DISCORD_TS_GUILD_ID = $env:GUILD_ID }

Write-Host "==> netbot run (discord-ts)" -ForegroundColor Cyan
Write-Host "    Bot image   : $env:NETBOT_BOT_CONTAINER_IMAGE" -ForegroundColor Gray
Write-Host "    Channel JID : $env:DISCORD_TEST_CHANNEL_JID" -ForegroundColor Gray
Write-Host "    Guard mode  : $env:NETBOT_CONTAINER_GUARD_MODE" -ForegroundColor Gray
Write-Host ""

dotnet run --project src/netbot.App -- run

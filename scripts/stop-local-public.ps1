<#
.SYNOPSIS
    Stops the local public netbot stack: API, Web, App, and detached channel containers.

.DESCRIPTION
    Stops netbot.Api, netbot.Web, and netbot.App processes launched from this
    repository, shuts down the dotnet build server, removes detached
    netbot-channel-* containers, clears channel status files, and removes a
    stale data/netbot.pid lock file when no matching app processes remain.
#>

[CmdletBinding()]
param(
    [int]$ApiPort = 5225,
    [int]$WebPort = 5256
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$ScriptDir = $PSScriptRoot
$RepoRoot = Split-Path $ScriptDir -Parent

function Write-Step {
    param([string]$Message)
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Get-ContainerCli {
    if (-not [string]::IsNullOrWhiteSpace($env:NETBOT_CONTAINER_BINARY)) {
        return $env:NETBOT_CONTAINER_BINARY
    }

    if ($env:NETBOT_CONTAINER_CLI -and $env:NETBOT_CONTAINER_CLI.Equals("podman", [System.StringComparison]::OrdinalIgnoreCase)) {
        return "podman"
    }

    return "docker"
}

function Get-NetbotProcesses {
    $patterns = @(
        "netbot.Api.csproj",
        "netbot.Web.csproj",
        "netbot.App.csproj",
        "netbot.Api.dll",
        "netbot.Web.dll",
        "netbot.App.dll",
        "netbot.Api.exe",
        "netbot.Web.exe",
        "netbot.App.exe"
    )

    return Get-CimInstance Win32_Process |
        Where-Object {
            $commandLine = $_.CommandLine
            ($_.Name -eq "dotnet.exe" -or $_.Name -like "netbot*.exe") -and
            -not [string]::IsNullOrWhiteSpace($commandLine) -and
            (@($patterns | Where-Object { $commandLine -like "*$_*" }).Count -gt 0)
        } |
        Sort-Object ProcessId -Unique
}

function Stop-NetbotProcesses {
    $processes = Get-NetbotProcesses
    foreach ($process in $processes) {
        Write-Host ("Stopping PID {0}: {1}" -f $process.ProcessId, $process.CommandLine) -ForegroundColor DarkGray
        Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
    }

    foreach ($port in @($ApiPort, $WebPort)) {
        $listeners = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue |
            Select-Object -ExpandProperty OwningProcess -Unique

        foreach ($owningProcessId in $listeners) {
            if ($null -ne $owningProcessId) {
                Write-Host ("Stopping listener on port {0} (PID {1})" -f $port, $owningProcessId) -ForegroundColor DarkGray
                Stop-Process -Id $owningProcessId -Force -ErrorAction SilentlyContinue
            }
        }
    }

    dotnet build-server shutdown | Out-Null

    $deadline = (Get-Date).AddSeconds(15)
    do {
        $remaining = Get-NetbotProcesses
        if (-not $remaining) {
            break
        }

        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)

    Start-Sleep -Seconds 2
}

function Stop-ChannelContainers {
    $containerCli = Get-ContainerCli
    $names = @()

    try {
        $names = & $containerCli ps -a --format "{{.Names}}" 2>$null |
            Where-Object { $_ -like "netbot-channel-*" }
    }
    catch {
        Write-Host ("Unable to enumerate channel containers via {0}: {1}" -f $containerCli, $_.Exception.Message) -ForegroundColor Yellow
        return
    }

    foreach ($name in $names) {
        if ([string]::IsNullOrWhiteSpace($name)) {
            continue
        }

        Write-Host ("Removing channel container {0}" -f $name) -ForegroundColor DarkGray
        $quotedCli = '"{0}"' -f $containerCli
        & cmd.exe /d /c "$quotedCli rm -f $name 1>nul 2>nul" | Out-Null
    }
}

function Clear-ChannelStatusFiles {
    $channelStatusRoot = Join-Path $RepoRoot "data\ipc\channels"
    if (-not (Test-Path $channelStatusRoot)) {
        return
    }

    Get-ChildItem -Path $channelStatusRoot -Directory -ErrorAction SilentlyContinue | ForEach-Object {
        foreach ($relativePath in @("status\current.json", "status\delivered-outbound.json")) {
            $statusFile = Join-Path $_.FullName $relativePath
            if (Test-Path $statusFile) {
                Remove-Item $statusFile -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

function Clear-StaleProcessLock {
    if (Get-NetbotProcesses) {
        return
    }

    $lockPath = Join-Path $RepoRoot "data\netbot.pid"
    if (Test-Path $lockPath) {
        Remove-Item $lockPath -Force -ErrorAction SilentlyContinue
    }
}

Write-Step "Stopping local public netbot stack"
Stop-NetbotProcesses
Stop-ChannelContainers
Clear-ChannelStatusFiles
Clear-StaleProcessLock

Write-Host "Local public stack stopped." -ForegroundColor Green
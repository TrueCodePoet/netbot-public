<#!
.SYNOPSIS
    Stops the local JSON-driven netbot server plane.

.DESCRIPTION
    Stops netbot.Api, netbot.Web, and netbot.App processes launched from this
    repository, removes detached channel containers, clears stale channel status
    files, and respects API/Web ports from the selected stack config.
#>

[CmdletBinding()]
param(
    [string]$ConfigPath = "server-plane.local.json"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$ScriptDir = $PSScriptRoot
$RepoRoot = Split-Path $ScriptDir -Parent

function Write-Step {
    param([string]$Message)
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function ConvertTo-HashtableRecursive {
    param($Value)

    if ($null -eq $Value) {
        return $null
    }

    if ($Value -is [System.Collections.IDictionary]) {
        $result = @{}
        foreach ($entry in $Value.GetEnumerator()) {
            $result[$entry.Key] = ConvertTo-HashtableRecursive -Value $entry.Value
        }

        return $result
    }

    if ($Value -is [pscustomobject]) {
        $result = @{}
        foreach ($property in $Value.PSObject.Properties) {
            $result[$property.Name] = ConvertTo-HashtableRecursive -Value $property.Value
        }

        return $result
    }

    if ($Value -is [System.Collections.IEnumerable] -and -not ($Value -is [string])) {
        $items = @()
        foreach ($item in $Value) {
            $items += @(ConvertTo-HashtableRecursive -Value $item)
        }

        return $items
    }

    return $Value
}

function Resolve-ConfigPath {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return Join-Path $RepoRoot "server-plane.local.json"
    }

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return $Path
    }

    return Join-Path $RepoRoot $Path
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

function Get-StackPorts {
    param([string]$ResolvedConfigPath)

    $apiPort = 5225
    $webPort = 5256

    if (Test-Path $ResolvedConfigPath) {
        try {
            $config = Get-Content $ResolvedConfigPath -Raw | ConvertFrom-Json
            $config = ConvertTo-HashtableRecursive -Value $config
            if ($config.ContainsKey("api") -and $config["api"] -is [hashtable] -and $config["api"].ContainsKey("port")) {
                $apiPort = [int]$config["api"]["port"]
            }

            if ($config.ContainsKey("web") -and $config["web"] -is [hashtable] -and $config["web"].ContainsKey("port")) {
                $webPort = [int]$config["web"]["port"]
            }
        }
        catch {
            Write-Host "Unable to parse stack config for ports; using defaults." -ForegroundColor Yellow
        }
    }

    return @{ ApiPort = $apiPort; WebPort = $webPort }
}

function Get-NetbotProcesses {
    $patterns = @(
        "netbot.Api.csproj",
        "netbot.Web.csproj",
        "netbot.App.csproj",
        "netbot.Api.dll",
        "netbot.Web.dll",
        "netbot.App.dll",
        "src\\netbot.Api\\bin\\",
        "src\\netbot.Web\\bin\\",
        "src\\netbot.App\\bin\\",
        "build\\runtime-bin\\api\\",
        "build\\runtime-bin\\web\\",
        "build\\runtime-bin\\app\\",
        "build\\runtime-bin\\api\\netbot.Api.dll",
        "build\\runtime-bin\\web\\netbot.Web.dll",
        "build\\runtime-bin\\app\\netbot.dll",
        "netbot.Api.exe",
        "netbot.Web.exe",
        "netbot.App.exe",
        "netbot.exe"
    )

    return Get-CimInstance Win32_Process |
        Where-Object {
            $commandLine = $_.CommandLine
            ($_.Name -eq "dotnet.exe" -or $_.Name -eq "powershell.exe" -or $_.Name -eq "pwsh.exe" -or $_.Name -like "netbot*.exe") -and
            -not [string]::IsNullOrWhiteSpace($commandLine) -and
            (@($patterns | Where-Object { $commandLine -like "*$_*" }).Count -gt 0)
        } |
        Sort-Object ProcessId -Unique
}

function Stop-NetbotProcesses {
    param(
        [int]$ApiPort,
        [int]$WebPort
    )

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

$resolvedConfigPath = Resolve-ConfigPath -Path $ConfigPath
$ports = Get-StackPorts -ResolvedConfigPath $resolvedConfigPath

Write-Step "Stopping local server plane"
Stop-NetbotProcesses -ApiPort $ports.ApiPort -WebPort $ports.WebPort
Stop-ChannelContainers
Clear-ChannelStatusFiles
Clear-StaleProcessLock

Write-Host "Local server plane stopped." -ForegroundColor Green
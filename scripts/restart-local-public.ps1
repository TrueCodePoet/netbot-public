<#
.SYNOPSIS
    Restarts the local public netbot stack: API, Web, and App.

.DESCRIPTION
    Stops any existing netbot.Api, netbot.Web, and netbot.App processes that were
    launched from this repository, then starts a fresh local-public stack with the
    known-good binding shape:

      - netbot.Api on 127.0.0.1:5225
      - netbot.Web on 0.0.0.0:5256
      - netbot.App with --force against the same data directory

    Per-process stdout/stderr logs are written under build/runtime-logs/.
#>

[CmdletBinding()]
param(
    [string]$DataDir = "",
    [string]$SecretPath = "",
    [string]$ControlBootstrapToken = "",
    [string]$JwtSigningKey = "",
    [string]$WebBootstrapToken = "",
    [string]$BotImage = "",
    [string]$ContainerImage = "",
    [string]$DiscordEnvFile = "",
    [string]$DiscordBotToken = "",
    [string]$DiscordClientId = "",
    [string]$DiscordGuildId = "",
    [string]$ApiBind = "127.0.0.1",
    [int]$ApiPort = 5225,
    [int]$WebPort = 5256,
    [switch]$SkipHealthChecks
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$ScriptDir = $PSScriptRoot
$RepoRoot = Split-Path $ScriptDir -Parent

if ([string]::IsNullOrWhiteSpace($DataDir)) {
    $DataDir = $RepoRoot
}

if ([string]::IsNullOrWhiteSpace($SecretPath)) {
    $SecretPath = Join-Path $RepoRoot "build\review-secrets\github-token.txt"
}

if ([string]::IsNullOrWhiteSpace($ControlBootstrapToken)) {
    $ControlBootstrapToken = if ($env:NETBOT_CONTROL_BOOTSTRAP_TOKEN) { $env:NETBOT_CONTROL_BOOTSTRAP_TOKEN } else { "review-install-token-1234567890" }
}

if ([string]::IsNullOrWhiteSpace($JwtSigningKey)) {
    $JwtSigningKey = if ($env:NETBOT_CONTROL_JWT_SIGNING_KEY) { $env:NETBOT_CONTROL_JWT_SIGNING_KEY } else { "review-signing-key-1234567890-abcdefghijklmnopqrstuvwxyz" }
}

if ([string]::IsNullOrWhiteSpace($WebBootstrapToken)) {
    $WebBootstrapToken = if ($env:NETBOT_WEB_BOOTSTRAP_TOKEN) { $env:NETBOT_WEB_BOOTSTRAP_TOKEN } else { "review-admin-token-12345678901234567890" }
}

if ([string]::IsNullOrWhiteSpace($BotImage)) {
    $BotImage = if ($env:NETBOT_BOT_CONTAINER_IMAGE) { $env:NETBOT_BOT_CONTAINER_IMAGE } else { "netbot-bot:local" }
}

if ([string]::IsNullOrWhiteSpace($ContainerImage)) {
    $ContainerImage = if ($env:NETBOT_CONTAINER_IMAGE) { $env:NETBOT_CONTAINER_IMAGE } else { "netbot:latest" }
}

if ([string]::IsNullOrWhiteSpace($DiscordEnvFile)) {
    $DiscordEnvFile = Join-Path $RepoRoot "functional\llm-discord-ts\.env.local"
}

function Get-DotEnvValue {
    param(
        [string]$Path,
        [string]$Key
    )

    if (-not (Test-Path $Path)) {
        return $null
    }

    $pattern = '^{0}=(.*)$' -f [regex]::Escape($Key)
    foreach ($line in Get-Content $Path) {
        if ($line -match $pattern) {
            return $Matches[1].Trim()
        }
    }

    return $null
}

if ([string]::IsNullOrWhiteSpace($DiscordBotToken)) {
    $DiscordBotToken = if ($env:DISCORD_TS_BOT_TOKEN) { $env:DISCORD_TS_BOT_TOKEN } elseif ($env:BOT_TOKEN) { $env:BOT_TOKEN } else { Get-DotEnvValue -Path $DiscordEnvFile -Key "BOT_TOKEN" }
}

if ([string]::IsNullOrWhiteSpace($DiscordClientId)) {
    $DiscordClientId = if ($env:DISCORD_TS_CLIENT_ID) { $env:DISCORD_TS_CLIENT_ID } elseif ($env:CLIENT_ID) { $env:CLIENT_ID } else { Get-DotEnvValue -Path $DiscordEnvFile -Key "CLIENT_ID" }
}

if ([string]::IsNullOrWhiteSpace($DiscordGuildId)) {
    $DiscordGuildId = if ($env:DISCORD_TS_GUILD_ID) { $env:DISCORD_TS_GUILD_ID } elseif ($env:GUILD_ID) { $env:GUILD_ID } else { Get-DotEnvValue -Path $DiscordEnvFile -Key "GUILD_ID" }
}

if (-not (Test-Path $SecretPath)) {
    throw "GitHub token file not found: $SecretPath"
}

$logDir = Join-Path $RepoRoot "build\runtime-logs"
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

$runtimeBinDir = Join-Path $RepoRoot "build\runtime-bin"
$apiPublishDir = Join-Path $runtimeBinDir "api"
$webPublishDir = Join-Path $runtimeBinDir "web"
$appPublishDir = Join-Path $runtimeBinDir "app"

$apiProject = Join-Path $RepoRoot "src\netbot.Api\netbot.Api.csproj"
$webProject = Join-Path $RepoRoot "src\netbot.Web\netbot.Web.csproj"
$appProject = Join-Path $RepoRoot "src\netbot.App\netbot.App.csproj"

function Write-Step {
    param([string]$Message)
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Remove-LogFiles {
    param([string]$BaseName)

    foreach ($suffix in @(".stdout.log", ".stderr.log")) {
        $path = Join-Path $logDir ($BaseName + $suffix)
        if (Test-Path $path) {
            Remove-Item $path -Force
        }
    }
}

function Reset-Directory {
    param([string]$Path)

    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            if (Test-Path $Path) {
                Remove-Item $Path -Recurse -Force
            }

            New-Item -ItemType Directory -Force -Path $Path | Out-Null
            return
        }
        catch {
            if ($attempt -eq 3) {
                throw
            }

            Stop-NetbotProcesses
            dotnet build-server shutdown | Out-Null
            Start-Sleep -Seconds 2
        }
    }
}

function Resolve-PublishedDll {
    param(
        [string]$Directory,
        [string[]]$PreferredNames
    )

    foreach ($preferredName in $PreferredNames) {
        $candidate = Join-Path $Directory $preferredName
        if (Test-Path $candidate) {
            return $candidate
        }
    }

    $fallback = Get-ChildItem -Path $Directory -Filter *.dll -File -ErrorAction SilentlyContinue |
        Sort-Object Name |
        Select-Object -First 1

    if ($fallback) {
        return $fallback.FullName
    }

    return $null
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

function Stop-NetbotProcesses {
    $patterns = @(
        "netbot.Api.csproj",
        "netbot.Web.csproj",
        "netbot.App.csproj",
        "netbot.Api.dll",
        "netbot.Web.dll",
        "netbot.App.dll",
        "build\runtime-bin\api\netbot.Api.dll",
        "build\runtime-bin\web\netbot.Web.dll",
        "build\runtime-bin\app\netbot.dll",
        "netbot.Api.exe",
        "netbot.Web.exe",
        "netbot.App.exe"
    )

    $processes = Get-CimInstance Win32_Process |
        Where-Object {
            $commandLine = $_.CommandLine
            ($_.Name -eq "dotnet.exe" -or $_.Name -like "netbot*.exe") -and
            -not [string]::IsNullOrWhiteSpace($commandLine) -and
            (@($patterns | Where-Object { $commandLine -like "*$_*" }).Count -gt 0)
        } |
        Sort-Object ProcessId -Unique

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
        $remaining = Get-CimInstance Win32_Process |
            Where-Object {
                $commandLine = $_.CommandLine
                ($_.Name -eq "dotnet.exe" -or $_.Name -like "netbot*.exe") -and
                -not [string]::IsNullOrWhiteSpace($commandLine) -and
                (@($patterns | Where-Object { $commandLine -like "*$_*" }).Count -gt 0)
            }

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

function Build-DiscordChannelImage {
    if ([string]::IsNullOrWhiteSpace($DiscordBotToken) -or [string]::IsNullOrWhiteSpace($DiscordClientId)) {
        Write-Host "Skipping discord-ts image build because Discord credentials are not configured." -ForegroundColor Yellow
        return
    }

    $channelDir = Join-Path $RepoRoot "channels\discord-ts"
    if (-not (Test-Path $channelDir)) {
        throw "Discord channel directory not found: $channelDir"
    }

    $containerCli = Get-ContainerCli
    Write-Step "Building discord-ts channel image"

    Push-Location $channelDir
    try {
        & $containerCli build -t "netbot-channel-discord-ts:local" .
        if ($LASTEXITCODE -ne 0) {
            throw "discord-ts image build failed."
        }
    }
    finally {
        Pop-Location
    }
}

function Start-NetbotProcess {
    param(
        [string]$Name,
        [string]$WorkingDirectory,
        [string[]]$Arguments,
        [hashtable]$Environment
    )

    Remove-LogFiles -BaseName $Name

    $stdoutPath = Join-Path $logDir ("$Name.stdout.log")
    $stderrPath = Join-Path $logDir ("$Name.stderr.log")

    $assignmentScript = ($Environment.GetEnumerator() |
        Sort-Object Key |
        ForEach-Object {
            '$env:{0} = ''{1}''' -f $_.Key, ([string]$_.Value).Replace("'", "''")
        }) -join "; "

    $argumentScript = ($Arguments | ForEach-Object {
        "'{0}'" -f ([string]$_).Replace("'", "''")
    }) -join ", "

    $resolvedWorkingDirectory = if ([string]::IsNullOrWhiteSpace($WorkingDirectory)) { $RepoRoot } else { $WorkingDirectory }
    $command = "& { $assignmentScript; Set-Location '$($resolvedWorkingDirectory.Replace("'", "''"))'; & dotnet @($argumentScript) }"

    $process = Start-Process `
        -FilePath "powershell" `
        -ArgumentList @("-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", $command) `
        -WorkingDirectory $resolvedWorkingDirectory `
        -RedirectStandardOutput $stdoutPath `
        -RedirectStandardError $stderrPath `
        -PassThru

    Write-Host ("Started {0} (PID {1})" -f $Name, $process.Id) -ForegroundColor Green
    Write-Host ("  stdout: {0}" -f $stdoutPath) -ForegroundColor DarkGray
    Write-Host ("  stderr: {0}" -f $stderrPath) -ForegroundColor DarkGray
    return $process
}

function Build-NetbotProject {
    param(
        [string]$Name,
        [string[]]$Arguments,
        [hashtable]$Environment,
        [string]$PublishDirectory,
        [int]$MaxAttempts = 3
    )

    Write-Step "Building $Name"

    Reset-Directory -Path $PublishDirectory

    $assignmentScript = ($Environment.GetEnumerator() |
        Sort-Object Key |
        ForEach-Object {
            '$env:{0} = ''{1}''' -f $_.Key, ([string]$_.Value).Replace("'", "''")
        }) -join "; "

    $argumentScript = ($Arguments | ForEach-Object {
        "'{0}'" -f ([string]$_).Replace("'", "''")
    }) -join ", "

    $command = "& { $assignmentScript; Set-Location '$($RepoRoot.Replace("'", "''"))'; & dotnet @($argumentScript); if (`$LASTEXITCODE -ne 0) { exit `$LASTEXITCODE } }"

    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        if ($attempt -gt 1) {
            Write-Host ("Retrying {0} build ({1}/{2}) after transient failure." -f $Name, $attempt, $MaxAttempts) -ForegroundColor Yellow
            Stop-NetbotProcesses
            dotnet build-server shutdown | Out-Null
            Start-Sleep -Seconds 2
            Reset-Directory -Path $PublishDirectory
        }

        $output = & powershell -NoProfile -ExecutionPolicy Bypass -Command $command 2>&1
        $exitCode = $LASTEXITCODE

        if ($output) {
            $output | ForEach-Object { Write-Host $_ }
        }

        if ($exitCode -eq 0) {
            return
        }

        $isLastAttempt = $attempt -eq $MaxAttempts
        $looksTransient = ($output | Out-String) -match "used by another process|file lock|because it is being used|Access to the path"
        if ($isLastAttempt -or -not $looksTransient) {
            throw "$Name build failed."
        }
    }
}

function Wait-ForHttp {
    param(
        [string]$Name,
        [string]$Uri,
        [int]$TimeoutSeconds = 30
    )

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            Invoke-WebRequest -Uri $Uri -UseBasicParsing -TimeoutSec 5 | Out-Null
            Write-Host ("{0} responded at {1}" -f $Name, $Uri) -ForegroundColor Green
            return
        }
        catch {
            Start-Sleep -Seconds 1
        }
    }

    throw "$Name did not become ready at $Uri within $TimeoutSeconds seconds."
}

function Assert-Running {
    param(
        [System.Diagnostics.Process]$Process,
        [string]$Name
    )

    Start-Sleep -Seconds 2
    if ($Process.HasExited) {
        throw "$Name exited immediately. Check logs under $logDir."
    }
}

Write-Step "Stopping existing netbot processes"
Stop-NetbotProcesses
Stop-ChannelContainers
Clear-ChannelStatusFiles
Build-DiscordChannelImage

$apiEnvironment = @{
    "NETBOT_DATA_DIR" = $DataDir
    "NETBOT_CONTROL_BOOTSTRAP_TOKEN" = $ControlBootstrapToken
    "NETBOT_CONTROL_JWT_SIGNING_KEY" = $JwtSigningKey
    "NETBOT_CONTROL_BIND" = $ApiBind
    "NETBOT_CONTROL_PORT" = "$ApiPort"
    "NETBOT_BOT_CONTAINER_IMAGE" = $BotImage
    "GITHUB_TOKEN_FILE" = $SecretPath
}

if (-not [string]::IsNullOrWhiteSpace($DiscordBotToken)) {
    $apiEnvironment["DISCORD_TS_BOT_TOKEN"] = $DiscordBotToken
}

if (-not [string]::IsNullOrWhiteSpace($DiscordClientId)) {
    $apiEnvironment["DISCORD_TS_CLIENT_ID"] = $DiscordClientId
}

if (-not [string]::IsNullOrWhiteSpace($DiscordGuildId)) {
    $apiEnvironment["DISCORD_TS_GUILD_ID"] = $DiscordGuildId
}

$webEnvironment = @{
    "NETBOT_CONTROL_API_BASE_URL" = "http://127.0.0.1:$ApiPort/"
    "NETBOT_WEB_BOOTSTRAP_TOKEN" = $WebBootstrapToken
    "NETBOT_CONTROL_BOOTSTRAP_TOKEN" = $ControlBootstrapToken
    "ASPNETCORE_URLS" = "http://0.0.0.0:$WebPort"
}

$appEnvironment = @{
    "NETBOT_DATA_DIR" = $DataDir
    "NETBOT_CONTROL_API_BASE_URL" = "http://127.0.0.1:$ApiPort/"
    "NETBOT_CONTAINER_CONTROL_API_BASE_URL" = "http://host.docker.internal:$ApiPort/"
    "NETBOT_CONTROL_BOOTSTRAP_TOKEN" = $ControlBootstrapToken
    "NETBOT_BOT_CONTAINER_IMAGE" = $BotImage
    "NETBOT_CONTAINER_IMAGE" = $ContainerImage
    "GITHUB_TOKEN_FILE" = $SecretPath
}

if (-not [string]::IsNullOrWhiteSpace($DiscordBotToken)) {
    $appEnvironment["DISCORD_TS_BOT_TOKEN"] = $DiscordBotToken
}

if (-not [string]::IsNullOrWhiteSpace($DiscordClientId)) {
    $appEnvironment["DISCORD_TS_CLIENT_ID"] = $DiscordClientId
}

if (-not [string]::IsNullOrWhiteSpace($DiscordGuildId)) {
    $appEnvironment["DISCORD_TS_GUILD_ID"] = $DiscordGuildId
}

$apiBuildArgs = @{
    Name = "netbot.Api"
    Arguments = @("publish", "-c", "Release", "-nologo", "-o", $apiPublishDir, $apiProject)
    Environment = $apiEnvironment
    PublishDirectory = $apiPublishDir
}
Build-NetbotProject @apiBuildArgs

$webBuildArgs = @{
    Name = "netbot.Web"
    Arguments = @("publish", "-c", "Release", "-nologo", "-o", $webPublishDir, $webProject)
    Environment = $webEnvironment
    PublishDirectory = $webPublishDir
}
Build-NetbotProject @webBuildArgs

$appBuildArgs = @{
    Name = "netbot.App"
    Arguments = @("publish", "-c", "Release", "-nologo", "-o", $appPublishDir, $appProject)
    Environment = $appEnvironment
    PublishDirectory = $appPublishDir
}
Build-NetbotProject @appBuildArgs

$apiDll = Resolve-PublishedDll -Directory $apiPublishDir -PreferredNames @("netbot.Api.dll")
$webDll = Resolve-PublishedDll -Directory $webPublishDir -PreferredNames @("netbot.Web.dll")
$appDll = Resolve-PublishedDll -Directory $appPublishDir -PreferredNames @("netbot.App.dll", "netbot.dll")

foreach ($requiredArtifact in @($apiDll, $webDll, $appDll)) {
    if (-not (Test-Path $requiredArtifact)) {
        throw "Expected published artifact not found: $requiredArtifact"
    }
}

Write-Step "Starting netbot.Api"
$apiStartArgs = @{
    Name = "netbot-api"
    WorkingDirectory = $apiPublishDir
    Arguments = @($apiDll)
    Environment = $apiEnvironment
}
$apiProcess = Start-NetbotProcess @apiStartArgs

Write-Step "Starting netbot.Web"
$webStartArgs = @{
    Name = "netbot-web"
    WorkingDirectory = $webPublishDir
    Arguments = @($webDll)
    Environment = $webEnvironment
}
$webProcess = Start-NetbotProcess @webStartArgs

Write-Step "Starting netbot.App"
$appStartArgs = @{
    Name = "netbot-app"
    WorkingDirectory = $appPublishDir
    Arguments = @($appDll, "run", "--force")
    Environment = $appEnvironment
}
$appProcess = Start-NetbotProcess @appStartArgs

Assert-Running -Process $apiProcess -Name "netbot.Api"
Assert-Running -Process $webProcess -Name "netbot.Web"
Assert-Running -Process $appProcess -Name "netbot.App"

if (-not $SkipHealthChecks) {
    Write-Step "Waiting for health checks"
    Wait-ForHttp -Name "netbot.Api" -Uri "http://127.0.0.1:$ApiPort/healthz"
    Wait-ForHttp -Name "netbot.Web" -Uri "http://127.0.0.1:$WebPort/"
}

Write-Host "" 
Write-Host "Local public stack is running." -ForegroundColor Green
Write-Host ("  API : http://127.0.0.1:{0}/healthz" -f $ApiPort) -ForegroundColor Gray
Write-Host ("  Web : http://127.0.0.1:{0}/" -f $WebPort) -ForegroundColor Gray
Write-Host ("  Logs: {0}" -f $logDir) -ForegroundColor Gray
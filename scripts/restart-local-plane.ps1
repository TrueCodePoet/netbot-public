<#!
.SYNOPSIS
    Restarts the local netbot server plane from a JSON stack file.

.DESCRIPTION
    Reconciles an agent-first stack definition into a running local topology:
      - netbot.Api
      - netbot.Web
      - netbot.App
      - channel endpoints, route bindings, and group runtime overrides

    The stack file is the source of truth for agents and their communication
    surfaces. Optional env files are only used as secret/value sources.
#>

[CmdletBinding()]
param(
    [string]$ConfigPath = "server-plane.local.json",
    [switch]$SkipHealthChecks
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$ScriptDir = $PSScriptRoot
$RepoRoot = Split-Path $ScriptDir -Parent
$logDir = Join-Path $RepoRoot "build\runtime-logs"
$runtimeBinDir = Join-Path $RepoRoot "build\runtime-bin"
$apiPublishDir = Join-Path $runtimeBinDir "api"
$webPublishDir = Join-Path $runtimeBinDir "web"
$appPublishDir = Join-Path $runtimeBinDir "app"

function Write-Step {
    param([string]$Message)
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Resolve-RepoPath {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return $RepoRoot
    }

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return $Path
    }

    return Join-Path $RepoRoot $Path
}

function Resolve-ConfigPath {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return Join-Path $RepoRoot "server-plane.local.json"
    }

    return Resolve-RepoPath -Path $Path
}

function Import-EnvFile {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not (Test-Path $Path)) {
        throw "Env file not found: $Path"
    }

    Get-Content $Path | ForEach-Object {
        $line = $_.Trim()
        if ([string]::IsNullOrWhiteSpace($line) -or $line.StartsWith("#")) {
            return
        }

        $parts = $line -split "=", 2
        if ($parts.Count -ne 2) {
            return
        }

        $key = $parts[0].Trim()
        $value = $parts[1].Trim()
        Set-Item -Path "env:$key" -Value $value
    }
}

function Resolve-TemplateString {
    param([string]$Value)

    if ($null -eq $Value) {
        return $null
    }

    return ([regex]::Replace($Value, '\$\{([^}:]+)(?::([^}]*))?\}', {
        param($match)

        $name = $match.Groups[1].Value
        $defaultValue = if ($match.Groups[2].Success) { $match.Groups[2].Value } else { $null }
        $resolved = [Environment]::GetEnvironmentVariable($name)
        if (-not [string]::IsNullOrWhiteSpace($resolved)) {
            return $resolved
        }

        if ($null -ne $defaultValue) {
            return $defaultValue
        }

        throw "Missing required environment value: $name"
    }))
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

function Has-ConfigKey {
    param(
        $Map,
        [string]$Key
    )

    return ($Map -is [System.Collections.IDictionary] -and $Map.ContainsKey($Key))
}

function Get-ConfigValue {
    param(
        $Map,
        [string]$Key,
        $Default = $null
    )

    if (Has-ConfigKey -Map $Map -Key $Key) {
        return $Map[$Key]
    }

    return $Default
}

function Resolve-ConfigValue {
    param($Value)

    if ($null -eq $Value) {
        return $null
    }

    if ($Value -is [string]) {
        return Resolve-TemplateString -Value $Value
    }

    if ($Value -is [System.Collections.IDictionary]) {
        $resolved = @{}
        foreach ($entry in $Value.GetEnumerator()) {
            $resolved[$entry.Key] = Resolve-ConfigValue -Value $entry.Value
        }

        return $resolved
    }

    if ($Value -is [System.Collections.IEnumerable] -and -not ($Value -is [string])) {
        $items = @()
        foreach ($item in $Value) {
            $items += @(Resolve-ConfigValue -Value $item)
        }

        return $items
    }

    return $Value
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

function Remove-LogFiles {
    param([string]$BaseName)

    foreach ($suffix in @(".stdout.log", ".stderr.log")) {
        $path = Join-Path $logDir ($BaseName + $suffix)
        if (Test-Path $path) {
            Remove-Item $path -Force
        }
    }
}

function Stop-ProcessesUsingPath {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return
    }

    $escapedPath = [regex]::Escape($Path)
    $processes = Get-CimInstance Win32_Process |
        Where-Object {
            -not [string]::IsNullOrWhiteSpace($_.CommandLine) -and
            $_.CommandLine -match $escapedPath
        } |
        Sort-Object ProcessId -Unique

    foreach ($process in $processes) {
        Write-Host ("Stopping path holder PID {0}: {1}" -f $process.ProcessId, $process.CommandLine) -ForegroundColor DarkGray
        Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
    }
}

function Reset-Directory {
    param([string]$Path)

    if (Test-Path $Path) {
        try {
            Remove-Item $Path -Recurse -Force
        }
        catch {
            Stop-ProcessesUsingPath -Path $Path
            Start-Sleep -Seconds 2
            Remove-Item $Path -Recurse -Force
        }
    }

    New-Item -ItemType Directory -Force -Path $Path | Out-Null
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

function Build-NetbotProject {
    param(
        [string]$Name,
        [string[]]$Arguments,
        [hashtable]$Environment,
        [string]$PublishDirectory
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
    & powershell -NoProfile -ExecutionPolicy Bypass -Command $command
    if ($LASTEXITCODE -ne 0) {
        throw "$Name build failed."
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

function Wait-ForChannelStatus {
    param(
        [string]$Path,
        [string]$DisplayName,
        [int]$TimeoutSeconds = 120
    )

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $Path) {
            try {
                $status = Get-Content $Path -Raw | ConvertFrom-Json
                Write-Host ("  [{0}] state={1}" -f $DisplayName, $status.state) -ForegroundColor Gray
                if ($status.state -eq "connected") {
                    return
                }
                if ($status.state -eq "failed") {
                    throw "$DisplayName failed: $($status.lastError)"
                }
            }
            catch {
            }
        }

        Start-Sleep -Seconds 2
    }

    throw "Timed out waiting for $DisplayName to connect."
}

function Invoke-ApiJson {
    param(
        [Parameter(Mandatory = $true)][ValidateSet("GET", "POST", "DELETE")][string]$Method,
        [Parameter(Mandatory = $true)][string]$Uri,
        [hashtable]$Headers,
        $Body
    )

    $invokeParams = @{
        Method = $Method
        Uri = $Uri
        TimeoutSec = 20
    }

    if ($Headers) {
        $invokeParams.Headers = $Headers
    }

    if ($PSBoundParameters.ContainsKey("Body") -and $null -ne $Body) {
        $invokeParams.ContentType = "application/json"
        $invokeParams.Body = ($Body | ConvertTo-Json -Depth 20)
    }

    return Invoke-RestMethod @invokeParams
}

function Invoke-DotNetCommand {
    param(
        [string[]]$Arguments,
        [hashtable]$Environment,
        [switch]$IgnoreExitCode
    )

    $assignmentScript = ($Environment.GetEnumerator() |
        Sort-Object Key |
        ForEach-Object {
            '$env:{0} = ''{1}''' -f $_.Key, ([string]$_.Value).Replace("'", "''")
        }) -join "; "

    $argumentScript = ($Arguments | ForEach-Object {
        "'{0}'" -f ([string]$_).Replace("'", "''")
    }) -join ", "

    $command = "& { $assignmentScript; Set-Location '$($RepoRoot.Replace("'", "''"))'; & dotnet @($argumentScript); if (`$LASTEXITCODE -ne 0) { exit `$LASTEXITCODE } }"
    & powershell -NoProfile -ExecutionPolicy Bypass -Command $command
    $exitCode = $LASTEXITCODE
    if (-not $IgnoreExitCode -and $exitCode -ne 0) {
        throw "dotnet command failed with exit code $exitCode"
    }

    return $exitCode
}

function Get-ManagedStatePath {
    param([string]$StackId)

    $stateDir = Join-Path $RepoRoot "build\server-plane"
    New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
    return Join-Path $stateDir ("{0}.state.json" -f $StackId)
}

function Load-ManagedState {
    param([string]$StackId)

    $path = Get-ManagedStatePath -StackId $StackId
    if (-not (Test-Path $path)) {
        return @{ endpointIds = @(); bindingIds = @() }
    }

    $state = Get-Content $path -Raw | ConvertFrom-Json
    return ConvertTo-HashtableRecursive -Value $state
}

function Save-ManagedState {
    param(
        [string]$StackId,
        [string[]]$EndpointIds,
        [string[]]$BindingIds
    )

    $path = Get-ManagedStatePath -StackId $StackId
    @{
        endpointIds = $EndpointIds
        bindingIds = $BindingIds
    } | ConvertTo-Json -Depth 10 | Set-Content -Path $path -Encoding UTF8
}

function Get-ChannelManifest {
    param([string]$ChannelId)

    $channelDir = Join-Path $RepoRoot (Join-Path "channels" $ChannelId)
    $manifestPath = Join-Path $channelDir "channel.json"
    if (-not (Test-Path $manifestPath)) {
        throw "Channel manifest not found for $ChannelId at $manifestPath"
    }

    $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
    $manifest = ConvertTo-HashtableRecursive -Value $manifest
    return @{
        ChannelDir = $channelDir
        Image = [string]$manifest["image"]
        ChannelId = [string]$manifest["id"]
    }
}

function Build-ChannelImages {
    param([object[]]$Channels)

    $containerCli = Get-ContainerCli
    foreach ($channel in $Channels) {
        $channelEnabled = Get-ConfigValue -Map $channel -Key "enabled" -Default $true
        if ($channelEnabled -is [bool] -and -not $channelEnabled) {
            continue
        }

        $buildImage = Get-ConfigValue -Map $channel -Key "buildImage" -Default $false
        if ($buildImage -is [bool] -and -not $buildImage) {
            continue
        }

        $manifest = Get-ChannelManifest -ChannelId (Get-ConfigValue -Map $channel -Key "channelId")
        Write-Step "Building $($manifest.ChannelId) channel image"
        Push-Location $manifest.ChannelDir
        try {
            & $containerCli build -t $manifest.Image .
            if ($LASTEXITCODE -ne 0) {
                throw "Channel image build failed for $($manifest.ChannelId)."
            }
        }
        finally {
            Pop-Location
        }
    }
}

function Get-PassThroughEnvironment {
    $names = @(
        "COPILOT_GITHUB_TOKEN",
        "COPILOT_GITHUB_TOKEN_FILE",
        "GH_TOKEN",
        "GH_TOKEN_FILE",
        "GITHUB_TOKEN",
        "GITHUB_TOKEN_FILE",
        "OPENAI_API_KEY",
        "OPENAI_API_KEY_FILE",
        "AZURE_OPENAI_API_KEY",
        "AZURE_OPENAI_API_KEY_FILE",
        "ANTHROPIC_AUTH_TOKEN",
        "ANTHROPIC_AUTH_TOKEN_FILE",
        "ANTHROPIC_API_KEY",
        "ANTHROPIC_API_KEY_FILE",
        "OPENAI_BASE_URL",
        "OPENAI_MODEL",
        "OPENAI_TEMPERATURE",
        "NETBOT_CONTAINER_GUARD_MODE",
        "NETBOT_CONTAINER_CLI",
        "NETBOT_CONTAINER_BINARY"
    )

    $result = @{}
    foreach ($name in $names) {
        $value = [Environment]::GetEnvironmentVariable($name)
        if (-not [string]::IsNullOrWhiteSpace($value)) {
            $result[$name] = $value
        }
    }

    return $result
}

function Merge-Hashtables {
    param(
        [hashtable]$Base,
        [hashtable]$Overlay
    )

    $merged = @{}
    foreach ($entry in $Base.GetEnumerator()) {
        $merged[$entry.Key] = $entry.Value
    }

    foreach ($entry in $Overlay.GetEnumerator()) {
        $merged[$entry.Key] = $entry.Value
    }

    return $merged
}

function New-SafeId {
    param([string]$Value)

    $normalized = if ($null -eq $Value) { "" } else { [string]$Value }
    $normalized = $normalized.ToLowerInvariant()
    $normalized = [regex]::Replace($normalized, '[^a-z0-9]+', '-')
    return $normalized.Trim('-')
}

function Get-AgentRuntimeArguments {
    param($Agent)

    $args = @("run", "--project", "src/netbot.App", "--", "groups", "runtime", "set", "--folder", $Agent.folder)
    $runtime = Get-ConfigValue -Map $Agent -Key "runtime" -Default @{}
    $hasUpdates = $false

    $engine = Get-ConfigValue -Map $runtime -Key "engine"
    if (-not [string]::IsNullOrWhiteSpace([string]$engine)) {
        $args += @("--engine", [string]$engine)
        $hasUpdates = $true
    }

    $model = Get-ConfigValue -Map $runtime -Key "model"
    if (-not [string]::IsNullOrWhiteSpace([string]$model)) {
        $args += @("--model", [string]$model)
        $hasUpdates = $true
    }

    $botRuntimeImage = Get-ConfigValue -Map $runtime -Key "botRuntimeImage"
    if (-not [string]::IsNullOrWhiteSpace([string]$botRuntimeImage)) {
        $args += @("--bot-runtime-image", [string]$botRuntimeImage)
        $hasUpdates = $true
    }

    $thinking = Get-ConfigValue -Map $runtime -Key "thinking"
    if (-not [string]::IsNullOrWhiteSpace([string]$thinking)) {
        $args += @("--thinking", [string]$thinking)
        $hasUpdates = $true
    }

    return @{ HasUpdates = $hasUpdates; Arguments = $args }
}

function Get-DesiredResources {
    param(
        [string]$StackId,
        [object[]]$Agents
    )

    $endpointPayloads = @()
    $bindingPayloads = @()
    $waitTargets = @{}

    foreach ($agent in $Agents) {
        $agentEnabled = Get-ConfigValue -Map $agent -Key "enabled" -Default $true
        if ($agentEnabled -is [bool] -and -not $agentEnabled) {
            continue
        }

        $communications = @(Get-ConfigValue -Map $agent -Key "communications" -Default @())
        $agentName = Get-ConfigValue -Map $agent -Key "name" -Default $agent.folder

        foreach ($communication in $communications) {
            $communicationEnabled = Get-ConfigValue -Map $communication -Key "enabled" -Default $true
            if ($communicationEnabled -is [bool] -and -not $communicationEnabled) {
                continue
            }

            $kind = [string](Get-ConfigValue -Map $communication -Key "kind")
            if ([string]::IsNullOrWhiteSpace($kind)) {
                throw "Agent '$($agent.folder)' has a communication without a kind."
            }

            switch ($kind) {
                "endpoint" {
                    $endpointId = [string](Get-ConfigValue -Map $communication -Key "endpointId")
                    if ([string]::IsNullOrWhiteSpace($endpointId)) {
                        throw "Endpoint communication for '$($agent.folder)' requires endpointId."
                    }

                    $channelId = [string](Get-ConfigValue -Map $communication -Key "channelId")
                    $runtimeKey = "{0}--{1}" -f $channelId, $endpointId
                    $displayName = Get-ConfigValue -Map $communication -Key "displayName" -Default ("{0} {1}" -f $agentName, $channelId)
                    $settings = Get-ConfigValue -Map $communication -Key "settings" -Default @{}
                    $secretValues = Get-ConfigValue -Map $communication -Key "secrets" -Default @{}
                    $bindingId = Get-ConfigValue -Map $communication -Key "bindingId"
                    if ([string]::IsNullOrWhiteSpace($bindingId)) {
                        $bindingId = New-SafeId -Value ("{0}-{1}-{2}" -f $StackId, $agent.folder, $endpointId)
                    }

                    $priority = Get-ConfigValue -Map $communication -Key "priority" -Default 10
                    $endpointPayloads += @{
                        endpointId = $endpointId
                        body = @{
                            channelId = $channelId
                            displayName = $displayName
                            accountId = Get-ConfigValue -Map $communication -Key "accountId"
                            enabled = $true
                            settings = $settings
                            secretValues = $secretValues
                        }
                    }

                    $bindingPayloads += @{
                        bindingId = $bindingId
                        body = @{
                            agentId = $agent.folder
                            channelId = $channelId
                            instanceId = $runtimeKey
                            chatJid = Get-ConfigValue -Map $communication -Key "chatJid"
                            priority = [int]$priority
                            enabled = $true
                        }
                    }

                    $waitTargets[$runtimeKey] = @{ Path = Join-Path $RepoRoot ("data\ipc\channels\{0}\status\current.json" -f $runtimeKey); Name = $runtimeKey }
                }

                "source" {
                    $channelId = [string](Get-ConfigValue -Map $communication -Key "channelId")
                    $source = Get-ConfigValue -Map $communication -Key "source"
                    if (-not $source) {
                        throw "Source communication for '$($agent.folder)' requires source."
                    }

                    $source = [string]$source
                    $chatJid = Get-ConfigValue -Map $communication -Key "chatJid" -Default ("{0}@{1}" -f $source, $channelId)
                    $bindingId = Get-ConfigValue -Map $communication -Key "bindingId"
                    if ([string]::IsNullOrWhiteSpace($bindingId)) {
                        $bindingId = New-SafeId -Value ("{0}-{1}-{2}-{3}" -f $StackId, $agent.folder, $channelId, $source)
                    }

                    $priority = Get-ConfigValue -Map $communication -Key "priority" -Default 10
                    $bindingPayloads += @{
                        bindingId = $bindingId
                        body = @{
                            agentId = $agent.folder
                            channelId = $channelId
                            instanceId = $null
                            chatJid = $chatJid
                            priority = [int]$priority
                            enabled = $true
                        }
                    }

                    $waitTargets[$channelId] = @{ Path = Join-Path $RepoRoot ("data\ipc\channels\{0}\status\current.json" -f $channelId); Name = $channelId }
                }

                default {
                    throw "Unsupported communication kind '$kind' for agent '$($agent.folder)'."
                }
            }
        }
    }

    return @{
        Endpoints = $endpointPayloads
        Bindings = $bindingPayloads
        WaitTargets = $waitTargets.Values
    }
}

$resolvedConfigPath = Resolve-ConfigPath -Path $ConfigPath
if (-not (Test-Path $resolvedConfigPath)) {
    throw "Stack config not found: $resolvedConfigPath"
}

$rawConfig = Get-Content $resolvedConfigPath -Raw | ConvertFrom-Json
$rawConfig = ConvertTo-HashtableRecursive -Value $rawConfig
foreach ($envFile in @($rawConfig["envFiles"])) {
    if (-not [string]::IsNullOrWhiteSpace($envFile)) {
        Import-EnvFile -Path (Resolve-RepoPath -Path $envFile)
    }
}

$config = Resolve-ConfigValue -Value $rawConfig
$stackId = [string](Get-ConfigValue -Map $config -Key "stackId" -Default "local-server-plane")

$dataDir = Resolve-RepoPath -Path (Get-ConfigValue -Map $config.runtime -Key "dataDir" -Default ".")
$apiBind = [string](Get-ConfigValue -Map $config.api -Key "bind" -Default "127.0.0.1")
$apiPort = [int](Get-ConfigValue -Map $config.api -Key "port" -Default 5225)
$webEnabled = if ($config.web.ContainsKey("enabled")) { [bool]$config.web.enabled } else { $true }
$webBind = [string](Get-ConfigValue -Map $config.web -Key "bind" -Default "0.0.0.0")
$webPort = [int](Get-ConfigValue -Map $config.web -Key "port" -Default 5256)
$botImage = [string](Get-ConfigValue -Map $config.runtime -Key "botImage")
$containerImage = [string](Get-ConfigValue -Map $config.runtime -Key "containerImage")
$controlBootstrapToken = [string](Get-ConfigValue -Map $config.runtime -Key "controlBootstrapToken")
$jwtSigningKey = [string](Get-ConfigValue -Map $config.runtime -Key "jwtSigningKey")
$webBootstrapToken = [string](Get-ConfigValue -Map $config.runtime -Key "webBootstrapToken")
$githubTokenFileConfig = Get-ConfigValue -Map $config.runtime -Key "githubTokenFile"
$githubTokenFile = if (-not [string]::IsNullOrWhiteSpace([string]$githubTokenFileConfig)) { Resolve-RepoPath -Path $githubTokenFileConfig } else { $null }

if ([string]::IsNullOrWhiteSpace($webBootstrapToken)) {
    $webBootstrapToken = $controlBootstrapToken
}

if ([string]::IsNullOrWhiteSpace($botImage)) {
    throw "runtime.botImage is required in $resolvedConfigPath"
}

New-Item -ItemType Directory -Force -Path $logDir | Out-Null

$apiProject = Join-Path $RepoRoot "src\netbot.Api\netbot.Api.csproj"
$webProject = Join-Path $RepoRoot "src\netbot.Web\netbot.Web.csproj"
$appProject = Join-Path $RepoRoot "src\netbot.App\netbot.App.csproj"

$passThroughEnvironment = Get-PassThroughEnvironment

$channelEnvironment = @{}
foreach ($channel in @($config.channels)) {
    $channelEnv = Get-ConfigValue -Map $channel -Key "env"
    if ($channelEnv -is [hashtable]) {
        foreach ($entry in $channelEnv.GetEnumerator()) {
            $channelEnvironment[$entry.Key] = [string]$entry.Value
        }
    }
}

$sharedEnvironment = @{
    "NETBOT_DATA_DIR" = $dataDir
    "NETBOT_CONTROL_BOOTSTRAP_TOKEN" = $controlBootstrapToken
    "NETBOT_CONTROL_JWT_SIGNING_KEY" = $jwtSigningKey
    "NETBOT_BOT_CONTAINER_IMAGE" = $botImage
    "NETBOT_CONTAINER_IMAGE" = $containerImage
}

$containerGuardMode = Get-ConfigValue -Map $config.runtime -Key "containerGuardMode"
if (-not [string]::IsNullOrWhiteSpace([string]$containerGuardMode)) {
    $sharedEnvironment["NETBOT_CONTAINER_GUARD_MODE"] = [string]$containerGuardMode
}

if (-not [string]::IsNullOrWhiteSpace($githubTokenFile)) {
    $sharedEnvironment["GITHUB_TOKEN_FILE"] = $githubTokenFile
}

$apiEnvironment = Merge-Hashtables -Base $passThroughEnvironment -Overlay (Merge-Hashtables -Base $sharedEnvironment -Overlay @{
    "NETBOT_CONTROL_BIND" = $apiBind
    "NETBOT_CONTROL_PORT" = "$apiPort"
})

$webEnvironment = Merge-Hashtables -Base $passThroughEnvironment -Overlay @{
    "NETBOT_CONTROL_API_BASE_URL" = "http://127.0.0.1:$apiPort/"
    "NETBOT_WEB_BOOTSTRAP_TOKEN" = $webBootstrapToken
    "NETBOT_CONTROL_BOOTSTRAP_TOKEN" = $controlBootstrapToken
    "ASPNETCORE_URLS" = ("http://{0}:{1}" -f $webBind, $webPort)
}

$appEnvironment = Merge-Hashtables -Base $passThroughEnvironment -Overlay (Merge-Hashtables -Base $sharedEnvironment -Overlay (Merge-Hashtables -Base $channelEnvironment -Overlay @{
    "NETBOT_CONTROL_API_BASE_URL" = "http://127.0.0.1:$apiPort/"
    "NETBOT_CONTAINER_CONTROL_API_BASE_URL" = "http://host.docker.internal:$apiPort/"
}))

$desired = Get-DesiredResources -StackId $stackId -Agents @($config.agents)

Write-Step "Stopping existing server plane"
Stop-NetbotProcesses -ApiPort $apiPort -WebPort $webPort
Stop-ChannelContainers
Clear-ChannelStatusFiles

Build-ChannelImages -Channels @($config.channels)

$apiBuildArgs = @{
    Name = "netbot.Api"
    Arguments = @("publish", "-c", "Release", "-nologo", "-o", $apiPublishDir, $apiProject)
    Environment = $apiEnvironment
    PublishDirectory = $apiPublishDir
}
Build-NetbotProject @apiBuildArgs

if ($webEnabled) {
    $webBuildArgs = @{
        Name = "netbot.Web"
        Arguments = @("publish", "-c", "Release", "-nologo", "-o", $webPublishDir, $webProject)
        Environment = $webEnvironment
        PublishDirectory = $webPublishDir
    }
    Build-NetbotProject @webBuildArgs
}

$appBuildArgs = @{
    Name = "netbot.App"
    Arguments = @("publish", "-c", "Release", "-nologo", "-o", $appPublishDir, $appProject)
    Environment = $appEnvironment
    PublishDirectory = $appPublishDir
}
Build-NetbotProject @appBuildArgs

$apiDll = Resolve-PublishedDll -Directory $apiPublishDir -PreferredNames @("netbot.Api.dll")
$appDll = Resolve-PublishedDll -Directory $appPublishDir -PreferredNames @("netbot.App.dll", "netbot.dll")
$webDll = if ($webEnabled) { Resolve-PublishedDll -Directory $webPublishDir -PreferredNames @("netbot.Web.dll") } else { $null }

Write-Step "Starting netbot.Api"
$apiProcess = Start-NetbotProcess -Name "netbot-api" -WorkingDirectory $apiPublishDir -Arguments @($apiDll) -Environment $apiEnvironment
Assert-Running -Process $apiProcess -Name "netbot.Api"
Wait-ForHttp -Name "netbot.Api" -Uri "http://127.0.0.1:$apiPort/healthz"

$setupStatus = Invoke-ApiJson -Method GET -Uri "http://127.0.0.1:$apiPort/api/setup/status"
if ($setupStatus.NeedsBootstrap) {
    Write-Step "Bootstrapping persisted operator token"
    Invoke-ApiJson -Method POST -Uri "http://127.0.0.1:$apiPort/api/setup/bootstrap-admin" -Body @{
        installToken = $controlBootstrapToken
        displayName = "Local Operator"
        bootstrapToken = $webBootstrapToken
    } | Out-Null
}

foreach ($agent in @($config.agents)) {
    $agentEnabled = Get-ConfigValue -Map $agent -Key "enabled" -Default $true
    if ($agentEnabled -is [bool] -and -not $agentEnabled) {
        continue
    }

    $folderPath = Join-Path $RepoRoot (Join-Path "groups" $agent.folder)
    if (-not (Test-Path $folderPath)) {
        throw "Agent folder not found: $folderPath"
    }

    $agentName = [string](Get-ConfigValue -Map $agent -Key "name" -Default $agent.folder)
    $agentTrigger = [string](Get-ConfigValue -Map $agent -Key "trigger" -Default ".*")
    $requiresTrigger = if ((Get-ConfigValue -Map $agent -Key "requiresTrigger" -Default $false)) { "true" } else { "false" }

    Write-Step "Registering agent group $($agent.folder)"
    Invoke-DotNetCommand -Environment $appEnvironment -IgnoreExitCode -Arguments @(
        "run", "--project", "src/netbot.App", "--", "groups", "register",
        "--jid", $agent.registeredJid,
        "--name", $agentName,
        "--folder", $agent.folder,
        "--trigger", $agentTrigger,
        "--requires-trigger", $requiresTrigger
    ) | Out-Null

    $runtimeCommand = Get-AgentRuntimeArguments -Agent $agent
    if ($runtimeCommand.HasUpdates) {
        Write-Step "Applying runtime config for $($agent.folder)"
        Invoke-DotNetCommand -Environment $appEnvironment -Arguments $runtimeCommand.Arguments | Out-Null
    }
}

$tokenResponse = Invoke-ApiJson -Method POST -Uri "http://127.0.0.1:$apiPort/api/auth/token" -Body @{ bootstrapToken = $controlBootstrapToken }
$headers = @{ Authorization = "Bearer $($tokenResponse.accessToken)" }

$previousState = Load-ManagedState -StackId $stackId
$desiredEndpointIds = @($desired.Endpoints | ForEach-Object { $_.endpointId })
$desiredBindingIds = @($desired.Bindings | ForEach-Object { $_.bindingId })

foreach ($bindingId in @($previousState.bindingIds)) {
    if ($desiredBindingIds -notcontains $bindingId) {
        Invoke-ApiJson -Method DELETE -Uri "http://127.0.0.1:$apiPort/api/route-bindings/$bindingId" -Headers $headers | Out-Null
    }
}

foreach ($endpointId in @($previousState.endpointIds)) {
    if ($desiredEndpointIds -notcontains $endpointId) {
        Invoke-ApiJson -Method DELETE -Uri "http://127.0.0.1:$apiPort/api/channel-endpoints/$endpointId" -Headers $headers | Out-Null
    }
}

foreach ($endpoint in @($desired.Endpoints)) {
    Invoke-ApiJson -Method POST -Uri "http://127.0.0.1:$apiPort/api/channel-endpoints/$($endpoint.endpointId)" -Headers $headers -Body $endpoint.body | Out-Null
}

foreach ($binding in @($desired.Bindings)) {
    Invoke-ApiJson -Method POST -Uri "http://127.0.0.1:$apiPort/api/route-bindings/$($binding.bindingId)" -Headers $headers -Body $binding.body | Out-Null
}

Save-ManagedState -StackId $stackId -EndpointIds $desiredEndpointIds -BindingIds $desiredBindingIds

if ($webEnabled) {
    Write-Step "Starting netbot.Web"
    $webProcess = Start-NetbotProcess -Name "netbot-web" -WorkingDirectory $webPublishDir -Arguments @($webDll) -Environment $webEnvironment
    Assert-Running -Process $webProcess -Name "netbot.Web"
}

Write-Step "Starting netbot.App"
$appProcess = Start-NetbotProcess -Name "netbot-app" -WorkingDirectory $appPublishDir -Arguments @($appDll, "run", "--force") -Environment $appEnvironment
Assert-Running -Process $appProcess -Name "netbot.App"

if ($webEnabled -and -not $SkipHealthChecks) {
    Wait-ForHttp -Name "netbot.Web" -Uri "http://127.0.0.1:$webPort/"
}

if (-not $SkipHealthChecks) {
    Write-Step "Waiting for channel health"
    foreach ($target in @($desired.WaitTargets)) {
        Wait-ForChannelStatus -Path $target.Path -DisplayName $target.Name
    }
}

Write-Host ""
Write-Host "Local server plane is running." -ForegroundColor Green
Write-Host ("  Config : {0}" -f $resolvedConfigPath) -ForegroundColor Gray
Write-Host ("  API    : http://127.0.0.1:{0}/healthz" -f $apiPort) -ForegroundColor Gray
if ($webEnabled) {
    Write-Host ("  Web    : http://127.0.0.1:{0}/" -f $webPort) -ForegroundColor Gray
}
Write-Host ("  Logs   : {0}" -f $logDir) -ForegroundColor Gray
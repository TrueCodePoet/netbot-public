param(
    [switch]$ClearSessions,
    [switch]$Cleanup,
    [switch]$CleanupOnly,
    [switch]$ContainerizedBot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Import-EnvFile {
    param([Parameter(Mandatory = $true)][string]$EnvFilePath)

    if (-not (Test-Path $EnvFilePath)) {
        return
    }

    Get-Content -Path $EnvFilePath | ForEach-Object {
        $line = $_.Trim()
        if ([string]::IsNullOrWhiteSpace($line) -or $line.StartsWith('#')) {
            return
        }

        $equalsIndex = $line.IndexOf('=')
        if ($equalsIndex -lt 1) {
            return
        }

        $key = $line.Substring(0, $equalsIndex).Trim()
        $value = $line.Substring($equalsIndex + 1).Trim().Trim('"').Trim("'")

        if ([string]::IsNullOrWhiteSpace($key)) {
            return
        }

        if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($key))) {
            [Environment]::SetEnvironmentVariable($key, $value)
        }
    }
}

function Test-Health {
    param([Parameter(Mandatory = $true)][string]$HealthUrl)

    try {
        $response = Invoke-RestMethod -Uri $HealthUrl -TimeoutSec 3
        return $null -ne $response
    }
    catch {
        return $false
    }
}

function Get-HealthUrlFromProviderUrl {
    param([Parameter(Mandatory = $true)][string]$BaseUrl)

    try {
        $uri = [Uri]$BaseUrl
    }
    catch {
        throw "OPENAI_BASE_URL is not a valid absolute URL: $BaseUrl"
    }

    $healthBuilder = [System.UriBuilder]::new($uri)
    $healthBuilder.Path = "/health"
    $healthBuilder.Query = ""
    return $healthBuilder.Uri.AbsoluteUri
}

function Test-LocalProviderUrl {
    param([Parameter(Mandatory = $true)][string]$BaseUrl)

    try {
        $uri = [Uri]$BaseUrl
    }
    catch {
        return $false
    }

    return $uri.Host -eq "127.0.0.1" -or $uri.Host -eq "localhost"
}

function Stop-LocalRuntimeService {
    param([Parameter(Mandatory = $true)][string]$BaseUrl)

    $uri = [Uri]$BaseUrl
    $port = $uri.Port
    $connections = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue
    if (-not $connections) {
        return
    }

    $pids = $connections | Select-Object -ExpandProperty OwningProcess -Unique
    foreach ($processId in $pids) {
        if ($processId -and $processId -ne $PID) {
            Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue
            Write-Host "Stopped local runtime service process PID=$processId on port $port"
        }
    }

    Start-Sleep -Milliseconds 500
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir "..")
$functionalEnvFile = Join-Path $scriptDir ".env.local"
$runtimeScriptPath = Join-Path $scriptDir "runtime-service-openai\run.ps1"
$clearSessionsScriptPath = Join-Path $scriptDir "runtime-service-openai\clear-sessions.ps1"
$llmScriptPath = Join-Path $scriptDir "llm\run.ps1"
$summaryPath = Join-Path $repoRoot "build\functional-llm\SUMMARY.md"
$runtimeResultPath = Join-Path $repoRoot "build\functional-llm\output\02-runtime-turn.json"
$runtimeLogDir = Join-Path $repoRoot "build\functional-local"
$runtimeStdOut = Join-Path $runtimeLogDir "runtime-service.stdout.log"
$runtimeStdErr = Join-Path $runtimeLogDir "runtime-service.stderr.log"

Import-EnvFile -EnvFilePath $functionalEnvFile

if ($ContainerizedBot) {
    $env:NETBOT_BOT_EXECUTION_MODE = "container"
    if ([string]::IsNullOrWhiteSpace($env:NETBOT_BOT_CONTAINER_DOCKERFILE)) {
        $env:NETBOT_BOT_CONTAINER_DOCKERFILE = (Join-Path $repoRoot "containers\bot\Dockerfile")
    }
    if ([string]::IsNullOrWhiteSpace($env:NETBOT_BOT_CONTAINER_CONTEXT)) {
        $env:NETBOT_BOT_CONTAINER_CONTEXT = $repoRoot
    }
}

if ([string]::IsNullOrWhiteSpace($env:NETBOT_BOT_CONTAINER_IMAGE)) {
    throw "NETBOT_BOT_CONTAINER_IMAGE is required. Set it in functional/.env.local."
}

if ([string]::IsNullOrWhiteSpace($env:OPENAI_BASE_URL) -and [string]::IsNullOrWhiteSpace($env:COPILOT_GITHUB_TOKEN)) {
    throw "Set COPILOT_GITHUB_TOKEN or OPENAI_BASE_URL in functional/.env.local."
}

if ($CleanupOnly) {
    if (-not [string]::IsNullOrWhiteSpace($env:OPENAI_BASE_URL) -and (Test-LocalProviderUrl -BaseUrl $env:OPENAI_BASE_URL)) {
        Write-Host "Cleanup-only requested: stopping local runtime service listeners..."
        Stop-LocalRuntimeService -BaseUrl $env:OPENAI_BASE_URL
    }
    else {
        Write-Host "Cleanup-only requested, but OPENAI_BASE_URL is not local. No cleanup action was performed."
    }

    return
}

if ($ClearSessions -and -not [string]::IsNullOrWhiteSpace($env:OPENAI_BASE_URL) -and (Test-LocalProviderUrl -BaseUrl $env:OPENAI_BASE_URL)) {
    Stop-LocalRuntimeService -BaseUrl $env:OPENAI_BASE_URL
}

if ($ClearSessions) {
    if (-not (Test-Path $clearSessionsScriptPath)) {
        throw "Session cleanup script not found: $clearSessionsScriptPath"
    }

    Write-Host "Clearing persisted runtime sessions..."
    & powershell -ExecutionPolicy Bypass -File $clearSessionsScriptPath
    if ($LASTEXITCODE -ne 0) {
        throw "clear-sessions.ps1 failed with exit code $LASTEXITCODE"
    }
}

$healthUrl = if (-not [string]::IsNullOrWhiteSpace($env:OPENAI_BASE_URL)) { Get-HealthUrlFromProviderUrl -BaseUrl $env:OPENAI_BASE_URL } else { $null }
$startedRuntime = $false
$runtimeProcess = $null

if ($healthUrl -and -not (Test-Health -HealthUrl $healthUrl)) {
    if (-not (Test-Path $runtimeScriptPath)) {
        throw "Runtime service launcher not found: $runtimeScriptPath"
    }

    New-Item -ItemType Directory -Path $runtimeLogDir -Force | Out-Null
    if (Test-Path $runtimeStdOut) { Remove-Item $runtimeStdOut -Force }
    if (Test-Path $runtimeStdErr) { Remove-Item $runtimeStdErr -Force }

    Write-Host "Starting local OpenAI-compatible provider via functional/runtime-service-openai/run.ps1 ..."
    $runtimeLaunchScript = Join-Path $runtimeLogDir "runtime-service.launch.ps1"
    @"
Remove-Item Env:OPENAI_BASE_URL -ErrorAction SilentlyContinue
Remove-Item Env:OPENAI_API_KEY -ErrorAction SilentlyContinue
Remove-Item Env:OPENAI_MODEL -ErrorAction SilentlyContinue
Remove-Item Env:OPENAI_TEMPERATURE -ErrorAction SilentlyContinue
& '$runtimeScriptPath'
"@ | Set-Content -Path $runtimeLaunchScript -Encoding UTF8
    $runtimeProcess = Start-Process -FilePath "powershell" `
        -ArgumentList @("-ExecutionPolicy", "Bypass", "-File", $runtimeLaunchScript) `
        -WorkingDirectory $repoRoot `
        -PassThru `
        -RedirectStandardOutput $runtimeStdOut `
        -RedirectStandardError $runtimeStdErr

    $startedRuntime = $true

    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        if ($runtimeProcess.HasExited) {
            $stderrTail = if (Test-Path $runtimeStdErr) { Get-Content -Path $runtimeStdErr -Tail 40 | Out-String } else { "" }
            $stdoutTail = if (Test-Path $runtimeStdOut) { Get-Content -Path $runtimeStdOut -Tail 40 | Out-String } else { "" }
            throw "Local provider exited early (code $($runtimeProcess.ExitCode)).`nSTDERR:`n$stderrTail`nSTDOUT:`n$stdoutTail"
        }

        if (Test-Health -HealthUrl $healthUrl) {
            Write-Host "Local provider is healthy at $healthUrl"
            break
        }

        Start-Sleep -Seconds 1
    }

    if (-not (Test-Health -HealthUrl $healthUrl)) {
        throw "Local provider did not become healthy within 60 seconds at $healthUrl"
    }
}
elseif ($healthUrl) {
    Write-Host "Local provider already healthy at $healthUrl"
}

try {
    if (-not (Test-Path $llmScriptPath)) {
        throw "LLM workflow script not found: $llmScriptPath"
    }

    & powershell -ExecutionPolicy Bypass -File $llmScriptPath
    if ($LASTEXITCODE -ne 0) {
        throw "functional/llm/run.ps1 failed with exit code $LASTEXITCODE"
    }

    Write-Host ""
    Write-Host "=== Functional local run summary ==="
    if (Test-Path $summaryPath) {
        Write-Host "Summary file: $summaryPath"
        Get-Content -Path $summaryPath
    }
    else {
        Write-Host "Summary file not found at $summaryPath"
    }

    if (Test-Path $runtimeResultPath) {
        try {
            $runtimeResult = Get-Content -Path $runtimeResultPath -Raw | ConvertFrom-Json
            Write-Host ""
            Write-Host "Runtime result:"
            Write-Host "- Succeeded: $($runtimeResult.Succeeded)"
            Write-Host "- Result: $($runtimeResult.Result)"
            Write-Host "- Session: $($runtimeResult.NewSessionId)"
        }
        catch {
            Write-Host ""
            Write-Host "Runtime result file exists but could not be parsed: $runtimeResultPath"
        }
    }
}
finally {
    if ($startedRuntime -and $runtimeProcess -and -not $runtimeProcess.HasExited) {
        Write-Host "Stopping local provider process (PID=$($runtimeProcess.Id))"
        Stop-Process -Id $runtimeProcess.Id -Force
    }

    if ($Cleanup -and -not [string]::IsNullOrWhiteSpace($env:OPENAI_BASE_URL) -and (Test-LocalProviderUrl -BaseUrl $env:OPENAI_BASE_URL)) {
        Write-Host "Cleanup requested: stopping any remaining local runtime service listeners..."
        Stop-LocalRuntimeService -BaseUrl $env:OPENAI_BASE_URL
    }
}

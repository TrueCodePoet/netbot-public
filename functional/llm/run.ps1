param(
    [switch]$ContainerizedBot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Import-FunctionalEnvFile {
    param([Parameter(Mandatory = $true)][string]$FunctionalDir)

    $envFile = Join-Path $FunctionalDir ".env.local"
    if (-not (Test-Path $envFile)) {
        return
    }

    Get-Content -Path $envFile | ForEach-Object {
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

function Ensure-HostMountAllowlist {
    param([Parameter(Mandatory = $true)][string]$AllowedPath)

    $configDir = Join-Path ([Environment]::GetFolderPath('UserProfile')) ".config\netbot"
    $allowlistPath = Join-Path $configDir "mount-allowlist.json"
    New-Item -ItemType Directory -Path $configDir -Force | Out-Null

    $fullAllowedPath = [System.IO.Path]::GetFullPath($AllowedPath)
    $allow = @()

    if (Test-Path $allowlistPath) {
        $raw = Get-Content -Path $allowlistPath -Raw
        if (-not [string]::IsNullOrWhiteSpace($raw)) {
            try {
                $parsed = $raw | ConvertFrom-Json
            }
            catch {
                throw "Invalid mount allowlist JSON at $allowlistPath"
            }

            if ($parsed -and $parsed.Allow) {
                $allow = @($parsed.Allow)
            }
        }
    }

    $normalizedAllow = @()
    foreach ($item in $allow) {
        if ([string]::IsNullOrWhiteSpace($item)) {
            continue
        }

        $normalizedAllow += [System.IO.Path]::GetFullPath($item)
    }

    $alreadyPresent = $normalizedAllow | Where-Object { $_.Equals($fullAllowedPath, [System.StringComparison]::OrdinalIgnoreCase) }
    if (-not $alreadyPresent) {
        $normalizedAllow += $fullAllowedPath
    }

    @{ Allow = $normalizedAllow } |
        ConvertTo-Json -Depth 4 |
        Set-Content -Path $allowlistPath -Encoding UTF8

    return $allowlistPath
}

function Get-ContainerRuntimeBinary {
    $overrideBinary = [Environment]::GetEnvironmentVariable("NETBOT_CONTAINER_BINARY")
    if (-not [string]::IsNullOrWhiteSpace($overrideBinary)) {
        return $overrideBinary
    }

    $configuredCli = [Environment]::GetEnvironmentVariable("NETBOT_CONTAINER_CLI")
    if ($configuredCli -and $configuredCli.Equals("podman", [System.StringComparison]::OrdinalIgnoreCase)) {
        return "podman"
    }

    return "docker"
}

function Assert-ContainerRuntimeReady {
    param([Parameter(Mandatory = $true)][string]$Binary)

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("netbot-functional-llm-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
    $stdoutPath = Join-Path $tempDir "runtime-info.stdout"
    $stderrPath = Join-Path $tempDir "runtime-info.stderr"

    try {
        $process = Start-Process -FilePath $Binary -ArgumentList @("info") -NoNewWindow -Wait -PassThru -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
        if ($process.ExitCode -ne 0) {
            $details = ""
            if (Test-Path $stderrPath) {
                $details = (Get-Content -Path $stderrPath -Raw).Trim()
            }

            if ([string]::IsNullOrWhiteSpace($details) -and (Test-Path $stdoutPath)) {
                $details = (Get-Content -Path $stdoutPath -Raw).Trim()
            }

            throw "Container runtime '$Binary' is not ready. Start the runtime daemon first. Details: $details"
        }
    }
    catch {
        if ($_.Exception -and $_.Exception.Message -like "Container runtime '*' is not ready.*") {
            throw
        }

        throw "Container runtime '$Binary' is not available or not ready. Ensure it is installed and running (for Docker Desktop, start Linux containers mode)."
    }
    finally {
        if (Test-Path $tempDir) {
            Remove-Item -Path $tempDir -Recurse -Force
        }
    }
}

function Ensure-ContainerImagePresent {
    param(
        [Parameter(Mandatory = $true)][string]$Binary,
        [Parameter(Mandatory = $true)][string]$Image
    )

    & $Binary image inspect $Image *> $null
    if ($LASTEXITCODE -eq 0) {
        return
    }

    Write-Host "Container image '$Image' not found locally. Pulling..."
    & $Binary pull $Image
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to pull container image '$Image' using '$Binary'."
    }
}

function Test-ByokConfigured {
    return -not [string]::IsNullOrWhiteSpace($env:OPENAI_API_KEY) `
        -or -not [string]::IsNullOrWhiteSpace($env:AZURE_OPENAI_API_KEY) `
        -or -not [string]::IsNullOrWhiteSpace($env:ANTHROPIC_API_KEY)
}

function Assert-CopilotAuthReady {
    param(
        [Parameter(Mandatory = $true)][string]$Binary,
        [Parameter(Mandatory = $true)][string]$Image
    )

    if (Test-ByokConfigured) {
        return
    }

    $copilotTokenPresent = -not [string]::IsNullOrWhiteSpace($env:COPILOT_GITHUB_TOKEN) `
        -or -not [string]::IsNullOrWhiteSpace($env:GH_TOKEN) `
        -or -not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)

    if (-not $copilotTokenPresent) {
        return
    }

    $args = @("run", "--rm")
    foreach ($envName in @("COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN", "COPILOT_MODEL")) {
        if (-not [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($envName))) {
            $args += @("-e", $envName)
        }
    }

    $args += @($Image, "/usr/local/bin/copilot", "-p", "Reply with OK only.")

    $previousErrorActionPreference = $ErrorActionPreference
    $nativeCommandPreferenceVariable = Get-Variable -Name PSNativeCommandUseErrorActionPreference -ErrorAction SilentlyContinue
    $previousNativeCommandPreference = if ($nativeCommandPreferenceVariable) { [bool]$nativeCommandPreferenceVariable.Value } else { $null }
    $ErrorActionPreference = 'Continue'
    if ($nativeCommandPreferenceVariable) {
        $PSNativeCommandUseErrorActionPreference = $false
    }
    $probeOutput = (& $Binary @args 2>&1 | Out-String).Trim()
    if ($nativeCommandPreferenceVariable) {
        $PSNativeCommandUseErrorActionPreference = $previousNativeCommandPreference
    }
    $ErrorActionPreference = $previousErrorActionPreference
    if ($LASTEXITCODE -ne 0) {
        throw "Copilot CLI auth probe failed inside bot container. $probeOutput"
    }
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir "..\..")
$functionalDir = Resolve-Path (Join-Path $scriptDir "..")
$artifactRoot = Join-Path $repoRoot "build\functional-llm"
$binDir = Join-Path $artifactRoot "bin"
$outputDir = Join-Path $artifactRoot "output"
$logDir = Join-Path $artifactRoot "logs"
$workspaceDir = Join-Path $artifactRoot "workspace"

Import-FunctionalEnvFile -FunctionalDir $functionalDir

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
    throw "NETBOT_BOT_CONTAINER_IMAGE is required. Example: netbot-bot:local"
}

if ([string]::IsNullOrWhiteSpace($env:COPILOT_GITHUB_TOKEN) -and [string]::IsNullOrWhiteSpace($env:OPENAI_API_KEY) -and [string]::IsNullOrWhiteSpace($env:AZURE_OPENAI_API_KEY) -and [string]::IsNullOrWhiteSpace($env:ANTHROPIC_API_KEY)) {
    throw "Runtime credentials are required. Set COPILOT_GITHUB_TOKEN or one of OPENAI_API_KEY, AZURE_OPENAI_API_KEY, or ANTHROPIC_API_KEY."
}

if ($env:NETBOT_CONTAINER_GUARD_MODE -and $env:NETBOT_CONTAINER_GUARD_MODE.Equals("off", [System.StringComparison]::OrdinalIgnoreCase)) {
    Write-Host "Container guard disabled for this run."
}
elseif ([string]::IsNullOrWhiteSpace($env:NETBOT_CONTAINER_IMAGE)) {
    throw "NETBOT_CONTAINER_IMAGE is required. Example: ghcr.io/<your-org>/<your-runtime-image>:latest"
}

$containerBinary = Get-ContainerRuntimeBinary
Assert-ContainerRuntimeReady -Binary $containerBinary
if (-not ($env:NETBOT_CONTAINER_GUARD_MODE -and $env:NETBOT_CONTAINER_GUARD_MODE.Equals("off", [System.StringComparison]::OrdinalIgnoreCase))) {
    Ensure-ContainerImagePresent -Binary $containerBinary -Image $env:NETBOT_CONTAINER_IMAGE
}
Assert-CopilotAuthReady -Binary $containerBinary -Image $env:NETBOT_BOT_CONTAINER_IMAGE

if (Test-Path $artifactRoot) {
    Remove-Item -Recurse -Force $artifactRoot
}

New-Item -ItemType Directory -Path $binDir | Out-Null
New-Item -ItemType Directory -Path $outputDir | Out-Null
New-Item -ItemType Directory -Path $logDir | Out-Null
New-Item -ItemType Directory -Path $workspaceDir | Out-Null
New-Item -ItemType Directory -Path (Join-Path $workspaceDir "groups\main") -Force | Out-Null
$allowlistPath = Ensure-HostMountAllowlist -AllowedPath (Join-Path $workspaceDir "groups")

# Seed workspace files for the main group so WorkspaceContextLoader has real
# files to inject — mirrors what RuntimeFoldersBootstrapper seeds at runtime.
$mainGroupDir = Join-Path $workspaceDir "groups\main"

@"
---
name: netbot-functional
description: Functional test agent for netbot LLM validation.
---
You are **netbot-functional**, a lightweight validation agent used in automated functional tests.
Answer concisely and always identify yourself as netbot-functional when asked.
"@ | Set-Content -Path (Join-Path $mainGroupDir "SOUL.md") -Encoding UTF8

@"
# Agents
netbot is a .NET agent host that combines container isolation with LLM runtimes.
For functional tests, keep answers short and deterministic.
"@ | Set-Content -Path (Join-Path $mainGroupDir "AGENTS.md") -Encoding UTF8

@"
# User
- **Name**: Functional Test Runner
- **Notes**: Automated validation; prefer one-line or token-echo responses.
"@ | Set-Content -Path (Join-Path $mainGroupDir "USER.md") -Encoding UTF8

@"
# Identity
- **Role**: Functional test validation agent
- **Environment**: netbot local functional run
"@ | Set-Content -Path (Join-Path $mainGroupDir "IDENTITY.md") -Encoding UTF8

@"
# Tools
No external tools are configured in the base functional test.
"@ | Set-Content -Path (Join-Path $mainGroupDir "TOOLS.md") -Encoding UTF8

Push-Location $repoRoot
try {
    dotnet publish src/netbot.App/netbot.App.csproj -c Release -o $binDir | Tee-Object -FilePath (Join-Path $logDir "01-publish.log")

    $candidateExecutables = @(
        (Join-Path $binDir "netbot.exe"),
        (Join-Path $binDir "netbot.App.exe")
    )
    $exePath = $candidateExecutables | Where-Object { Test-Path $_ } | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($exePath)) {
        throw "Published executable not found in $binDir"
    }

    $previousNetbotDataDir = [Environment]::GetEnvironmentVariable("NETBOT_DATA_DIR")
    [Environment]::SetEnvironmentVariable("NETBOT_DATA_DIR", $workspaceDir)

    Push-Location $workspaceDir
    try {
        & $exePath doctor --json | Tee-Object -FilePath (Join-Path $outputDir "01-doctor.json") | Out-Null

        # Use --group-folder + --chat-jid so workspace files (SOUL.md, AGENTS.md, etc.) are
        # loaded by WorkspaceContextLoader and injected into the prompt — parity with netbot run.
        & $exePath runtime turn --group-folder main --chat-jid main@g.us `
            --prompt "You are in an automated functional test. Provide a one-line health status for netbot functional LLM validation. Start your reply with 'STATUS:'" `
            --json |
            Tee-Object -FilePath (Join-Path $outputDir "02-runtime-turn.json") | Out-Null

        if ($LASTEXITCODE -ne 0) {
            throw "runtime turn failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
        [Environment]::SetEnvironmentVariable("NETBOT_DATA_DIR", $previousNetbotDataDir)
    }

    $doctor = Get-Content (Join-Path $outputDir "01-doctor.json") -Raw | ConvertFrom-Json
    $runtimeTurn = Get-Content (Join-Path $outputDir "02-runtime-turn.json") -Raw | ConvertFrom-Json
    $summaryPath = Join-Path $artifactRoot "SUMMARY.md"
    $utcNow = (Get-Date).ToUniversalTime().ToString("o")

    @(
        "# Functional LLM Summary",
        "",
        "- Timestamp (UTC): $utcNow",
        "- Root path: $repoRoot",
        "- Workspace path: $workspaceDir",
        "- Executable: $exePath",
        "- NETBOT_BOT_CONTAINER_IMAGE: $($env:NETBOT_BOT_CONTAINER_IMAGE)",
        "- Runtime auth path: $(if ($env:COPILOT_GITHUB_TOKEN) { 'copilot-github-token' } elseif ($env:OPENAI_API_KEY) { 'openai-byok' } elseif ($env:AZURE_OPENAI_API_KEY) { 'azure-byok' } elseif ($env:ANTHROPIC_API_KEY) { 'anthropic-byok' } else { 'missing' })",
        "- NETBOT_CONTAINER_IMAGE: $($env:NETBOT_CONTAINER_IMAGE)",
        "- Host mount allowlist path: $allowlistPath",
        "- Doctor agentRuntimeReady: $($doctor.agentRuntimeReady)",
        "- Doctor containerImageConfigured: $($doctor.containerImageConfigured)",
        "- Runtime turn succeeded: $($runtimeTurn.Succeeded)",
        "- Workspace files seeded: SOUL.md, AGENTS.md, USER.md, IDENTITY.md, TOOLS.md",
        "",
        "Artifacts:",
        "- output/01-doctor.json",
        "- output/02-runtime-turn.json",
        "- logs/01-publish.log"
    ) | Set-Content -Path $summaryPath -Encoding UTF8

    if (-not $runtimeTurn.Succeeded) {
        throw "Runtime turn failed. See $summaryPath"
    }

    Write-Host "Functional LLM workflow completed."
    Write-Host "Artifacts: $artifactRoot"
}
finally {
    Pop-Location
}

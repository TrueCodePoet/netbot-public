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

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir "..\..")
$functionalDir = Resolve-Path (Join-Path $scriptDir "..")
$artifactRoot = Join-Path $repoRoot "build\functional-smoke"
$binDir = Join-Path $artifactRoot "bin"
$workspaceDir = Join-Path $artifactRoot "workspace"
$workspaceSkillsDir = Join-Path $workspaceDir "skills"
$outputDir = Join-Path $artifactRoot "output"
$logDir = Join-Path $artifactRoot "logs"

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

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("netbot-functional-smoke-" + [Guid]::NewGuid().ToString("N"))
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

if ($ContainerizedBot) {
    $containerBinary = Get-ContainerRuntimeBinary
    Assert-ContainerRuntimeReady -Binary $containerBinary
}

function Copy-DirectoryFiltered {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Get-ChildItem -Path $Source -Recurse -Force | ForEach-Object {
        if ($_.PSIsContainer) {
            if ($_.Name -ieq 'bin' -or $_.Name -ieq 'obj') {
                return
            }
            $relative = $_.FullName.Substring($Source.Length).TrimStart('\\')
            if ($relative.Length -gt 0) {
                New-Item -ItemType Directory -Path (Join-Path $Destination $relative) -Force | Out-Null
            }
            return
        }

        if ($_.FullName -match '\\bin\\' -or $_.FullName -match '\\obj\\') {
            return
        }

        $relativePath = $_.FullName.Substring($Source.Length).TrimStart('\\')
        $targetPath = Join-Path $Destination $relativePath
        $targetDir = Split-Path -Parent $targetPath
        if (-not (Test-Path $targetDir)) {
            New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
        }
        Copy-Item -Path $_.FullName -Destination $targetPath -Force
    }
}

if (Test-Path $artifactRoot) {
    Remove-Item -Recurse -Force $artifactRoot
}

New-Item -ItemType Directory -Path $binDir | Out-Null
New-Item -ItemType Directory -Path $workspaceDir | Out-Null
New-Item -ItemType Directory -Path $outputDir | Out-Null
New-Item -ItemType Directory -Path $logDir | Out-Null

New-Item -ItemType Directory -Path $workspaceSkillsDir | Out-Null
Copy-Item -Path (Join-Path $repoRoot "skills\echo-dotnet.json") -Destination $workspaceSkillsDir -Force
Copy-DirectoryFiltered -Source (Join-Path $repoRoot "skills\echo-text") -Destination (Join-Path $workspaceSkillsDir "echo-text")
Copy-DirectoryFiltered -Source (Join-Path $repoRoot "skills\examples\dotnet-echo") -Destination (Join-Path $workspaceSkillsDir "examples\dotnet-echo")
Copy-DirectoryFiltered -Source (Join-Path $repoRoot "skills\examples\ts-echo") -Destination (Join-Path $workspaceSkillsDir "examples\ts-echo")

Push-Location $repoRoot
try {
    dotnet publish src/netbot.App/netbot.App.csproj -c Release -o $binDir | Tee-Object -FilePath (Join-Path $logDir "01-publish.log")

    $exeCandidates = @(
        (Join-Path $binDir "netbot.exe"),
        (Join-Path $binDir "netbot.App.exe")
    )
    $exePath = $exeCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $exePath) {
        throw "Published executable not found in $binDir"
    }

    $previousNetbotDataDir = [Environment]::GetEnvironmentVariable("NETBOT_DATA_DIR")
    [Environment]::SetEnvironmentVariable("NETBOT_DATA_DIR", $workspaceDir)

    Push-Location $workspaceDir
    try {
        & $exePath doctor --json | Tee-Object -FilePath (Join-Path $outputDir "01-doctor.json") | Out-Null
        & $exePath skills validate --json | Tee-Object -FilePath (Join-Path $outputDir "02-skills-validate.json") | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "skills validate failed with exit code $LASTEXITCODE"
        }

        & $exePath skills list --json | Tee-Object -FilePath (Join-Path $outputDir "03-skills-list.json") | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "skills list failed with exit code $LASTEXITCODE"
        }

        & $exePath skills explain --input "please echo this text back to me" --json | Tee-Object -FilePath (Join-Path $outputDir "04-skills-explain.json") | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "skills explain failed with exit code $LASTEXITCODE"
        }

        & $exePath skills run --name echo-dotnet --input "functional smoke dotnet" --json | Tee-Object -FilePath (Join-Path $outputDir "05-skills-run-dotnet.json") | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "skills run failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
        [Environment]::SetEnvironmentVariable("NETBOT_DATA_DIR", $previousNetbotDataDir)
    }

    $doctor = Get-Content (Join-Path $outputDir "01-doctor.json") -Raw | ConvertFrom-Json
    $validation = Get-Content (Join-Path $outputDir "02-skills-validate.json") -Raw | ConvertFrom-Json
    $dotnetRun = Get-Content (Join-Path $outputDir "05-skills-run-dotnet.json") -Raw | ConvertFrom-Json

    $summaryPath = Join-Path $artifactRoot "SUMMARY.md"
    $utcNow = (Get-Date).ToUniversalTime().ToString("o")

    $summaryLines = @(
        "# Functional Smoke Summary",
        "",
        "- Timestamp (UTC): $utcNow",
        "- Root path: $repoRoot",
        "- Executable: $exePath",
        "- Workspace path: $workspaceDir",
        "- Skill files discovered: $($validation.TotalFiles)",
        "- Skill files valid: $($validation.ValidFiles)",
        "- Skill files invalid: $($validation.InvalidFiles)",
        "- DotNet skill run succeeded: $($dotnetRun.Succeeded)",
        "- DotNet skill runtime: $($dotnetRun.Runtime)",
        "- DotNet skill durationMs: $([int]([TimeSpan]::Parse($dotnetRun.Duration)).TotalMilliseconds)",
        "- Doctor rootExists: $($doctor.rootExists)",
        "- Doctor groupsDir: $($doctor.groupsDir)",
        "- Doctor storeDir: $($doctor.storeDir)",
        "",
        "Artifacts:",
        "- output/01-doctor.json",
        "- output/02-skills-validate.json",
        "- output/03-skills-list.json",
        "- output/04-skills-explain.json",
        "- output/05-skills-run-dotnet.json",
        "- logs/01-publish.log"
    )

    $summaryLines | Set-Content -Path $summaryPath -Encoding UTF8
    Write-Host "Functional smoke workflow completed."
    Write-Host "Artifacts: $artifactRoot"
}
finally {
    Pop-Location
}

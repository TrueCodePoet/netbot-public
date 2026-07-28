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

function Copy-DirectoryFiltered {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Get-ChildItem -Path $Source -Recurse -Force | ForEach-Object {
        if ($_.PSIsContainer) {
            if ($_.Name -ieq 'bin' -or $_.Name -ieq 'obj' -or $_.Name -ieq 'node_modules' -or $_.Name -ieq '.git') {
                return
            }

            $relative = $_.FullName.Substring($Source.Length).TrimStart('\\')
            if ($relative.Length -gt 0) {
                New-Item -ItemType Directory -Path (Join-Path $Destination $relative) -Force | Out-Null
            }
            return
        }

        if ($_.FullName -match '\\bin\\' -or $_.FullName -match '\\obj\\' -or $_.FullName -match '\\node_modules\\') {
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
                if ($parsed -and $parsed.Allow) {
                    $allow = @($parsed.Allow)
                }
            }
            catch {
                throw "Invalid mount allowlist JSON at $allowlistPath"
            }
        }
    }

    $normalized = @()
    foreach ($item in $allow) {
        if ([string]::IsNullOrWhiteSpace($item)) {
            continue
        }

        $normalized += [System.IO.Path]::GetFullPath($item)
    }

    $alreadyPresent = $normalized | Where-Object { $_.Equals($fullAllowedPath, [System.StringComparison]::OrdinalIgnoreCase) }
    if (-not $alreadyPresent) {
        $normalized += $fullAllowedPath
    }

    @{ Allow = $normalized } |
        ConvertTo-Json -Depth 4 |
        Set-Content -Path $allowlistPath -Encoding UTF8

    return $allowlistPath
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$functionalDir = Resolve-Path (Join-Path $scriptDir "..")
$repoRoot = Resolve-Path (Join-Path $functionalDir "..")
$runLocalScript = Join-Path $functionalDir "run-local.ps1"
$functionalEnvFile = Join-Path $functionalDir ".env.local"
$artifactRoot = Join-Path $repoRoot "build\functional-llm-skills"
$workspaceDir = Join-Path $artifactRoot "workspace"
$skillsDir = Join-Path $workspaceDir "skills"
$outputDir = Join-Path $artifactRoot "output"
$logDir = Join-Path $artifactRoot "logs"
$summaryPath = Join-Path $artifactRoot "SUMMARY.md"

if (-not (Test-Path $runLocalScript)) {
    throw "Required script not found: $runLocalScript"
}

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

if ($env:NETBOT_SKILL_EXECUTION_MODE -and $env:NETBOT_SKILL_EXECUTION_MODE.Equals("container", [System.StringComparison]::OrdinalIgnoreCase)) {
    if ([string]::IsNullOrWhiteSpace($env:NETBOT_SKILL_CONTAINER_DOCKERFILE)) {
        $env:NETBOT_SKILL_CONTAINER_DOCKERFILE = (Join-Path $repoRoot "containers\skills\Dockerfile")
    }
    if ([string]::IsNullOrWhiteSpace($env:NETBOT_SKILL_CONTAINER_CONTEXT)) {
        $env:NETBOT_SKILL_CONTAINER_CONTEXT = $repoRoot
    }
}

Write-Host "Bootstrapping local runtime + published netbot executable..."
if ($CleanupOnly) {
    Write-Host "Cleanup-only requested for skills workflow wrapper."
    & powershell -ExecutionPolicy Bypass -File $runLocalScript -CleanupOnly
    if ($LASTEXITCODE -ne 0) {
        throw "functional/run-local.ps1 -CleanupOnly failed with exit code $LASTEXITCODE"
    }

    return
}

if ($ClearSessions) {
    if ($Cleanup) {
        if ($ContainerizedBot) {
            & powershell -ExecutionPolicy Bypass -File $runLocalScript -ClearSessions -Cleanup -ContainerizedBot
        }
        else {
            & powershell -ExecutionPolicy Bypass -File $runLocalScript -ClearSessions -Cleanup
        }
    }
    else {
        if ($ContainerizedBot) {
            & powershell -ExecutionPolicy Bypass -File $runLocalScript -ClearSessions -ContainerizedBot
        }
        else {
            & powershell -ExecutionPolicy Bypass -File $runLocalScript -ClearSessions
        }
    }
}
else {
    if ($Cleanup) {
        if ($ContainerizedBot) {
            & powershell -ExecutionPolicy Bypass -File $runLocalScript -Cleanup -ContainerizedBot
        }
        else {
            & powershell -ExecutionPolicy Bypass -File $runLocalScript -Cleanup
        }
    }
    else {
        if ($ContainerizedBot) {
            & powershell -ExecutionPolicy Bypass -File $runLocalScript -ContainerizedBot
        }
        else {
            & powershell -ExecutionPolicy Bypass -File $runLocalScript
        }
    }
}

if ($LASTEXITCODE -ne 0) {
    throw "functional/run-local.ps1 failed with exit code $LASTEXITCODE"
}

$bootstrapBin = Join-Path $repoRoot "build\functional-llm\bin"
$exeCandidates = @(
    (Join-Path $bootstrapBin "netbot.exe"),
    (Join-Path $bootstrapBin "netbot.App.exe")
)
$exePath = $exeCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not (Test-Path $exePath)) {
    throw "Published executable not found in $bootstrapBin"
}

if (Test-Path $artifactRoot) {
    Remove-Item -Path $artifactRoot -Recurse -Force
}

New-Item -ItemType Directory -Path $workspaceDir -Force | Out-Null
New-Item -ItemType Directory -Path $skillsDir -Force | Out-Null
New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $workspaceDir "groups\main") -Force | Out-Null
$allowlistPath = Ensure-HostMountAllowlist -AllowedPath (Join-Path $workspaceDir "groups")

# Seed workspace files for the main group (parity with RuntimeFoldersBootstrapper).
$mainGroupDir = Join-Path $workspaceDir "groups\main"

@"
---
name: netbot-skills-agent
description: Skills validation agent for functional LLM skills workflow.
---
You are **netbot-skills-agent**, a validation agent focused on skills and task orchestration.
Always identify yourself as netbot-skills-agent when asked.
"@ | Set-Content -Path (Join-Path $mainGroupDir "SOUL.md") -Encoding UTF8

@"
# Agents
netbot skills functional run: validates executable + instruction-only skills and OpenClaw parity.
"@ | Set-Content -Path (Join-Path $mainGroupDir "AGENTS.md") -Encoding UTF8

@"
# User
- **Name**: Skills Workflow Runner
- **Notes**: Automated skills + LLM parity test.
"@ | Set-Content -Path (Join-Path $mainGroupDir "USER.md") -Encoding UTF8

@"
# Identity
- **Role**: Skills validation agent
- **Environment**: netbot local functional run (skills-llm)
"@ | Set-Content -Path (Join-Path $mainGroupDir "IDENTITY.md") -Encoding UTF8

@"
# Tools
Skills are available via AUTO_SKILL_HINT injection in prompts.
Use skills/echo-dotnet, skills/echo-python, skills/echo-typescript for echo validation.
"@ | Set-Content -Path (Join-Path $mainGroupDir "TOOLS.md") -Encoding UTF8

# Seed a per-group skill to validate per-folder skill merging (§19 parity).
# This skill must appear in `skills list` merged with global skills.
$perGroupSkillDir = Join-Path $mainGroupDir "skills\local-info"
New-Item -ItemType Directory -Path $perGroupSkillDir -Force | Out-Null
@"
---
name: local-info
description: Returns local environment information for the current netbot functional test run. Use when asked about the test group, agent name, or local workspace context.
---
# local-info

This is a per-group instruction-only skill for the main functional test group.

## What it provides

- Agent identity: netbot-skills-agent
- Group folder: main
- Test context: functional LLM skills workflow validation
- Workspace path: from NETBOT_DATA_DIR environment variable

## Usage

No execution required — information is injected as context.
Respond with agent name and group folder when asked.
"@ | Set-Content -Path (Join-Path $perGroupSkillDir "SKILL.md") -Encoding UTF8

# Executable skill fixtures (.NET/Python/TypeScript)
Copy-Item -Path (Join-Path $repoRoot "skills\echo-dotnet.json") -Destination $skillsDir -Force
Copy-Item -Path (Join-Path $repoRoot "skills\echo-python.json") -Destination $skillsDir -Force
Copy-Item -Path (Join-Path $repoRoot "skills\echo-typescript.json") -Destination $skillsDir -Force
Copy-DirectoryFiltered -Source (Join-Path $repoRoot "skills\examples\dotnet-echo") -Destination (Join-Path $skillsDir "examples\dotnet-echo")
Copy-DirectoryFiltered -Source (Join-Path $repoRoot "skills\examples\python-echo") -Destination (Join-Path $skillsDir "examples\python-echo")
Copy-DirectoryFiltered -Source (Join-Path $repoRoot "skills\examples\ts-echo") -Destination (Join-Path $skillsDir "examples\ts-echo")

# Pull many OpenClaw markdown skills for instruction-mode validation/use.
$openclawSkillsRoot = if (-not [string]::IsNullOrWhiteSpace($env:OPENCLAW_SKILLS_ROOT)) {
    $env:OPENCLAW_SKILLS_ROOT
}
else {
    Join-Path $repoRoot "..\..\openclaw\openclaw\skills"
}

$openclawSkillsRoot = [System.IO.Path]::GetFullPath($openclawSkillsRoot)
if (-not (Test-Path $openclawSkillsRoot)) {
    throw "OpenClaw skills root not found: $openclawSkillsRoot. Set OPENCLAW_SKILLS_ROOT to override."
}

$selectedOpenClawSkills = @(
    "github",
    "slack",
    "weather",
    "trello",
    "tmux",
    "session-logs",
    "himalaya",
    "coding-agent",
    "model-usage",
    "healthcheck",
    "summarize",
    "gog",
    "oracle"
)

$importedOpenClawSkills = @()
foreach ($skillName in $selectedOpenClawSkills) {
    $sourceSkill = Join-Path $openclawSkillsRoot $skillName
    $sourceSkillFile = Join-Path $sourceSkill "SKILL.md"
    if (-not (Test-Path $sourceSkillFile)) {
        continue
    }

    $targetSkillDir = Join-Path $skillsDir "openclaw\$skillName"
    New-Item -ItemType Directory -Path $targetSkillDir -Force | Out-Null
    Copy-Item -Path $sourceSkillFile -Destination (Join-Path $targetSkillDir "SKILL.md") -Force
    $importedOpenClawSkills += $skillName
}

if ($importedOpenClawSkills.Count -lt 8) {
    throw "Expected to import at least 8 OpenClaw skills, imported $($importedOpenClawSkills.Count)."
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

    & $exePath skills run --name echo-dotnet --input "skill llm dotnet" --json |
        Tee-Object -FilePath (Join-Path $outputDir "04-skills-run-dotnet.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "skills run echo-dotnet failed" }

    & $exePath skills run --name echo-python --input "skill llm python" --json |
        Tee-Object -FilePath (Join-Path $outputDir "05-skills-run-python.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "skills run echo-python failed" }

    & $exePath skills run --name echo-typescript --input "skill llm typescript" --json |
        Tee-Object -FilePath (Join-Path $outputDir "06-skills-run-typescript.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "skills run echo-typescript failed" }

    # LLM turn with an imported OpenClaw instruction-only skill.
    $instructionPrompt = @"
[AUTO_SKILL_HINT]
name=github
mode=instructions
[/AUTO_SKILL_HINT]
User request: summarize how to review a pull request safely in one short sentence.
"@

    & $exePath runtime turn --group-folder main --chat-jid main@g.us --prompt $instructionPrompt --json |
        Tee-Object -FilePath (Join-Path $outputDir "07-runtime-turn-instruction-skill.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "runtime turn with instruction skill failed" }

    # LLM turn with executable skill hint to validate script execution + LLM integration.
    $scriptPrompt = @"
[AUTO_SKILL_HINT]
name=echo-python
mode=execute
runtime=Python
entryPoint=examples/python-echo/echo.py
[/AUTO_SKILL_HINT]
Read AUTO_SKILL_RESULT and reply in one line that includes the script output string.
"@

    & $exePath runtime turn --group-folder main --chat-jid main@g.us --prompt $scriptPrompt --json |
        Tee-Object -FilePath (Join-Path $outputDir "08-runtime-turn-script-skill.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "runtime turn with script skill failed" }

    # Validate skills explain selects the healthcheck OpenClaw skill for a health-check prompt
    # (parity: openclaw skills auto-selection behavior).
    & $exePath skills explain --input "audit my server security posture and harden SSH" --group-folder main --json |
        Tee-Object -FilePath (Join-Path $outputDir "09-skills-explain-openclaw.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "skills explain (openclaw healthcheck) failed" }

    # Validate per-group skill (local-info) appears when listing skills for the main group.
    & $exePath skills list --group-folder main --json |
        Tee-Object -FilePath (Join-Path $outputDir "10-skills-list-with-group.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "skills list --group-folder main failed" }

    # Agents CLI parity: add a named agent, verify it lists, seed files verified, then delete.
    & $exePath agents add --name skills-sub-agent --persona "You are skills-sub-agent, a validation helper." --json |
        Tee-Object -FilePath (Join-Path $outputDir "11-agents-add.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "agents add failed" }

    & $exePath agents list --json |
        Tee-Object -FilePath (Join-Path $outputDir "12-agents-list.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "agents list failed" }

    & $exePath agents delete --name skills-sub-agent --json |
        Tee-Object -FilePath (Join-Path $outputDir "13-agents-delete.json") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "agents delete failed" }
}
finally {
    Pop-Location
    [Environment]::SetEnvironmentVariable("NETBOT_DATA_DIR", $previousNetbotDataDir)
}

$doctor = Get-Content (Join-Path $outputDir "01-doctor.json") -Raw | ConvertFrom-Json
$validation = Get-Content (Join-Path $outputDir "02-skills-validate.json") -Raw | ConvertFrom-Json
$skillsList = Get-Content (Join-Path $outputDir "03-skills-list.json") -Raw | ConvertFrom-Json
$dotnetRun = Get-Content (Join-Path $outputDir "04-skills-run-dotnet.json") -Raw | ConvertFrom-Json
$pythonRun = Get-Content (Join-Path $outputDir "05-skills-run-python.json") -Raw | ConvertFrom-Json
$typescriptRun = Get-Content (Join-Path $outputDir "06-skills-run-typescript.json") -Raw | ConvertFrom-Json
$instructionTurn = Get-Content (Join-Path $outputDir "07-runtime-turn-instruction-skill.json") -Raw | ConvertFrom-Json
$scriptTurn = Get-Content (Join-Path $outputDir "08-runtime-turn-script-skill.json") -Raw | ConvertFrom-Json
$explainResult = Get-Content (Join-Path $outputDir "09-skills-explain-openclaw.json") -Raw | ConvertFrom-Json
$skillsListGroup = Get-Content (Join-Path $outputDir "10-skills-list-with-group.json") -Raw | ConvertFrom-Json
$agentsAdd = Get-Content (Join-Path $outputDir "11-agents-add.json") -Raw | ConvertFrom-Json
$agentsList = Get-Content (Join-Path $outputDir "12-agents-list.json") -Raw | ConvertFrom-Json
$agentsDelete = Get-Content (Join-Path $outputDir "13-agents-delete.json") -Raw | ConvertFrom-Json

# Per-group skill validation: local-info must appear in the group skills list.
$perGroupSkillPresent = ((@($skillsListGroup) | Where-Object { $_.Name -eq "local-info" } | Measure-Object).Count) -gt 0

# Agents CLI validation.
$agentAddSucceeded = $agentsAdd.ok
$agentListContainsNew = ((@($agentsList) | Where-Object { $_.name -eq "skills-sub-agent" } | Measure-Object).Count) -gt 0
$agentDeleteSucceeded = $agentsDelete.ok
$agentWorkflowDir = Join-Path $workspaceDir "groups\agent-skills-sub-agent"
$agentSoulExists = Test-Path (Join-Path $agentWorkflowDir "SOUL.md")
$agentsCliSucceeded = $agentAddSucceeded -and $agentListContainsNew -and $agentDeleteSucceeded

$utcNow = (Get-Date).ToUniversalTime().ToString("o")

@(
    "# Functional LLM Skills Summary",
    "",
    "- Timestamp (UTC): $utcNow",
    "- Root path: $repoRoot",
    "- Workspace path: $workspaceDir",
    "- Executable: $exePath",
    "- Imported OpenClaw skills: $($importedOpenClawSkills.Count)",
    "- Imported skill names: $([string]::Join(', ', $importedOpenClawSkills))",
    "- Total skills discovered: $($skillsList.Count)",
    "- Skill files discovered: $($validation.TotalFiles)",
    "- Skill files valid: $($validation.ValidFiles)",
    "- Skill files invalid: $($validation.InvalidFiles)",
    "- DotNet skill run succeeded: $($dotnetRun.Succeeded)",
    "- Python skill run succeeded: $($pythonRun.Succeeded)",
    "- TypeScript skill run succeeded: $($typescriptRun.Succeeded)",
    "- Runtime turn (instruction skill) succeeded: $($instructionTurn.Succeeded)",
    "- Runtime turn (script skill) succeeded: $($scriptTurn.Succeeded)",
    "- Runtime turn (script skill) result: $($scriptTurn.Result)",
    "- Host mount allowlist path: $allowlistPath",
    "- Doctor agentRuntimeReady: $($doctor.agentRuntimeReady)",
    "- Workspace files seeded (main): SOUL.md, AGENTS.md, USER.md, IDENTITY.md, TOOLS.md",
    "- Per-group skill (local-info) seeded: $perGroupSkillPresent",
    "",
    "OpenClaw skills parity:",
    "- skills explain (openclaw healthcheck) matched: $($explainResult.Matched)",
    "- Skills explain selected skill: $($explainResult.SelectedSkill)",
    "",
    "Agents CLI parity:",
    "- agents add succeeded: $agentAddSucceeded",
    "- agents list contains new agent: $agentListContainsNew",
    "- agents delete succeeded: $agentDeleteSucceeded",
    "- agent SOUL.md seeded on add: $agentSoulExists",
    "- agents CLI overall: $agentsCliSucceeded",
    "",
    "Artifacts:",
    "- output/01-doctor.json",
    "- output/02-skills-validate.json",
    "- output/03-skills-list.json",
    "- output/04-skills-run-dotnet.json",
    "- output/05-skills-run-python.json",
    "- output/06-skills-run-typescript.json",
    "- output/07-runtime-turn-instruction-skill.json",
    "- output/08-runtime-turn-script-skill.json",
    "- output/09-skills-explain-openclaw.json",
    "- output/10-skills-list-with-group.json",
    "- output/11-agents-add.json",
    "- output/12-agents-list.json",
    "- output/13-agents-delete.json"
) | Set-Content -Path $summaryPath -Encoding UTF8

if (-not $dotnetRun.Succeeded -or -not $pythonRun.Succeeded -or -not $typescriptRun.Succeeded) {
    throw "One or more script runtime skill executions failed. See $summaryPath"
}

if (-not $instructionTurn.Succeeded -or -not $scriptTurn.Succeeded) {
    throw "One or more LLM runtime turns with skills failed. See $summaryPath"
}

if (-not $perGroupSkillPresent) {
    throw "Per-group skill 'local-info' not found in skills list for group 'main'. See $summaryPath"
}

if (-not $agentsCliSucceeded) {
    throw "Agents CLI parity test failed. See $summaryPath"
}

Write-Host "Functional LLM skills workflow completed."
Write-Host "Artifacts: $artifactRoot"

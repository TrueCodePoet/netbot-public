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

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$functionalDir = Resolve-Path (Join-Path $scriptDir "..")
$repoRoot = Resolve-Path (Join-Path $functionalDir "..")
$runLocalScript = Join-Path $functionalDir "run-local.ps1"
$functionalEnvFile = Join-Path $functionalDir ".env.local"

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

if (-not (Test-Path $runLocalScript)) {
    throw "Required script not found: $runLocalScript"
}

Write-Host "Running baseline local workflow (runtime service + publish + single runtime turn)..."
if ($CleanupOnly) {
    Write-Host "Cleanup-only requested for true workflow wrapper."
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

$artifactRoot = Join-Path $repoRoot "build\functional-llm"
$workspaceDir = Join-Path $artifactRoot "workspace"
$outputDir = Join-Path $artifactRoot "output"
$exeCandidates = @(
    (Join-Path $artifactRoot "bin\netbot.exe"),
    (Join-Path $artifactRoot "bin\netbot.App.exe")
)
$exePath = $exeCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
$workflowSummaryPath = Join-Path $artifactRoot "TRUE_WORKFLOW_SUMMARY.md"

if (-not (Test-Path $exePath)) {
	throw "Published executable not found in $(Join-Path $artifactRoot 'bin')"
}

if (-not (Test-Path $workspaceDir)) {
    throw "Workspace not found: $workspaceDir"
}

# Seed workspace files for the main group so WorkspaceContextLoader injects them.
$mainGroupDir = Join-Path $workspaceDir "groups\main"
New-Item -ItemType Directory -Path $mainGroupDir -Force | Out-Null

@"
---
name: netbot-workflow-agent
description: True workflow validation agent that echoes tokens to test session continuity.
---
You are **netbot-workflow-agent**. Your only job in this session is to echo tokens exactly as instructed.
"@ | Set-Content -Path (Join-Path $mainGroupDir "SOUL.md") -Encoding UTF8

@"
# Agents
netbot true-workflow test: validate session continuity across turns.
"@ | Set-Content -Path (Join-Path $mainGroupDir "AGENTS.md") -Encoding UTF8

@"
# User
- **Name**: True Workflow Runner
- **Notes**: Automated session-continuity test; respond only with the exact token format requested.
"@ | Set-Content -Path (Join-Path $mainGroupDir "USER.md") -Encoding UTF8

@"
# Identity
- **Role**: Session continuity test agent
- **Environment**: netbot local functional run (true-workflow)
"@ | Set-Content -Path (Join-Path $mainGroupDir "IDENTITY.md") -Encoding UTF8

@"
# Tools
No external tools are configured in the true workflow test.
"@ | Set-Content -Path (Join-Path $mainGroupDir "TOOLS.md") -Encoding UTF8

$token = ("wf-" + [Guid]::NewGuid().ToString("N").Substring(0, 12))

$turn1Prompt = @"
You are in a runtime validation workflow.
Return exactly one line in this format and nothing else:
TOKEN: <token>
Use this exact token: $token
"@

$turn2Prompt = @"
Using only the prior conversation in this same session, return exactly one line:
TOKEN: <the token from previous step>
Do not add any extra text.
"@

$previousNetbotDataDir = [Environment]::GetEnvironmentVariable("NETBOT_DATA_DIR")
[Environment]::SetEnvironmentVariable("NETBOT_DATA_DIR", $workspaceDir)

Push-Location $workspaceDir
try {
    $turn1Raw = & $exePath runtime turn --group-folder main --chat-jid main@g.us --prompt $turn1Prompt --json
    if ($LASTEXITCODE -ne 0) {
        throw "Turn 1 failed with exit code $LASTEXITCODE"
    }

    $turn1Raw | Set-Content -Path (Join-Path $outputDir "03-workflow-turn-1.json") -Encoding UTF8
    $turn1 = $turn1Raw | ConvertFrom-Json

    if (-not $turn1.Succeeded) {
        throw "Turn 1 returned failure: $($turn1.Error)"
    }

    if ([string]::IsNullOrWhiteSpace($turn1.NewSessionId)) {
        throw "Turn 1 did not return a session id."
    }

    $sessionId = $turn1.NewSessionId

    $turn2Raw = & $exePath runtime turn --group-folder main --chat-jid main@g.us --session-id $sessionId --prompt $turn2Prompt --json
    if ($LASTEXITCODE -ne 0) {
        throw "Turn 2 failed with exit code $LASTEXITCODE"
    }

    $turn2Raw | Set-Content -Path (Join-Path $outputDir "04-workflow-turn-2.json") -Encoding UTF8
    $turn2 = $turn2Raw | ConvertFrom-Json

    if (-not $turn2.Succeeded) {
        throw "Turn 2 returned failure: $($turn2.Error)"
    }

    $turn1Result = if ($turn1.Result) { [string]$turn1.Result } else { "" }
    $turn2Result = if ($turn2.Result) { [string]$turn2.Result } else { "" }

    $turn1ContainsToken = $turn1Result.IndexOf($token, [System.StringComparison]::Ordinal) -ge 0
    $turn2ContainsToken = $turn2Result.IndexOf($token, [System.StringComparison]::Ordinal) -ge 0
    $sessionPersisted = ($turn2.NewSessionId -eq $sessionId)
    $workflowSucceeded = $turn1ContainsToken -and $turn2ContainsToken -and $sessionPersisted

    # --- Agents CLI parity test ---
    # Validate that named-agent lifecycle (add / list / delete) works end-to-end.
    & $exePath agents add --name workflow-agent-test --persona "You are workflow-agent-test, a functional validation sub-agent." --json |
        Tee-Object -FilePath (Join-Path $outputDir "05-agents-add.json") | Out-Null
    $agentsAddExitCode = $LASTEXITCODE

    & $exePath agents list --json |
        Tee-Object -FilePath (Join-Path $outputDir "06-agents-list.json") | Out-Null
    $agentsListExitCode = $LASTEXITCODE

    & $exePath agents delete --name workflow-agent-test --json |
        Tee-Object -FilePath (Join-Path $outputDir "07-agents-delete.json") | Out-Null
    $agentsDeleteExitCode = $LASTEXITCODE

    $agentsAdd = Get-Content (Join-Path $outputDir "05-agents-add.json") -Raw | ConvertFrom-Json
    $agentsList = Get-Content (Join-Path $outputDir "06-agents-list.json") -Raw | ConvertFrom-Json
    $agentsDelete = Get-Content (Join-Path $outputDir "07-agents-delete.json") -Raw | ConvertFrom-Json

    # Verify: add succeeded, list contains the new agent, delete succeeded.
    $agentAddSucceeded = ($agentsAddExitCode -eq 0 -and $agentsAdd.ok)
    $agentListContainsNew = ((@($agentsList) | Where-Object { $_.name -eq "workflow-agent-test" } | Measure-Object).Count) -gt 0
    $agentDeleteSucceeded = ($agentsDeleteExitCode -eq 0 -and $agentsDelete.ok)

    # Verify workspace files were seeded for the new agent.
    $agentGroupDir = Join-Path $workspaceDir "groups\agent-workflow-agent-test"
    $agentSoulExists = Test-Path (Join-Path $agentGroupDir "SOUL.md")

    $agentsCliSucceeded = $agentAddSucceeded -and $agentListContainsNew -and $agentDeleteSucceeded

    @(
        "# True LLM Workflow Summary",
        "",
        "- Timestamp (UTC): $((Get-Date).ToUniversalTime().ToString('o'))",
        "- Token: $token",
        "- Session id (from turn 1): $sessionId",
        "- Session id persisted on turn 2: $sessionPersisted",
        "- Turn 1 contains token: $turn1ContainsToken",
        "- Turn 2 contains token (memory check): $turn2ContainsToken",
        "- Workflow succeeded: $workflowSucceeded",
        "- Workspace files seeded (main): SOUL.md, AGENTS.md, USER.md, IDENTITY.md, TOOLS.md",
        "",
        "Agents CLI parity:",
        "- agents add succeeded: $agentAddSucceeded",
        "- agents list contains new agent: $agentListContainsNew",
        "- agents delete succeeded: $agentDeleteSucceeded",
        "- agent SOUL.md seeded on add: $agentSoulExists",
        "- agents CLI overall: $agentsCliSucceeded",
        "",
        "Artifacts:",
        "- output/03-workflow-turn-1.json",
        "- output/04-workflow-turn-2.json",
        "- output/05-agents-add.json",
        "- output/06-agents-list.json",
        "- output/07-agents-delete.json"
    ) | Set-Content -Path $workflowSummaryPath -Encoding UTF8

    Write-Host ""
    Write-Host "True workflow summary: $workflowSummaryPath"
    Get-Content -Path $workflowSummaryPath

    if (-not $workflowSucceeded) {
        throw "True LLM workflow validation failed. See $workflowSummaryPath"
    }

    if (-not $agentsCliSucceeded) {
        throw "Agents CLI parity test failed. See $workflowSummaryPath"
    }
}
finally {
    Pop-Location
    [Environment]::SetEnvironmentVariable("NETBOT_DATA_DIR", $previousNetbotDataDir)
}

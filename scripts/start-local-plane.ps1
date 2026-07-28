<#!
.SYNOPSIS
    Starts the local agent-first netbot server plane from a JSON stack file.

.DESCRIPTION
    Delegates to restart-local-plane.ps1 so operators get one stable start
    command. The restart flow is intentionally idempotent and reconciles the
    configured agents, channels, and process topology.
#>

[CmdletBinding()]
param(
    [string]$ConfigPath = "server-plane.local.json",
    [switch]$SkipHealthChecks
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$restartScript = Join-Path $PSScriptRoot "restart-local-plane.ps1"
if (-not (Test-Path $restartScript)) {
    throw "Missing restart script: $restartScript"
}

$params = @{
    ConfigPath = $ConfigPath
}

if ($SkipHealthChecks) {
    $params["SkipHealthChecks"] = $true
}

& $restartScript @params
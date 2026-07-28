<#
.SYNOPSIS
    Starts the local public netbot stack using the known-good lifecycle script.

.DESCRIPTION
    Delegates to restart-local-public.ps1 so operators have a single stable
    start command for the local public shape. The delegated restart flow is
    intentionally idempotent and safe to use as the default start entrypoint.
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

$restartScript = Join-Path $PSScriptRoot "restart-local-public.ps1"
if (-not (Test-Path $restartScript)) {
    throw "Missing restart script: $restartScript"
}

$restartParams = @{}
foreach ($name in @(
    "DataDir",
    "SecretPath",
    "ControlBootstrapToken",
    "JwtSigningKey",
    "WebBootstrapToken",
    "BotImage",
    "ContainerImage",
    "DiscordEnvFile",
    "DiscordBotToken",
    "DiscordClientId",
    "DiscordGuildId",
    "ApiBind",
    "ApiPort",
    "WebPort")) {
    if ($PSBoundParameters.ContainsKey($name)) {
        $restartParams[$name] = $PSBoundParameters[$name]
    }
}

if ($SkipHealthChecks) {
    $restartParams["SkipHealthChecks"] = $true
}

& $restartScript @restartParams
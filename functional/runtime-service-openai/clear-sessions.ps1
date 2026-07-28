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
$envFile = Join-Path $scriptDir ".env.local"
Import-EnvFile -EnvFilePath $envFile

$sessionStorePath = $env:SESSION_STORE_PATH
if ([string]::IsNullOrWhiteSpace($sessionStorePath)) {
    $sessionStorePath = Join-Path $scriptDir "data\sessions.json"
}
elseif (-not [System.IO.Path]::IsPathRooted($sessionStorePath)) {
    $sessionStorePath = Join-Path $scriptDir $sessionStorePath
}

$sessionStorePath = [System.IO.Path]::GetFullPath($sessionStorePath)
$sessionStoreDir = Split-Path -Parent $sessionStorePath

if (-not [string]::IsNullOrWhiteSpace($sessionStoreDir)) {
    New-Item -ItemType Directory -Path $sessionStoreDir -Force | Out-Null
}

if (Test-Path $sessionStorePath) {
    Remove-Item -Path $sessionStorePath -Force
}

# Recreate as an empty JSON object so service start/load stays explicit and predictable.
"{}" | Set-Content -Path $sessionStorePath -Encoding UTF8

Write-Host "Cleared runtime session store: $sessionStorePath"

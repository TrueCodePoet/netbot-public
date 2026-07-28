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

if ([string]::IsNullOrWhiteSpace($env:OPENAI_API_KEY)) {
    throw "OPENAI_API_KEY is required. Set it in your shell or in functional/runtime-service-openai/.env.local"
}

Push-Location $scriptDir
try {
    dotnet run --project .\runtime-service-openai.csproj
}
finally {
    Pop-Location
}

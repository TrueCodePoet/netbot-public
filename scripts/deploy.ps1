<#
.SYNOPSIS
    Builds netbot Docker images, generates a versioned docker-compose.yml, and optionally pushes to a registry.

.DESCRIPTION
    Full deploy cycle:
      1. Compute or accept a version string.
      2. docker build  netbt          → netbot:$version  + netbot:latest
      3. docker build  netbot-bot     → netbot-bot:$version  + netbot-bot:latest
      4. docker build  netbot-skills  → netbot-skills:$version  + netbot-skills:latest
      5. Substitute version into docker-compose.template.yml → dist/docker-compose.yml
      6. Write dist/version.txt
      7. If -Push and $env:NETBOT_REGISTRY set → docker push all three images.
      8. Print next-step instructions.

.PARAMETER Version
    Override the computed version string (e.g. "2026.02.19-r2"). Default: output of scripts/version.ps1.

.PARAMETER Env
    Target environment label: "local" | "dev" | "prod". Default: "local".
    Controls whether images are pushed and which registry prefix is used.

.PARAMETER Push
    Push images to $env:NETBOT_REGISTRY after a successful build.

.PARAMETER DryRun
    Print all commands that would be run without executing them.

.PARAMETER NoBuild
    Skip docker build steps (useful for regenerating compose from existing images).

.EXAMPLE
    # Local development build (no push)
    scripts/deploy.ps1

.EXAMPLE
    # Production release — push to registry
    $env:NETBOT_REGISTRY = "ghcr.io/yourorg/"
    scripts/deploy.ps1 -Env prod -Push

.EXAMPLE
    # Dry run — see what would happen
    scripts/deploy.ps1 -DryRun -Env prod
#>

[CmdletBinding()]
param(
    [string]$Version      = "",
    [string]$Env          = "local",
    [switch]$Push,
    [switch]$DryRun,
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# ── Resolve repo root ──────────────────────────────────────────────────────────
$ScriptDir  = $PSScriptRoot
$RepoRoot   = Split-Path $ScriptDir -Parent
Push-Location $RepoRoot

try {

# ── Helpers ────────────────────────────────────────────────────────────────────
function Invoke-Step {
    param([string]$Description, [scriptblock]$Block)
    Write-Host ""
    Write-Host "── $Description" -ForegroundColor Cyan
    & $Block
}

function Invoke-Cmd {
    param([string[]]$Cmd)
    $display = $Cmd -join " "
    if ($DryRun) {
        Write-Host "  [dry-run] $display" -ForegroundColor DarkGray
        return
    }
    Write-Host "  > $display" -ForegroundColor DarkGray
    & $Cmd[0] $Cmd[1..($Cmd.Count - 1)]
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed (exit $LASTEXITCODE): $display"
    }
}

function DockerTag { param([string]$Image, [string]$Tag) return "${Image}:${Tag}" }

# ── Version ────────────────────────────────────────────────────────────────────
Invoke-Step "Resolving version" {
    if (-not $Version) {
        $Version = & "$ScriptDir/version.ps1"
        if ($LASTEXITCODE -ne 0 -or -not $Version) {
            $Version = (Get-Date -Format "yyyy.MM.dd") + "-dev"
        }
    }
    Write-Host "  Version: $Version" -ForegroundColor Green
}

# ── Registry prefix ────────────────────────────────────────────────────────────
$Registry = $env:NETBOT_REGISTRY
if ($null -eq $Registry) { $Registry = "" }
$RegistryPrefix = if ($Registry) { $Registry.TrimEnd("/") + "/" } else { "" }

# ── Image names ────────────────────────────────────────────────────────────────
$HostImage   = "${RegistryPrefix}netbot"
$BotImage    = "${RegistryPrefix}netbot-bot"
$SkillsImage = "${RegistryPrefix}netbot-skills"

# ── Build ──────────────────────────────────────────────────────────────────────
if (-not $NoBuild) {
    Invoke-Step "Building host image ($(DockerTag $HostImage $Version))" {
        Invoke-Cmd @("docker", "build",
            "--file", "Dockerfile",
            "--build-arg", "VERSION=$Version",
            "--tag", (DockerTag $HostImage $Version),
            "--tag", (DockerTag $HostImage "latest"),
            ".")
    }

    Invoke-Step "Building bot image ($(DockerTag $BotImage $Version))" {
        Invoke-Cmd @("docker", "build",
            "--file", "containers/bot/Dockerfile",
            "--tag", (DockerTag $BotImage $Version),
            "--tag", (DockerTag $BotImage "latest"),
            ".")
    }

    Invoke-Step "Building skills image ($(DockerTag $SkillsImage $Version))" {
        Invoke-Cmd @("docker", "build",
            "--file", "containers/skills/Dockerfile",
            "--tag", (DockerTag $SkillsImage $Version),
            "--tag", (DockerTag $SkillsImage "latest"),
            "containers/skills")
    }
}

# ── Generate dist/ ─────────────────────────────────────────────────────────────
Invoke-Step "Generating dist/" {
    $DistDir = Join-Path $RepoRoot "dist"
    if (-not $DryRun) { New-Item -ItemType Directory -Path $DistDir -Force | Out-Null }

    # Write version.txt
    $VersionFile = Join-Path $DistDir "version.txt"
    if ($DryRun) {
        Write-Host "  [dry-run] Write $VersionFile" -ForegroundColor DarkGray
    } else {
        Set-Content -Path $VersionFile -Value $Version -NoNewline
        Write-Host "  wrote: $VersionFile" -ForegroundColor DarkGray
    }

    # Substitute compose template
    $Template  = Join-Path $RepoRoot "docker-compose.template.yml"
    $ComposeDst = Join-Path $DistDir "docker-compose.yml"
    if (-not (Test-Path $Template)) {
        throw "Template not found: $Template"
    }

    $content = Get-Content $Template -Raw
    $content = $content `
        -replace '\$\{NETBOT_VERSION\}',        $Version `
        -replace '\$\{NETBOT_REGISTRY_PREFIX\}', $RegistryPrefix `
        -replace '\$\{NETBOT_GENERATED_AT\}',   (Get-Date -Format "yyyy-MM-dd HH:mm:ss UTC")

    if ($DryRun) {
        Write-Host "  [dry-run] Write $ComposeDst" -ForegroundColor DarkGray
    } else {
        Set-Content -Path $ComposeDst -Value $content
        Write-Host "  wrote: $ComposeDst" -ForegroundColor DarkGray
    }
}

# ── Push ───────────────────────────────────────────────────────────────────────
if ($Push) {
    if (-not $Registry) {
        throw "NETBOT_REGISTRY env var must be set to push. Example: `$env:NETBOT_REGISTRY = 'ghcr.io/yourorg/'"
    }

    Invoke-Step "Pushing images to $Registry" {
        foreach ($img in @($HostImage, $BotImage, $SkillsImage)) {
            Invoke-Cmd @("docker", "push", (DockerTag $img $Version))
            Invoke-Cmd @("docker", "push", (DockerTag $img "latest"))
        }
    }
}

# ── Summary ────────────────────────────────────────────────────────────────────
Write-Host ""
Write-Host "─────────────────────────────────────────────────────────────────" -ForegroundColor Green
Write-Host "  netbot deploy complete" -ForegroundColor Green
Write-Host "  Version : $Version" -ForegroundColor Green
Write-Host "  Env     : $Env" -ForegroundColor Green
Write-Host ""
Write-Host "  Images built:"
Write-Host "    $(DockerTag $HostImage $Version)"
Write-Host "    $(DockerTag $BotImage $Version)"
Write-Host "    $(DockerTag $SkillsImage $Version)"
Write-Host ""
Write-Host "  Output:"
Write-Host "    dist/version.txt"
Write-Host "    dist/docker-compose.yml"
Write-Host ""
Write-Host "  Next steps (first deploy):"
Write-Host "    1. Copy dist/docker-compose.yml to your server"
Write-Host "    2. Create /var/netbot/.env with your API keys"
Write-Host "    3. docker compose --env-file /var/netbot/.env up -d"
Write-Host ""
Write-Host "  Next steps (update):"
Write-Host "    1. scp dist/docker-compose.yml server:/opt/netbot/"
Write-Host "    2. ssh server 'cd /opt/netbot && docker compose pull && docker compose up -d'"
Write-Host "─────────────────────────────────────────────────────────────────" -ForegroundColor Green

} finally {
    Pop-Location
}

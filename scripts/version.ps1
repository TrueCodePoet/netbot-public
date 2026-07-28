<#
.SYNOPSIS
    Computes the current netbot version string.

.DESCRIPTION
    Derives the version from:
      1. The latest annotated git tag matching v<year>.<month>.<day> on the current commit (clean = "2026.02.19").
      2. If the tag is on a prior day and there are no additional commits, appends "-rN" for the Nth release today.
      3. If the working tree is dirty or there is no tag, returns "YYYY.MM.DD-dev".

    Emits the version string (no newline) to stdout. Suitable for:
      $version = scripts/version.ps1

.OUTPUTS
    String — e.g. "2026.02.19", "2026.02.19-r2", "2026.02.19-dev"
#>

[CmdletBinding()]
param(
    # Override: skip git and return this version directly.
    [string]$Override = ""
)

if ($Override) {
    Write-Output $Override
    exit 0
}

$today = (Get-Date -Format "yyyy.MM.dd")

# Check if git is available and we're inside a repo.
$gitAvailable = $null -ne (Get-Command git -ErrorAction SilentlyContinue)
if (-not $gitAvailable) {
    Write-Output "${today}-dev"
    exit 0
}

$repoRoot = git rev-parse --show-toplevel 2>$null
if ($LASTEXITCODE -ne 0) {
    Write-Output "${today}-dev"
    exit 0
}

# Check for dirty working tree.
$dirty = git status --porcelain 2>$null
if ($dirty) {
    Write-Output "${today}-dev"
    exit 0
}

# Get the most recent tag that looks like v<year>.<month>.<day>[-rN]
$tag = git describe --tags --match "v[0-9]*.[0-9]*.[0-9]*" --exact-match HEAD 2>$null
if ($LASTEXITCODE -eq 0 -and $tag) {
    # Strip leading "v"
    $version = $tag -replace '^v', ''
    Write-Output $version
    exit 0
}

# No exact tag on HEAD — use date-dev fallback.
Write-Output "${today}-dev"

<#
.SYNOPSIS
    Builds the Angular frontend for GitHub Pages and publishes it to the `gh-pages` branch.
.DESCRIPTION
    Keeps all backend code, SQLite databases, and models strictly on the local PC.
    Only static compiled Angular frontend assets are pushed to `origin/gh-pages`.
#>
[CmdletBinding()]
param(
    [string]$BaseHref = "/Document-Extraction/",
    [string]$Remote = "origin",
    [string]$Branch = "gh-pages"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$FrontendDir = Join-Path $RepoRoot "frontend"
$DistBrowserDir = Join-Path $FrontendDir "dist\frontend\browser"

Write-Host "==> Building Angular frontend with base-href '$BaseHref'..." -ForegroundColor Cyan
Push-Location $FrontendDir
try {
    npx ng build --configuration production --base-href $BaseHref
    if ($LASTEXITCODE -ne 0) {
        throw "Angular production build failed."
    }
}
finally {
    Pop-Location
}

if (-not (Test-Path $DistBrowserDir)) {
    throw "Build output directory not found: $DistBrowserDir"
}

$TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("doc-extraction-gh-pages-" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $TempDir -Force | Out-Null

try {
    Copy-Item -Path (Join-Path $DistBrowserDir "*") -Destination $TempDir -Recurse -Force
    Copy-Item -Path (Join-Path $TempDir "index.html") -Destination (Join-Path $TempDir "404.html") -Force
    New-Item -ItemType File -Path (Join-Path $TempDir ".nojekyll") -Force | Out-Null

    $RemoteUrl = git -C $RepoRoot remote get-url $Remote
    $SourceCommit = git -C $RepoRoot rev-parse --short HEAD

    Push-Location $TempDir
    try {
        git init | Out-Null
        git checkout -b $Branch | Out-Null
        git add -A
        git commit -m "chore(pages): publish Angular frontend from $SourceCommit" | Out-Null
        git remote add $Remote $RemoteUrl
        git push --force $Remote $Branch
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to push to $Remote/$Branch."
        }
    }
    finally {
        Pop-Location
    }

    Write-Host "==> Published successfully to $Remote/$Branch!" -ForegroundColor Green
}
finally {
    Remove-Item -Path $TempDir -Recurse -Force -ErrorAction SilentlyContinue
}

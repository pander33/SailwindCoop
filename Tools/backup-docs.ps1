<#
.SYNOPSIS
    Creates a timestamped ZIP backup of all gitignored project documentation and local agent rules.
.DESCRIPTION
    Critical project docs (CLAUDE.md, DESIGN.md, СОСТОЯНИЕ.md, GAME_INTERACTIONS.md,
    INTERACTION_RULES.md, AVATAR_PIPELINE.md, README.md, docs/*) are gitignored on the public
    branch and have no git history. This script backs them up outside the repository build
    directories (default: ..\SailwindCoop_DocBackups) and retains the latest N archives.
.EXAMPLE
    pwsh Tools/backup-docs.ps1
    pwsh Tools/backup-docs.ps1 -Keep 30
#>
[CmdletBinding()]
param(
    [string]$BackupRoot,
    [ValidateRange(1, 200)][int]$Keep = 20
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ([string]::IsNullOrWhiteSpace($BackupRoot)) {
    $parentDir = Split-Path -Parent $repoRoot
    $BackupRoot = Join-Path $parentDir 'SailwindCoop_DocBackups'
}

New-Item -ItemType Directory -Force -Path $BackupRoot | Out-Null

$stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
$stageDir = Join-Path $BackupRoot ".stage-$stamp"
$zipPath = Join-Path $BackupRoot "SailwindCoop-docs-$stamp.zip"

$docPaths = @(
    'AGENTS.md',
    'CLAUDE.md',
    'DESIGN.md',
    'СОСТОЯНИЕ.md',
    'AVATAR_PIPELINE.md',
    'GAME_INTERACTIONS.md',
    'INTERACTION_RULES.md',
    'MOD_COMPATIBILITY.md',
    'MULTIPLAYER_GUIDE.md',
    'CHANGELOG.md',
    'README.md',
    'docs',
    '.agents',
    '.claude'
)

try {
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    $copied = 0
    foreach ($rel in $docPaths) {
        $src = Join-Path $repoRoot $rel
        if (-not (Test-Path -LiteralPath $src)) { continue }
        $dst = Join-Path $stageDir $rel
        $dstParent = Split-Path -Parent $dst
        if (-not (Test-Path -LiteralPath $dstParent)) {
            New-Item -ItemType Directory -Force -Path $dstParent | Out-Null
        }
        Copy-Item -LiteralPath $src -Destination $dst -Recurse -Force
        $copied++
    }

    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $zipPath -Force
    $sizeKb = [math]::Round(((Get-Item -LiteralPath $zipPath).Length / 1KB), 1)
    Write-Host "Backed up $copied paths ($sizeKb KB) -> $zipPath" -ForegroundColor Green

    $archives = @(Get-ChildItem -LiteralPath $BackupRoot -Filter 'SailwindCoop-docs-*.zip' -File | Sort-Object Name -Descending)
    if ($archives.Count -gt $Keep) {
        foreach ($old in ($archives | Select-Object -Skip $Keep)) {
            Remove-Item -LiteralPath $old.FullName -Force
            Write-Host "Pruned old backup: $($old.Name)" -ForegroundColor DarkGray
        }
    }
}
finally {
    if (Test-Path -LiteralPath $stageDir) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

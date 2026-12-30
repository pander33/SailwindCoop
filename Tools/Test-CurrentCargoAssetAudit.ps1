#Requires -Version 7.3
[CmdletBinding()]param([Parameter(Mandatory)][string]$GameDir, [string]$Python = 'python')
# Validate the actual local retail market inputs, never a game/profile/save or a running player.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$exporter = Join-Path $PSScriptRoot 'export-vanilla-cargo-catalog.py'
$warehouse = Join-Path $PSScriptRoot '../WorldServer/Economy/VanillaWarehouse102.cs'
$dir = [IO.Directory]::CreateTempSubdirectory('sailwind-price-audit-').FullName
$output = Join-Path $dir 'static-107.json'
$wrong = Join-Path $dir 'wrong-build.json'
try {
    & $Python $exporter --game-dir $GameDir --audit-build 27660374 --compare-warehouse $warehouse --output $output
    if ($LASTEXITCODE -ne 0) { throw 'Exact 1.0.7 native market extraction or Warehouse102 comparison failed.' }
    $a = Get-Content -Raw -LiteralPath $output | ConvertFrom-Json -AsHashtable
    if ($a.Format -cne 'SailwindCargoAssetAuditV1' -or $a.GameVersion -cne '1.0.7' -or $a.GameBuild -cne '27660374' -or
        $a.Contains('Provider') -or $a.Contains('CargoCredit') -or $a.SourceHashes.Count -ne 15 -or
        $a.AssemblySha256 -cne '87d95676a47e1f31361f7ef46d9e319f38a00dfef46e77ca9768260d2c96cde8') { throw 'Invalid build, provenance or deployable audit.' }
    if ($a.Ports.Count -ne 32 -or @($a.Ports | Where-Object { $_.Goods.Count -ne 62 }).Count -ne 0) { throw 'Expected 32 ports and exactly 62 payable goods at each.' }
    $before = (Get-FileHash -LiteralPath $output).Hash
    & $Python $exporter --game-dir $GameDir --audit-build 27660374 --output $output 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0 -or (Get-FileHash -LiteralPath $output).Hash -cne $before) { throw 'Existing artifact overwritten.' }
    & $Python $exporter --game-dir $GameDir --audit-build 27456040 --output $wrong 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0 -or (Test-Path -LiteralPath $wrong)) { throw 'Mislabeled 1.0.3 source passed.' }
    & $Python $exporter --game-dir $GameDir --output $wrong 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0 -or (Test-Path -LiteralPath $wrong)) { throw 'Unqualified legacy catalog emitted.' }
    Write-Output '1.0.7 static market: 6/6; 15 bound sources, 32 ports x 62 payable goods; no running game, EO quotes or gameplay.'
} finally {
    foreach ($f in @($output, $wrong)) { if (Test-Path -LiteralPath $f) { [IO.File]::Delete($f) } }
    [IO.Directory]::Delete($dir, $false)
}
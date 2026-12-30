#Requires -Version 7.3
[CmdletBinding()]param([Parameter(Mandatory)][string]$GameDir, [Parameter(Mandatory)][string]$Eo124Dll, [string]$Python='python')
# Synthetic quote observations exercise the packer; only the 15 market inputs and mod DLL are real.
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$dir=[IO.Directory]::CreateTempSubdirectory('sailwind-price-pack-').FullName
$audit=Join-Path $dir 'static.json'
$obs=Join-Path $dir 'evidence.json'
$out=Join-Path $dir 'catalog.json'
$bad=Join-Path $dir 'bad.json'
$packer=Join-Path $PSScriptRoot 'New-EconomyOverhaulNativeCatalog.ps1'
function Pack([string]$base,[string]$target) {
    & $packer -GameDir $GameDir -BaseCatalog $base -Evidence $obs -OutputPath $target -EconomyOverhaulDll $Eo124Dll -Python $Python -ApproveDisposableReference
}
function Reject([string]$match,[string]$base=$audit) {
    try { Pack $base $bad; throw 'Unexpected success' } catch { if ($_.Exception.Message -notmatch $match) { throw } }
    if(Test-Path -LiteralPath $bad) { throw 'Rejected request left a catalog.' }
}
function SaveObs { $script:e | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $obs -Encoding utf8NoBOM }
try {
    & $Python (Join-Path $PSScriptRoot 'export-vanilla-cargo-catalog.py') --game-dir $GameDir --audit-build 27660374 --output $audit
    if($LASTEXITCODE -ne 0) {throw 'Static asset survey did not pass.'}
    $facts=Get-Content -LiteralPath $audit -Raw | ConvertFrom-Json -AsHashtable
    $port=$facts.Ports[0]; $good=$port.Goods[0]
    $script:e=[ordered]@{
        Format=2; Mode='EO124WitnessedWarehouse107'; GameAssemblySha256=$facts.AssemblySha256
        AssemblySha256=(Get-FileHash -LiteralPath $Eo124Dll).Hash.ToLowerInvariant(); SettingsSha256=('3'*64)
        GameDay=5; FxDay=5; PortId=$port.PortId; GoodId=$good.Good; PaymentCurrency=$port.Currency
        ReputationLevel=1; SmoothedRates=@(1,1.25,1.9,1.75); InitialStock=2.25; PurchaseLimit=-5.25
        OriginAllowed=$true; LiveBuyCrossChecked=$true; LiveSellCrossChecked=$true
        Rows=@(@{Stock=1.25;Buy=8;Sell=7},@{Stock=2.25;Buy=7;Sell=6},@{Stock=3.25;Buy=6;Sell=5})
    }
    SaveObs; Pack $audit $out
    $pack=Get-Content -LiteralPath $out -Raw | ConvertFrom-Json -AsHashtable
    if($pack.Format -ne 1 -or $pack.Provider.Kind -cne 'NativeQuotes107V1' -or $pack.GameVersion -cne '1.0.7' -or
       $pack.Ports.Count -ne 1 -or $pack.Ports[0].Goods.Count -ne 1 -or $pack.Ports[0].Goods[0].PriceSteps.Count -ne 3) {throw 'Incorrect sampled catalog.'}
    $e.LiveBuyCrossChecked=$false; SaveObs; Reject 'both native';
    $e.LiveBuyCrossChecked=$true; $e.LiveSellCrossChecked=$false; SaveObs; Reject 'both native';
    $e.LiveSellCrossChecked=$true; $e.GameDay=6; SaveObs; Reject 'both native';
    $e.GameDay=5; $e.Mode='EO124NativeWarehouse'; SaveObs; Reject 'reference';
    $e.Mode='EO124WitnessedWarehouse107'; $e.AssemblySha256='428aaf' + '1'*58; SaveObs; Reject 'reference';
    $e.AssemblySha256=(Get-FileHash -LiteralPath $Eo124Dll).Hash.ToLowerInvariant(); SaveObs
    $facts.Ports[0].Goods[0].BasePrice += 1
    $facts | ConvertTo-Json -Depth 16 -Compress | Set-Content -LiteralPath $audit -Encoding utf8NoBOM
    Reject 'static audit'
    Write-Output '1.0.7 witnessed quote packer: 7/7; genuine assets and release DLL; synthetic prices, not a live quote.'
} finally {
    foreach ($f in @($audit,$obs,$out,$bad)) {if(Test-Path -LiteralPath $f){[IO.File]::Delete($f)}}
    [IO.Directory]::Delete($dir,$false)
}
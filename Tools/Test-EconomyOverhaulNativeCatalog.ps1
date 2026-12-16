#Requires -Version 7.3
# Synthetic quotes exercise ingestion and provenance checks only.
param([Parameter(Mandatory)][string]$GameDir, [Parameter(Mandatory)][string]$BaseCatalog)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('sailwind-native-quote-test-' + [guid]::NewGuid().ToString('N'))
New-Item $root -ItemType Directory | Out-Null
$base = Get-Content -LiteralPath $BaseCatalog -Raw | ConvertFrom-Json
$port = $base.Ports[0]
$goods = @($port.Goods | Where-Object BasePrice -GT 0 | Select-Object -First 2)
$source = [ordered]@{
    Format=2; Mode='EO124NativeWarehouse'
    GameAssemblySha256='218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4'
    AssemblySha256='77e199fbdc1f6c2c292d213bc62cf548fa330e27cbf841363d5a2649afcbb31f'
    SettingsSha256=('1'*64)
    PortId=$port.PortId; GoodId=$goods[0].Good; PaymentCurrency=$port.Currency
    GameDay=5; FxDay=5; ReputationLevel=1; SmoothedRates=@(1,1.25,1.9,1.75)
    InitialStock=2.25; PurchaseLimit=-5.25; OriginAllowed=$true
    Rows=@(@{Stock=1.25; Buy=8; Sell=7},@{Stock=2.25; Buy=7; Sell=6},@{Stock=3.25; Buy=6; Sell=5})
}
$one = Join-Path $root 'synthetic-1.json'
$two = Join-Path $root 'synthetic-2.json'
$target = Join-Path $root 'synthetic-world.json'
$packer = Join-Path $PSScriptRoot 'New-EconomyOverhaulNativeCatalog.ps1'
$source | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $one -Encoding utf8NoBOM
$source.GoodId = $goods[1].Good
$source.OriginAllowed = $false
$source | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $two -Encoding utf8NoBOM
& $packer -GameDir $GameDir -BaseCatalog $BaseCatalog -Evidence @($one,$two) -OutputPath $target -ApproveDisposableReference
$result = Get-Content -LiteralPath $target -Raw | ConvertFrom-Json
if ($result.Provider.Kind -ne 'NativeQuotesV2' -or $result.Ports[0].Goods.Count -ne 2 -or
    $result.Ports[0].Goods[1].Buyable -or $result.FX[1] -ne 1.25 -or
    $result.Ports[0].Goods[0].PurchaseLimit -ne -5.25) { throw 'Incorrect native catalog.' }
Write-Host 'PASS native observations retain purchase origins, purchase limit, smoothed rates, and multiple goods'
$creditOutput = Join-Path $root 'synthetic-native-credit.json'
$creditInput = Get-Content -LiteralPath $one -Raw | ConvertFrom-Json -AsHashtable
$creditInput.CreditReference = [ordered]@{
    PortId=$port.PortId; LenderAccount=$port.Currency; LenderCurrency=$port.Currency; Level=1
    MinimumReputation=300; MaximumReputation=1199; CreditUnits=10000; Interest=0.7
    FxDay=$creditInput.FxDay; SmoothRate=$creditInput.SmoothedRates[$port.Currency]
}
$creditInput | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $one -Encoding utf8NoBOM
& $packer -GameDir $GameDir -BaseCatalog $BaseCatalog -Evidence @($one) -OutputPath $creditOutput -CreditPort $port.PortId -ApproveDisposableReference
$packedCredit = (Get-Content -LiteralPath $creditOutput -Raw | ConvertFrom-Json).CargoCredit
if ($packedCredit.Format -ne 2 -or $packedCredit.Ports[0].Interest -ne 0.7 -or
    $packedCredit.Ports[0].SmoothRate -ne $creditInput.CreditReference.SmoothRate) { throw 'Incorrect native credit descriptor.' }
$creditInput.CreditReference.SmoothRate += 0.01
$creditInput | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $one -Encoding utf8NoBOM
$badCredit = Join-Path $root 'mismatched-native-credit.json'
try {
    & $packer -GameDir $GameDir -BaseCatalog $BaseCatalog -Evidence @($one) -OutputPath $badCredit -CreditPort $port.PortId -ApproveDisposableReference
    throw 'Expected mismatched lending evidence rejection.'
} catch { if ($_.Exception.Message -notmatch 'Lending terms do not match') { throw } }
if (Test-Path -LiteralPath $badCredit) { throw 'Unapproved native credit was written.' }
Write-Host 'PASS native credit packs only a matching optional lending observation'
function Reject([string]$match) {
    try {
        & $packer -GameDir $GameDir -BaseCatalog $BaseCatalog -Evidence @($one,$two) -OutputPath $target -ApproveDisposableReference
        throw "Expected rejection: $match"
    } catch { if ($_.Exception.Message -notmatch $match) { throw } }
}
$source.FxDay++
$source | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $two -Encoding utf8NoBOM
Reject 'must share settings'
$source.FxDay--
$source.PurchaseLimit++
$source | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $two -Encoding utf8NoBOM
Reject 'must share capacity'
$source.PurchaseLimit--
$source.GoodId = $goods[0].Good
$source | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $two -Encoding utf8NoBOM
Reject 'Repeated or nonpayable'
Write-Host 'PASS native packer rejects day/stock limit drift and duplicate reference'
Write-Host "Synthetic catalog path: $target"

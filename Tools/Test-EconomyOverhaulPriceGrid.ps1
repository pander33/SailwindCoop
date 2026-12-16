#Requires -Version 7.3
# Creates only synthetic price rows; never use the outputs in a game or server world.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameDir,
    [Parameter(Mandatory)][string]$BaseCatalog
)
$ErrorActionPreference='Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) 'sailwind-price-grid-tests'
New-Item $root -ItemType Directory -Force | Out-Null
$vanilla = (Resolve-Path -LiteralPath $BaseCatalog).ProviderPath
$game = $GameDir
$exporter = Join-Path $PSScriptRoot 'New-EconomyOverhaulPriceGrid.ps1'
$base=Get-Content $vanilla -Raw | ConvertFrom-Json
$port=$base.Ports | Select -First 1
$good=$port.Goods | Where-Object { $_.Buyable -and $_.BasePrice -gt 0 } | Select -First 1
$run=Join-Path $root ([guid]::newGuid().ToString('N'))
New-Item $run -ItemType Directory | Out-Null
# All generated fixtures are synthetic and live only under the test temp directory.
$s=Join-Path $run 'synthetic-settings.json'; $c=Join-Path $run 'synthetic-quotes.csv'; $o=Join-Path $run 'synthetic-grid.json'
[ordered]@{Format=1;Mode='EO124NativeWarehouseSingleUnit';DisposableOfflineWorld=$true;FreshUnfinancedCargoOnly=$true;NoOfficeCartOrDebt=$true;SettingsSha256=('1'*64);PortId=$port.PortId;GoodId=$good.Good;PaymentCurrency=$port.Currency;GameDay=1;ReputationLevel=0;SmoothedRates=@(1,1,1,1);InitialStock='2.25'} | ConvertTo-Json | Set-Content -LiteralPath $s -Encoding utf8NoBOM
$h=(Get-FileHash $s).Hash.ToLowerInvariant()
@("Stock,Buy,Sell,ProfileSha256","1.25,8,7,$h","2.25,7,6,$h","3.25,6,5,$h") | Set-Content -LiteralPath $c -Encoding utf8NoBOM
& $exporter -GameDir $game -BaseCatalog $vanilla -Settings $s -QuotesCsv $c -OutputPath $o
$grid=Get-Content $o -Raw | ConvertFrom-Json
if ($grid.Provider.Kind -ne 'PriceGridV1' -or $grid.Provider.SettingsSha256 -ne ('1'*64) -or $grid.Ports.Count -ne 1 -or $grid.Ports[0].Goods.Count -ne 1 -or $grid.Ports[0].Goods[0].PriceSteps.Count -ne 3) {throw 'Bad output shape.'}
function Reject([string]$Case, [string[]]$Rows,[string]$Expected) {
    $csv=Join-Path $run "$Case.csv"; $out=Join-Path $run "$Case.json"
    @('Stock,Buy,Sell,ProfileSha256') + $Rows | Set-Content -LiteralPath $csv
    try { & $exporter -GameDir $game -BaseCatalog $vanilla -Settings $s -QuotesCsv $csv -OutputPath $out }
    catch {
        if (Test-Path $out) { throw "$Case wrote an output file." }
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        Write-Host "PASS reject $Case"
        return
    }
    throw "$Case silently passed."
}
Reject gap @("1.25,8,7,$h","2.25,7,6,$h","4.25,6,5,$h") "exactly one"
Reject duplicate @("1.25,8,7,$h","2.25,7,6,$h","2.25,6,5,$h") "exactly one"
Reject price @("1.25,8,7,$h","2.25,7.00,6,$h","3.25,6,5,$h") "Noncanonical"
Reject drift @("1.25,8,7,$h","2.25,7,6,$('2'*64)","3.25,6,5,$h") "do not match"
Reject initial @("3.25,8,7,$h","4.25,7,6,$h","5.25,6,5,$h") "Initial stock"
try { & $exporter -GameDir $game -BaseCatalog $vanilla -Settings $s -QuotesCsv $c -OutputPath $o; throw 'Overwrite permitted' }
catch [System.IO.IOException] { Write-Host "PASS existing file unchanged" }
Write-Host "Synthetic catalog path: $o"

# A second independently approved profile for a different port, plus another good at port 0.
$profiles = @($s)
$csvs = @($c)
foreach ($p in @($port, $base.Ports[1])) {
    $id = $profiles.Length
    $sample = Get-Content $s -Raw | ConvertFrom-Json
    $sample.PortId = $p.PortId
    $sample.PaymentCurrency = $p.Currency
    $sample.GoodId = ($p.Goods | Where-Object { $_.Buyable -and $_.BasePrice -gt 0 -and $_.Good -ne $good.Good } | Select-Object -First 1).Good
    $profiles += Join-Path $run "$id.json"
    $csvs += Join-Path $run "$id.csv"
    $sample | ConvertTo-Json | Set-Content -LiteralPath $profiles[$id] -Encoding utf8NoBOM
    $hash=(Get-FileHash $profiles[$id]).Hash.ToLowerInvariant()
    @("Stock,Buy,Sell,ProfileSha256","1.25,8,7,$hash","2.25,7,6,$hash","3.25,6,5,$hash") | Set-Content -LiteralPath $csvs[$id] -Encoding utf8NoBOM
}
$multi = Join-Path $run 'synthetic-multi.json'
& $exporter -GameDir $game -BaseCatalog $vanilla -Settings $profiles -QuotesCsv $csvs -OutputPath $multi
$grid=Get-Content $multi -Raw | ConvertFrom-Json
if (!$grid.Provider.MultiMarket -or $grid.Ports.Count -ne 2 -or $grid.Ports[0].Goods.Count -ne 2 -or
    $grid.Ports[1].Goods.Count -ne 1 -or $grid.Ports[1].Goods[0].PriceSteps.Count -ne 3) { throw 'Incorrect combined grid.' }
Write-Host 'PASS combine independently approved markets'
try { & $exporter -GameDir $game -BaseCatalog $vanilla -Settings @($s,$s) -QuotesCsv @($csvs[0],$csvs[0]) -OutputPath $multi; throw 'Duplicate pair permitted' }
catch { if ($_.Exception.Message -notmatch 'Repeated port/good') { throw } }
$sample.GameDay++
$sample | ConvertTo-Json | Set-Content -LiteralPath $profiles[2] -Encoding utf8NoBOM
try { & $exporter -GameDir $game -BaseCatalog $vanilla -Settings $profiles -QuotesCsv $csvs -OutputPath $multi; throw 'Time drift permitted' }
catch { if ($_.Exception.Message -notmatch 'must share settings') { throw } }
Write-Host 'PASS reject repeated market and reference-day drift'

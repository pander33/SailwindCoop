#Requires -Version 7.3
# Pack reference files written by the co-op client's explicit offline observation mode.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameDir,
    [Parameter(Mandatory)][string]$BaseCatalog,
    [Parameter(Mandatory)][string[]]$Evidence,
    [Parameter(Mandatory)][string]$OutputPath,
    [string]$EconomyOverhaulDll,
    [string]$Python='python',
    [ValidateRange(-1,65535)][int]$CreditPort = -1,
    [Parameter(Mandatory)][switch]$ApproveDisposableReference
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$ApproveDisposableReference) { throw 'Review the disposable reference before approving these observations.' }

$eo = '77e199fbdc1f6c2c292d213bc62cf548fa330e27cbf841363d5a2649afcbb31f'
$gameHash = '218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4'
$game = (Resolve-Path -LiteralPath $GameDir).ProviderPath.TrimEnd('\', '/')
$target = [IO.Path]::GetFullPath($OutputPath, (Get-Location).Path)
$dir = Get-Item -LiteralPath ([IO.Path]::GetDirectoryName($target))
if ($dir -isnot [IO.DirectoryInfo] -or
    $target.StartsWith($game + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Output must be in an existing directory outside the game installation.'
}
for (; $null -ne $dir; $dir = $dir.Parent) {
    if (($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Output may not use a junction or symlink.' }
}
function Read-ApprovedFile([string]$Path, [long]$Maximum) {
    $file = Get-Item -LiteralPath $Path
    if ($file -isnot [IO.FileInfo] -or $file.Length -lt 1 -or $file.Length -gt $Maximum) { throw 'Invalid input file length.' }
    return Get-Content -LiteralPath $file.FullName -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable -Depth 16
}
function Integer-InRange($Value, [long]$Min, [long]$Max) {
    return ($Value -is [int] -or $Value -is [long]) -and $Value -ge $Min -and $Value -le $Max
}
function Number-InRange($Value, [double]$Min, [double]$Max) {
    return ($Value -is [int] -or $Value -is [long] -or $Value -is [double]) -and
        [double]::IsFinite([double]$Value) -and $Value -ge $Min -and $Value -le $Max
}

if (!$EconomyOverhaulDll) { $EconomyOverhaulDll = Join-Path $game 'BepInEx/plugins/EconomyOverhaul/EconomyOverhaul.dll' }
$observedGame=(Get-FileHash -LiteralPath (Join-Path $game 'Sailwind_Data/Managed/Assembly-CSharp.dll')).Hash.ToLowerInvariant()
$current = $observedGame -ceq '87d95676a47e1f31361f7ef46d9e319f38a00dfef46e77ca9768260d2c96cde8'
if ((Get-FileHash -LiteralPath $EconomyOverhaulDll).Hash -ine $eo -or (!$current -and $observedGame -cne $gameHash)) {
    throw 'Reference requires the verified EO 1.2.4 and exact Sailwind 1.0.2 or 1.0.7 binaries.'
}
$mode='EO124NativeWarehouse'
$kind='NativeQuotesV2'
if ($current) {
    $gameHash=$observedGame
    $kind='NativeQuotes107V1'
    $mode='EO124WitnessedWarehouse107'
    # Never turn caller-supplied values with plausible metadata into authority.
    # Re-extract the original 15 current inputs; consume that private result, not a second read of BaseCatalog.
    $tmp=[IO.Directory]::CreateTempSubdirectory('sailwind-sources-').FullName
    $derived=Join-Path $tmp 'static.json'
    try {
        & $Python (Join-Path $PSScriptRoot 'export-vanilla-cargo-catalog.py') --game-dir $game --audit-build 27660374 --compare-warehouse (Join-Path $PSScriptRoot '../WorldServer/Economy/VanillaWarehouse102.cs') --output $derived
        if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $derived -PathType Leaf) -or
            (Get-Item -LiteralPath $BaseCatalog).Length -gt 4MB -or
            (Get-FileHash -LiteralPath $derived).Hash -cne (Get-FileHash -LiteralPath $BaseCatalog).Hash) {
            throw 'The 1.0.7 static audit must match freshly decoded retail market data exactly.'
        }
        $catalog=Read-ApprovedFile $derived (4MB)
        if ($catalog.Format -cne 'SailwindCargoAssetAuditV1' -or $catalog.GameBuild -cne '27660374' -or
            $catalog.GameVersion -cne '1.0.7' -or $catalog.AssemblySha256 -cne $gameHash) { throw 'Incorrect 1.0.7 static audit.' }
        $catalog.Format=1
    } finally {
        if (Test-Path -LiteralPath $derived) { [IO.File]::Delete($derived) }
        [IO.Directory]::Delete($tmp, $false)
    }
} else { $catalog = Read-ApprovedFile $BaseCatalog (4MB) }
if (!$current -and ($catalog.Format -ne 1 -or $catalog.GameBuild -cne '27229928' -or
    $catalog.GameVersion -cne '1.0.2' -or $catalog.AssemblySha256 -ine $gameHash -or $catalog.Contains('Provider'))) {
    throw 'Use an unmodified verified vanilla asset catalog for this build.'
}

if ($Evidence.Length -lt 1 -or $Evidence.Length -gt 4096) { throw 'Supply 1-4096 reference files.' }
$chosen = [ordered]@{}
$reference = $null
$total = 0
$creditReference = $null
foreach ($path in $Evidence) {
    $e = Read-ApprovedFile $path (256KB)
    if ($e.Format -ne 2 -or $e.Mode -cne $mode -or
        $e.AssemblySha256 -cne $eo -or $e.GameAssemblySha256 -cne $gameHash -or
        $e.SettingsSha256 -cnotmatch '^[0-9a-f]{64}$' -or $e.SettingsSha256 -ceq ('0' * 64) -or
        !(Integer-InRange $e.PortId 0 65535) -or !(Integer-InRange $e.GoodId 1 255) -or
        !(Integer-InRange $e.PaymentCurrency 0 2) -or !(Integer-InRange $e.GameDay 0 1000000) -or
        !(Integer-InRange $e.FxDay 0 1000000) -or !(Integer-InRange $e.ReputationLevel 0 10) -or
        !(Number-InRange $e.InitialStock -1000000 1000000) -or !(Number-InRange $e.PurchaseLimit -1000000 1000000) -or
        $e.OriginAllowed -isnot [bool] -or $e.SmoothedRates -isnot [array] -or $e.SmoothedRates.Count -ne 4 -or
        $e.Rows -isnot [array] -or $e.Rows.Count -lt 3 -or $e.Rows.Count -gt 4096) {
        throw 'Invalid native quote reference.'
    }
    if ($current -and ($e.LiveBuyCrossChecked -isnot [bool] -or !$e.LiveBuyCrossChecked -or
        $e.LiveSellCrossChecked -isnot [bool] -or !$e.LiveSellCrossChecked -or $e.GameDay -ne $e.FxDay)) {
        throw 'Current pricing requires both native unit previews and a settled current FX day.'
    }
    foreach ($rate in $e.SmoothedRates) {
        if (!(Number-InRange $rate 0.00001 10000)) { throw 'Invalid reference currency rate.' }
    }
    $profile = ConvertTo-Json -Compress -InputObject @($e.SettingsSha256, [int]$e.GameDay, [int]$e.FxDay, [double[]]$e.SmoothedRates)
    if ($null -eq $reference) {
        $reference = $profile
        $catalog.FX = [double[]]$e.SmoothedRates
        $catalog.Provider = [ordered]@{
            Kind = $kind
            ModGuid = 'DogEggz.EconomyOverhaul'
            ModVersion = '1.2.4'
            AssemblySha256 = $eo
            SettingsSha256 = $e.SettingsSha256
            GameDay = $e.GameDay
            FxDay = $e.FxDay
        }
    }
    elseif ($reference -cne $profile) { throw 'All observations must share settings, game/FX day and rates.' }
    $ports = @($catalog.Ports | Where-Object PortId -EQ $e.PortId)
    if ($ports.Count -ne 1 -or $ports[0].Currency -ne $e.PaymentCurrency) { throw 'Unknown port or wrong native currency.' }
    $port = $ports[0]
    if ($CreditPort -eq $e.PortId) {
        if (!$e.Contains('CreditReference') -or $e.CreditReference -isnot [System.Collections.IDictionary]) {
            throw 'The opted-in lending port requires native credit reference observations for each selected good.'
        }
        $c = $e.CreditReference
        if ($c.PortId -ne $e.PortId -or $c.LenderAccount -ne $e.PaymentCurrency -or $c.LenderCurrency -ne $e.PaymentCurrency -or
            $c.Level -ne $e.ReputationLevel -or !(Integer-InRange $c.Level 1 8) -or $c.FxDay -ne $e.FxDay -or
            $c.SmoothRate -cne $e.SmoothedRates[$e.PaymentCurrency] -or !(Integer-InRange $c.MinimumReputation 1 288000) -or
            !(Integer-InRange $c.MaximumReputation $c.MinimumReputation 288000) -or !(Number-InRange $c.CreditUnits 1 400000) -or
            !(Number-InRange $c.Interest 0.15 0.7)) { throw 'Lending terms do not match the selected reference port/FX day.' }
        if ($null -eq $creditReference) { $creditReference = $c }
        elseif (($creditReference | ConvertTo-Json -Compress) -cne ($c | ConvertTo-Json -Compress)) {
            throw 'Selected lending-port observations disagree about terms.'
        }
    }
    $goods = @($port.Goods | Where-Object Good -EQ $e.GoodId)
    if ($goods.Count -ne 1 -or $goods[0].BasePrice -le 0 -or $goods[0].Contains('PriceSteps')) {
        throw 'Repeated or nonpayable cargo.'
    }
    $good = $goods[0]
    $stock = [single]$e.InitialStock
    $initial = $false
    $prior = $null
    foreach ($row in $e.Rows) {
        if (!(Number-InRange $row.Stock -1000000 1000000) -or !(Integer-InRange $row.Buy 0 100000000) -or
            !(Integer-InRange $row.Sell 0 100000000)) { throw 'Invalid observed price row.' }
        $cur = [single]$row.Stock
        if ($null -ne $prior -and ([single]($prior+1) -ne $cur -or [single]($cur-1) -ne $prior)) {
            throw 'Stock rows must be sorted and exactly one float32 unit apart in both directions.'
        }
        $initial = $initial -or $stock -eq $cur
        $prior = $cur
    }
    if (!$initial) { throw 'The initial stock must have a reference row.' }
    $good.Production = $stock
    $good.PurchaseLimit = [single]$e.PurchaseLimit
    $good.Buyable = $e.OriginAllowed
    $good.PriceSteps = $e.Rows
    $key = [string]$e.PortId
    if (!$chosen.Contains($key)) {
        $chosen[$key] = $port.Clone()
        $chosen[$key].Goods = @()
        $chosen[$key].ReferenceReputation = [int]$e.ReputationLevel
        $chosen[$key].ReferencePurchaseLimit = [single]$e.PurchaseLimit
    } elseif ($chosen[$key].ReferenceReputation -ne $e.ReputationLevel -or
        $chosen[$key].ReferencePurchaseLimit -ne [single]$e.PurchaseLimit) {
        throw 'Goods at the same port must share capacity and reputation.'
    }
    $chosen[$key].Goods += $good
    $total += $e.Rows.Count
    if ($total -gt 131072) { throw 'Too many approved rows.' }
}
$catalog.Ports = @($chosen.Values)
if ($CreditPort -ge 0) {
    if ($null -eq $creditReference) { throw 'The selected lending port is not covered by native reference evidence.' }
    $catalog.CargoCredit = [ordered]@{ Format = 2; Ports = @($creditReference) }
}
$raw = [Text.UTF8Encoding]::new($false).GetBytes((ConvertTo-Json -InputObject $catalog -Compress -Depth 16))
if ($raw.Length -gt 4MB) { throw 'Catalog exceeds 4 MiB.' }
$stream = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write($raw, 0, $raw.Length) } finally { $stream.Dispose() }
Write-Host "${kind}: $($chosen.Count) ports, $total approved quote rows."
Write-Host "Catalog SHA256: $((Get-FileHash -LiteralPath $target).Hash.ToLowerInvariant())"

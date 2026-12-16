#Requires -Version 7.3
<#
Build an operator-approved, single-unit PriceGridV1 from verified
EO 1.2.4 observations. Does not execute either game assembly or read any save.
See README-economy-overhaul-price-grid.md for acquisition and validation.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameDir,
    [Parameter(Mandatory)][string]$BaseCatalog,
    [Parameter(Mandatory)][string[]]$Settings,
    [Parameter(Mandatory)][string[]]$QuotesCsv,
    [Parameter(Mandatory)][string]$OutputPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$expectedEo = '77e199fbdc1f6c2c292d213bc62cf548fa330e27cbf841363d5a2649afcbb31f'
$invariant = [Globalization.CultureInfo]::InvariantCulture

function Get-InputFile([string]$Path, [long]$Maximum) {
    $file = Get-Item -LiteralPath $Path
    if ($file -isnot [IO.FileInfo] -or $file.Length -lt 1 -or $file.Length -gt $Maximum) {
        throw 'Expected a nonempty input file within the size limit.'
    }
    return $file
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-Integer($Value, [int]$Minimum, [int]$Maximum, [string]$Label) {
    if ($Value -is [string] -and $Value -cnotmatch '^(0|[1-9][0-9]*)$') { throw "Noncanonical $Label." }
    if ($Value -isnot [string] -and $Value -isnot [int] -and $Value -isnot [long]) { throw "Invalid $Label." }
    $number = 0
    if (-not [int]::TryParse([string]$Value, [Globalization.NumberStyles]::None, $invariant, [ref]$number) -or
        $number -lt $Minimum -or $number -gt $Maximum) { throw "Out-of-range $Label." }
    return $number
}

function Get-Stock([string]$Text) {
    $value = [single]0
    if ($Text -cnotmatch '^-?[0-9]+(\.[0-9]+)?([Ee][+-]?[0-9]+)?$' -or
        -not [single]::TryParse($Text, [Globalization.NumberStyles]::Float, $invariant, [ref]$value) -or
        -not [single]::IsFinite($value) -or [Math]::Abs($value) -gt 1000000) { throw 'Invalid stock.' }
    return $value
}

$game = (Resolve-Path -LiteralPath $GameDir).ProviderPath.TrimEnd('\', '/')
if (-not [IO.Directory]::Exists($game)) { throw 'GameDir is not a directory.' }
$target = [IO.Path]::GetFullPath($OutputPath, (Get-Location).Path)
$targetParent = Get-Item -LiteralPath ([IO.Path]::GetDirectoryName($target))
if ($targetParent -isnot [IO.DirectoryInfo] -or
    $target.StartsWith($game + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Output must be in an existing directory outside the game installation.'
}
for ($dir = $targetParent; $null -ne $dir; $dir = $dir.Parent) {
    if (($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Output directory may not use a junction or symlink.' }
}

$eo = Get-InputFile (Join-Path $game 'BepInEx/plugins/EconomyOverhaul/EconomyOverhaul.dll') (32MB)
if ((Get-Sha256 $eo.FullName) -cne $expectedEo) { throw 'Unrecognized Economy Overhaul 1.2.4 binary.' }
$gameAssembly = Get-InputFile (Join-Path $game 'Sailwind_Data/Managed/Assembly-CSharp.dll') (32MB)
$catalogFile = Get-InputFile $BaseCatalog (4MB)
$catalog = (Get-Content -LiteralPath $catalogFile.FullName -Raw -Encoding utf8) | ConvertFrom-Json -AsHashtable -Depth 16
if ($catalog.Format -ne 1 -or [string]$catalog.GameBuild -cne '27229928' -or
    [string]$catalog.GameVersion -cne '1.0.2' -or
    $catalog.AssemblySha256 -ine (Get-Sha256 $gameAssembly.FullName) -or $catalog.Contains('Provider')) {
    throw 'Use an unmodified vanilla Format 1 catalog from the supported Sailwind install.'
}

# One independently approved reference profile and CSV per port/good.
if (!$Settings.Length -or $Settings.Length -ne $QuotesCsv.Length -or $Settings.Length -gt 8192) {
    throw 'Supply matching nonempty Settings and QuotesCsv arrays.'
}
$chosen = [ordered]@{}
$reference = $null
$totalRows = 0
for ($index = 0; $index -lt $Settings.Length; $index++) {
    $settingsFile = Get-InputFile $Settings[$index] (16KB)
    # Hash exactly the same bytes we inspect; do not normalize or generate a new approval hash.
    $settingsBytes = [IO.File]::ReadAllBytes($settingsFile.FullName)
    $profileHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($settingsBytes)).ToLowerInvariant()
    $approved = [Text.UTF8Encoding]::new($false, $true).GetString($settingsBytes) | ConvertFrom-Json -AsHashtable -Depth 8
    if ($approved.Format -ne 1 -or $approved.Mode -cne 'EO124NativeWarehouseSingleUnit' -or
        $approved.DisposableOfflineWorld -isnot [bool] -or -not $approved.DisposableOfflineWorld -or
        $approved.FreshUnfinancedCargoOnly -isnot [bool] -or -not $approved.FreshUnfinancedCargoOnly -or
        $approved.NoOfficeCartOrDebt -isnot [bool] -or -not $approved.NoOfficeCartOrDebt) {
        throw 'Missing operator approval for the specific isolated single-unit quote scenario.'
    }
    if ($approved.SettingsSha256 -isnot [string] -or $approved.SettingsSha256 -cnotmatch '^[0-9a-f]{64}$' -or
        $approved.SettingsSha256 -eq ('0' * 64)) { throw 'Copy the observed canonical EO settings SHA-256 from the client.' }
    $portId = Get-Integer $approved.PortId 0 65535 'PortId'
    $goodId = Get-Integer $approved.GoodId 1 255 'GoodId'
    $currency = Get-Integer $approved.PaymentCurrency 0 2 'PaymentCurrency'
    $null = Get-Integer $approved.GameDay 0 1000000 'GameDay'
    $null = Get-Integer $approved.ReputationLevel 0 10 'ReputationLevel'
    if ($approved.SmoothedRates -isnot [array] -or $approved.SmoothedRates.Count -lt 4 -or $approved.SmoothedRates.Count -gt 64) {
        throw 'Record the complete fixed EO FX rate array.'
    }
    foreach ($rate in $approved.SmoothedRates) {
        if (($rate -isnot [double] -and $rate -isnot [long] -and $rate -isnot [int]) -or -not [double]::IsFinite([double]$rate) -or $rate -le 0 -or $rate -gt 10000) {
            throw 'Invalid EO FX rate.'
        }
    }

    $scenario = ConvertTo-Json -Compress -InputObject @($approved.SettingsSha256, [int]$approved.GameDay,
        [int]$approved.ReputationLevel, [double[]]$approved.SmoothedRates)
    if ($null -eq $reference) { $reference = $scenario }
    elseif ($scenario -cne $reference) { throw 'All observations must share settings, day, reputation and rates.' }
    $start = Get-Stock $approved.InitialStock
    $ports = @($catalog.Ports | Where-Object { $_.PortId -eq $portId })
    if ($ports.Count -ne 1 -or $ports[0].Currency -ne $currency) { throw 'Expected one known port in its native currency.' }
    $port = $ports[0]
    $goods = @($port.Goods | Where-Object { $_.Good -eq $goodId })
    if ($goods.Count -ne 1 -or $goods[0].Buyable -ne $true -or $goods[0].BasePrice -le 0) { throw 'Expected one ordinary buyable cargo good.' }
    $good = $goods[0]
    if ($good.Contains('PriceSteps')) { throw 'Repeated port/good or preexisting price steps.' }

    $quotes = Get-InputFile $QuotesCsv[$index] (1MB)
    if ((Get-Content -LiteralPath $quotes.FullName -First 1 -Encoding utf8) -cne 'Stock,Buy,Sell,ProfileSha256') {
        throw 'Expected CSV header Stock,Buy,Sell,ProfileSha256.'
    }
    $rows = @(Import-Csv -LiteralPath $quotes.FullName -Encoding utf8)
    if ($rows.Count -lt 3 -or $rows.Count -gt 4096) { throw 'Expected 3-4096 approved quotes.' }
    $steps = [Collections.Generic.List[object]]::new()
    $seenInitial = $false
    foreach ($row in $rows) {
        if ($row.ProfileSha256 -cne $profileHash) { throw 'Quote settings do not match the approved fixture.' }
        $stock = Get-Stock $row.Stock
        if ($steps.Count -gt 0) {
            $prior = [single]$steps[$steps.Count - 1].Stock
            if ([single]($prior + [single]1) -ne $stock -or [single]($stock - [single]1) -ne $prior) {
                throw 'Stock rows must be sorted, unique and exactly one float32 unit apart in both directions.'
            }
        }
        if ($stock -eq $start) { $seenInitial = $true }
        $steps.Add([ordered]@{
            Stock = $stock
            Buy = (Get-Integer $row.Buy 0 100000000 'Buy')
            Sell = (Get-Integer $row.Sell 0 100000000 'Sell')
        })
    }
    if (-not $seenInitial) { throw 'Initial stock is not in the approved grid.' }

    $good.Production = $start
    $good.PriceSteps = $steps.ToArray()
    $key = [string]$portId
    if (!$chosen.Contains($key)) { $chosen[$key] = $port.Clone(); $chosen[$key].Goods = @() }
    $chosen[$key].Goods += $good
    $totalRows += $steps.Count
    if ($totalRows -gt 131072) { throw 'Too many approved rows for a server catalog.' }
    Write-Host "Port $portId, good $goodId, $($steps.Count) rows. Reference profile SHA256: $profileHash"
}
$catalog.Ports = @($chosen.Values)
$catalog.Provider = [ordered]@{
    Kind = 'PriceGridV1'
    ModGuid = 'DogEggz.EconomyOverhaul'
    ModVersion = '1.2.4'
    AssemblySha256 = $expectedEo
    SettingsSha256 = $approved.SettingsSha256
}
if ($Settings.Length -gt 1) { $catalog.Provider.MultiMarket = $true }
$json = ConvertTo-Json -InputObject $catalog -Depth 16 -Compress
$bytes = [Text.UTF8Encoding]::new($false).GetBytes($json)
if ($bytes.Length -gt 4MB) { throw 'Catalog exceeds the server limit of 4 MiB.' }
$stream = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
Write-Host "PriceGridV1: $($chosen.Count) ports, $totalRows approved rows."
Write-Host "Settings SHA256: $($approved.SettingsSha256)"
Write-Host "Catalog SHA256: $(Get-Sha256 $target)"

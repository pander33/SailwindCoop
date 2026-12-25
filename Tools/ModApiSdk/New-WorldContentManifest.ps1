[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ManifestPath,
    [switch]$UpdateInPlace,
    [switch]$EmitCSharp
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-Crc32([byte[]]$Bytes) {
    [uint32]$crc = [uint32]::MaxValue
    [uint32]$poly = [uint32]0xEDB88320L
    foreach ($b in $Bytes) {
        $crc = [uint32]($crc -bxor [uint32]$b)
        for ($bit = 0; $bit -lt 8; $bit++) {
            if (($crc -band [uint32]1) -ne 0) {
                $crc = [uint32](([uint32]($crc -shr 1)) -bxor $poly)
            } else {
                $crc = [uint32]($crc -shr 1)
            }
        }
    }
    [uint32]$result = [uint32]($crc -bxor [uint32]::MaxValue)
    if ($result -eq 0) { return [uint32]1 }
    return $result
}

function Get-RowFingerprint([string[]]$Rows) {
    [string[]]$sorted = @($Rows)
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    $text = ($sorted -join "`n") + "`n"
    $bytes = [Text.Encoding]::UTF8.GetBytes($text)
    return Get-Crc32 $bytes
}

# Schema 3 fields are inputs to an elected recipe. Unlike [int] coercion,
# this accepts only bounded JSON numbers with no rounding or string parsing.
function Read-Schema3Integer([object]$Value, [string]$Field, [int]$Min, [int]$Max) {
    if ($Value -isnot [int] -and $Value -isnot [long] -and $Value -isnot [double] -and $Value -isnot [decimal]) {
        throw "Expected a JSON integer for $Field."
    }
    $number = [double]$Value
    if (!($number -ge $Min -and $number -le $Max -and $number -eq [Math]::Truncate($number))) {
        throw "Invalid integer $Field (expected $Min..$Max)."
    }
    return [int]$number
}

function Test-CatalogObject([object]$Value) {
    # The [pscustomobject] type accelerator names PSObject, which can also wrap an array.
    return $null -ne $Value -and $Value.GetType() -eq [System.Management.Automation.PSCustomObject]
}

function Get-RepairConfigRow([object]$Recipe, [Collections.Generic.HashSet[string]]$RepairTargets, [string]$Guid) {
    if (!(Test-CatalogObject $Recipe)) {
        throw "Mod '$Guid': worldOperation must be one complete repair-held-item-v1 recipe object."
    }
    $names = @($Recipe.PSObject.Properties.Name)
    if ($names.Count -ne 4 -or $names -cnotcontains 'kind' -or $names -cnotcontains 'product' -or
        $names -cnotcontains 'currency' -or $names -cnotcontains 'price' -or
        $Recipe.kind -isnot [string] -or $Recipe.kind -cne 'repair-held-item-v1') {
        throw "Mod '$Guid': expected exactly kind, product, currency and price for repair-held-item-v1."
    }
    if ($Recipe.product -isnot [string] -or $Recipe.product -cnotmatch '\A[a-z0-9_-]{1,48}\z' -or !$RepairTargets.Contains($Recipe.product)) {
        throw "Mod '$Guid': repair requires a single-item product of this package, with the same box and unit slot."
    }
    $currency = Read-Schema3Integer $Recipe.currency 'worldOperation.currency' 0 3
    $price = Read-Schema3Integer $Recipe.price 'worldOperation.price' 1 10000000
    return [string]::Format([Globalization.CultureInfo]::InvariantCulture,
        '@repair-held-item-v1|{0}|{1}|{2}', $Recipe.product, $currency, $price)
}

$fullPath = (Resolve-Path -LiteralPath $ManifestPath).Path
$rawText = [IO.File]::ReadAllText($fullPath)
$doc = $rawText | ConvertFrom-Json
if ($doc.schema -ne 1 -and $doc.schema -ne 2 -and $doc.schema -ne 3) { throw "Unsupported world-content schema '$($doc.schema)'. Expected 1, 2 or 3." }
$schema3 = $doc.schema -eq 3
if ($schema3) {
    # The legacy pipeline unwraps a one-entry root array; new catalogs must keep their actual JSON shape.
    $rootShape = ConvertFrom-Json -InputObject $rawText -NoEnumerate
    if (!(Test-CatalogObject $rootShape)) { throw 'Schema 3 requires a JSON root object.' }
    $null = Read-Schema3Integer $doc.schema 'schema' 3 3
    if ($doc.mods -isnot [array]) { throw 'Schema 3 mods must be a JSON array.' }
}
if (!$doc.mods -or $doc.mods.Count -eq 0) { throw 'Manifest contains no mods.' }

$summary = @()
$schema3Guids = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$schema3Prefabs = [Collections.Generic.HashSet[int]]::new()
foreach ($mod in $doc.mods) {
    if ($schema3) {
        if (!(Test-CatalogObject $mod)) { throw 'Schema 3 mod entry must be a JSON object.' }
        if ($mod.guid -isnot [string]) { throw 'Expected a JSON string for mod.guid.' }
        if ($mod.version -isnot [string] -or [string]::IsNullOrWhiteSpace($mod.version)) {
            throw 'Expected a nonempty JSON string for mod.version.'
        }
        $null = Read-Schema3Integer $mod.schema 'mod.schema' 1 65535
    }
    $guid = [string]$mod.guid
    if ([string]::IsNullOrWhiteSpace($guid)) { throw 'Mod entry is missing guid.' }
    if ($schema3 -and !$schema3Guids.Add($guid)) { throw "Duplicate mod GUID '$guid' in schema 3 catalog." }
    if ($schema3 -and ($mod.products -isnot [array] -or $mod.offers -isnot [array])) {
        throw "Mod '$guid': schema 3 products and offers must be JSON arrays."
    }
    if (!$mod.products -or $mod.products.Count -eq 0) { throw "Mod '$guid' has no products." }
    if (!$schema3 -and (!$mod.offers -or $mod.offers.Count -eq 0)) { throw "Mod '$guid' has no offers." }

    $productRows = @()
    $configRows = @()
    $productKeys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $repairTargets = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $usedPrefabs = [Collections.Generic.HashSet[int]]::new()
    if ($schema3) { $usedPrefabs = $schema3Prefabs }
    foreach ($p in $mod.products) {
        if ($schema3 -and !(Test-CatalogObject $p)) { throw 'Schema 3 product entry must be a JSON object.' }
        if ($schema3 -and $p.key -isnot [string]) { throw 'Expected a JSON string for product.key.' }
        $key = [string]$p.key
        $kind = 'consumable'
        if ($schema3 -and $null -ne $p.PSObject.Properties['kind'] -and
            ($p.kind -isnot [string] -or [string]::IsNullOrWhiteSpace($p.kind))) {
            throw "Product '$key': expected a nonempty JSON string for product.kind."
        }
        if ($doc.schema -ge 2 -and $null -ne $p.PSObject.Properties['kind'] -and ![string]::IsNullOrWhiteSpace([string]$p.kind)) {
            $kind = ([string]$p.kind).Trim().ToLowerInvariant()
            if ($kind -ne 'consumable' -and $kind -ne 'item' -and $kind -ne 'cargo') {
                throw "Product '$key' has unknown kind '$kind' (expected consumable, item, or cargo)."
            }
        }
        $hasUnit = $null -ne $p.PSObject.Properties['unitPrefab'] -and $null -ne $p.unitPrefab
        $hasCap = $null -ne $p.PSObject.Properties['capacity'] -and $null -ne $p.capacity
        if ($schema3) {
            $box = Read-Schema3Integer $p.boxPrefab 'product.boxPrefab' 24568 32767
            $unit = if ($kind -eq 'consumable' -or $null -ne $p.PSObject.Properties['unitPrefab']) {
                Read-Schema3Integer $p.unitPrefab 'product.unitPrefab' 24568 32767
            } else { $box }
            $cap = if ($kind -eq 'item' -and $null -eq $p.PSObject.Properties['capacity']) { 1 } else {
                Read-Schema3Integer $p.capacity 'product.capacity' 1 64
            }
        } else {
            $box = [int]$p.boxPrefab
            $unit = if ($kind -eq 'consumable' -or $hasUnit) { [int]$p.unitPrefab } else { $box }
            $cap = if ($kind -eq 'item' -and !$hasCap) { 1 } else { [int]$p.capacity }
        }
        if ($key -notmatch '^[a-z0-9_-]{1,48}$' -or ($schema3 -and $key -cnotmatch '\A[a-z0-9_-]{1,48}\z')) { throw "Invalid product key '$key' in '$guid'." }
        if (!$productKeys.Add($key)) { throw "Duplicate product key '$key' in '$guid'." }
        if ($box -lt 24568 -or $box -gt 32767 -or $unit -lt 24568 -or $unit -gt 32767 -or ($kind -eq 'consumable' -and $box -eq $unit)) {
            throw "Product '$key' prefabs ($box, $unit) must be within 24568..32767 (and distinct for consumable)."
        }
        if (!$usedPrefabs.Add($box) -or ($unit -ne $box -and !$usedPrefabs.Add($unit))) {
            throw "Duplicate prefab slot in '$guid'."
        }
        if ($cap -lt 1 -or $cap -gt 64) { throw "Product '$key' capacity ($cap) must be in 1..64." }
        if ($schema3 -and $kind -eq 'item' -and $box -eq $unit) { $null = $repairTargets.Add($key) }
        # Mirror WorldContentCatalog.Parse: an elected starter is one durable item.
        # A missing/false flag contributes no row and cannot replace a shop offer.
        $starter = $p.PSObject.Properties['starterBelt']
        if ($null -ne $starter -and $starter.Name -ceq 'starterBelt') {
            if (!$schema3 -or $starter.Value -isnot [bool]) {
                throw "Product '$key': starterBelt requires a JSON boolean in schema 3."
            }
            if ($starter.Value) {
                if ($kind -ne 'item' -or $box -ne $unit -or $cap -ne 1) {
                    throw "Product '$key': starterBelt requires one durable single-item prefab."
                }
                $configRows += "starter-belt:$key"
            }
        }
        $productRows += ('{0}:{1}:{2}:{3}' -f $key, $box, $unit, $cap)
    }

    if ($schema3 -and $mod.offers.Count -eq 0 -and $configRows.Count -eq 0) {
        throw "Mod '$guid' has no offers or starter belt items."
    }
    $offerKeys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($o in $mod.offers) {
        if ($schema3 -and !(Test-CatalogObject $o)) { throw 'Schema 3 offer entry must be a JSON object.' }
        if ($schema3 -and $o.key -isnot [string]) { throw 'Expected a JSON string for offer.key.' }
        if ($schema3 -and $o.product -isnot [string]) { throw 'Expected a JSON string for offer.product.' }
        $okey = [string]$o.key
        $pkey = [string]$o.product
        if ($schema3) {
            $port = Read-Schema3Integer $o.port 'offer.port' 0 32767
            $cur = Read-Schema3Integer $o.currency 'offer.currency' 0 3
            $price = Read-Schema3Integer $o.price 'offer.price' 1 10000000
            $restock = Read-Schema3Integer $o.restockMs 'offer.restockMs' 1000 120000
        } else {
            $port = [int]$o.port
            $cur = [int]$o.currency
            $price = [int]$o.price
            $restock = [int]$o.restockMs
        }
        if ($okey -notmatch '^[a-z0-9_-]{1,48}$' -or ($schema3 -and $okey -cnotmatch '\A[a-z0-9_-]{1,48}\z')) { throw "Invalid offer key '$okey' in '$guid'." }
        if (!$offerKeys.Add($okey)) { throw "Duplicate offer key '$okey' in '$guid'." }
        if (!$productKeys.Contains($pkey)) { throw "Offer '$okey' references unknown product '$pkey'." }
        if ($cur -lt 0 -or $cur -gt 3) { throw "Offer '$okey' currency ($cur) must be 0..3." }
        if ($price -lt 1 -or $price -gt 10000000) { throw "Offer '$okey' price ($price) out of range." }
        if ($restock -lt 1000) { throw "Offer '$okey' restockMs ($restock) must be >= 1000." }
        $configRows += ('{0}:{1}:{2}:{3}:{4}:{5}' -f $okey, $pkey, $port, $cur, $price, $restock)
    }

    $recipe = $mod.PSObject.Properties['worldOperation']
    if ($schema3 -and $null -ne $recipe) {
        $configRows += Get-RepairConfigRow $recipe.Value $repairTargets $guid
    }

    $prefabFp = Get-RowFingerprint $productRows
    $configFp = Get-RowFingerprint $configRows
    $prefabHex = $prefabFp.ToString('x8')
    $configHex = $configFp.ToString('x8')

    if ($UpdateInPlace) {
        $mod.prefabFingerprint = $prefabHex
        $mod.configFingerprint = $configHex
    }

    $entry = [ordered]@{
        guid = $guid
        prefabFingerprint = $prefabHex
        configFingerprint = $configHex
    }
    if ($schema3) {
        $entry['prefabMatch'] = $mod.prefabFingerprint -is [string] -and $mod.prefabFingerprint -ieq $prefabHex
        $entry['configMatch'] = $mod.configFingerprint -is [string] -and $mod.configFingerprint -ieq $configHex
    } else {
        $entry['prefabMatch'] = ($mod.prefabFingerprint -ieq $prefabHex)
        $entry['configMatch'] = ($mod.configFingerprint -ieq $configHex)
    }
    $summary += $entry

    if ($EmitCSharp) {
        Write-Output "// $guid"
        Write-Output "const uint ConfigFingerprint = 0x${configHex}u;"
        Write-Output "const uint PrefabFingerprint = 0x${prefabHex}u;"
    }
}

if ($UpdateInPlace) {
    $utf8 = [Text.UTF8Encoding]::new($false)
    $updated = ($doc | ConvertTo-Json -Depth 10) -replace "`r`n", "`n"
    [IO.File]::WriteAllText($fullPath, $updated + "`n", $utf8)
}

if (!$EmitCSharp) {
    $summary | ConvertTo-Json -Depth 5
}

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tool = Join-Path $PSScriptRoot '../New-WorldContentManifest.ps1'
$legacy = Join-Path $PSScriptRoot '../../ModApiSamples/LanternCrate/world-content.v1.json'
$utf8 = [Text.UTF8Encoding]::new($false)
$casePath = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'sailwind-world-content-' + [Guid]::NewGuid().ToString('N') + '.json')
$caseHandle = [IO.File]::Open($casePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
$caseHandle.Dispose()

function Check([bool]$Condition, [string]$Label) {
    if (!$Condition) { throw $Label }
    Write-Output "PASS: $Label"
}

function Read-Summary([string]$Path) {
    & $tool -ManifestPath $Path | ConvertFrom-Json
}

function Save-Example([object]$Example) {
    $text = (ConvertTo-Json -InputObject $Example -Depth 10) + [char]10
    [IO.File]::WriteAllText($casePath, $text, $utf8)
}

function Reject([object]$Example, [string]$Message, [string]$Label) {
    Save-Example $Example
    $before = [Convert]::ToBase64String([IO.File]::ReadAllBytes($casePath))
    $refusal = $null
    try { & $tool -ManifestPath $casePath -UpdateInPlace | Out-Null }
    catch { $refusal = $_.Exception.Message }
    Check ($null -ne $refusal -and $refusal.Contains($Message) -and
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($casePath)) -ceq $before) $Label
}

try {
    $oldText = [IO.File]::ReadAllText($legacy)
    $legacyPins = Read-Summary $legacy
    Check ($legacyPins.prefabFingerprint -ceq 'a699734b' -and $legacyPins.configFingerprint -ceq 'ebd35d16' -and
        $legacyPins.prefabMatch -and $legacyPins.configMatch -and [IO.File]::ReadAllText($legacy) -ceq $oldText) 'schema 1 pins and default read-only behavior stay unchanged'

    # Same product, offer and default parameters as the dedicated portable-repair server fixture.
    $mod = [pscustomobject][ordered]@{
        guid = 'examples.sailwind.repair'
        version = '1.0.0'
        schema = 1
        configFingerprint = 'b26b15db'
        prefabFingerprint = '91585dff'
        products = @([pscustomobject]@{ kind = 'item'; key = 'hand-tool'; boxPrefab = 24570 })
        offers = @([pscustomobject]@{
            key = 'tool-gold-rock'; product = 'hand-tool'; port = 0; currency = 0
            price = 80; restockMs = 120000; x = -43645.439; y = 2.797; z = -44054.786
        })
    }
    $example = [pscustomobject][ordered]@{ schema = 2; mods = @($mod) }
    Save-Example $example
    $without = Read-Summary $casePath
    Check ($without.prefabFingerprint -ceq '91585dff' -and $without.configFingerprint -ceq 'b26b15db' -and
        $without.prefabMatch -and $without.configMatch) 'schema 2 item layout and offer pins are unchanged'

    $example.schema = 3
    Save-Example $example
    $noOptIn = Read-Summary $casePath
    Check ($noOptIn.prefabMatch -and $noOptIn.configMatch) 'schema 3 without an explicit recipe does not elect terms'

    $recipe = [pscustomobject]@{ kind = 'repair-held-item-v1'; product = 'hand-tool'; currency = 0; price = 17 }
    $mod | Add-Member -NotePropertyName worldOperation -NotePropertyValue $recipe
    Save-Example $example
    $prior = [IO.File]::ReadAllText($casePath)
    $proposed = Read-Summary $casePath
    Check ($proposed.configFingerprint -ceq '30e2ef92' -and !$proposed.configMatch -and $proposed.prefabMatch -and
        [IO.File]::ReadAllText($casePath) -ceq $prior) 'opt-in pins the exact terms, changes only the config pin and does not write by default'

    $emitted = (& $tool -ManifestPath $casePath -UpdateInPlace -EmitCSharp) -join [char]10
    $checked = Read-Summary $casePath
    $rewritten = [IO.File]::ReadAllText($casePath) | ConvertFrom-Json
    Check ($checked.configMatch -and $checked.prefabMatch -and $rewritten.mods[0].worldOperation.price -eq 17 -and
        $emitted.Contains('const uint ConfigFingerprint = 0x30e2ef92u;') -and
        $emitted.Contains('const uint PrefabFingerprint = 0x91585dffu;')) 'rewrite and emitted registration constants agree'
    $recipe.price = 18
    Save-Example $example
    Check ((Read-Summary $casePath).configFingerprint -ceq 'e86f8a3a') 'a new recipe price changes the same canonical pin'
    $recipe.price = 17
    $recipe.currency = 1
    Save-Example $example
    Check ((Read-Summary $casePath).configFingerprint -ceq '1acad7f0') 'changing the recipe currency also changes the pin'
    $recipe.currency = 0

    $recipe.kind = 'repair-held-item-v2'
    Reject $example 'repair-held-item-v1' 'an unknown recipe kind is refused before a rewrite'
    $recipe.kind = 'repair-held-item-v1'
    $recipe | Add-Member -NotePropertyName extra -NotePropertyValue 1
    Reject $example 'repair-held-item-v1' 'a recipe cannot add a fifth field'
    $recipe.PSObject.Properties.Remove('extra')
    $mod.worldOperation = @($recipe)
    Reject $example 'repair-held-item-v1' 'a one-element array is not a recipe object'
    $mod.worldOperation = $null
    Reject $example 'repair-held-item-v1' 'null cannot act as an explicit recipe'
    $mod.worldOperation = $recipe

    $recipe.product = 'Hand-Tool'
    Reject $example 'single-item product' 'recipe product identity is case-sensitive'
    $recipe.product = 'missing-tool'
    Reject $example 'single-item product' 'recipe cannot reference another package or an undeclared product'
    $recipe.product = 'hand-tool'
    $mod.products[0].kind = 'cargo'
    $mod.products[0] | Add-Member -NotePropertyName capacity -NotePropertyValue 1
    Reject $example 'single-item product' 'recipe cannot treat cargo as a repair tool'
    $mod.products[0].kind = 'item'
    $mod.products[0] | Add-Member -NotePropertyName unitPrefab -NotePropertyValue 24571
    Reject $example 'single-item product' 'the repair target cannot have different box and unit slots'
    $mod.products[0].PSObject.Properties.Remove('unitPrefab')

    $recipe.price = '17'
    Reject $example 'price' 'a quoted price is not a JSON number'
    $recipe.price = 17.25
    Reject $example 'price' 'a fractional price is never rounded into a pin'
    $recipe.price = 0
    Reject $example 'price' 'the scope has no zero-price repair'
    $recipe.price = 10000001
    Reject $example 'price' 'price above the server limit is refused'
    $recipe.price = 17
    $recipe.currency = 4
    Reject $example 'currency' 'unknown wallet currency is refused'
    $recipe.currency = $false
    Reject $example 'currency' 'a boolean is not a wallet region'
    $recipe.currency = 0

    $product = $mod.products[0]
    $offer = $mod.offers[0]
    $product.kind = @('item')
    Reject $example 'product.kind' 'a one-element kind array cannot become an elected repair product'
    $product.kind = $null
    Reject $example 'product.kind' 'an explicit null product kind is not a string'
    $product.kind = '  '
    Reject $example 'product.kind' 'an empty product kind is not a valid selection'
    $product.kind = 'item'

    $mod.products = ,@($product)
    Reject $example 'product entry' 'a nested product array cannot supply member values as a product object'
    $mod.products = @($product)
    $mod.offers = ,@($offer)
    Reject $example 'offer entry' 'a nested offer array cannot supply member values as an offer object'
    $mod.offers = @($offer)
    $example.mods = ,@($mod)
    Reject $example 'mod entry' 'a nested mod array is not a catalog package'
    $example.mods = @($mod)
    Reject (,$example) 'root object' 'a one-element root array cannot masquerade as a schema 3 object'

    $otherProduct = [pscustomobject]@{ key = 'basic'; boxPrefab = 24571; unitPrefab = 24572; capacity = 8 }
    $mod.products = @($product, $otherProduct)
    Save-Example $example
    Check ((Read-Summary $casePath).configFingerprint -ceq '30e2ef92') 'an omitted kind keeps existing consumable behavior'
    $recipe.product = 'basic'
    Reject $example 'single-item product' 'an implicit consumable cannot be a repair target'
    $recipe.product = 'hand-tool'
    $mod.products = @($product)

    $mod.prefabFingerprint = @('91585dff')
    $mod.configFingerprint = @('30e2ef92')
    Save-Example $example
    $malformedPins = Read-Summary $casePath
    Check ($malformedPins.prefabMatch -is [bool] -and !$malformedPins.prefabMatch -and
        $malformedPins.configMatch -is [bool] -and !$malformedPins.configMatch) 'read-only reporting never accepts an array as a matching pin'
    $mod.prefabFingerprint = '91585dff'
    $mod.configFingerprint = '30e2ef92'
    $product.key = 123
    $offer.product = '123'
    $recipe.product = '123'
    Reject $example 'product.key' 'a numeric product key cannot become a repair target by string coercion'
    $product.key = '123'
    $offer.product = 123
    Reject $example 'offer.product' 'a numeric offer product cannot bind to a matching string product'
    $offer.product = '123'
    $offer.key = 456
    Reject $example 'offer.key' 'a numeric offer key cannot be emitted as valid JSON'
    $offer.key = 'tool-gold-rock'
    $product.key = $offer.product = $recipe.product = 'hand-tool'

    $mod.guid = 123
    Reject $example 'mod.guid' 'a numeric GUID cannot be emitted as a mod identity'
    $mod.guid = 'examples.sailwind.repair'
    $mod.version = 100
    Reject $example 'mod.version' 'version must be a JSON string'
    $mod.version = '1.0.0'

    $other = $mod | ConvertTo-Json -Depth 10 | ConvertFrom-Json
    $other.guid = 'examples.sailwind.repair.other'
    $example.mods = @($mod, $other)
    Reject $example 'Duplicate prefab slot' 'the same schema 3 prefab cannot be owned by two packages'
    $other.products[0].boxPrefab = 24571
    $other.guid = $mod.guid
    Reject $example 'Duplicate mod GUID' 'a schema 3 manifest cannot claim the same mod twice'
    $example.mods = @($mod)

    $example.schema = 2
    Save-Example $example
    Check ((Read-Summary $casePath).configFingerprint -ceq 'b26b15db') 'legacy schema does not interpret the new field'
    $example.schema = '3'
    Reject $example 'schema' 'schema 3 must be explicitly numeric'

    # Golden rows shared with the host's schema-3 parser, not computed by the tool under test.
    $scroll = [pscustomobject]@{ kind = 'item'; key = 'herald-scroll'; boxPrefab = 24640; starterBelt = $true }
    $herald = [pscustomobject]@{
        guid = 'com.pander33.sailwind.heraldchat.content'; version = '1.0.0'; schema = 2
        configFingerprint = '418e40f0'; prefabFingerprint = '418c2b69'; products = @($scroll); offers = @()
    }
    $starterDoc = [pscustomobject]@{ schema = 3; mods = @($herald) }
    Save-Example $starterDoc
    $pins = Read-Summary $casePath
    Check ($pins.configMatch -and $pins.prefabMatch -and [Convert]::ToUInt32($pins.configFingerprint,16) -eq 1099841776) 'starter-only Herald with no shops matches the actual registered policy and layout'
    $herald.configFingerprint = '00000000'
    Save-Example $starterDoc
    $constants = (& $tool -ManifestPath $casePath -UpdateInPlace -EmitCSharp) -join [char]10
    $updated = [IO.File]::ReadAllText($casePath) | ConvertFrom-Json
    Check ($constants.Contains('ConfigFingerprint = 0x418e40f0u;') -and (Read-Summary $casePath).configMatch -and
        $updated.mods[0].offers.Count -eq 0 -and $updated.mods[0].products[0].starterBelt -eq $true) 'starter-only update rewrites the right pin without inventing an offer'
    $herald.configFingerprint = '418e40f0'

    $extra = [pscustomobject]@{ kind = 'item'; key = 'another-tool'; boxPrefab = 24641; starterBelt = $false }
    $herald.products = @($scroll,$extra)
    Save-Example $starterDoc
    Check ((Read-Summary $casePath).configMatch) 'explicit false does not grant another product or add a fingerprint row'
    $extra.starterBelt = $true
    Save-Example $starterDoc
    $two = Read-Summary $casePath
    $herald.products = @($extra,$scroll)
    Save-Example $starterDoc
    $swapped = Read-Summary $casePath
    Check ($two.configFingerprint -ceq 'd40e4b5d' -and $swapped.configFingerprint -ceq $two.configFingerprint -and
        $swapped.prefabFingerprint -ceq $two.prefabFingerprint) 'all starters are pinned in ordinal order, independent of input order'
    $herald.products = @($scroll)
    foreach ($bad in @('true',1,$null)) {
        $scroll.starterBelt = $bad
        Reject $starterDoc 'starterBelt' 'starterBelt rejects non-boolean JSON without rewriting the file'
    }
    $scroll.starterBelt = $false
    Reject $starterDoc 'no offers' 'empty offers plus an explicitly disabled starter remain invalid'
    $scroll.PSObject.Properties.Remove('starterBelt')
    Reject $starterDoc 'no offers' 'empty offers with no starter remain invalid'
    $scroll | Add-Member -NotePropertyName starterBelt -NotePropertyValue $true
    $scroll | Add-Member -NotePropertyName capacity -NotePropertyValue 2
    Reject $starterDoc 'starterBelt' 'a starter must have unit capacity'
    $scroll.capacity = 1
    $scroll | Add-Member -NotePropertyName unitPrefab -NotePropertyValue 24641
    Reject $starterDoc 'starterBelt' 'a starter must have the same box and unit prefab'
    $scroll.kind = 'consumable'
    Reject $starterDoc 'starterBelt' 'a consumable cannot be elected as a starter'
    $scroll.unitPrefab = 24640
    $scroll.kind = 'cargo'
    Reject $starterDoc 'starterBelt' 'cargo cannot be elected as a starter'

    $example.schema = 3
    $product | Add-Member -NotePropertyName starterBelt -NotePropertyValue $true
    Save-Example $example
    Check ((Read-Summary $casePath).configFingerprint -ceq 'd52e23c9') 'offer, repair recipe and starter all contribute to the same policy'
    $product.starterBelt = $false
    Save-Example $example
    Check ((Read-Summary $casePath).configFingerprint -ceq '30e2ef92') 'false preserves all existing offer and repair terms'
    $example.schema = 2
    Reject $example 'starterBelt' 'starterBelt requires schema 3 even when set to false in a legacy catalog'
} finally {
    [IO.File]::Delete($casePath)
}

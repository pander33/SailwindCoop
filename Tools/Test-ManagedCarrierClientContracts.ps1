# Read-only metadata check. Does not load the game or either managed mod.
[CmdletBinding()]
param([string]$GameDir = 'D:/SteamLibrary/steamapps/common/Sailwind', [string]$EconomyOverhaulDll)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $GameDir).FullName
$vanilla = Join-Path $root 'Sailwind_Data/Managed/Assembly-CSharp.dll'
$eo = if ($EconomyOverhaulDll) { (Resolve-Path -LiteralPath $EconomyOverhaulDll).ProviderPath }
    else { Join-Path $root 'BepInEx/plugins/EconomyOverhaul/EconomyOverhaul.dll' }
Add-Type -LiteralPath (Join-Path $root 'BepInEx/core/Mono.Cecil.dll')

function Need($condition, [string]$detail) {
    if (!$condition) { throw "Unverified managed cart path: $detail" }
}
function Method($assembly, [string]$type, [string]$name) {
    $t = $assembly.GetTypes() | Where-Object FullName -eq $type
    $m = @($t.Methods | Where-Object Name -eq $name)
    Need ($m.Count -eq 1 -and $m[0].HasBody) "$type.$name"
    return $m[0]
}
function Calls($method, [string]$pattern) {
    return @($method.Body.Instructions | Where-Object {
        $_.Operand -is [Mono.Cecil.MemberReference] -and $_.Operand.FullName -match $pattern
    }).Count -gt 0
}

& "$PSScriptRoot/Assert-EoAdapterInputs.ps1" -GameDll $vanilla -EconomyDll $eo

$v = [Mono.Cecil.ModuleDefinition]::ReadModule($vanilla)
$e = [Mono.Cecil.ModuleDefinition]::ReadModule($eo)
try {
    $insert = Method $v 'CargoCarrier' 'InsertItem'
    $remove = Method $v 'CargoCarrier' 'WithdrawItem'
    $place = Method $v 'CargoCarrier' 'LoadSavedItem'
    Need ((Calls (Method $v 'GoPointer' 'LateUpdate') 'CargoCarrier::InsertItem\(ShipItem\)') -and
          (Calls (Method $v 'CargoStorageUI' 'ActivateButton') 'CargoCarrier::WithdrawItem\(GoPointer,System.Int32\)')) 'normal loose-item input and the selected cart button use the guarded entry points'
    Need ((Calls $insert 'PlayerGold::currency$') -and (Calls $remove 'PlayerGold::currency$') -and
          (Calls $remove 'GoPointer::PickUpItem') -and !(Calls $place 'PlayerGold::|GetTransportPrice|GetWithdrawPrice')) 'guarded methods debit natively; checkpoint projection does not'

    $execute = Method $e 'EconomyOverhaul.BulkTrade' 'Execute'
    $quote = Method $e 'EconomyOverhaul.BulkTrade' 'Quote'
    $units = $e.GetType('EconomyOverhaul.TradeBatch').Fields | Where-Object Name -eq 'Units'
    $cart = $e.GetType('EconomyOverhaul.TradeBatch').Fields | Where-Object Name -eq 'Carrier'
    $cargo = $e.GetType('EconomyOverhaul.TradeUnit').Fields | Where-Object Name -eq 'Cargo'
    Need ($quote.ReturnType.FullName -eq 'EconomyOverhaul.TradeBatch' -and
         $execute.ReturnType.FullName -eq 'System.Void' -and $quote.IsStatic -and $execute.IsStatic -and
         (($quote.Parameters.ParameterType.FullName -join ',') -eq 'EconomyUI,EconomyOverhaul.TradeAction,System.Int32') -and
         (($execute.Parameters.ParameterType.FullName -join ',') -eq 'EconomyUI,EconomyOverhaul.TradeAction,System.Int32') -and
         $cart.FieldType.FullName -eq 'CargoCarrier' -and $cargo.FieldType.FullName -eq 'Good' -and
         $units.FieldType.FullName -match '<EconomyOverhaul.TradeUnit>$') 'exact shapes for the cart buy and cart sale selectors'
    Need ((Calls $execute 'CartDelivery::Stage\(') -and (Calls $execute 'CartDelivery::Detach\(') -and
          (Calls $execute 'PlayerGold::currency$') -and
          !(Calls $execute 'CargoCarrier::InsertItem\(|CargoCarrier::WithdrawItem\(')) 'EO cart trades bypass the vanilla debit guards'
    Need ((Calls $quote 'TradeBatch::Carrier$') -and (Calls $quote 'TradeUnit::Cargo$') -and
          !(Calls $quote 'CartDelivery::Stage\(|CartDelivery::Detach\(') -and
          !@($quote.Body.Instructions | Where-Object { $_.OpCode.Name -match '^stelem' }).Count) 'the exact quote identifies cart paths without a native placement or wallet-array write'
    Write-Output 'Verified installed native cart input, debit-free projection and exact EO bulk cart bypass/quote shape.'
}
finally { $v.Dispose(); $e.Dispose() }

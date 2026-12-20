#requires -Version 7.2
# Read local game metadata only. Domain checks do not decide whether a player can join.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameAssembly,
    [Parameter(Mandatory)][string]$CecilPath,
    [ValidateSet('Shelf','Shipyard','All')][string]$Only = 'All'
)
$ErrorActionPreference = 'Stop'
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
[void][Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $CecilPath).Path)
$assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Resolve-Path -LiteralPath $GameAssembly).Path)
function Digest([string]$text) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))).ToLowerInvariant()
}
function Emit-Method($m) {
    if (!$m.HasBody) { throw "Missing body: $($m.FullName)" }
    "$($m.FullName)|$($m.Attributes)|$($m.Body.InitLocals)"
    foreach ($v in $m.Body.Variables) { "v|$($v.Index)|$($v.VariableType.FullName)" }
    foreach ($i in $m.Body.Instructions) {
        $o = $i.Operand
        $arg = if ($null -eq $o) { '' }
            elseif ($o -is [Mono.Cecil.Cil.Instruction]) { $m.Body.Instructions.IndexOf($o) }
            elseif ($o -is [Mono.Cecil.Cil.Instruction[]]) { ($o | ForEach-Object { $m.Body.Instructions.IndexOf($_) }) -join ',' }
            elseif ($o -is [string]) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($o)) }
            elseif ($o -is [single]) { [BitConverter]::SingleToInt32Bits($o) }
            elseif ($o -is [double]) { [BitConverter]::DoubleToInt64Bits($o) }
            else { [string]$o }
        "$($i.OpCode.Name)|$arg"
    }
    foreach ($e in $m.Body.ExceptionHandlers) {
        $bounds = foreach ($t in @($e.TryStart,$e.TryEnd,$e.HandlerStart,$e.HandlerEnd,$e.FilterStart)) {
            if ($null -eq $t) { -1 } else { $m.Body.Instructions.IndexOf($t) }
        }
        "$($e.HandlerType)|$($e.CatchType.FullName)|$($bounds -join '|')"
    }
}
# Unity serializes eligible instance fields in base-to-derived declaration order.
# Pin that layout as well as behavior: matching IL names do not prove that the
# offsets read from a MonoBehaviour's on-disk payload still denote those fields.
function Emit-Layout([string]$name) {
    $type = $assembly.MainModule.GetType($name)
    if (!$type) { throw "Missing native serialized type: $name" }
    $chain = [Collections.Generic.Stack[object]]::new()
    while ($null -ne $type) {
        $chain.Push($type)
        if ($null -eq $type.BaseType) { break }
        $type = $assembly.MainModule.GetType($type.BaseType.FullName)
    }
    foreach ($t in $chain) {
        "type|$($t.FullName)"
        foreach ($f in $t.Fields) {
            if (!$f.IsStatic -and !$f.IsNotSerialized -and
                ($f.IsPublic -or 'UnityEngine.SerializeField' -in $f.CustomAttributes.AttributeType.FullName)) {
                "field|$($f.FullName)"
            }
        }
    }
}
function Domain($groups, [string[]]$layouts) {
    $parts = [Collections.Generic.List[string]]::new()
    foreach ($n in $layouts) { $parts.Add((@(Emit-Layout $n) -join "`n")) }
    foreach ($name in $groups.Keys) {
        $type = $assembly.MainModule.GetType($name)
        if (!$type) { throw "Missing type: $name" }
        foreach ($method in $groups[$name]) {
            $matches = @($type.Methods | Where-Object Name -ceq $method | Sort-Object FullName -CaseSensitive)
            if (!$matches.Count) { throw "Missing native contract: $name.$method" }
            foreach ($m in $matches) { $parts.Add((@(Emit-Method $m) -join "`n")) }
        }
    }
    Digest (($parts -join "`n") + "`n")
}
$shelf = [ordered]@{
    ShopArea=@('Awake','Update','OnTriggerEnter','OnTriggerExit','GetShopkeeper')
    ShopItemSpawner=@('Start','Update','LateUpdate','SpawnItem')
    Shopkeeper=@('Start','WalkTo','RegisterShop','OnTriggerEnter','OnTriggerExit','HasShop','GetLocalPrice','GetPrice','TryToSellItem','SellItem')
    Region=@('OnTriggerEnter')
    ShipItem=@('AddToShop','Sell','IsBulk')
    PlayerReputation=@('GetLevel','GetRequiredRep','GetRepLevel','GetRep')
    CurrencyMarket=@('GetBuyPriceInCurrency','GetExchangeRate')
}
$yard = [ordered]@{
    Shipyard=@('GetShipyardFee','GetCurrencyRate','UpdateOrder','GetCurrentOrderTotal','ChangeCustomColor','RepairHull','ConfirmOrder')
    BoatCustomColors=@('ApplyColor','ApplyPartColor')
}
try {
    if ($Only -ne 'Shipyard') {
        $pin = Domain $shelf @('ShopArea','ShopItemSpawner','Shopkeeper','Region','ShipItemCompass','SaveablePrefab')
        "compass-shelf: $pin"
        if ($pin -cne '75a2d715d6cb123de47b810be4dac9c6254674d20cf8698731bdca0cc83e2053') { throw 'Native shelf method contract changed.' }
    }
    if ($Only -ne 'Shelf') {
        $pin = Domain $yard @('BoatDamage','BoatCustomColors','PurchasableBoat','SaveableObject')
        "shipyard-paint-repair: $pin"
        if ($pin -cne '9e432a88782170825e78828b273344ff96b8b51471f186de5354428916186091') { throw 'Native shipyard method contract changed.' }
    }
    'Structural method/layout checks only; these do not verify scene/prefab data or enable a purchase.'
} finally { $assembly.Dispose() }

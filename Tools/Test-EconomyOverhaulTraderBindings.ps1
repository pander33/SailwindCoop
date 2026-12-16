param([Parameter(Mandatory)][string]$GameDir, [string]$EconomyOverhaulDll)
$ErrorActionPreference = 'Stop'
# Inspect the installed DLL as metadata; never run it or touch either game profile.
$base = (Resolve-Path -LiteralPath $GameDir).ProviderPath
Add-Type -Path (Join-Path $base 'BepInEx/core/Mono.Cecil.dll')
$path = if ($EconomyOverhaulDll) { (Resolve-Path -LiteralPath $EconomyOverhaulDll).ProviderPath }
    else { Join-Path $base 'BepInEx/plugins/EconomyOverhaul/EconomyOverhaul.dll' }
$asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($path)
try {
    if ($asm.Name.Version -ne [version]'1.2.4.0') { throw 'Expected EO assembly version 1.2.4.0.' }
    $types = $asm.MainModule.Types
    function TypeOf($name) {
        $row = $types | Where-Object FullName -CEQ "EconomyOverhaul.$name"
        if ($null -eq $row) { throw "Missing EO type: $name" }
        $row
    }
    function CheckField($type, $name, $value) {
        $field = $type.Fields | Where-Object Name -CEQ $name
        if ($field.FieldType.Name -cne $value) { throw "Missing EO field marker: $($type.Name)::$name $value" }
    }
    function CheckMethod($type, $name, $value, [string[]]$argsExpected) {
        $method = $type.Methods | Where-Object {
            $_.IsStatic -and $_.Name -ceq $name -and $_.ReturnType.Name -ceq $value -and
                ($_.Parameters.ParameterType.Name -join ',') -ceq ($argsExpected -join ',')
        }
        if ($null -eq $method) { throw "Missing EO method marker: $($type.Name)::$name $value" }
    }
    $traders = TypeOf 'VisibleTraders'
    $visual = $traders.NestedTypes | Where-Object Name -CEQ 'Visual'
    $copy = TypeOf 'TraderCopy'
    $pool = TypeOf 'TraderPool'
    if ((Get-FileHash -LiteralPath $path).Hash -ne '77e199fbdc1f6c2c292d213bc62cf548fa330e27cbf841363d5a2649afcbb31f') {
        throw 'Logical fleet adapter requires the exact unmodified EO release.'
    }
    CheckMethod (TypeOf 'Fleet') 'Tick' 'Void' @('Double')
    CheckMethod $traders 'Clocked' 'Boolean' @('BoatState','Double')
    CheckMethod (TypeOf 'FleetDefinitions') 'KnownGroup' 'Boolean' @('String')
    CheckMethod (TypeOf 'Startup') 'get_BlocksGameplay' 'Boolean' @()
    CheckField (TypeOf 'World') 'State' 'SaveState'
    CheckField (TypeOf 'SaveState') 'trafficTime' 'Double'
    CheckField (TypeOf 'SaveState') 'fleet' 'List`1'
    CheckField (TypeOf 'SaveState') 'bookSnapshots' 'List`1'
    CheckField (TypeOf 'SaveState') 'bookNextId' 'Int32'
    CheckField (TypeOf 'SaveState') 'playerBook' 'List`1'
    CheckField (TypeOf 'TradeBook') 'indexed' 'SaveState'
    CheckField (TypeOf 'TradeBook') 'reclassed' 'SaveState'
    foreach ($field in @('reports','incoming','book','bookIncoming','released')) {
        CheckField (TypeOf 'MarketState') $field 'List`1'
    }
    CheckField (TypeOf 'MarketState') 'lastDeparture' 'DepartureState'
    CheckField (TypeOf 'BookEntry') 'snapshot' 'Int32'
    foreach ($row in @('BoatState','ReportState','BookSnapshot','BookEntry','DepartureState')) {
        $native = TypeOf $row
        if (!($native.Methods | Where-Object { $_.IsPublic -and $_.IsConstructor -and !$_.IsStatic -and $_.Parameters.Count -eq 0 })) {
            throw "Missing native constructor: $row"
        }
    }
    $clock = $traders.Methods | Where-Object Name -CEQ 'Clocked'
    $writes = @($clock.Body.Instructions | Where-Object {
        $_.OpCode.Name -ceq 'stfld' -and $_.Operand.DeclaringType.Name -ceq 'BoatState'
    } | ForEach-Object { $_.Operand.Name } | Sort-Object -Unique)
    if ($writes.Count -ne 1 -or $writes[0] -cne 'remaining') { throw 'Clocked logical write-set changed' }
    CheckMethod $traders 'Update' 'Void' @()
    CheckMethod $traders 'Begin' 'Void' @('BoatState')
    CheckMethod $traders 'Release' 'Void' @('Visual')
    CheckMethod $traders 'PlayerReal' 'Vector2' @()
    CheckMethod $traders 'Shifted' 'Vector3' @('Vector3')
    CheckMethod $pool 'Take' 'TraderCopy' @('String')
    $take = $pool.Methods | Where-Object Name -CEQ 'Take'
    $candidate = $take.Body.Instructions |
        Where-Object { $_.OpCode.Name -ceq 'ldftn' -and $_.Operand.Parameters.Count -eq 1 } |
        Select-Object -First 1
    $predicate = $candidate.Operand.Resolve()
    $uses = $predicate.Body.Instructions | Where-Object { $_.OpCode.Name -ceq 'ldfld' } |
        ForEach-Object { $_.Operand.Name }
    foreach ($field in @('Go', 'Shown', 'Boat')) {
        if ($field -cnotin $uses) { throw "EO Take eligibility contract changed: $field" }
    }
    CheckMethod $pool 'Give' 'Void' @('TraderCopy')
    CheckMethod $pool 'get_LooksReady' 'Boolean' @()
    CheckMethod $pool 'SetLit' 'Void' @('TraderCopy', 'Boolean')
    CheckMethod $pool 'SetCargo' 'Void' @('TraderCopy', 'Int32')
    CheckMethod $pool 'ShowSteps' 'Int32' @('TraderCopy')
    CheckMethod $pool 'MayStep' 'Boolean' @('TraderCopy', 'Int32')
    CheckMethod $pool 'ShowStep' 'Void' @('TraderCopy', 'Int32')
    CheckMethod (TypeOf 'TraderHulls') 'Template' 'HullTemplate' @('String')
    CheckMethod (TypeOf 'Settings') 'get_VisibleTradersEnabled' 'Boolean' @()
    CheckField $traders 'shown' 'Dictionary`2'
    CheckField $traders 'nextScan' 'Single'
    CheckField (TypeOf 'TraderHulls') 'pool' 'Dictionary`2'
    CheckField $visual 'Key' 'String'
    CheckField $visual 'Copy' 'TraderCopy'
    CheckField $visual 'Boat' 'BoatState'
    CheckField $visual 'Placed' 'Boolean'
    CheckField $visual 'TargetRot' 'Quaternion'
    CheckField $visual 'TargetReal' 'Vector3'
    CheckField $visual 'TX' 'Double'
    CheckField $visual 'TZ' 'Double'
    CheckField $copy 'Go' 'GameObject'
    CheckField $copy 'Body' 'Rigidbody'
    CheckField $copy 'Boat' 'BoatState'
    CheckField $copy 'Shown' 'Boolean'
    CheckField $copy 'Lit' 'Boolean'
    CheckField $copy 'CargoGood' 'Int32'
    CheckField $copy 'Colliders' 'Collider[]'
    CheckField (TypeOf 'World') 'Ready' 'Boolean'
    CheckField (TypeOf 'World') 'Loading' 'Boolean'
    CheckField (TypeOf 'BoatState') 'id' 'Int32'
    "PASS EO trader binding markers, SHA256 $((Get-FileHash -LiteralPath $path).Hash)"
}
finally { $asm.Dispose() }

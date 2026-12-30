#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$EconomyDll,
    [string]$ServerDll = (Join-Path $PSScriptRoot '../Server/bin/Release/net10.0/SailwindCoop.Server.dll'),
    [string]$GameDir = 'D:\SteamLibrary\steamapps\common\Sailwind'
)
# Execute just the four unchanged arithmetic methods from the pinned EO DLL, copied
# in memory with Cecil. No plugin/game initializer, game instance, save, or Unity type.
$ErrorActionPreference='Stop'
Add-Type -Path (Join-Path $GameDir 'BepInEx/core/Mono.Cecil.dll')
$flags=[Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
$coop=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ServerDll).Path)
$ct=$coop.GetType('SailwindCoop.WorldServer.RentalReturnBasis',$true)
$ctor=@($ct.GetConstructors($flags))[0]; $calc=$ct.GetMethod('TryFees',$flags)
$pt=$coop.GetType('SailwindCoop.WorldServer.RentalSailCondition',$true); $pc=@($pt.GetConstructors($flags))[0]
$rateType=$coop.GetType('SailwindCoop.WorldServer.RentalRateSource',$true)
$sailType=$coop.GetType('SailwindCoop.WorldServer.RentalSailSource',$true)
foreach($dll in $EconomyDll) {
    $path=(Resolve-Path -LiteralPath $dll).Path; $digest=(Get-FileHash -LiteralPath $path).Hash
    if($digest -notin '77E199FBDC1F6C2C292D213BC62CF548FA330E27CBF841363D5A2649AFCBB31F','428AAF5168C69E8097678ECF25442588D716D767A96A65BCFA7BC127F1A69EC2'){
        throw 'Unqualified Economy Overhaul build.'
    }
    $m=[Mono.Cecil.ModuleDefinition]::ReadModule($path)
    $stream=[IO.MemoryStream]::new()
    try {
        $version=$m.Assembly.Name.Version
        $rules=$m.GetType('EconomyOverhaul.Rules')
        $keep='ShipyardBase','RepairFee','CleaningFee','SailRepairFee'
        foreach($type in @($m.Types)) {if($type -ne $rules -and $type.Name -ne '<Module>'){ [void]$m.Types.Remove($type) }}
        if($m.Types[0].Methods.Count -ne 0){throw 'Module initializer is not allowed in the arithmetic oracle.'}
        $m.Resources.Clear(); $m.CustomAttributes.Clear(); $m.Assembly.CustomAttributes.Clear()
        foreach($type in @($rules.NestedTypes)){if($type.Name -ne 'SailHoles'){[void]$rules.NestedTypes.Remove($type)}}
        $rules.Fields.Clear(); $rules.Properties.Clear(); $rules.Events.Clear(); $rules.CustomAttributes.Clear()
        foreach($method in @($rules.Methods)){if($method.Name -notin $keep){[void]$rules.Methods.Remove($method)}}
        if($rules.Methods.Count -ne 4 -or $rules.NestedTypes.Count -ne 1){throw 'Unexpected arithmetic surface.'}
        foreach($method in $rules.Methods){
            foreach($i in $method.Body.Instructions){
                if($i.OpCode.Name -in 'call','callvirt'){
                    $t=$i.Operand.DeclaringType.FullName
                    if($t -notlike 'System.*' -and !($t -ceq $rules.FullName -and $i.Operand.Name -ceq 'ShipyardBase')){
                        throw "Non-arithmetic dependency $t"
                    }
                }
                if($i.OpCode.Name -in 'calli','newobj','ldsfld','stsfld','stfld'){throw "Unexpected arithmetic opcode $($i.OpCode)."}
            }
        }
        $m.Assembly.Name.Name='RentalRuleOracle'+$version.ToString().Replace('.','')
        $m.Write($stream)
        $oracle=[Reflection.Assembly]::Load($stream.ToArray())
    } finally { $m.Dispose(); $stream.Dispose() }
    $rt=$oracle.GetType('EconomyOverhaul.Rules',$true); $st=$rt.GetNestedType('SailHoles',$flags)
    $nf=$rt.GetMethod('RepairFee',$flags); $nc=$rt.GetMethod('CleaningFee',$flags); $ns=$rt.GetMethod('SailRepairFee',$flags)
    $passed=0
    foreach($count in 0,2){
        $native=[Array]::CreateInstance($st,$count); $ours=[Array]::CreateInstance($pt,$count)
        for($i=0;$i -lt $count;$i++){
            $values=[single[]]@((12.125+$i*100), ($i+0.125), ($i*7.5), ($i*0.25))
            $o=[Activator]::CreateInstance($st); $j=0
            foreach($name in 'Price','Hole','Area','Full') {$st.GetField($name,$flags).SetValue($o,$values[$j]); $j++}
            $native.SetValue($o,$i); $ours.SetValue($pc.Invoke([object[]]$values),$i)
        }
        $repairShare=[single]$(if($count){0.65}else{0})
        foreach($price in 42,75,260,50,110,333,88,44){foreach($spot in 0.006,0.22,1,1.9,12.5){
            foreach($damage in 0,0.001,0.2,0.875){foreach($clean in 0.949999,0.95){
                $rate=[single]$spot; $h=[single]$damage; $water=[single]1000
                $expected=2*([int]$nf.Invoke($null,@($price,$rate,$h,$water))+
                    [int]$ns.Invoke($null,@($native,$rate,$repairShare)))
                if($clean -lt 0.95){$expected+=2*[int]$nc.Invoke($null,@($price,$rate))}
                $basis=$ctor.Invoke(@([uint32]1,[Enum]::ToObject($rateType,[byte]1),$rate,$h,$water,$true,[double]$clean,
                    [Enum]::ToObject($sailType,[byte]$(if($count){2}else{1})),$repairShare,$ours))
                $par=@($price,0)
                if(-not $calc.Invoke($basis,$par) -or $par[1] -ne $expected){throw "Mismatch: release $version, price $price, rate $rate, damage $h, clean $clean, sails $count; returned $($par[1]), expected $expected."}
                $passed++
            }}
        }}
    }
    "EO $version rental arithmetic vs actual rule IL: $passed passed, 0 failed."
}

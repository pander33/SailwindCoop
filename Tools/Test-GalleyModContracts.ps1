# Metadata-only fixture gate: ordinary pot hooks and every persistent record in the Vittles adapter.
# No Unity process, assembly initializers or game save files are used.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$VittlesDll,[Parameter(Mandatory)][string]$BetterStovesDll,
      [string]$GameDir='D:\SteamLibrary\steamapps\common\Sailwind')
$ErrorActionPreference='Stop'
Add-Type -Path (Join-Path $GameDir 'BepInEx\core\Mono.Cecil.dll')
$v=[Mono.Cecil.AssemblyDefinition]::ReadAssembly((Resolve-Path $VittlesDll).Path)
$b=[Mono.Cecil.AssemblyDefinition]::ReadAssembly((Resolve-Path $BetterStovesDll).Path)
$script:passed=0
function Check([bool]$ok,[string]$what) {
    if (!$ok){throw "Missing or changed native contract: $what"}
    $script:passed++
}
function Fields($asm,[string]$type,[string]$list) {
    $t=$asm.MainModule.GetType($type)
    Check ($null -ne $t) $type
    foreach($name in $list.Split(' ')){Check ($null -ne ($t.Fields|Where-Object Name -ceq $name|Select-Object -First 1)) "$type.$name"}
}
function Methods($asm,[string]$type,[string[]]$spec) {
    $t=$asm.MainModule.GetType($type)
    Check ($null -ne $t) $type
    foreach($entry in $spec){
        $parts=$entry.Split('|'); $name=$parts[0];$argsKey=$parts[1]
        $found=@($t.Methods|Where-Object {$_.Name -ceq $name -and (($_.Parameters|ForEach-Object {$_.ParameterType.FullName}) -join ',') -ceq $argsKey})
        Check ($found.Count -eq 1) "$type $entry"
    }
}
try {
    foreach($x in @(@($v,'com.dixiecapt.sailwind.vittles','1.0.80'),@($b,'com.dixiecapt.sailwind.betterstoves','1.0.20'))){
        $attrs=@($x[0].MainModule.Types|ForEach-Object {$_.CustomAttributes}|Where-Object {$_.AttributeType.Name -eq 'BepInPlugin'})
        Check ($null -ne ($attrs|Where-Object {$_.ConstructorArguments[0].Value -eq $x[1] -and $_.ConstructorArguments[2].Value -eq $x[2]})) ("BepInPlugin "+$x[1]+"/"+$x[2])
    }
    Fields $v Vittles.MindVittles 'Version _mix _drinks _heated _baked _fresh _pieFull _cure _thin'
    Fields $v Vittles.SkilletItem 'pan overcook kind0 kind1 kind2 _kindE'
    Fields $v Vittles.BowlItem 'foodPerUnit vitPerUnit protPerUnit saltPerUnit heat spoil look k0 k1 k2 cold pie'
    Fields $v Vittles.SoupMug 'foodPerUnit vitPerUnit protPerUnit heat spoil'
    Fields $v Vittles.Dry '_flour _onlyRice'
    Fields $v Vittles.Bake '_loads'
    Fields $v 'Vittles.Bake/Load' 'kinds salted progress'
    Fields $v Vittles.Jars '_c'
    Fields $v 'Vittles.Jars/Content' 'food vit prot salt spoil hours heat soup sealedJar method'
    Fields $v Vittles.Hens '_flocks'
    Fields $v 'Vittles.Hens/Flock' 'portions eggs lastDay fedUntil'
    Fields $v Vittles.SaltMeat '_casks _sealed _clocks _brine _drying'
    Fields $v 'Vittles.SaltMeat/CaskState' 'closed openDays'
    Fields $v 'Vittles.SaltMeat/Clock' 'state hours packedDay'
    Fields $b BetterStoves.SoupMug 'foodPerUnit vitPerUnit protPerUnit heat spoil'
    Methods $b BetterStoves.SoupSpoilFix @('Arm|HarmonyLib.Harmony','Before|ShipItemSoup,BetterStoves.SoupSpoilFix/State&','After|ShipItemSoup,BetterStoves.SoupSpoilFix/State')
    Methods $v Vittles.Drinks @('BeforePotDrink|ShipItemSoup,System.Boolean,System.Single[]&','AfterPotDrink|ShipItemSoup,System.Single[]')
    Methods $v Vittles.MindVittles @('Drinks|UnityEngine.Component','ScaleDrinks|UnityEngine.Component,System.Single','ClearDrinks|UnityEngine.Component')
    Methods $v Vittles.Dishes @('Extra|UnityEngine.Component,Vittles.Dishes/Method,System.Single')
    Methods $v Vittles.Pots @('LiquidIndexOf|System.String')
    Methods $v Vittles.ColdPot @('IsColdMix|ShipItemSoup')
    Methods $v Vittles.SaltMeat @('IsBrine|ShipItemSoup')
    Methods $v Vittles.Dry @('IsDoughPot|ShipItemSoup','RiceDoughPot|ShipItemSoup')
    Methods $v SailwindProvisions.Provisions @('PotState|ShipItemSoup','BeforePotDrink|ShipItemSoup,System.Boolean,UnityEngine.Vector3&','AfterPotDrink|ShipItemSoup,UnityEngine.Vector3')
    Write-Output "Galley mod contracts: $passed passed, 0 failed (Vittles 1.0.80, BetterStoves 1.0.20)."
} finally { $v.Dispose(); $b.Dispose() }

# Checks the unmodified release assemblies as metadata only. Does not load the game or run vendor code.
param(
    [Parameter(Mandatory)][string]$VendorDll,
    [Parameter(Mandatory)][string]$HelperDll,
    [Parameter(Mandatory)][string]$CecilDll,
    [string]$CoopDll = "$PSScriptRoot\..\bin\Full\SailwindCoop.dll"
)
$ErrorActionPreference = 'Stop'
[void][Reflection.Assembly]::LoadFrom((Resolve-Path $CecilDll))
function Open-Module($path) { [Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path $path).Path) }
function Method($module, $type, $name) {
    $t = $module.GetType($type)
    if (-not $t) { throw "Missing type $type" }
    $m = @($t.Methods | Where-Object Name -eq $name)
    if ($m.Count -ne 1) { throw "Expected one method: ${type}::$name" }
    $m[0]
}
function Calls($m, $type, $name) {
    @($m.Body.Instructions | Where-Object {
        $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.DeclaringType.FullName -eq $type -and $_.Operand.Name -eq $name
    }).Count -gt 0
}
$count = 0
function Check($ok, $label) {
    if (!$ok) { throw "FAIL $label" }
    $script:count++; Write-Output "PASS $label"
}
$v=Open-Module $VendorDll; $h=Open-Module $HelperDll; $c=Open-Module $CoopDll
try {
    $mod='PlayerHome.PlayerHomePlugin'; $helper='SailwindModdingHelper.ModSave'; $adapter='SailwindCoop.Sync.PlayerHomeCompat'
    $buy=Method $v $mod 'TryBuy'; $setup=Method $v $mod 'OnWorldReady'
    Check (Calls (Method $v 'PlayerHome.HomeBuyButton' 'OnActivate') $mod 'TryBuy') 'actual Buy Tavern button calls TryBuy'
    Check (@($buy.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.FieldReference] -and $_.Operand.FullName -like '*PlayerGold::currency' }).Count -gt 0 -and
        (Calls $buy $helper 'Save')) 'native purchase mutates player currency and saves locally'
    Check (Calls $setup $helper 'Load') 'native scene setup loads the mod sidecar'
    $typed = $h.GetType($helper).Methods | Where-Object { $_.Name -eq 'Load' -and $_.HasGenericParameters }
    Check (Calls $typed $helper 'Load') 'typed vendor load passes through the intercepted object overload'
    $presence=Method $v $mod 'UpdateHomePresence'
    Check ((Calls $presence $mod 'CaptureItemsFor') -and (Calls $presence $mod 'RestoreItemsFor')) 'storage has separate save and restore boundaries'
    $rest=Method $v $mod 'Rest'
    Check ((Calls (Method $v 'PlayerHome.HomeRestButton' 'OnActivate') $mod 'Rest') -and (Calls $rest 'Sleep' 'FallAsleep') -and
        (Calls $rest 'Tavern' 'ClickSleepButton')) 'ordinary and placeable home buttons share Rest, but placeable homes bypass Tavern'
    $gate=Method $c $adapter 'PreHomeRest'
    Check (Calls $gate $adapter 'CanUse') 'the native Rest action rechecks current title/crew, not the last projected button state'
    $buyGuard=Method $c $adapter 'PreTryBuy'
    Check ((Calls $buyGuard 'SailwindCoop.ModApi.IModWorldOperations' 'Submit') -and
        -not (Calls $buyGuard $mod 'TryBuy')) 'network button submits a world operation, never replays vanilla debit'
    $patches=Method $c $adapter 'ApplyPatches'
    $strings=@($patches.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldstr' } | ForEach-Object Operand)
    foreach ($hook in @('PreTryBuy','PreHomeRest','PreTavernRest','PreGuestZeroInt','PreModSaveLoad','PreModSaveSave')) {
        Check ($hook -in $strings) "Harmony installs $hook"
    }
    "Player Home native contract: $count passed, 0 failed"
} finally { $v.Dispose(); $h.Dispose(); $c.Dispose() }

# Offline conformance test: use the released plugin/Core and the built Co-op DLL. Never starts Unity.
param([Parameter(Mandatory=$true)][string]$VendorDll,[Parameter(Mandatory=$true)][string]$CoreDll,
    [string]$GameDir='D:\SteamLibrary\steamapps\common\Sailwind',[string]$CoopDll=(Join-Path $PSScriptRoot '..\bin\Full\SailwindCoop.dll'))
$ErrorActionPreference='Stop'
$flags=[Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
$vendor=(Resolve-Path -LiteralPath $VendorDll).Path;$core=(Resolve-Path -LiteralPath $CoreDll).Path;$coop=(Resolve-Path -LiteralPath $CoopDll).Path
$null=[Reflection.Assembly]::LoadFrom((Join-Path $GameDir 'BepInEx\core\Mono.Cecil.dll'))
$done=0
function Check([bool]$ok,[string]$what){if(!$ok){throw $what}; $script:done++; Write-Output "PASS $what"}
Check ((Get-FileHash $vendor).Hash -eq 'FE968AECB2288806CA50BFFAB77071DD964E5B498D0DDD1CC23A6B7B9F8D7CDE') 'official Virtual Crew 0.4.3 plugin'
Check ((Get-FileHash $core).Hash -eq '74D620EF975334D5C791D29572E921A7927B2EDEA4D3EAEA87CA02600CCD898D') 'official Virtual Crew 0.4.3 Core'
$va=[Mono.Cecil.AssemblyDefinition]::ReadAssembly($vendor);$ca=[Mono.Cecil.AssemblyDefinition]::ReadAssembly($core);$out=[Mono.Cecil.AssemblyDefinition]::ReadAssembly($coop)
try {
    function Method($asm,$type,$name,$count){$t=$asm.MainModule.GetType($type);$m=@($t.Methods|Where-Object {$_.Name -eq $name -and $_.Parameters.Count -eq $count});if($m.Count -ne 1){throw "$type.$name / $count"};$m[0]}
    function Calls($m,[string]$needle){@($m.Body.Instructions|Where-Object {$_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName.Contains($needle)}).Count -gt 0}
    $m=Method $va 'SailwindVirtualCrew.VirtualCrewManager' 'OnNewDay' 0
    Check (Calls $m 'CrewPayroll::PayDailySalaries(System.Int32)') 'native midnight calls the actual intercepted salary method'
    $m=Method $va 'SailwindVirtualCrew.VirtualCrewManager' 'RecordCargoSale' 3
    Check (Calls $m 'CrewPayroll::RecordSale(') 'native sale remains on the original profit-share method'
    $m=Method $ca 'SailwindVirtualCrew.Core.CrewPayroll' 'RecordSale' 5
    Check (Calls $m 'IPurse::Take(System.Int32,System.Int32)') 'native commission uses its own purse debit as part of the trade'
    $m=Method $va 'SailwindVirtualCrew.SaveLoadPatches' 'DoLoad' 0
    Check (Calls $m 'ModSaveBackups.ModSave::Load<') 'save-load admission sees the released mod sidecar call'
    $m=Method $va 'SailwindVirtualCrew.SaveLoadPatches' 'DoSave' 0
    Check (Calls $m 'ModSaveBackups.ModSave::Save') 'the native solo save entry remains available'
    $m=Method $va 'SailwindVirtualCrew.BailTask' 'OnTick' 1
    Check ($m.Parameters[0].ParameterType.FullName -eq 'System.Double') '0.4.3 scoop/pump task contract'
    $mgr=$va.MainModule.GetType('SailwindVirtualCrew.VirtualCrewManager')
    foreach($pair in @(@('HireCrew',2),@('FireCrew',1),@('RestoreShipCrew',1),@('RestorePayData',6),@('GetCargoPayRecordsSnapshot',0))){$m=Method $va $mgr.FullName $pair[0] $pair[1];Check ($m.HasBody) ("released manager "+$pair[0])}
    $t=$ca.MainModule.GetType('SailwindVirtualCrew.Core.CrewRoster');Check (@($t.Properties|Where-Object Name -eq All).Count -eq 1) 'whole fleet roster and not just the current ship'
    $t=$va.MainModule.GetType('SailwindVirtualCrew.VesselSaveData');Check (@($t.Fields|Where-Object {$_.Name -in @('postedCrewIds','inactiveCrewIds','crewRestLocations')}).Count -eq 3) 'vessel assignment/rest fields exist'
    $m=Method $out 'SailwindCoop.Sync.VirtualCrewCompat' 'Install' 1
    $t=$out.MainModule.GetType('SailwindCoop.Sync.VirtualCrewCompat')
    $hook=Method $out $t.FullName 'InstallOpenWorldCrew' 2
    Check ($m.HasBody -and (Calls $hook 'CoopModApi::RegisterMod(')) 'actual shipping plugin has the optional owner-scoped endpoint'
    Check (@($t.Methods|Where-Object {$_.Name -in @('VcPurseTake','VcPurseBalance','VcEnterSale')}).Count -eq 0) 'the shipping adapter never suppresses a native sale or separately charges its profit share'
    Check (Calls $hook 'VirtualCrewCompat::InstallServerTradeBookFence(') 'managed market guard is wired into the released binding'
    $fence=Method $out $t.FullName 'InstallServerTradeBookFence' 1
    $literals=@($fence.Body.Instructions|Where-Object {$_.OpCode.Code -eq [Mono.Cecil.Cil.Code]::Ldstr}|ForEach-Object Operand)
    Check ($literals -contains 'BuyGood' -and $literals -contains 'SellGood' -and $literals -contains 'VcBeginTradeBook' -and $literals -contains 'VcEndTradeBook') 'both warehouse actions install the entry and exception-safe terminal hooks'
    $begin=Method $out $t.FullName 'VcBeginTradeBook' 1
    Check ((Calls $begin 'AuthoritativeCargoTradePatches::get_RequiresAuthoritativeCargo') -and (Calls $begin 'VirtualCrew043Native::EnterServerTradeBook(')) 'early server-owned checkout guard takes the official book'
    $terminal=Method $out $t.FullName 'VcEndTradeBook' 3
    Check (Calls $terminal 'VirtualCrew043Native::FinishWarehouseTrade(') 'actual installed finalizer clears the native failed pending receipt and releases our book'
    $register=Method $va 'SailwindVirtualCrew.SaveablePrefabRegisterCrewPayPatch' 'Postfix' 1
    Check (Calls $register 'VirtualCrewManager::RecordCargoPurchase(') 'released registration can record a stale pending purchase'
    $gate='SailwindCoop.Sync.AuthoritativeCargoTradePatches'
    foreach($side in 'Buy','Sell'){
        $entry=Method $out $gate ("Before"+$side) 2
        Check ((Calls $entry 'AuthoritativeCargoTradePatches::BeforeTrade(') -and (Calls $entry 'AuthoritativeCargoTradePatches::KeepBlockedTradeBook(')) ("actual native "+$side+" cancellation elects the book, even during fallback stock loading")
    }
    $finish=Method $out $gate 'ReleaseBlockedTradeBook' 1
    Check (Calls $finish 'System.IDisposable::Dispose()') 'the central fallback guard releases its lease even when another Harmony patch throws'
    foreach($side in @('Buy','Sell')){
        $prefix=Method $va ("SailwindVirtualCrew.EconomyUi"+$side+"GoodCrewPayPatch") 'Prefix' 1
        Check (Calls $prefix 'CrewTrade::get_TradeBookTaken()') ("released "+$side+" honors the official book claim before staging")
    }
    $post=Method $va 'SailwindVirtualCrew.EconomyUiSellGoodCrewPayPatch' 'Postfix' 0
    Check (Calls $post 'VirtualCrewManager::RecordCargoSale(') 'released native postfix would settle any uncleared sale even if the original did not run'
    $m=Method $va 'SailwindVirtualCrew.SupercargoTradeService' 'TrySellCargoAtPort' 3
    Check ($m.ReturnType.FullName -eq 'System.Boolean') 'existing supercargo sale entry retained'
} finally {$va.Dispose();$ca.Dispose();$out.Dispose()}
Write-Output "Virtual Crew released API: $done passed, 0 failed."

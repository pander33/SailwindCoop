#requires -Version 7.2
<#
.SYNOPSIS
    Check the native recovery and lamp-socket contracts for an explicitly selected
    local Sailwind Steam build. This is static laboratory evidence, not admission.
.EXAMPLE
    pwsh -File Tools/Test-NativeRecoveryLampProfiles.ps1 -GameDir 'X:\Games\Sailwind' -SteamBuild 27456040
.NOTES
    Needs local Mono.Cecil (defaults to the BepInEx copy) and Python with UnityPy 1.25.4.
    No game, save, client, server or runtime catalog is started or modified.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameDir,
    [Parameter(Mandatory)][ValidateSet('27229928', '27456040')][string]$SteamBuild,
    [string]$CecilPath,
    [string]$Python = 'python'
)
$ErrorActionPreference = 'Stop'
$ci = [Globalization.CultureInfo]::InvariantCulture
[Threading.Thread]::CurrentThread.CurrentCulture = $ci
[Threading.Thread]::CurrentThread.CurrentUICulture = $ci
$assemblyPins = @{
    '27229928' = '218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4'
    '27456040' = '812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d'
}
function Need($condition, [string]$reason) {
    if (!$condition) { throw $reason }
}
function HashLines([string[]]$lines) {
    $data = [Text.Encoding]::UTF8.GetBytes(($lines -join "`n") + "`n")
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($data)).ToLowerInvariant()
}

$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$dataPath = Join-Path $GameDir 'Sailwind_Data'
$assemblyPath = Join-Path $dataPath 'Managed/Assembly-CSharp.dll'
$digest = (Get-FileHash -LiteralPath $assemblyPath).Hash.ToLowerInvariant()
Need ($digest -ceq $assemblyPins[$SteamBuild]) "Unexpected Assembly-CSharp SHA-256 for Steam build ${SteamBuild}: $digest"
if (!$CecilPath) { $CecilPath = Join-Path $GameDir 'BepInEx/core/Mono.Cecil.dll' }
[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $CecilPath).Path) | Out-Null
$a = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($assemblyPath)

function MethodBy([string]$query) {
    $sep = $query.LastIndexOf('::')
    $tn = $query.Substring(0, $sep)
    $mn = $query.Substring($sep + 2)
    $type = $a.MainModule.GetType($tn)
    if ($null -eq $type -and $tn.Contains('/')) {
        $type = $a.MainModule.GetType(($tn -split '/')[0]).NestedTypes | Where-Object FullName -CEQ $tn
    }
    $ms = @($type.Methods | Where-Object Name -CEQ $mn)
    Need ($ms.Count -eq 1 -and $ms[0].HasBody) "Missing unique native method body: $query"
    return $ms[0]
}
function FieldBy([string]$type, [string]$name) {
    $fields = @($a.MainModule.GetType($type).Fields | Where-Object Name -CEQ $name)
    Need ($fields.Count -eq 1) "Missing unique native field: ${type}::$name"
    return $fields[0]
}
function BodyLines($m) {
    "method|${m}|$($m.Attributes)|$($m.Body.InitLocals)"
    foreach ($v in $m.Body.Variables) { "local|$($v.Index)|$($v.VariableType.FullName)" }
    foreach ($x in $m.Body.Instructions) {
        $o = $x.Operand
        $v = if ($o -is [Mono.Cecil.Cil.Instruction]) { 'target:' + $m.Body.Instructions.IndexOf($o) }
            elseif ($o -is [Mono.Cecil.Cil.Instruction[]]) {
                'targets:' + (($o | ForEach-Object { $m.Body.Instructions.IndexOf($_) }) -join ',')
            } elseif ($o -is [string]) { 'text:' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($o)) }
            elseif ($o -is [Single] -or $o -is [Double]) { $o.ToString('R', $ci) }
            else { [string]$o }
        "$($x.OpCode.Name)|$v"
    }
    foreach ($e in $m.Body.ExceptionHandlers) {
        $indices = foreach ($target in @($e.TryStart, $e.TryEnd, $e.HandlerStart, $e.HandlerEnd, $e.FilterStart)) {
            if ($null -eq $target) { -1 } else { $m.Body.Instructions.IndexOf($target) }
        }
        "eh|$($e.HandlerType)|$($e.CatchType.FullName)|$($indices -join '|')"
    }
}
function Manifest([string[]]$queries) {
    foreach ($q in $queries) {
        $m = MethodBy $q
        "$q $($m.Body.Instructions.Count) $(HashLines @(BodyLines $m))"
    }
}
function ContainsAll($body, [string[]]$fragments) {
    $ops = ($body.Instructions | ForEach-Object { "$($_.OpCode.Name) $($_.Operand)" }) -join "`n"
    foreach ($fragment in $fragments) {
        if (!$ops.Contains($fragment)) { return $false }
    }
    return $true
}
try {
    $recover = MethodBy 'Recovery::RecoverPlayer'
    $entry = MethodBy 'Recovery::DoRecoverPlayer'
    $boat = MethodBy 'Recovery::RecoverBoat'
    Need ($recover.FullName -ceq 'System.Void Recovery::RecoverPlayer(RecoveryReason)' -and $recover.IsStatic -and
          $entry.FullName -ceq 'System.Collections.IEnumerator Recovery::DoRecoverPlayer(RecoveryReason)' -and
          $entry.IsStatic -and $boat.FullName -ceq 'System.Collections.IEnumerator Recovery::RecoverBoat(RecoveryPort)' -and
          $boat.IsStatic) 'Native recovery entry ABI changed'
    $done = FieldBy 'Recovery' 'boatRecovered'
    Need ($done.IsStatic -and $done.FieldType.FullName -ceq 'System.Boolean' -and
          (FieldBy 'RecoveryPort' 'parentPort').FieldType.FullName -ceq 'Port') 'Native recovery port/flag ABI changed'
    $playerStep = @($a.MainModule.GetType('Recovery').NestedTypes | Where-Object Name -CLike '<DoRecoverPlayer>d__*')
    $boatStep = @($a.MainModule.GetType('Recovery').NestedTypes | Where-Object Name -CLike '<RecoverBoat>d__*')
    Need ($playerStep.Count -eq 1 -and $boatStep.Count -eq 1) 'Native recovery state machine was not found'
    $playerBody = (MethodBy "$($playerStep[0].FullName)::MoveNext").Body
    $needs = @($playerBody.Instructions | Where-Object {
        $_.OpCode.Name -ceq 'stsfld' -and $_.Operand.DeclaringType.FullName -ceq 'PlayerNeeds' -and
        $_.Previous.OpCode.Name -ceq 'ldc.r4' -and $_.Previous.Operand -eq 100
    } | ForEach-Object { $_.Operand.Name } | Sort-Object)
    Need (($needs -join ',') -ceq 'food,foodDebt,protein,sleep,sleepDebt,vitamins,water') 'Native recovery needs reset changed'
    Need ((ContainsAll (MethodBy 'Recovery::GetRecoveryPercentageCost').Body @(
        'Refs::observerMirror', 'Recovery::FindLastVisitedPort()', 'Vector3::Distance(', 'ldc.r4 5000',
        'ldc.r4 30000', 'ldc.r4 70000', 'ldc.i4.s 10', 'ldc.i4.s 15', 'ldc.i4.s 20')) -and
          (ContainsAll $playerBody @('ldc.r4 0.01', 'Mathf::RoundToInt(', 'PlayerGold::currency',
                                     'DayLog::LogRecovery(System.Int32)', 'Sleep::WakeUp()', 'Refs::SetPlayerControl(')) -and
          (ContainsAll (MethodBy 'RecoveryPort::Start').Body @('Refs::shiftingWorld', 'Recovery::RegisterPort('))) 'Native recovery fee, reset or port registration changed'

    Need (ContainsAll (MethodBy 'RecoveryPort::Update').Body @('Refs::observerMirror', 'Vector3::Distance(',
        'ldc.r4 1000', 'ldc.r4 30', 'GameState::lastVisitedPort', 'RecoveryPort::parentPort')) 'Native last-port witness changed'

    $hook = FieldBy 'HangableItem' 'currentHook'
    Need ($hook.IsPrivate -and $hook.FieldType.FullName -ceq 'UnityEngine.Collider' -and
          (MethodBy 'ShipItemLampHook::OnItemClick').FullName -ceq 'System.Boolean ShipItemLampHook::OnItemClick(PickupableItem)' -and
          (ContainsAll (MethodBy 'HangableItem::ConnectJoint').Body @('HangableItem::currentHook', 'ShipItemLampHook::CreateJoint()',
              'Joint::set_connectedBody(', 'ItemRigidbody::attached', 'ItemRigidbody::disableCol', 'ItemRigidbody::inStove',
              'ItemRigidbody::ForceRigidbodyToWalkCol()', 'ShipItem::ToggleDisallowDisembarking(')) -and
          (ContainsAll (MethodBy 'ShipItemLampHook::CreateJoint').Body @('ShipItem::itemRigidbody', 'ShipItemLampHook::CopyJoint(')) -and
          (ContainsAll (MethodBy 'HangableItem::DisconnectJoint').Body @('ShipItemLampHook::RemoveJoint()', 'HangableItem::currentHook'))) 'Native lamp persistent fixture ABI changed'

    $recovery = HashLines @(Manifest @('Recovery::RecoverPlayer', 'Recovery::DoRecoverPlayer', 'Recovery::RecoverBoat',
        'Recovery::FindLastVisitedPort', 'Recovery::FindClosestPort', 'Recovery::GetRecoveryPercentageCost',
        "$($playerStep[0].FullName)::MoveNext", "$($boatStep[0].FullName)::MoveNext",
        'RecoveryPort::Start', 'RecoveryPort::GetBoatPos', 'DayLog::LogRecovery'))
    $lamps = HashLines @(Manifest @('HangableItem::Awake', 'HangableItem::FixedUpdate', 'HangableItem::OnTriggerEnter',
        'HangableItem::ConnectJoint', 'HangableItem::DisconnectJoint', 'HangableItem::IsHanging', 'ShipItemLampHook::OnItemClick',
        'ShipItemLampHook::CreateJoint', 'ShipItemLampHook::CopyJoint', 'ShipItemLampHook::RemoveJoint',
        'ShipItem::GetItemRigidbody', 'ItemRigidbody::GetBody'))
    # The old profile has known roles and source pins, not a measured normalized IL digest.
    if ($SteamBuild -ceq '27456040') {
        Need ($recovery -ceq 'cf90606d6a0d30df2f2e32d2c0af40f6778a5f3c4d503e33865c64f7290cc53f' -and
              $lamps -ceq '743468738aed9dfb242463d76ea6727309ea8fb3e836906e6f68a09eece63d2d') 'Pinned native method manifest changed'
    }
    "Assembly $digest; MVID $($a.MainModule.Mvid)"
    "Recovery ABI $recovery"
    "Lamp ABI $lamps"
} finally { $a.Dispose() }

& $Python -B (Join-Path $PSScriptRoot 'verify-native-recovery-lamp-layout.py') --data $dataPath --build $SteamBuild
Need ($LASTEXITCODE -eq 0) 'Native asset profile did not verify'
'Static verification only: this build has not been enabled or verified in a running world.'

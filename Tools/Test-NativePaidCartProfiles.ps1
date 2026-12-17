#requires -Version 7.2
# Read-only metadata test for the exact managed 1.0.2 and 1.0.3 snapshots.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Assembly102,
    [Parameter(Mandatory)][string]$Assembly103,
    [Parameter(Mandatory)][string]$CecilPath,
    [string]$MissionSceneData,
    [string]$Python = 'python'
)
$ErrorActionPreference = 'Stop'
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture

function Need($condition, [string]$detail) {
    if (!$condition) { throw "Unverified native cart: $detail" }
}
Need ((Get-FileHash -LiteralPath $Assembly102).Hash -ieq '218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4') '1.0.2 source hash'
Need ((Get-FileHash -LiteralPath $Assembly103).Hash -ieq '812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d') '1.0.3 source hash'
[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $CecilPath).Path) | Out-Null

function Method($assembly, [string]$type, [string]$name) {
    $methods = @($assembly.MainModule.GetType($type).Methods | Where-Object Name -CEQ $name)
    Need ($methods.Count -eq 1 -and $methods[0].HasBody) "$type.$name body"
    return $methods[0]
}
function Signature($method) {
    "$($method.FullName)|$($method.Attributes)|$($method.Body.InitLocals)"
    foreach ($v in $method.Body.Variables) { "$($v.Index)|$($v.VariableType.FullName)" }
    foreach ($i in $method.Body.Instructions) {
        $o = $i.Operand
        $arg = if ($o -is [Mono.Cecil.Cil.Instruction]) { $method.Body.Instructions.IndexOf($o) }
            elseif ($o -is [Mono.Cecil.Cil.Instruction[]]) {
                ($o | ForEach-Object { $method.Body.Instructions.IndexOf($_) }) -join ','
            } elseif ($o -is [string]) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($o)) }
            else { [string]$o }
        "$($i.OpCode.Name)|$arg"
    }
    foreach ($eh in $method.Body.ExceptionHandlers) {
        $bounds = foreach ($target in @($eh.TryStart,$eh.TryEnd,$eh.HandlerStart,$eh.HandlerEnd,$eh.FilterStart)) {
            if ($null -eq $target) { -1 } else { $method.Body.Instructions.IndexOf($target) }
        }
        "$($eh.HandlerType)|$($eh.CatchType.FullName)|$($bounds -join '|')"
    }
}
function CallSites($method, [string]$pattern) {
    for ($i = 0; $i -lt $method.Body.Instructions.Count; $i++) {
        $ins = $method.Body.Instructions[$i]
        if ($ins.OpCode.Name -in @('call', 'callvirt') -and $ins.Operand.FullName -match $pattern) { $i }
    }
}

$old = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Resolve-Path -LiteralPath $Assembly102).Path)
$new = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Resolve-Path -LiteralPath $Assembly103).Path)
try {
    foreach ($entry in @('CargoCarrier.InsertItem','CargoCarrier.WithdrawItem','CargoCarrier.LoadSavedItem',
            'CargoCarrier.GetTransportPrice','CargoCarrier.GetWithdrawPrice','CargoStorageUI.ActivateButton','GoPointer.LateUpdate')) {
        $type, $name = $entry -split '\.'
        $before = Method $old $type $name
        $after = Method $new $type $name
        Need ((@(Signature $before) -join "`n") -ceq (@(Signature $after) -join "`n")) "changed native body: $entry"
    }
    foreach ($entry in @('InsertItem','WithdrawItem')) {
        $m = Method $new 'CargoCarrier' $entry
        $il = $m.Body.Instructions
        $debits = @(for ($i = 8; $i -lt $il.Count; $i++) {
            if ($il[$i].OpCode.Name -ceq 'stind.i4' -and $il[$i-1].OpCode.Name -ceq 'sub' -and
                $il[$i-3].OpCode.Name -ceq 'ldind.i4' -and $il[$i-4].OpCode.Name -ceq 'dup' -and
                $il[$i-5].OpCode.Name -ceq 'ldelema' -and $il[$i-5].Operand.FullName -ceq 'System.Int32' -and
                $il[$i-6].Operand.FullName -match 'CargoCarrier::currency$' -and
                $il[$i-7].OpCode.Name -ceq 'ldarg.0' -and $il[$i-8].Operand.FullName -ceq 'System.Int32[] PlayerGold::currency') { $i }
        })
        $log = @(CallSites $m 'DayLog::LogTransaction\(System.Int32,TransactionCategory\)$')
        $sound = @(CallSites $m 'UISoundPlayer::PlayGoldSound\(\)$')
        $notice = @(CallSites $m 'MoneyNotification::PlayNotif\(System.Int32,System.Int32\)$')
        Need ($debits.Count -eq 1 -and $log.Count -eq 1 -and $sound.Count -eq 1 -and $notice.Count -eq 1 -and
              $debits[0] -lt $log[0] -and $log[0] -lt $sound[0] -and $sound[0] -lt $notice[0]) "$entry single debit followed by feedback"
    }
    Need (@(CallSites (Method $new 'GoPointer' 'LateUpdate') 'CargoCarrier::InsertItem\(ShipItem\)$').Count -eq 1 -and
          @(CallSites (Method $new 'CargoStorageUI' 'ActivateButton') 'CargoCarrier::WithdrawItem\(GoPointer,System.Int32\)$').Count -eq 1 -and
          !(Method $new 'CargoCarrier' 'LoadSavedItem').Body.Instructions.Where({$_.Operand.FullName -match 'PlayerGold::|GetTransportPrice|GetWithdrawPrice'}).Count) 'native input and debit-free reconstruction'
    'Static native cart contracts match: seven body pairs, two exact debits, both input paths and debit-free reconstruction.'
    if ($MissionSceneData) {
        foreach ($entry in @('PortDude.Awake','PortDude.OnTriggerEnter','Mission.DeliverGood','PlayerMissions.CompleteMission',
                'PlayerReputation.Init','PlayerReputation.GetSaveData','PlayerReputation.ChangeReputation','PlayerReputation.UpdateReputation')) {
            $type, $name = $entry -split '\.'
            Need ((@(Signature (Method $old $type $name)) -join "`n") -ceq
                  (@(Signature (Method $new $type $name)) -join "`n")) "changed native mission body: $entry"
        }
        $rep = Method $new 'PlayerReputation' 'Init'
        $arrays = @($rep.Body.Instructions | Where-Object { $_.OpCode.Name -ceq 'newarr' })
        Need ($arrays.Count -eq 4 -and @($arrays | Where-Object { $_.Previous.OpCode.Name -ceq 'ldc.i4.4' }).Count -eq 4) 'native reputation arrays'
        & $Python -B (Join-Path $PSScriptRoot 'verify-vanilla-mission-scene103.py') --data $MissionSceneData
        Need ($LASTEXITCODE -eq 0) 'native mission scene data'
        'Static native mission contracts match: eight body pairs and four native reputation currency slots.'
    }
} finally { $old.Dispose(); $new.Dispose() }

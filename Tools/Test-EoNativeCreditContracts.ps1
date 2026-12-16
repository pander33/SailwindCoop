#Requires -Version 7.3
[CmdletBinding()]
param([string]$GameDir = 'D:/SteamLibrary/steamapps/common/Sailwind', [string]$PluginPath)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $GameDir).FullName
$gameFile = Join-Path $root 'Sailwind_Data/Managed/Assembly-CSharp.dll'
$eoFile = Join-Path $root 'BepInEx/plugins/EconomyOverhaul/EconomyOverhaul.dll'
function Need($condition, [string]$why) {
    if (!$condition) { throw "Unverified native credit contract: $why" }
}
Need ((Get-FileHash -LiteralPath $gameFile).Hash -ieq '218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4') 'game assembly'
Need ((Get-FileHash -LiteralPath $eoFile).Hash -ieq '77e199fbdc1f6c2c292d213bc62cf548fa330e27cbf841363d5a2649afcbb31f') 'EO assembly'
Add-Type -LiteralPath (Join-Path $root 'BepInEx/core/Mono.Cecil.dll')
$v = [Mono.Cecil.ModuleDefinition]::ReadModule($gameFile)
$e = [Mono.Cecil.ModuleDefinition]::ReadModule($eoFile)
try {
    function Method($assembly, [string]$type, [string]$member) {
        $matches = @($assembly.GetType($type).Methods | Where-Object Name -eq $member)
        Need ($matches.Count -eq 1 -and $matches[0].HasBody) "$type.$member"
        return $matches[0]
    }
    function ArrayDoubles($field) {
        Need ($null -ne $field -and $field.InitialValue.Length -gt 0 -and $field.InitialValue.Length % 8 -eq 0) 'declared double table'
        for ($i=0; $i -lt $field.InitialValue.Length; $i += 8) { [BitConverter]::ToDouble($field.InitialValue, $i) }
    }
    function Ref($method, [string]$pattern) {
        return $method.Body.Instructions | Where-Object { $_.Operand.FullName -match $pattern } | Select-Object -First 1
    }
    $rep = Method $v 'PlayerReputation' 'GetRequiredRep'
    $thresholds = @($rep.Body.Instructions | Where-Object { $_.Operand -is [int] -and $_.Operand -ge 300 } | ForEach-Object Operand)
    Need (($thresholds -join ',') -ceq '300,1200,3600,9000,18000,36000,72000,144000,288000,576000') 'native regional reputation thresholds'
    $capacity = Method $e 'EconomyOverhaul.Rules' 'CreditLimit'
    $capacityTable = ArrayDoubles (($capacity.Body.Instructions | Where-Object { $_.OpCode.Name -eq 'ldtoken' })[0].Operand)
    Need (($capacityTable -join ',') -ceq '0,10000,20000,40000,60000,80000,100000,200000,400000') 'native capacity levels 0–8'
    $init = Method $e 'EconomyOverhaul.Rules' '.cctor'
    $interestField = Ref $init '::InterestByLevel$'
    $interestTable = ArrayDoubles $interestField.Previous.Previous.Operand
    $expectedInterest = @(0.7,0.7,0.6,0.5,0.4,0.3,0.25,0.2,0.15,0.1,0.05)
    for ($i=0; $i -lt $expectedInterest.Count; $i++) {
        Need ($interestTable[$i] -eq $expectedInterest[$i]) "native interest level $i"
    }

    $quote = Method $e 'EconomyOverhaul.BulkTrade' 'Quote'
    $buy = Ref $quote '::Available\(System.Int32\)'
    $principal = Ref $quote '::Principal$'
    $interest = Ref $quote '::Interest\(System.Int32\)'
    Need ($buy -and $principal -and $interest -and $buy.Offset -lt $principal.Offset -and $principal.Offset -lt $interest.Offset -and
          (Ref $quote 'System.Math::Floor\(') -and (Ref $quote 'System.Math::Ceiling\(')) 'native loan principal and interest rounding'
    $execute = Method $e 'EconomyOverhaul.BulkTrade' 'Execute'
    $reservation = Ref $execute 'CargoState::reservation$'
    Need ($reservation -and $reservation.Previous.OpCode.Name -eq 'div' -and
          (Ref $execute 'Loans::SettleSale\(')) 'actual loan reservation and settlement bindings'
    $rate = Method $e 'EconomyOverhaul.Loans' 'Rate'
    Need ((Ref $rate 'FxState::smooth$') -and
          @($rate.Body.Instructions | Where-Object { $_.OpCode.Name -eq 'ldelem.r8' }).Count -eq 1) 'native credit uses double smoothed FX'
    $settle = Method $e 'EconomyOverhaul.Rules' 'Settle'
    Need ((Ref $settle 'Settlement::Shortfall$') -and (Ref $settle 'Settlement::Payout$') -and
          (Ref $settle 'System.Math::Floor\(') -and (Ref $settle 'System.Math::Ceiling\(')) 'native settlement rounding'
    $collect = Method $e 'EconomyOverhaul.Loans' 'Collect'
    $p = Ref $collect 'CargoState::principal$'
    $i = Ref $collect 'CargoState::interest$'
    $debit = Ref $collect 'Loans::Debit\('
    $close = Ref $collect 'Loans::Close\('
    Need ($p -and $i -and $p.Offset -lt $i.Offset -and $i.Next.OpCode.Name -eq 'add.ovf' -and
          $debit -and $close -and $i.Offset -lt $debit.Offset -and $debit.Offset -lt $close.Offset) 'standalone principal plus interest before close'
    $guard = Method $e 'EconomyOverhaul.UnsealDebtPatch' 'Prefix'
    Need ($guard.Parameters[1].Name -eq '__runOriginal' -and $guard.Body.Instructions[0].OpCode.Name -eq 'ldarg.1' -and
          $guard.Body.Instructions[1].OpCode.Name -like 'brfalse*' -and
          $guard.Body.Instructions[1].Operand.Offset -gt (Ref $guard 'Loans::Use\(').Offset) 'native unseal honors prior cancellation'
    if ($PluginPath) {
        $plugin = [Mono.Cecil.ModuleDefinition]::ReadModule((Get-Item -LiteralPath $PluginPath).FullName)
        try {
            $entry = Method $plugin 'SailwindCoop.Sync.EconomyOverhaulCompat' 'RefuseFinancedUnseal'
            $module = 'SailwindCoop.Runtime.DedicatedCargoTradeModule'
            $select = Method $plugin $module 'SelectPayoff'
            $receive = Method $plugin $module 'ReceiveQuote'
            $commit = Method $plugin $module 'Commit'
            Need ((Ref $entry '::get_SupportsCreditPayoff\(') -and (Ref $entry '::get_PayoffModifier\(') -and
                  (Ref $entry '::SelectPayoff\(') -and (Ref $entry '::get_Suppressed\(')) 'unseal gated physical entry point'
            Need ((Ref $select '::_modifierReleased$') -and (Ref $select '::PayoffStillValid\(') -and
                  (Ref $select '::Commit\(') -and (Ref $select '::PayoffItemId$') -and
                  (Ref $receive '::get_IsStandalonePayoff\(') -and
                  (Ref $commit 'CargoTradeIntent::Record\(').Offset -lt (Ref $commit '::Send\(').Offset) 'separate confirmation and journal before commit'
            $mission = 'SailwindCoop.Sync.MissionPatches'
            $apply = Method $plugin $mission 'Apply'
            Need ((Ref $apply '::TryPatchCreditCargoDelivery\(') -and (Ref $apply '::set_CreditMissionFenceReady\(') -and
                  (Ref (Method $plugin $mission 'PreCreditCargoDelivery') '::RefuseNativeCreditMission\(') -and
                  (Ref (Method $plugin $mission 'PreAcceptMission') '::RefuseNativeCreditMission\(') -and
                  (Ref (Method $plugin $mission 'PreDeliver') '::RefuseNativeCreditMission\(')) 'credit mission fences apply before native mutation'
            $delivery = Method $v 'Good' 'Deliver'
            Need ((Ref $delivery '::set_tag\(').Offset -lt (Ref $delivery 'Mission::DeliverGood\(').Offset -and
                  (Ref $delivery 'ShipItem::DestroyItem\(').Offset -gt (Ref $delivery 'Mission::DeliverGood\(').Offset) 'blocking only the native payout would still consume cargo'
            $office = 'SailwindCoop.Sync.EconomyOverhaulCompat'
            $forward = Method $plugin $office 'ForwardOfficeWages'
            $safeWages = Method $plugin $office 'PayOfficeWages'
            Need ((Ref $forward '::_applyingVerifiedOfficeWages$') -and (Ref $forward '::RequestPayWages\(') -and
                  (Ref $safeWages '::CanPay\(').Offset -lt (Ref $safeWages '::_applyingVerifiedOfficeWages$').Offset -and
                  $safeWages.Body.ExceptionHandlers.Where({ $_.HandlerType -eq 'Finally' }).Count -eq 1) 'Dedicated leader native wage bypass is scoped to verified staging'
            Write-Output 'Verified staged standalone payoff, mission fences, treasury guard and journal bindings (metadata only).'
        } finally { $plugin.Dispose() }
    }
    Write-Output 'Verified installed native EO regional thresholds, credit limits, interest, double reservation, standalone payoff and same-currency settlement.'
}
finally { $v.Dispose(); $e.Dispose() }

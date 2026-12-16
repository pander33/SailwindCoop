[CmdletBinding()]
param([string]$GameDir = 'D:/SteamLibrary/steamapps/common/Sailwind', [string]$EconomyOverhaulDll)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $GameDir).FullName
$vanilla = Join-Path $root 'Sailwind_Data/Managed/Assembly-CSharp.dll'
$core = Join-Path $root 'Sailwind_Data/Managed/UnityEngine.CoreModule.dll'
$eo = if ($EconomyOverhaulDll) { (Resolve-Path -LiteralPath $EconomyOverhaulDll).ProviderPath }
    else { Join-Path $root 'BepInEx/plugins/EconomyOverhaul/EconomyOverhaul.dll' }
$c = Join-Path $root 'BepInEx/core/Mono.Cecil.dll'
Add-Type -LiteralPath $c

function Need($condition, [string]$detail) {
    if (!$condition) { throw "Unverified cargo native contract: $detail" }
}

Need ((Get-FileHash -LiteralPath $vanilla -Algorithm SHA256).Hash -eq '218C096056C1838AC54BD9FA1A059B8BDD83549FA5ED3D5060739BCB134C6EC4') 'Sailwind binary'
Need ((Get-FileHash -LiteralPath $eo -Algorithm SHA256).Hash -eq '77E199FBDC1F6C2C292D213BC62CF548FA330E27CBF841363D5A2649AFCBB31F') 'EO binary'
$v = [Mono.Cecil.ModuleDefinition]::ReadModule($vanilla)
$u = [Mono.Cecil.ModuleDefinition]::ReadModule($core)
$e = [Mono.Cecil.ModuleDefinition]::ReadModule($eo)
try {
    function Method($module, [string]$type, [string]$name) {
        $t = @($module.GetTypes() | Where-Object FullName -eq $type)
        Need ($t.Count -eq 1) $type
        $m = @($t[0].Methods | Where-Object Name -eq $name)
        Need ($m.Count -eq 1 -and $m[0].HasBody) "$type.$name"
        return $m[0]
    }

    function HasOperand($method, [string]$pattern) {
        return @($method.Body.Instructions | Where-Object {$_.Operand -and $_.Operand.FullName -match $pattern}).Count -gt 0
    }

    function HasLiteral($method, [single]$literal) {
        return @($method.Body.Instructions | Where-Object {$_.OpCode.Name -eq 'ldc.r4' -and [single]$_.Operand -eq $literal}).Count -gt 0
    }

    $store = Method $v 'CargoCarrier' 'GetTransportPrice'
    $withdraw = Method $v 'CargoCarrier' 'GetWithdrawPrice'
    $insert = Method $v 'CargoCarrier' 'InsertItem'
    $convert = Method $v 'CurrencyMarket' 'GetBuyPriceInCurrency'
    $round = Method $u 'UnityEngine.Mathf' 'RoundToInt'
    $fx = Method $e 'EconomyOverhaul.Fx' 'Sync'
    Need ((HasLiteral $store 121) -and (HasLiteral $store 0.016) -and
          (HasOperand $store 'ShipItem::mass$') -and (HasOperand $store 'CargoCarrier::transportPriceMult$') -and
          (HasOperand $store 'CurrencyMarket::GetBuyPriceInCurrency')) 'native transport amount and conversion'
    Need ((HasLiteral $withdraw 2.5) -and (HasOperand $withdraw 'CargoCarrier::GetTransportPrice') -and
          (HasOperand $withdraw 'ShipItem::daysInStorage$') -and (HasOperand $withdraw 'ShipItem::value$') -and
          (HasOperand $withdraw 'CargoCarrier::storagePriceMult$') -and
          (HasOperand $withdraw 'CurrencyMarket::GetBuyPriceInCurrency')) 'native withdrawal surcharge, cap and second conversion'
    $insertBody = @($insert.Body.Instructions)
    $crateTest = $insertBody | Where-Object { $_.OpCode.Name -eq 'ldtoken' -and $_.Operand.FullName -eq 'ShipItemCrate' } | Select-Object -First 1
    $amountTest = $insertBody | Where-Object {
        $_.Operand.FullName -eq 'System.Single ShipItem::amount' -and $_.Next.OpCode.Name -eq 'ldc.r4' -and
        [single]$_.Next.Operand -eq 0 -and $_.Next.Next.OpCode.Name -eq 'bgt.un.s'
    } | Select-Object -First 1
    $priceCall = $insertBody | Where-Object { $_.Operand.FullName -like '* CargoCarrier::GetTransportPrice(*' } | Select-Object -First 1
    Need ($crateTest -and $amountTest -and $priceCall -and $crateTest.Offset -lt $amountTest.Offset -and
          $amountTest.Offset -lt $priceCall.Offset -and
          (HasOperand $insert 'System.Object::GetType\(') -and (HasOperand $insert 'System.Type::op_Equality\(')) 'exact unsealed native crate rejected before transport price'
    Need ((HasOperand $convert 'CurrencyMarket::currentPrices$') -and (HasOperand $convert 'Mathf::RoundToInt') -and
          (HasOperand $round 'System.Math::Round')) 'native non-conversion midpoint rounding'
    Need ((HasOperand $fx 'FxState::smooth$') -and (HasOperand $fx 'CurrencyMarket::currentPrices$') -and
          (@($fx.Body.Instructions | Where-Object {$_.OpCode.Name -eq 'conv.r4'}).Count -gt 0)) 'EO smooth FX reaches native float array'

    $currency = @($v.GetTypes() | Where-Object FullName -eq 'Currency')[0]
    $slots = @($currency.Fields | Where-Object HasConstant | ForEach-Object {[int]$_.Constant} | Sort-Object)
    Need (($slots -join ',') -eq '0,1,2,3') 'native currencies'
    $carriers = @($v.GetTypes() | Where-Object FullName -eq 'CargoCarrier')[0]
    $found = @($carriers.Methods | Where-Object HasBody | ForEach-Object {
        $_.Body.Instructions | Where-Object {
            $_.OpCode.Name -eq 'newarr' -and $_.Operand.FullName -eq 'CargoCarrier' -and
            $_.Previous.OpCode.Name -in @('ldc.i4','ldc.i4.s') -and [int]$_.Previous.Operand -eq 50
        }
    })
    Need ($found.Count -gt 0) '50 native carrier slots'
    Write-Output 'Verified installed native carrier fee and exact crate admission shape, 50 slots, four currencies and EO 1.2.4 smooth FX binding.'
}
finally { $v.Dispose(); $u.Dispose(); $e.Dispose() }

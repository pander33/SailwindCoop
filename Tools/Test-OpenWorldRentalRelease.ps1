#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$EconomyDll,
    [string]$GameDir = 'D:\SteamLibrary\steamapps\common\Sailwind'
)
# Read managed metadata only. Never load the mod/game, start Unity, or write a player save.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -Path (Join-Path $GameDir 'BepInEx/core/Mono.Cecil.dll')
$pins = @{
    '1.2.4.0' = '77e199fbdc1f6c2c292d213bc62cf548fa330e27cbf841363d5a2649afcbb31f'
    '1.3.3.0' = '428aaf5168c69e8097678ecf25442588d716d767a96a65bcfa7bc127f1a69ec2'
}
function Require([bool]$ok, [string]$message) {
    if (!$ok) { throw $message }
    $script:passed++
}
foreach ($dll in $EconomyDll) {
    $script:passed = 0
    $path = (Resolve-Path -LiteralPath $dll).Path
    $stream = [IO.File]::OpenRead($path)
    try {
        $hash = (Get-FileHash -InputStream $stream).Hash
        $stream.Position = 0
        $m = [Mono.Cecil.ModuleDefinition]::ReadModule($stream)
        try {
            $version = $m.Assembly.Name.Version.ToString()
            Require ($pins[$version] -and $hash -ieq $pins[$version]) 'Unqualified Economy Overhaul build.'
            Require ((Get-FileHash -LiteralPath (Join-Path $GameDir 'Sailwind_Data/Managed/Assembly-CSharp.dll')).Hash -ieq
                '87D95676A47E1F31361F7EF46D9E319F38A00DFEF46E77CA9768260D2C96CDE8') 'Stock Sailwind 1.0.7.'
            $r = $m.GetType('EconomyOverhaul.Rentals')
            $panel = $m.GetType('EconomyOverhaul.RentalPanel')
            $rules = $m.GetType('EconomyOverhaul.Rules')
            function Body($type, [string]$name) {
                $results = @($type.Methods | Where-Object { $_.Name -ceq $name -and $_.HasBody })
                if ($results.Count -ne 1) { throw "Missing or ambiguous method $name." }
                return $results[0].Body.Instructions
            }
            function Calls($body, $method) {
                return @($body | Where-Object { $_.OpCode.Name -in 'call','callvirt' -and $_.Operand.FullName -ceq $method }).Count -gt 0
            }
            $confirm = @(Body $panel 'Confirm')
            foreach ($action in 'Rent','Return') {
                Require (Calls $confirm "System.Boolean EconomyOverhaul.Rentals::${action}(PurchasableBoat)") "Sign confirms $action."
            }
            $loaded = @(Body $r 'Loaded')
            # Loaded clears its own scene cache before reading the private lease. A guarded null
            # takes the early return without touching the EO model or writing hull ownership.
            $getter = @($loaded | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and
                $_.Operand.FullName -ceq 'EconomyOverhaul.RentalState EconomyOverhaul.Rentals::get_Current()' })[0]
            $jump = $getter.Next.Next.Next
            Require ($jump.OpCode.Name -in 'brtrue','brtrue.s' -and $jump.Next.OpCode.Name -ceq 'ret') 'Loaded must exit immediately for a null lease.'
            $writes = @($loaded | Where-Object { $_.OpCode.Name -ceq 'stfld' -and
                $_.Operand.FullName -in 'System.Boolean SaveableObject::extraSetting','EconomyOverhaul.RentalState EconomyOverhaul.SaveState::rental' })
            Require ($writes.Count -eq 2 -and @($writes | Where-Object Offset -lt $jump.Offset).Count -eq 0) 'Late load cannot mutate a private lease or a hull before the guard.'
            $state = @(Body $r 'get_Current')
            Require (@($state | Where-Object { $_.OpCode.Name -ceq 'ldfld' -and $_.Operand.FullName -ceq 'EconomyOverhaul.RentalState EconomyOverhaul.SaveState::rental' }).Count -eq 1) 'Guarded getter is the EO private model.'
            foreach ($pair in @(@('RentalDeposit',0.2),@('RentalDaily',0.05))) {
                $ops = @(Body $rules $pair[0])
                Require ($ops[0].OpCode.Name -ceq 'ldc.r8' -and $ops[0].Operand -eq $pair[1] -and
                    ($ops.OpCode.Name -join ' ') -ceq 'ldc.r8 ldarg.0 mul call ret' -and
                    $ops[3].Operand.FullName -ceq 'System.Int32 EconomyOverhaul.Rules::Round(System.Double)') "Currency calculation $($pair[0])."
            }
            $ops = @(Body $rules 'Round')
            Require (($ops.OpCode.Name -join ' ') -ceq 'ldarg.0 ldc.i4.0 call conv.ovf.i4 ret' -and
                $ops[2].Operand.FullName -ceq 'System.Double System.Math::Round(System.Double,System.MidpointRounding)') 'Checked nearest-even currency rounding.'
            Require (((Body $rules 'RentalValue').OpCode.Name -join ' ') -ceq 'ldarg.0 conv.r8 ldarg.1 div ldarg.2 mul ret') 'Native hull gold price divided by gold rate then multiplied by home rate.'
            $value = @(Body $r 'Value')
            Require (@($value | Where-Object { $_.OpCode.Name -ceq 'ldfld' -and $_.Operand.FullName -ceq 'System.Double[] EconomyOverhaul.FxState::smooth' }).Count -eq 2) 'Rental value must read smoothed FX for both currencies.'
            $resource = @($m.Resources | Where-Object Name -ceq 'EconomyOverhaul.Data.regions.csv')[0]
            $reader = [IO.StreamReader]::new($resource.GetResourceStream())
            try { $regions = @($reader.ReadToEnd() | ConvertFrom-Csv) } finally { $reader.Dispose() }
            Require ($regions.Count -eq 4 -and ($regions.currency -join ',') -ceq '0,1,2,3' -and
                $regions[3].flags -match '\bgold\b') 'Stock regional currency table and gold index.'
            $bill = @(Body $r 'BillFor')
            foreach ($field in 'rent','repair','sails','clean','deposit') {
                Require (@($bill | Where-Object { $_.OpCode.Name -ceq 'stfld' -and $_.Operand.Name -ceq $field }).Count -eq 1) "Return bill includes $field."
            }
            # Current sign identity, physical evidence and exact cash settlement come from
            # different native sources. Verify the actual release implementation, not a DTO.
            foreach ($member in 'Instance','root','boat') {
                Require (@($panel.Fields | Where-Object Name -ceq $member).Count -eq 1) "Read-only qualification: active sign $member."
            }
            $ret = @(Body $r 'Return')
            $settlement = @($ret | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq 'BillFor' })
            Require ($settlement.Count -eq 1 -and $settlement[0].Previous.OpCode.Name -ceq 'ldc.i4.0') 'Settlement bypasses cached PanelClean.'
            foreach ($fee in 'RepairFee','CleaningFee') {
                $site = @($bill | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.DeclaringType.FullName -ceq $r.FullName -and $_.Operand.Name -ceq $fee })
                Require ($site.Count -eq 1 -and $site[0].Next.OpCode.Name -ceq 'mul' -and
                    $site[0].Previous.Previous.Previous.Previous.OpCode.Name -ceq 'ldc.i4.2') "Twice the $fee on an actual return."
            }
            $sails = @($bill | Where-Object { $_.OpCode.Name -ceq 'stfld' -and $_.Operand.Name -ceq 'sails' })[0]
            Require ($sails.Previous.OpCode.Name -ceq 'mul.ovf' -and $sails.Previous.Previous.Previous.OpCode.Name -ceq 'ldc.i4.2') 'Checked twice the optional sail bill.'
            $total = @(Body ($m.GetType('EconomyOverhaul.Rentals/Bill')) 'get_Total')
            Require (($total.OpCode.Name -join ' ') -ceq 'ldarg.0 ldfld ldarg.0 ldfld add ldarg.0 ldfld add ldarg.0 ldfld add ldarg.0 ldfld sub ret' -and
                (@($total | Where-Object { $_.OpCode.Name -ceq 'ldfld' } | ForEach-Object {$_.Operand.Name}) -join ',') -ceq 'rent,repair,sails,clean,deposit') 'Actual return ledger: add all costs, subtract the deposit.'
            $clean = @(Body $r 'Clean')
            Require ((Calls $clean 'UnityEngine.Texture CleanableObject::GetCurrentDirtTex()') -and
                (Calls $clean 'System.Double EconomyOverhaul.RentalDirt::CleanShare(UnityEngine.Texture)') -and
                @($clean | Where-Object { $_.OpCode.Name -ceq 'ldc.r8' -and $_.Operand -eq 0.95 }).Count -eq 1) 'Real surface texture and native cleaning threshold, not a saved scalar.'
            $sailFee = @(Body ($m.GetType('EconomyOverhaul.SailDamageCompatibility')) 'RepairFee')
            Require ((Calls $sailFee 'System.Single Sail::GetSailPrice()') -and
                @($sailFee | Where-Object { $_.OpCode.Name -ceq 'ldfld' -and $_.Operand.FullName -ceq 'System.Single Sail::sailArea' }).Count -gt 0 -and
                @($sailFee | Where-Object { $_.OpCode.Name -ceq 'ldsfld' -and $_.Operand.Name -ceq 'share' }).Count -gt 0) 'Optional sail fee needs installed sail price, area and mod configuration.'
            $block = @(Body $r 'ReturnRefusal')
            Require ((Calls $block 'System.Collections.Generic.IEnumerable`1<EconomyOverhaul.BottomryLoan> EconomyOverhaul.Bottomry::On(System.Int32)') -and
                (Calls $block 'System.Boolean EconomyOverhaul.Rentals::Moored(PurchasableBoat)')) 'Return requires unpledged ship and native mooring.'
            $moored = @(Body $r 'Moored')
            $near = @($moored | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq 'NearBerth' })
            Require ((Calls $moored 'System.Boolean EconomyOverhaul.Rentals::AtHomeCleats(PurchasableBoat)') -and
                $near.Count -eq 1 -and $near[0].Previous.Operand -eq 25 -and (Calls $moored 'System.Boolean BoatMooringRopes::AnyRopeMoored()') -and
                (Calls $moored 'System.Boolean Anchor::IsSet()')) 'Native fallback is within 25m and physically held by rope or anchor.'
            $rate = @(Body $r 'Rate')
            Require (@($rate | Where-Object { $_.OpCode.Name -ceq 'ldfld' -and $_.Operand.FullName -ceq 'System.Single[] CurrencyMarket::currentPrices' }).Count -eq 1 -and
                @($rate | Where-Object { $_.OpCode.Name -ceq 'ldfld' -and $_.Operand.FullName -ceq 'System.Double[] EconomyOverhaul.FxState::rates' }).Count -eq 1) 'Price source is present native market, otherwise the spot-rate fallback.'
            $sync = @(Body ($m.GetType('EconomyOverhaul.Fx')) 'Sync')
            Require (@($sync | Where-Object { $_.OpCode.Name -ceq 'ldfld' -and $_.Operand.FullName -ceq 'System.Double[] EconomyOverhaul.FxState::smooth' -and
                $_.Next.Next.OpCode.Name -ceq 'ldelem.r8' -and $_.Next.Next.Next.OpCode.Name -ceq 'conv.r4' -and $_.Next.Next.Next.Next.OpCode.Name -ceq 'stelem.r4' }).Count -gt 0) 'Fx.Sync projects smoothed rates to float into currentPrices.'
            $pixels = @(Body ($m.GetType('EconomyOverhaul.RentalDirt')) 'CleanShare')
            Require (@($pixels | Where-Object { $_.OpCode.Name -ceq 'ldfld' -and $_.Operand.FullName -ceq 'System.Byte UnityEngine.Color32::a' -and
                $_.Next.Operand -eq 13 -and $_.Next.Next.OpCode.Name -in 'bgt','bgt.s' }).Count -eq 1) 'Cleaned pixels have alpha <= 13.'
            $adapter = $m.GetType('EconomyOverhaul.SailDamageCompatibility')
            Require (@($adapter.Fields | Where-Object Name -cin 'boatSails','fullArea','holeArea','share','warned').Count -eq 5) 'Optional native sail source, pricing and fault guards.'
            Require (@($adapter.NestedTypes | ForEach-Object {$_.Methods} | Where-Object { $_.HasBody -and $_.Name -clike '<Installed>*' -and
                (Calls $_.Body.Instructions 'System.Boolean Sail::IsInstalled()') }).Count -eq 1) 'Count only sails whose IsInstalled flag is true.'
            $day = @(Body $r 'AdvanceDay')
            Require (Calls $day 'System.Void EconomyOverhaul.Rentals::ChargeLoans(System.Int32)') 'Unpaid rental first settles vessel loans.'
            Require (@($day | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq 'ForcedEnd' }).Count -eq 1) 'Unpaid rental goes through native forced recovery.'
            Write-Output "EO $version rental metadata: $script:passed passed, 0 failed."
        } finally { $m.Dispose() }
    } finally { $stream.Dispose() }
}

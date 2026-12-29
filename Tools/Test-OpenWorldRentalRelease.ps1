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
            $day = @(Body $r 'AdvanceDay')
            Require (Calls $day 'System.Void EconomyOverhaul.Rentals::ChargeLoans(System.Int32)') 'Unpaid rental first settles vessel loans.'
            Require (@($day | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq 'ForcedEnd' }).Count -eq 1) 'Unpaid rental goes through native forced recovery.'
            Write-Output "EO $version rental metadata: $script:passed passed, 0 failed."
        } finally { $m.Dispose() }
    } finally { $stream.Dispose() }
}

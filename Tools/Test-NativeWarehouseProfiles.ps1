#requires -Version 7.0
<#
.SYNOPSIS
Matches the exact native warehouse ABI and normalized IL in the authorized
Sailwind 1.0.2 and 1.0.3 snapshots. Does not run Unity or edit the snapshots.
.PARAMETER SnapshotRoot
Directory containing 1.0.2-assembly/Managed and 1.0.3/Managed.
.PARAMETER CecilPath
Path to an existing trusted Mono.Cecil.dll (for example the local BepInEx copy).
.PARAMETER ShowMethodDigests
Prints the SHA-256 digests of matching normalized methods.
.NOTES
This checks managed implementation parity only, not live market state, asset
geometry, mod compatibility, or the server's admission decision.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $SnapshotRoot,
    [Parameter(Mandatory)] [string] $CecilPath,
    [switch] $ShowMethodDigests
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$inputs = @(
    @{ Version = '1.0.2'; Folder = '1.0.2-assembly'; Build = '27229928'
       Sha = '218C096056C1838AC54BD9FA1A059B8BDD83549FA5ED3D5060739BCB134C6EC4'
       Mvid = [Guid]'e49a7ee7-0714-42bd-9087-d7f424d2c13b' },
    @{ Version = '1.0.3'; Folder = '1.0.3'; Build = '27456040'
       Sha = '812A5CE320D8ACEC4E000467C263B8CC1C72D66895DD82A4180290EC8BA1883D'
       Mvid = [Guid]'4faf6eb3-f8f7-4713-af9c-79463d20a494' }
)
foreach ($s in $inputs) {
    $assemblyPath = Join-Path (Join-Path $SnapshotRoot $s.Folder) 'Managed/Assembly-CSharp.dll'
    $s.Path = (Resolve-Path -LiteralPath $assemblyPath).ProviderPath
    if ((Get-FileHash -LiteralPath $s.Path -Algorithm SHA256).Hash -cne $s.Sha) {
        throw "Unexpected Assembly-CSharp.dll hash for $($s.Version) / $($s.Build)."
    }
}

Add-Type -Path (Resolve-Path -LiteralPath $CecilPath).ProviderPath

function Get-TextDigest([string] $text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text))).Replace('-', '') }
    finally { $sha.Dispose() }
}

function Get-ExactConstant($value) {
    if ($null -eq $value) { return '<null>' }
    if ($value -is [single] -or $value -is [double]) {
        # The IEEE words preserve signed zero and do not round by culture.
        return $value.GetType().Name + ':' + [BitConverter]::ToString([BitConverter]::GetBytes($value))
    }
    if ($value -is [string]) { return 'String:' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($value)) }
    return $value.GetType().Name + ':' + [Convert]::ToString($value, [Globalization.CultureInfo]::InvariantCulture)
}

function Get-Index($indices, $instruction) {
    if ($null -eq $instruction) { return 'END' }
    return [string] $indices[$instruction.Offset]
}

function Get-MethodShape($method) {
    $shape = [Text.StringBuilder]::new()
    [void] $shape.AppendLine("$($method.FullName)|$($method.Attributes)|$($method.ImplAttributes)")
    if (-not $method.HasBody) { return $shape.ToString() }

    $body = $method.Body
    [void] $shape.AppendLine("InitLocals=$($body.InitLocals);MaxStack=$($body.MaxStackSize)")
    foreach ($local in $body.Variables) {
        [void] $shape.AppendLine("V$($local.Index):$($local.VariableType.FullName)")
    }
    $indices = @{}
    for ($i = 0; $i -lt $body.Instructions.Count; $i++) {
        $indices[$body.Instructions[$i].Offset] = $i
    }
    foreach ($instruction in $body.Instructions) {
        $op = $instruction.OpCode.Name
        $arg = $instruction.Operand
        if ($arg -is [Mono.Cecil.Cil.Instruction]) {
            $op = $op -replace '\.s$', ''
            $value = 'J' + (Get-Index $indices $arg)
        }
        elseif ($arg -is [Mono.Cecil.Cil.Instruction[]]) {
            $value = ($arg | ForEach-Object { 'J' + (Get-Index $indices $_) }) -join ','
        }
        elseif ($arg -is [Mono.Cecil.Cil.VariableDefinition]) { $value = "V$($arg.Index):$($arg.VariableType.FullName)" }
        elseif ($arg -is [Mono.Cecil.ParameterDefinition]) { $value = "P$($arg.Index):$($arg.ParameterType.FullName)" }
        elseif ($arg -is [Mono.Cecil.TypeReference]) { $value = "$($arg.Scope.Name):$($arg.FullName)" }
        elseif ($arg -is [Mono.Cecil.MemberReference]) { $value = "$($arg.DeclaringType.Scope.Name):$($arg.FullName)" }
        elseif ($arg -is [Mono.Cecil.CallSite]) { $value = $arg.FullName }
        else { $value = Get-ExactConstant $arg }
        [void] $shape.AppendLine("$op|$value")
    }
    foreach ($handler in $body.ExceptionHandlers) {
        $catch = if ($null -eq $handler.CatchType) { '-' } else { $handler.CatchType.FullName }
        $bounds = @($handler.TryStart, $handler.TryEnd, $handler.HandlerStart, $handler.HandlerEnd, $handler.FilterStart) |
            ForEach-Object { Get-Index $indices $_ }
        [void] $shape.AppendLine("EH|$($handler.HandlerType)|$catch|$($bounds -join ',')")
    }
    # Stable digests across hosts that use different output line endings.
    return $shape.ToString().Replace([string][char]13, '')
}

function Get-FieldShape($type) {
    return ($type.Fields | ForEach-Object {
        "$($_.FullName)|$($_.Attributes)|$(Get-ExactConstant $_.Constant)"
    }) -join [char]10
}

function Get-NestedTypes($type) {
    $type
    foreach ($child in $type.NestedTypes) { Get-NestedTypes $child }
}

function Compare-NativeType($old, $new, [string[]] $onlyMethods = @()) {
    $leftBase = if ($null -eq $old.BaseType) { '' } else { $old.BaseType.FullName }
    $rightBase = if ($null -eq $new.BaseType) { '' } else { $new.BaseType.FullName }
    if ($old.FullName -cne $new.FullName -or $old.Attributes -ne $new.Attributes -or
        $leftBase -cne $rightBase -or (Get-FieldShape $old) -cne (Get-FieldShape $new)) {
        throw "Native type or field ABI differs: $($old.FullName)."
    }

    $left = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $right = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($method in $old.Methods) {
        if ($onlyMethods.Count -eq 0 -or $onlyMethods -ccontains $method.Name) { $left.Add($method.FullName, $method) }
    }
    foreach ($method in $new.Methods) {
        if ($onlyMethods.Count -eq 0 -or $onlyMethods -ccontains $method.Name) { $right.Add($method.FullName, $method) }
    }
    foreach ($name in $onlyMethods) {
        if (-not (($left.Values | ForEach-Object Name) -ccontains $name)) {
            throw "Required native dependency missing: $($old.FullName)::$name."
        }
    }
    if ($left.Count -ne $right.Count) { throw "Native method count differs: $($old.FullName)." }
    foreach ($signature in $left.Keys | Sort-Object -CaseSensitive) {
        if (-not $right.ContainsKey($signature)) { throw "Native signature missing: $signature." }
        $leftShape = Get-MethodShape $left[$signature]
        $rightShape = Get-MethodShape $right[$signature]
        $digest = Get-TextDigest $leftShape
        if ($leftShape -cne $rightShape) {
            $changed = Get-TextDigest $rightShape
            throw "Native IL differs: $signature ($digest vs $changed)."
        }
        if ($ShowMethodDigests) { Write-Host "$digest  $signature" }
    }
    Write-Host "PASS $($old.FullName): $($left.Count) matching methods; field ABI matches."
    return $left.Count
}

$reader = [Mono.Cecil.ReaderParameters]::new()
$reader.InMemory = $true
$assemblies = @()
try {
    foreach ($s in $inputs) {
        $assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($s.Path, $reader)
        $assemblies += $assembly
        if ($assembly.MainModule.Mvid -ne $s.Mvid) { throw "Unexpected module identity: $($s.Version)." }
        Write-Host "Pinned Sailwind $($s.Version) / $($s.Build): $($s.Sha)"
    }
    $leftModule = $assemblies[0].MainModule
    $rightModule = $assemblies[1].MainModule
    $oldRefs = ($leftModule.AssemblyReferences | ForEach-Object FullName | Sort-Object -CaseSensitive) -join '|'
    $newRefs = ($rightModule.AssemblyReferences | ForEach-Object FullName | Sort-Object -CaseSensitive) -join '|'
    if ($oldRefs -cne $newRefs) { throw 'Managed reference assembly identities differ.' }

    $core = @('EconomyUI', 'EconomyUIButton', 'EconomyUIGoodsOrder', 'EconomyUIReceiptScribe',
        'IslandMarket', 'IslandMarketWarehouseArea', 'CurrencyMarket')
    $total = 0
    foreach ($name in $core) {
        $a = $leftModule.GetType($name); $b = $rightModule.GetType($name)
        if ($null -eq $a -or $null -eq $b) { throw "Missing native type: $name." }
        $oldTypes = @(Get-NestedTypes $a); $newTypes = @(Get-NestedTypes $b)
        if ($oldTypes.Count -ne $newTypes.Count) { throw "Native nested types differ: $name." }
        foreach ($type in $oldTypes) {
            $pair = @($newTypes | Where-Object FullName -CEQ $type.FullName)
            if ($pair.Count -ne 1) { throw "Missing nested type: $($type.FullName)." }
            $total += Compare-NativeType $type $pair[0]
        }
    }

    $dependencies = [ordered]@{
        Currency = @(); PortRegion = @()
        PrefabsDirectory = @('GoodToItemIndex', 'ItemToGoodIndex', 'GetItem', 'GetGood')
        Good = @('RegisterAsMissionless', 'GetMissionIndex')
        ShipItem = @('GetCurrentInventorySlot', 'GetItemRigidbody', 'DestroyItem')
        SaveablePrefab = @('RegisterToSave', 'GetParentObject')
        ItemRigidbody = @('GetCurrentInventorySlot', 'GetCurrentBox')
        ShipItemCrate = @('GetContainedPrefab')
    }
    foreach ($name in $dependencies.Keys) {
        $a = $leftModule.GetType($name); $b = $rightModule.GetType($name)
        if ($null -eq $a -or $null -eq $b) { throw "Missing native dependency: $name." }
        $total += Compare-NativeType $a $b $dependencies[$name]
    }
    Write-Host "PASS: $total matching managed methods across the pinned warehouse implementation and selected dependencies."
}
finally {
    foreach ($assembly in $assemblies) { $assembly.Dispose() }
}

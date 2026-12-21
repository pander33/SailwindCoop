#requires -Version 7.2
<#
.SYNOPSIS
    Read-only Solo save reference precheck for Sailwind 1.0.5.
.DESCRIPTION
    Inspects the stock slot writer and loader with a trusted local Mono.Cecil.
    A pass records the observed contract, not approval of any projection or export.
    No game assembly is loaded for execution; no saves, profiles or assets are opened.
.EXAMPLE
    pwsh -NoProfile -File Tools/Test-SoloExportNativeReference.ps1 -GameDir 'X:\SailwindReferences'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameDir,
    [string]$CecilPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Need($condition, [string]$reason) {
    if (!$condition) { throw $reason }
}

function NativeMethod($type, [string]$name, [string[]]$parameters = @()) {
    $want = $parameters -join ','
    $methods = @($type.Methods | Where-Object {
        $actual = ($_.Parameters | ForEach-Object { $_.ParameterType.FullName }) -join ','
        $_.Name -ceq $name -and $actual -ceq $want
    })
    Need ($methods.Count -eq 1 -and $methods[0].HasBody) "Missing unique native body: $($type.FullName)::$name($want)"
    return $methods[0]
}

function FindCall($method, [string]$target) {
    $method.Body.Instructions | Where-Object {
        $_.OpCode.FlowControl -eq 'Call' -and $_.Operand -is [Mono.Cecil.MethodReference] -and
        $_.Operand.FullName -ceq $target
    }
}

function FindField($method, [string]$opcode, [string]$field) {
    $method.Body.Instructions | Where-Object {
        $_.OpCode.Name -ceq $opcode -and $_.Operand -is [Mono.Cecil.FieldReference] -and
        $_.Operand.FullName -ceq $field
    }
}

$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
if (!$CecilPath) { $CecilPath = Join-Path $GameDir 'BepInEx/core/Mono.Cecil.dll' }
$path = Join-Path $GameDir 'Sailwind_Data/Managed/Assembly-CSharp.dll'
$digest105 = '3721A35947D2EA75803A34D3E8F02A723E85BBD7EE191A3F7C19AF2FCCFFEB71'
$mvid105 = [Guid]'2327da23-1c21-44fb-81e4-e9fab92b4c69'
$stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
    Need ($digest -ceq $digest105) 'This is not the audited Sailwind 1.0.5 Steam build 27539301 assembly.'
    $stream.Position = 0
    Add-Type -Path (Resolve-Path -LiteralPath $CecilPath).Path
    $assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($stream)
    try {
        $module = $assembly.MainModule
        Need ($module.Mvid -eq $mvid105) 'Unexpected Sailwind 1.0.5 module ID.'
        $manager = $module.GetType('SaveLoadManager')
        $slots = $module.GetType('SaveSlots')
        $save = NativeMethod $manager 'SaveGame' @('System.Boolean')
        $doSave = NativeMethod $manager 'DoSaveGame' @('System.Boolean')
        $state = @($doSave.CustomAttributes | Where-Object {
            $_.AttributeType.FullName -ceq 'System.Runtime.CompilerServices.IteratorStateMachineAttribute'
        })
        Need ($save.IsPublic -and $doSave.IsPrivate -and $state.Count -eq 1 -and
            @(FindCall $save $doSave.FullName).Count -eq 1 -and
            @(FindCall $save 'UnityEngine.Coroutine UnityEngine.MonoBehaviour::StartCoroutine(System.Collections.IEnumerator)').Count -eq 1) 'Unexpected native save entry path.'
        $stepType = $module.GetType($state[0].ConstructorArguments[0].Value.FullName)
        $step = NativeMethod $stepType 'MoveNext'
        $formatter = 'System.Runtime.Serialization.Formatters.Binary.BinaryFormatter'
        $serialize = "System.Void $formatter::Serialize(System.IO.Stream,System.Object)"
        $types = $module.GetTypes()
        $callers = @(
            foreach ($type in $types) {
                foreach ($method in $type.Methods) {
                    if ($method.HasBody -and @(FindCall $method $serialize).Count -gt 0) { $method.FullName }
                }
            }
        )
        Need ($callers.Count -eq 1 -and $callers[0] -ceq $step.FullName -and
            $step.Body.Variables.VariableType.FullName -ccontains 'SaveContainer') 'Expected only the live iterator to serialize the native DTO.'
        $containerMethods = @(
            foreach ($type in $types) {
                foreach ($method in $type.Methods) {
                    $parameters = @($method.Parameters | ForEach-Object { $_.ParameterType.FullName })
                    if ($method.ReturnType.FullName -ceq 'SaveContainer' -or
                        $parameters -ccontains 'SaveContainer' -or
                        $parameters -ccontains 'SaveContainer&') { $method.FullName }
                }
            }
        )
        Need ($containerMethods.Count -eq 1 -and $containerMethods[0] -ceq
            'System.Void SaveLoadManager::LoadNeeds(SaveContainer)') 'Unexpected separate native method passing a save DTO.'
        $order = @(
            'System.Void SaveLoadManager::SaveModData()'
            'System.Void SaveSlots::PushBackups()'
            'System.String SaveSlots::GetCurrentSavePath()'
            'System.IO.FileStream System.IO.File::Create(System.String)'
            $serialize
        )
        $last = -1
        foreach ($target in $order) {
            $call = @(FindCall $step $target)
            Need ($call.Count -eq 1 -and $call[0].Offset -gt $last) "Native write sequence changed at $target"
            $last = $call[0].Offset
        }
        $currentPathCall = FindCall $step 'System.String SaveSlots::GetCurrentSavePath()'
        Need ($currentPathCall.Next.Operand.FullName -ceq 'System.IO.FileStream System.IO.File::Create(System.String)') 'Native writer no longer opens the actual current slot.'
        $backups = NativeMethod $slots 'PushBackups'
        $savePath = NativeMethod $slots 'GetCurrentSavePath'
        $explicitPath = NativeMethod $slots 'GetSlotSavePath' @('System.Int32')
        Need (@(FindCall $backups 'System.Void System.IO.File::Delete(System.String)').Count -gt 0 -and
            @(FindCall $backups 'System.Void System.IO.File::Move(System.String,System.String)').Count -gt 0 -and
            @(FindField $savePath 'ldsflda' 'System.Int32 SaveSlots::currentSlot').Count -eq 1 -and
            @(FindCall $explicitPath 'System.String UnityEngine.Application::get_persistentDataPath()').Count -eq 1) 'Unexpected slot path or backup effect.'
        Write-Output 'PASS: sole native serializer call rotates real slot backups and uses File.Create; no detached native writer found.'

        $load = NativeMethod $manager 'LoadGame' @('System.Int32')
        foreach ($target in @(
            'System.String SaveSlots::GetCurrentSavePath()'
            'System.String SaveSlots::GetBackupPath(System.Int32,System.Int32)'
            "System.Object $formatter::Deserialize(System.IO.Stream)"
            'System.Void SaveableObject::Load(SaveObjectData)'
            'System.Void SaveablePrefab::Load(SavePrefabData)'
            'System.Void SaveLoadManager::LoadModData()'
        )) {
            Need (@(FindCall $load $target).Count -gt 0) "Missing native loading dependency: $target"
        }
        $containerCtor = NativeMethod ($module.GetType('SaveContainer')) '.ctor'
        $demand = 'System.Int32[][] SaveContainer::portDemands'
        $demandLength = @(FindField $load 'ldfld' $demand | Where-Object { $_.Next.OpCode.Name -ceq 'ldlen' })
        $priceLength = @(FindField $load 'ldfld' 'PriceReport[][] SaveContainer::marketsKnownPrices' | Where-Object {
            $_.Next.Next.OpCode.Name -ceq 'ldelem.ref' -and $_.Next.Next.Next.OpCode.Name -ceq 'ldlen'
        })
        Need ($demandLength.Count -eq 1 -and $priceLength.Count -eq 1 -and
            @(FindField $containerCtor 'stfld' $demand).Count -eq 0) 'Native demand/market load shape changed.'
        Write-Output 'PASS: LoadGame applies to live slots and scene; a new SaveContainer does not initialize portDemands used by the loader.'

        $objectLoad = NativeMethod ($module.GetType('SaveableObject')) 'Load' @('SaveObjectData')
        $moor = @(FindField $objectLoad 'ldfld' 'GPButtonDockMooring[] Moorings::moorings')
        Need ($moor.Count -eq 1 -and $moor[0].Next.Next.Operand.FullName -ceq 'System.Single SaveObjectData::extraValue' -and
            $moor[0].Next.Next.Next.OpCode.Name -ceq 'conv.i4' -and
            $moor[0].Next.Next.Next.Next.OpCode.Name -ceq 'ldelem.ref' -and
            @(FindCall $objectLoad 'System.Void PickupableBoatMooringRope::MoorTo(GPButtonDockMooring)').Count -eq 1 -and
            @(FindCall $objectLoad 'System.Void Anchor::OnLoad(System.Boolean,System.Single)').Count -eq 1) 'Native attachment load shape changed.'
        Write-Output 'PASS: active ropes use the persisted native mooring index; anchors use the native object data.'
    }
    finally { $assembly.Dispose() }
}
finally { $stream.Dispose() }

Write-Output '3 read-only checks passed. Solo export is still closed; real 1.0.5 scene projection and acceptance are not proven.'

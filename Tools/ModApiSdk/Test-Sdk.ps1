[CmdletBinding()]
param([string]$GameDir, [switch]$Json)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$issues = [Collections.Generic.List[object]]::new()
function Add-Issue([string]$Code, [string]$Path, [string]$Message) {
    $issues.Add([ordered]@{ code = $Code; file = $Path; message = $Message })
}
$manifestPath = Join-Path $PSScriptRoot 'sdk-manifest.json'
$versions = $null
$manifest = $null
try {
    $manifest = [IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json -AsHashtable
    if ($manifest.schema -ne 1 -or $manifest.files -isnot [System.Collections.IDictionary]) { throw 'Unknown SDK manifest schema.' }
    $versions = $manifest.versions
} catch {
    $manifest = $null
    Add-Issue 'MANIFEST_INVALID' 'sdk-manifest.json' 'Extract a fresh SDK archive before running this checker.'
}

$required = @(
    'LICENSE',
    'README.md',
    'AUTHOR-GUIDE.md',
    'VESSEL-ITEM-FIXTURES.md',
    'VERSIONS.md',
    'CoopModBridge.cs',
    'New-WorldContentManifest.ps1',
    'Test-WorldPorts.ps1',
    'Samples/MapPorts/port-berths.override.json',
    'Test-Sdk.ps1',
    'ClientStarter/SailwindModStarter.cs',
    'ClientStarter/SailwindModStarter.csproj',
    'ServerPluginTemplate/MySailwindPlugin.cs',
    'ServerPluginTemplate/MySailwindPlugin.csproj',
    'ServerPluginTemplate/MySailwindPlugin.plugin.json',
    'ServerPluginTemplate/README.md',
    'Samples/LanternCrate/LanternCrate.csproj',
    'Samples/LanternCrate/LanternPlugin.cs',
    'Samples/LanternCrate/README.md',
    'Samples/LanternCrate/world-content.v1.json',
    'Samples/OpenWorldSample/OpenWorldSample.csproj',
    'Samples/OpenWorldSample/BoundItemTimers.cs',
    'Samples/OpenWorldSample/BoundWorldCounters.cs',
    'Samples/OpenWorldSample/OpenWorldPlugin.cs',
    'Samples/OpenWorldSample/SavedWorldActions.cs',
    'Samples/OpenWorldSample/SavedActionsFile.cs',
    'Samples/OpenWorldSample/README.md',
    'Samples/DeckMechanicSample/DeckMechanicSample.csproj',
    'Samples/DeckMechanicSample/DeckMechanicPlugin.cs',
    'Samples/DeckMechanicSample/README.md',
    'Samples/ServerCompanionSample/ServerCompanionSample.csproj',
    'Samples/ServerCompanionSample/ServerCompanionPlugin.cs',
    'Samples/ServerCompanionSample/ServerCompanionSample.plugin.json',
    'Samples/ServerCompanionSample/README.md',
    'ref/net10.0/SailwindCoop.Server.Contracts.dll'
)
if ($manifest) {
    foreach ($path in $required) {
        $fullPath = Join-Path $PSScriptRoot $path
        if (!$manifest.files.Contains($path)) {
            Add-Issue 'MANIFEST_FILE_MISSING' $path 'File has no checksum in the SDK manifest.'
        } elseif (!(Test-Path -LiteralPath $fullPath -PathType Leaf)) {
            Add-Issue 'SDK_FILE_MISSING' $path 'This file is missing from the extracted SDK.'
        } elseif ((Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash -ine $manifest.files[$path]) {
            Add-Issue 'SDK_HASH_MISMATCH' $path 'The file differs from the original SDK. Verify a fresh copy before modifying templates.'
        }
    }
    foreach ($path in $manifest.files.Keys) {
        if ($path -cnotin $required) {
            Add-Issue 'MANIFEST_FILE_UNEXPECTED' '' 'The manifest contains an unknown file entry.'
        }
    }
}

if (!$GameDir) { $GameDir = $env:SAILWIND_GAME_DIR }
if ($GameDir) {
    foreach ($path in @('BepInEx/core/BepInEx.dll', 'Sailwind_Data/Managed/UnityEngine.dll',
            'Sailwind_Data/Managed/UnityEngine.CoreModule.dll', 'Sailwind_Data/Managed/UnityEngine.PhysicsModule.dll',
            'Sailwind_Data/Managed/Assembly-CSharp.dll', 'Sailwind_Data/Managed/netstandard.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $GameDir $path) -PathType Leaf)) {
            Add-Issue 'GAME_REFERENCE_MISSING' $path 'Point GameDir at a local Sailwind install with BepInEx 5.'
        }
    }
}

$ok = $issues.Count -eq 0
if ($Json) {
    [ordered]@{ schema = 1; ok = $ok; versions = $versions; localGameChecked = [bool]$GameDir; issues = $issues.ToArray() } | ConvertTo-Json -Depth 8
} elseif ($ok) {
    Write-Output 'SDK checks passed. This is not a live game or server compatibility test.'
} else {
    foreach ($issue in $issues) {
        Write-Output ('{0}: {1} {2}' -f $issue.code, $issue.file, $issue.message)
    }
}
if (!$ok) { exit 1 }

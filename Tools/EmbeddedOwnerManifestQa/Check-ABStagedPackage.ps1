# Private staged-input check for two disposable Unity QA copies, not a launcher.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Run,
    [Parameter(Mandatory)][string]$ChildTempRoot,
    [Parameter(Mandatory)][string]$PayloadManifestSha256
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $PSVersionTable.PSVersion.Major -lt 7) { throw 'This staged QA check requires PowerShell 7 on Windows.' }
if ($Run -cnotmatch '\A[0-9a-f]{32}\z' -or $Run -eq ('0' * 32) -or
    $PayloadManifestSha256 -notmatch '\A[a-f0-9]{64}\z') {
    throw 'An exact nonzero QA run ID and externally reviewed manifest SHA-256 are required.'
}

function Get-LocalScratchPath([string]$Path) {
    if ($Path -notmatch '\A[A-Za-z]:[\\/]') { throw 'QA TEMP must be a local absolute path.' }
    $full = [IO.Path]::GetFullPath($Path)
    $drive = [IO.Path]::GetPathRoot($full)
    $root = $full.TrimEnd([char[]]@('\', '/'))
    if ($root.Length -le $drive.Length -or [IO.DriveInfo]::new($drive).DriveType -ne [IO.DriveType]::Fixed) {
        throw 'QA TEMP must be a directory below a fixed local drive.'
    }
    return $root
}
$effectiveTemp = Get-LocalScratchPath ([IO.Path]::GetTempPath())
foreach ($declared in @($env:TEMP, $env:TMP, $ChildTempRoot)) {
    if (![string]::Equals((Get-LocalScratchPath $declared), $effectiveTemp, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Supervisor TEMP/TMP/GetTempPath and the planned child TEMP must agree.'
    }
}
. (Join-Path $PSScriptRoot 'Import-StagedInputHandle.ps1')
$runRoot = [IO.Path]::Combine($effectiveTemp, 'SailwindCoop.UnityQA', $Run)
$company = 'Raw Lion Workshop'
$pluginPrefix = 'BepInEx/plugins/'
$appRelative = 'Sailwind_Data/app.info'
$required = @('SailwindCoop/SailwindCoop.dll', 'SailwindCoop/LiteNetLib.dll')
$allowedCommon = $required + @(
    'SailwindCoop/Facepunch.Steamworks.Win64.dll', 'SailwindCoop/steam_api64.dll',
    'SailwindCoop/sounds/landho.wav', 'SailwindCoop/native/sailwind_opus.dll',
    'SailwindCoop/native/sailwind_rnnoise.dll', 'SailwindCoopDevConsole/SailwindCoopDevConsole.dll'
)
$ownerWitness = 'EmbeddedOwnerManifestQa/SailwindCoop.EmbeddedOwnerManifestQa.dll'
$inputs = [Collections.Generic.List[IO.FileStream]]::new()

function Assert-RegularPath([string]$Path, [bool]$Directory) {
    $expectedDirectory = $Directory
    for ($entry = [IO.FileInfo]::new($Path); $null -ne $entry;) {
        $attrs = [IO.File]::GetAttributes($entry.FullName)
        if (($attrs -band [IO.FileAttributes]::ReparsePoint) -or
            [bool]($attrs -band [IO.FileAttributes]::Directory) -ne $expectedDirectory) {
            throw 'Unexpected path kind or alias in the staged QA input.'
        }
        $entry = if ($entry -is [IO.FileInfo]) { $entry.Directory } else { $entry.Parent }
        $expectedDirectory = $true
    }
}

function Open-ReviewedFile([string]$Path, [long]$Maximum, [string]$Sha256) {
    Assert-RegularPath $Path $false
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        Assert-RegularPath $Path $false
        [SailwindCoop.Tools.EmbeddedOwnerQa.StagedInputHandle]::RequireSingleNamedFile($stream.SafeFileHandle, $Path)
        if ($stream.Length -lt 1 -or $stream.Length -gt $Maximum) { throw 'Staged QA file size refused.' }
        if ($Sha256) {
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
            finally { $sha.Dispose() }
            if ($actual -ine $Sha256) { throw 'Staged QA input differs from its reviewed SHA-256.' }
            $stream.Position = 0
        }
        $inputs.Add($stream)
        return ,$stream
    }
    catch { $stream.Dispose(); throw }
}

function Read-BoundedUtf8([IO.FileStream]$Stream) {
    [SailwindCoop.Tools.EmbeddedOwnerQa.StagedInputHandle]::RequireSingleNamedFile($Stream.SafeFileHandle, $Stream.Name)
    $reader = [IO.StreamReader]::new($Stream, [Text.UTF8Encoding]::new($false, $true), $false, 4096, $true)
    try { return $reader.ReadToEnd() }
    finally { $reader.Dispose() }
}

function Assert-PluginInventory([string]$Base, $Pins) {
    $expectedDirs = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($rel in $Pins.Keys) {
        $slash = $rel.LastIndexOf('/')
        while ($slash -ge 0) {
            [void]$expectedDirs.Add($rel.Substring(0, $slash))
            $slash = $rel.Substring(0, $slash).LastIndexOf('/')
        }
    }
    $found = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    function VisitDirectory([string]$Path, [string]$Prefix) {
        Assert-RegularPath $Path $true
        foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($Path)) {
            $attrs = [IO.File]::GetAttributes($entry)
            if ($attrs -band [IO.FileAttributes]::ReparsePoint) { throw 'Staged QA plugin alias refused.' }
            $rel = $Prefix + [IO.Path]::GetFileName($entry)
            if ($attrs -band [IO.FileAttributes]::Directory) {
                if (!$expectedDirs.Contains($rel)) { throw 'Unexpected staged QA plugin directory.' }
                VisitDirectory $entry ($rel + '/')
            } elseif (!$Pins.ContainsKey($rel) -or !$found.Add($rel)) {
                throw 'Unexpected staged QA plugin file.'
            }
        }
    }
    VisitDirectory $Base ''
    if ($found.Count -ne $Pins.Count) { throw 'A reviewed QA plugin file is missing.' }
}

try {
    $manifestPath = [IO.Path]::Combine($runRoot, 'approved-inputs.json')
    $manifestInput = Open-ReviewedFile $manifestPath 1MB $PayloadManifestSha256
    # This is the existing A-side path/sha256 inventory. Unlike the A-only
    # launcher, this check never opens inventoried native game/core binaries.
    $json = [Text.Json.JsonDocument]::Parse((Read-BoundedUtf8 $manifestInput))
    $common = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $ownerOnly = ''
    $appPinA = ''
    try {
        $rows = $json.RootElement
        if ($rows.ValueKind -ne [Text.Json.JsonValueKind]::Array -or
            $rows.GetArrayLength() -lt 1 -or $rows.GetArrayLength() -gt 4096) {
            throw 'Invalid reviewed QA manifest inventory.'
        }
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($row in $rows.EnumerateArray()) {
            if ($row.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'Invalid QA manifest row.' }
            $fields = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
            foreach ($field in $row.EnumerateObject()) {
                if ($field.Name -cnotin @('path','sha256') -or $field.Value.ValueKind -ne [Text.Json.JsonValueKind]::String -or
                    !$fields.TryAdd($field.Name, $field.Value.GetString())) { throw 'Invalid or duplicate QA manifest field.' }
            }
            $rel = $fields['path']
            $pin = $fields['sha256']
            if ($rel -notmatch '\A[^:/\\\p{C}]+(?:/[^:/\\\p{C}]+)*\z' -or ($rel -split '/') -contains '.' -or
                ($rel -split '/') -contains '..' -or $pin -notmatch '\A[a-f0-9]{64}\z' -or !$seen.Add($rel)) {
                throw 'Invalid or duplicate reviewed QA manifest path or SHA-256.'
            }
            if ($rel -ceq $appRelative) { $appPinA = $pin }
            if (!$rel.StartsWith($pluginPrefix, [StringComparison]::OrdinalIgnoreCase)) { continue }
            if (!$rel.StartsWith($pluginPrefix, [StringComparison]::Ordinal)) { throw 'Noncanonical QA plugin path.' }
            $plugin = $rel.Substring($pluginPrefix.Length)
            if ($plugin -ceq $ownerWitness) { $ownerOnly = $pin; continue }
            if ($plugin -cnotin $allowedCommon) { throw 'The reviewed manifest includes an unexpected QA plugin.' }
            $common.Add($plugin, $pin)
        }
    }
    finally { $json.Dispose() }
    if (!$appPinA -or @($required | Where-Object { !$common.ContainsKey($_) }).Count -ne 0) {
        throw 'Missing reviewed A app.info or shared Co-op package pins.'
    }

    $verified = @{}
    foreach ($tag in @('A','B')) {
        $game = [IO.Path]::Combine($runRoot, 'client' + $tag)
        $app = [IO.Path]::Combine($game, $appRelative)
        $appPin = if ($tag -ceq 'A') { $appPinA } else { '' }
        $appStream = Open-ReviewedFile $app 512 $appPin
        $expectedApp = '\A' + [regex]::Escape($company) + '\r?\nSailwindCoopUnityQA_' + $Run + '_' + $tag + '(?:\r?\n)?\z'
        if ((Read-BoundedUtf8 $appStream) -cnotmatch $expectedApp) { throw "Staged QA app.info has the wrong $tag product." }

        $pins = [Collections.Generic.Dictionary[string,string]]::new($common, [StringComparer]::Ordinal)
        if ($tag -ceq 'A' -and $ownerOnly) { $pins.Add($ownerWitness, $ownerOnly) }
        $plugins = [IO.Path]::Combine($game, 'BepInEx', 'plugins')
        Assert-PluginInventory $plugins $pins
        foreach ($rel in $pins.Keys) {
            $null = Open-ReviewedFile ([IO.Path]::Combine($plugins, $rel)) 64MB $pins[$rel]
        }
        $verified[$tag] = @{ Directory = $plugins; Pins = $pins }
    }
    foreach ($tag in @('A','B')) {
        Assert-PluginInventory $verified[$tag].Directory $verified[$tag].Pins
    }

    # Successful observation is not a launch token or an input lease for a later process.
    [pscustomobject]@{
        Mode = 'read-only-ab-package-preflight'
        Launchable = $false
        AppInfoRolesMatch = $true
        SharedPluginFiles = $common.Count
        OwnerOnlyWitness = [bool]$ownerOnly
    }
}
finally { foreach ($input in $inputs) { $input.Dispose() } }

<#
.SYNOPSIS
  Captures Sailwind managed DLLs + decompiled C# sources and compares snapshots across game updates.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File Tools/game-snapshot.ps1 -Capture -Label 0.41.1
  powershell -NoProfile -ExecutionPolicy Bypass -File Tools/game-snapshot.ps1 -Diff -From 0.41.1 -To 1.0
#>
param(
    [switch]$Capture,
    [switch]$Diff,
    [string]$Label,
    [string]$From,
    [string]$To,
    [string]$GameDir = "D:\SteamLibrary\steamapps\common\Sailwind",
    [string]$SnapshotRoot,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrEmpty($SnapshotRoot)) {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $SnapshotRoot = Join-Path $repoRoot "bin\GameSnapshots"
}

function Test-ValidLabel {
    param([string]$Value, [string]$ParamName)
    if ([string]::IsNullOrWhiteSpace($Value)) {
        throw "Parameter -$ParamName is required."
    }
    if ($Value -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$') {
        throw "Parameter -$ParamName ('$Value') must start with a letter or digit and may only contain letters, digits, '.', '_' and '-'."
    }
}

function Resolve-ChildDir {
    param([string]$Root, [string]$Child)
    $fullRoot = [System.IO.Path]::GetFullPath($Root).TrimEnd('\', '/')
    $prefix = $fullRoot + [System.IO.Path]::DirectorySeparatorChar
    $fullChild = [System.IO.Path]::GetFullPath((Join-Path $fullRoot $Child))
    if (-not $fullChild.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Resolved path '$fullChild' escapes root '$fullRoot'."
    }
    return $fullChild
}

function Write-Utf8NoBom {
    param([string]$Path, [string]$Content)
    $parent = Split-Path -Parent $Path
    if (-not [string]::IsNullOrEmpty($parent) -and -not (Test-Path $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    $encoding = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Content, $encoding)
}

function Get-Sha256Hex {
    param([string]$Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($Path)
        try {
            $hashBytes = $sha.ComputeHash($stream)
            return ([System.BitConverter]::ToString($hashBytes)).Replace("-", "")
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $sha.Dispose()
    }
}

function Get-SourceHashMap {
    param([string]$RootDir)
    $map = @{}
    if (-not (Test-Path $RootDir)) {
        return $map
    }
    $fullRoot = [System.IO.Path]::GetFullPath($RootDir).TrimEnd('\', '/')
    $files = Get-ChildItem -Path $fullRoot -Filter '*.cs' -Recurse -File
    foreach ($file in $files) {
        $rel = $file.FullName.Substring($fullRoot.Length).TrimStart('\', '/').Replace('\', '/')
        $map[$rel] = Get-Sha256Hex -Path $file.FullName
    }
    return $map
}

function Invoke-Capture {
    Test-ValidLabel -Value $Label -ParamName "Label"

    $ilspy = Get-Command ilspycmd -ErrorAction SilentlyContinue
    if ($null -eq $ilspy) {
        throw "ilspycmd was not found on PATH. Install ICSharpCode.Decompiler CLI (ilspycmd) first."
    }

    $managedDir = Join-Path $GameDir "Sailwind_Data\Managed"
    $mainDll = Join-Path $managedDir "Assembly-CSharp.dll"
    if (-not (Test-Path $mainDll)) {
        throw "Required game assembly not found: $mainDll"
    }

    $dest = Resolve-ChildDir -Root $SnapshotRoot -Child $Label
    if ((Test-Path -LiteralPath $dest) -and (-not $Force)) {
        throw "Snapshot '$Label' already exists at '$dest'. Pass -Force to overwrite."
    }

    $stage = Resolve-ChildDir -Root $SnapshotRoot -Child (".staging-$Label-" + [Guid]::NewGuid().ToString("N"))
    $stageManaged = Join-Path $stage "Managed"
    $stageSrc = Join-Path $stage "src"

    $unityInfo = $null
    $dllRecords = New-Object System.Collections.ArrayList
    $sourceCounts = [ordered]@{}

    try {
        New-Item -ItemType Directory -Path $stageManaged -Force | Out-Null
        New-Item -ItemType Directory -Path $stageSrc -Force | Out-Null

        $unityPath = Join-Path $GameDir "UnityPlayer.dll"
        if (Test-Path $unityPath) {
            $uFile = Get-Item -LiteralPath $unityPath
            $uVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($unityPath)
            $unityInfo = [ordered]@{
                name             = "UnityPlayer.dll"
                fileVersion      = $uVer.FileVersion
                productVersion   = $uVer.ProductVersion
                length           = [long]$uFile.Length
                lastWriteTimeUtc = $uFile.LastWriteTimeUtc.ToString("o")
                sha256           = Get-Sha256Hex -Path $unityPath
            }
        }
        else {
            Write-Warning "UnityPlayer.dll not found at $unityPath"
        }

        $dllSpecs = @(
            @{ Name = "Assembly-CSharp.dll"; Required = $true },
            @{ Name = "Assembly-CSharp-firstpass.dll"; Required = $false },
            @{ Name = "Crest.dll"; Required = $false },
            @{ Name = "Oculus.VR.dll"; Required = $false }
        )

        foreach ($spec in $dllSpecs) {
            $dllName = $spec.Name
            $srcDll = Join-Path $managedDir $dllName
            if (-not (Test-Path $srcDll)) {
                if ($spec.Required) {
                    throw "Required DLL missing: $srcDll"
                }
                Write-Warning "Optional DLL missing, skipping: $srcDll"
                continue
            }
            $dstDll = Join-Path $stageManaged $dllName
            Copy-Item -LiteralPath $srcDll -Destination $dstDll -Force
            $fi = Get-Item -LiteralPath $dstDll
            [void]$dllRecords.Add([ordered]@{
                name             = $dllName
                length           = [long]$fi.Length
                lastWriteTimeUtc = $fi.LastWriteTimeUtc.ToString("o")
                sha256           = Get-Sha256Hex -Path $dstDll
            })
        }

        $decompileTargets = @("Assembly-CSharp.dll", "Crest.dll", "Oculus.VR.dll")
        foreach ($dllName in $decompileTargets) {
            $srcDll = Join-Path $managedDir $dllName
            if (-not (Test-Path $srcDll)) {
                continue
            }
            $folderName = [System.IO.Path]::GetFileNameWithoutExtension($dllName)
            $outDir = Join-Path $stageSrc $folderName
            New-Item -ItemType Directory -Path $outDir -Force | Out-Null

            Write-Host "Decompiling $dllName -> $outDir ..."
            & ilspycmd --disable-updatecheck --nested-directories -p -r $managedDir -o $outDir $srcDll
            if ($LASTEXITCODE -ne 0) {
                throw "ilspycmd failed with exit code $LASTEXITCODE while decompiling $dllName"
            }
            Get-ChildItem -Path $outDir -Filter '*.csproj' -File | Remove-Item -Force
            $csCount = @(Get-ChildItem -Path $outDir -Filter '*.cs' -Recurse -File).Count
            $sourceCounts[$folderName] = $csCount
        }

        $manifest = [ordered]@{
            label            = $Label
            capturedUtc      = [DateTime]::UtcNow.ToString("o")
            gameDir          = $GameDir
            unityPlayer      = $unityInfo
            dlls             = @($dllRecords)
            sourceFileCounts = $sourceCounts
        }

        $manifestPath = Join-Path $stage "manifest.json"
        $json = $manifest | ConvertTo-Json -Depth 6
        Write-Utf8NoBom -Path $manifestPath -Content ($json + [Environment]::NewLine)

        if (Test-Path -LiteralPath $dest) {
            if (-not $Force) {
                throw "Snapshot '$Label' already exists at '$dest'. Pass -Force to overwrite."
            }
            $backup = Resolve-ChildDir -Root $SnapshotRoot -Child (".old-$Label-" + [Guid]::NewGuid().ToString("N"))
            Move-Item -LiteralPath $dest -Destination $backup
            try {
                Move-Item -LiteralPath $stage -Destination $dest
            }
            catch {
                if ((-not (Test-Path -LiteralPath $dest)) -and (Test-Path -LiteralPath $backup)) {
                    Move-Item -LiteralPath $backup -Destination $dest -ErrorAction SilentlyContinue
                }
                throw
            }
            Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
        }
        else {
            Move-Item -LiteralPath $stage -Destination $dest
        }
    }
    finally {
        if (Test-Path -LiteralPath $stage) {
            Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    Write-Host ""
    Write-Host "Snapshot captured: $dest"
    if ($null -ne $unityInfo) {
        Write-Host ("  UnityPlayer.dll : product={0} file={1} sha256={2}" -f $unityInfo.productVersion, $unityInfo.fileVersion, $unityInfo.sha256)
    }
    foreach ($rec in $dllRecords) {
        Write-Host ("  DLL {0,-28} : {1,9} bytes  sha256={2}" -f $rec.name, $rec.length, $rec.sha256)
    }
    foreach ($key in $sourceCounts.Keys) {
        Write-Host ("  Sources {0,-24} : {1} .cs files" -f $key, $sourceCounts[$key])
    }
}

function Invoke-Diff {
    Test-ValidLabel -Value $From -ParamName "From"
    Test-ValidLabel -Value $To -ParamName "To"

    $fromDir = Resolve-ChildDir -Root $SnapshotRoot -Child $From
    $toDir = Resolve-ChildDir -Root $SnapshotRoot -Child $To
    $fromManifestPath = Join-Path $fromDir "manifest.json"
    $toManifestPath = Join-Path $toDir "manifest.json"

    if (-not (Test-Path $fromManifestPath)) {
        throw "Source snapshot manifest not found: $fromManifestPath"
    }
    if (-not (Test-Path $toManifestPath)) {
        throw "Target snapshot manifest not found: $toManifestPath"
    }

    $gitCmd = Get-Command git -ErrorAction SilentlyContinue
    if ($null -eq $gitCmd) {
        throw "git was not found on PATH."
    }

    $fromManifest = Get-Content -LiteralPath $fromManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $toManifest = Get-Content -LiteralPath $toManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json

    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("Sailwind Snapshot Diff: $From -> $To")
    $lines.Add("Generated UTC: $([DateTime]::UtcNow.ToString('o'))")
    $lines.Add("From: $fromDir (captured $($fromManifest.capturedUtc))")
    $lines.Add("To:   $toDir (captured $($toManifest.capturedUtc))")
    $lines.Add("")

    # Compare UnityPlayer
    $lines.Add("=== UnityPlayer.dll ===")
    $uFrom = $fromManifest.unityPlayer
    $uTo = $toManifest.unityPlayer
    if ($null -eq $uFrom -and $null -eq $uTo) {
        $lines.Add("  Missing in both snapshots.")
    }
    elseif ($null -eq $uFrom -or $null -eq $uTo) {
        $lines.Add("  [WARNING] UnityPlayer metadata missing in one snapshot!")
    }
    elseif ($uFrom.sha256 -eq $uTo.sha256 -and $uFrom.productVersion -eq $uTo.productVersion) {
        $lines.Add("  UNCHANGED: product=$($uTo.productVersion), file=$($uTo.fileVersion), size=$($uTo.length), sha256=$($uTo.sha256)")
    }
    else {
        $lines.Add("  [ALERT] UNITY CHANGED!")
        $lines.Add("    From: product=$($uFrom.productVersion), file=$($uFrom.fileVersion), size=$($uFrom.length), sha256=$($uFrom.sha256)")
        $lines.Add("    To:   product=$($uTo.productVersion), file=$($uTo.fileVersion), size=$($uTo.length), sha256=$($uTo.sha256)")
    }
    $lines.Add("")

    # Compare DLLs
    $lines.Add("=== Managed DLLs ===")
    $fromDlls = @{}
    foreach ($d in @($fromManifest.dlls)) {
        if ($null -ne $d) { $fromDlls[$d.name] = $d }
    }
    $toDlls = @{}
    foreach ($d in @($toManifest.dlls)) {
        if ($null -ne $d) { $toDlls[$d.name] = $d }
    }
    $allDllNames = New-Object System.Collections.Generic.SortedSet[string]([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($k in $fromDlls.Keys) { [void]$allDllNames.Add($k) }
    foreach ($k in $toDlls.Keys) { [void]$allDllNames.Add($k) }

    $changedDllCount = 0
    foreach ($name in $allDllNames) {
        $hasFrom = $fromDlls.ContainsKey($name)
        $hasTo = $toDlls.ContainsKey($name)
        if ($hasFrom -and $hasTo) {
            $df = $fromDlls[$name]
            $dt = $toDlls[$name]
            if ($df.sha256 -eq $dt.sha256) {
                $lines.Add("  UNCHANGED  $name ($($dt.length) bytes, sha256=$($dt.sha256))")
            }
            else {
                $changedDllCount++
                $lines.Add("  CHANGED    $name")
                $lines.Add("    From: $($df.length) bytes, sha256=$($df.sha256)")
                $lines.Add("    To:   $($dt.length) bytes, sha256=$($dt.sha256)")
            }
        }
        elseif ($hasTo) {
            $changedDllCount++
            $dt = $toDlls[$name]
            $lines.Add("  ADDED      $name ($($dt.length) bytes, sha256=$($dt.sha256))")
        }
        else {
            $changedDllCount++
            $df = $fromDlls[$name]
            $lines.Add("  REMOVED    $name ($($df.length) bytes, sha256=$($df.sha256))")
        }
    }
    $lines.Add("")

    # Compare decompiled .cs files per module
    $fromSrcRoot = Join-Path $fromDir "src"
    $toSrcRoot = Join-Path $toDir "src"
    $srcDirs = New-Object System.Collections.Generic.SortedSet[string]([System.StringComparer]::OrdinalIgnoreCase)
    if (Test-Path $fromSrcRoot) {
        foreach ($d in Get-ChildItem -Path $fromSrcRoot -Directory) { [void]$srcDirs.Add($d.Name) }
    }
    if (Test-Path $toSrcRoot) {
        foreach ($d in Get-ChildItem -Path $toSrcRoot -Directory) { [void]$srcDirs.Add($d.Name) }
    }

    $totalAdded = 0
    $totalRemoved = 0
    $totalModified = 0

    $lines.Add("=== Decompiled C# Sources ===")
    foreach ($sub in $srcDirs) {
        $fromMap = Get-SourceHashMap -RootDir (Join-Path $fromSrcRoot $sub)
        $toMap = Get-SourceHashMap -RootDir (Join-Path $toSrcRoot $sub)

        $allFiles = New-Object System.Collections.Generic.SortedSet[string]([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($k in $fromMap.Keys) { [void]$allFiles.Add($k) }
        foreach ($k in $toMap.Keys) { [void]$allFiles.Add($k) }

        $added = New-Object System.Collections.Generic.List[string]
        $removed = New-Object System.Collections.Generic.List[string]
        $modified = New-Object System.Collections.Generic.List[string]

        foreach ($rel in $allFiles) {
            $inFrom = $fromMap.ContainsKey($rel)
            $inTo = $toMap.ContainsKey($rel)
            if ($inFrom -and $inTo) {
                if ($fromMap[$rel] -ne $toMap[$rel]) {
                    $modified.Add($rel)
                }
            }
            elseif ($inTo) {
                $added.Add($rel)
            }
            else {
                $removed.Add($rel)
            }
        }

        $totalAdded += $added.Count
        $totalRemoved += $removed.Count
        $totalModified += $modified.Count

        $lines.Add("[$sub] total_from=$($fromMap.Count) total_to=$($toMap.Count) added=$($added.Count) removed=$($removed.Count) modified=$($modified.Count)")
        foreach ($f in $added) { $lines.Add("  + $f") }
        foreach ($f in $removed) { $lines.Add("  - $f") }
        foreach ($f in $modified) { $lines.Add("  M $f") }
        $lines.Add("")
    }

    $reportPath = Join-Path $SnapshotRoot ("diff-{0}-to-{1}.txt" -f $From, $To)
    $patchPath = Join-Path $SnapshotRoot ("diff-{0}-to-{1}.patch" -f $From, $To)
    Write-Utf8NoBom -Path $reportPath -Content (($lines -join [Environment]::NewLine) + [Environment]::NewLine)

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & git diff --no-index --output="$patchPath" -- "$fromSrcRoot" "$toSrcRoot"
        $gitExit = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
    if ($gitExit -gt 1) {
        throw "git diff --no-index failed with exit code $gitExit"
    }
    if (-not (Test-Path $patchPath)) {
        Write-Utf8NoBom -Path $patchPath -Content ""
    }

    Write-Host "Diff complete: $From -> $To"
    Write-Host "  Changed/Added/Removed DLLs : $changedDllCount"
    Write-Host "  Decompiled .cs changes     : +$totalAdded -$totalRemoved M$totalModified"
    Write-Host "  Summary report             : $reportPath"
    Write-Host "  Unified patch              : $patchPath"
}

if ($Capture -and $Diff) {
    throw "Specify either -Capture or -Diff, not both."
}
if (-not $Capture -and -not $Diff) {
    throw "Specify one mode: -Capture -Label <name> OR -Diff -From <a_label> -To <b_label>."
}

if ($Capture) {
    Invoke-Capture
}
else {
    Invoke-Diff
}

<#
.SYNOPSIS
  Publishes and packages the standalone headless SailwindCoop dedicated server.

.DESCRIPTION
  Builds Server\SailwindCoop.Server.csproj for the target runtime, stages the
  launcher scripts, example configuration, and server README, and
  writes an archive into dist\server\ (or -OutputDirectory).

.EXAMPLE
  pwsh Tools/pack-server.ps1
  pwsh Tools/pack-server.ps1 -Runtime linux-x64 -SelfContained
  pwsh Tools/pack-server.ps1 -Runtime portable -Format TarGz
  pwsh Tools/pack-server.ps1 -Runtime osx-arm64 -NoZip -OutputDirectory $env:TEMP\server-stage
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [ValidateNotNullOrEmpty()]
    [string]$Runtime = 'win-x64',
    [switch]$SelfContained,
    [string]$OutputDirectory,
    [switch]$NoZip,
    [ValidateSet('Zip', 'TarGz')]
    [string]$Format = 'Zip',
    [string]$Version,
    # Used by combined pack transactions to carry forward the checksums of sibling server archives.
    [string]$PreviousChecksumDirectory
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Fail([string]$message) { throw "pack-server: $message" }

# NTFS does not supply Unix execute bits to bsdtar. Use the same staged
# content, but write the Linux mode explicitly when packing on Windows.
function Write-WindowsLinuxTarGz([string]$source, [string]$target) {
    try { Add-Type -AssemblyName System.Formats.Tar }
    catch { Fail 'Packaging a Linux tarball on Windows requires PowerShell 7.4 or newer (pwsh).' }
    $execute = @('SailwindCoop.Server', 'start-server.sh', 'createdump')
    $temp = $target + '.partial-' + [Guid]::NewGuid().ToString('N')
    try {
        $fs = [IO.File]::Open($temp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $gzip = [IO.Compression.GZipStream]::new($fs, [IO.Compression.CompressionLevel]::Optimal, $true)
            try {
                $writer = [System.Formats.Tar.TarWriter]::new($gzip, [System.Formats.Tar.TarEntryFormat]::Pax, $true)
                try {
                    $entries = @(Get-ChildItem -LiteralPath $source -Force -Recurse)
                    [string[]]$names = $entries.ForEach({
                        [IO.Path]::GetRelativePath($source, $_.FullName).Replace([char]92, [char]47)
                    })
                    [Array]::Sort($names, [StringComparer]::Ordinal)
                    foreach ($name in $names) {
                        $item = Get-Item -LiteralPath (Join-Path $source $name) -Force
                        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                            Fail "Cannot package a symbolic link or junction: $name"
                        }
                        if ($item.PSIsContainer) {
                            $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::Directory, $name + '/')
                            $entry.Mode = [IO.UnixFileMode]493 # 0755
                        } else {
                            $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, $name)
                            $entry.Mode = [IO.UnixFileMode]$(if ($execute -ccontains $name) { 493 } else { 420 }) # 0755 / 0644
                        }
                        $entry.ModificationTime = [DateTimeOffset]$item.LastWriteTimeUtc
                        if ($item.PSIsContainer) { $writer.WriteEntry($entry) }
                        else {
                            $data = [IO.File]::OpenRead($item.FullName)
                            try {
                                $entry.DataStream = $data
                                $writer.WriteEntry($entry)
                            } finally { $data.Dispose() }
                        }
                    }
                } finally { $writer.Dispose() }
            } finally { $gzip.Dispose() }
        } finally { $fs.Dispose() }
        [IO.File]::Move($temp, $target)
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}

. (Join-Path $PSScriptRoot 'New-CheckedReleaseArchive.ps1')
$repo = Split-Path -Parent $PSScriptRoot
$serverProj = Join-Path (Join-Path $repo 'Server') 'SailwindCoop.Server.csproj'
$worldMapPluginProj = Join-Path (Join-Path (Join-Path $repo 'ServerPlugins') 'WorldMap') 'SailwindWorldMap.ServerPlugin.csproj'
if (-not (Test-Path -LiteralPath $serverProj)) { Fail "Project not found: $serverProj" }
if (-not (Test-Path -LiteralPath $worldMapPluginProj)) { Fail "Project not found: $worldMapPluginProj" }

$bundleSources = @(
    'Server/README-SERVER.md',
    'Server/docker-compose.yml',
    'Server/sailwind-server.service',
    'Server/server.config.example.json',
    'Server/start-server.bat',
    'Server/start-server.sh'
)
foreach ($rel in $bundleSources) {
    $full = Join-Path $repo $rel
    if (-not (Test-Path -LiteralPath $full)) { Fail "Required server bundle file missing: $rel" }
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $pluginPath = Join-Path $repo 'Plugin.cs'
    if (-not (Test-Path -LiteralPath $pluginPath)) { Fail "Plugin.cs not found: $pluginPath" }
    $pluginSource = Get-Content -LiteralPath $pluginPath -Raw
    if ($pluginSource -notmatch 'public const string Version = "(\d+\.\d+\.\d+)"') {
        Fail 'Plugin.Version not found in Plugin.cs'
    }
    $resolvedVersion = $Matches[1]
}
else {
    $resolvedVersion = $Version.Trim()
}

if ($resolvedVersion.IndexOfAny([System.IO.Path]::GetInvalidFileNameChars()) -ge 0) {
    Fail "Invalid -Version value: $resolvedVersion"
}

$isPortable = [string]::Equals($Runtime.Trim(), 'portable', [System.StringComparison]::OrdinalIgnoreCase)
$useSelfContained = [bool]$SelfContained
if ($isPortable -and $useSelfContained) {
    Fail '-SelfContained cannot be combined with -Runtime portable'
}

$runtimeLabel = if ($isPortable) { 'portable' } else { $Runtime.Trim() }
$outDir = if ($OutputDirectory) { [System.IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path (Join-Path $repo 'dist') 'server' }
$checksumBase = if ($PreviousChecksumDirectory) { [IO.Path]::GetFullPath($PreviousChecksumDirectory) } else { $outDir }
$stageRoot = Join-Path $outDir 'stage'
$stageDir = Join-Path $stageRoot ('server-' + $runtimeLabel)

if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$modeText = if ($isPortable) { 'framework-dependent portable' } elseif ($useSelfContained) { 'self-contained' } else { 'framework-dependent' }
Write-Host ("== Dedicated Server {0} ({1}, {2}, {3})" -f $resolvedVersion, $Configuration, $runtimeLabel, $modeText)

$publishArgs = New-Object System.Collections.Generic.List[string]
$publishArgs.Add('publish')
$publishArgs.Add($serverProj)
$publishArgs.Add('-c')
$publishArgs.Add($Configuration)
$publishArgs.Add('--nologo')
$publishArgs.Add('-v')
$publishArgs.Add('quiet')
$publishArgs.Add('-o')
$publishArgs.Add($stageDir)
$publishArgs.Add("-p:Version=$resolvedVersion")
$publishArgs.Add("-p:SelfContained=$($useSelfContained.ToString().ToLowerInvariant())")
if (-not $isPortable) {
    $publishArgs.Add('-r')
    $publishArgs.Add($runtimeLabel)
}

$global:LASTEXITCODE = 0
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    Fail "dotnet publish failed with exit code $LASTEXITCODE"
}

Get-ChildItem -LiteralPath $stageDir -Filter *.pdb -File -Recurse | Remove-Item -Force

$pluginBuildDir = Join-Path $stageRoot ('worldmap-plugin-' + $runtimeLabel)
if (Test-Path -LiteralPath $pluginBuildDir) { Remove-Item -LiteralPath $pluginBuildDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $pluginBuildDir | Out-Null
try {
    $global:LASTEXITCODE = 0
    & dotnet build $worldMapPluginProj -c $Configuration "-p:SailwindServerContractsDllPath=$(Join-Path $stageDir 'SailwindCoop.Server.Contracts.dll')" "-p:OutDir=$pluginBuildDir/" "-p:SkipServerBinCopy=true" --nologo -v quiet "-p:Version=$resolvedVersion"
    if ($LASTEXITCODE -ne 0) {
        Fail "WorldMap ServerPlugin build failed with exit code $LASTEXITCODE"
    }
    $builtPluginDll = Join-Path $pluginBuildDir 'SailwindWorldMap.ServerPlugin.dll'
    if (-not (Test-Path -LiteralPath $builtPluginDll)) {
        Fail "Built WorldMap server plugin DLL missing: $builtPluginDll"
    }
    $stagePluginsDir = Join-Path $stageDir 'server_plugins'
    New-Item -ItemType Directory -Force -Path $stagePluginsDir | Out-Null
    Copy-Item -LiteralPath $builtPluginDll -Destination (Join-Path $stagePluginsDir 'SailwindWorldMap.ServerPlugin.dll') -Force
}
finally {
    if (Test-Path -LiteralPath $pluginBuildDir) { Remove-Item -LiteralPath $pluginBuildDir -Recurse -Force }
}

foreach ($rel in $bundleSources) {
    $src = Join-Path $repo $rel
    $leaf = Split-Path -Leaf $rel
    $dst = Join-Path $stageDir $leaf
    if ($leaf -eq 'start-server.sh') {
        $shText = ([System.IO.File]::ReadAllText($src) -replace "`r`n", "`n")
        [System.IO.File]::WriteAllText($dst, $shText, [System.Text.UTF8Encoding]::new($false))
        if (-not [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)) {
            & chmod +x $dst
            if ($LASTEXITCODE -ne 0) { Fail "chmod +x failed on $dst" }
        }
    }
    elseif ($leaf -eq 'start-server.bat') {
        $batText = (([System.IO.File]::ReadAllText($src) -replace "`r`n", "`n") -replace "`n", "`r`n")
        [System.IO.File]::WriteAllText($dst, $batText, [System.Text.UTF8Encoding]::new($false))
    }
    elseif ($leaf -eq 'server.config.example.json') {
        $cfgText = ([System.IO.File]::ReadAllText($src) -replace "`r`n", "`n")
        [System.IO.File]::WriteAllText($dst, $cfgText, [System.Text.UTF8Encoding]::new($false))
    }
    else {
        Copy-Item -LiteralPath $src -Destination $dst -Force
    }
}

$licensePath = Join-Path $repo 'LICENSE'
if (Test-Path -LiteralPath $licensePath) {
    Copy-Item -LiteralPath $licensePath -Destination (Join-Path $stageDir 'LICENSE') -Force
}

$requiredFiles = @(
    'SailwindCoop.Server.dll',
    'SailwindCoop.Server.Contracts.dll',
    'SailwindCoop.Server.deps.json',
    'SailwindCoop.Server.runtimeconfig.json',
    'LiteNetLib.dll',
    'server_plugins/SailwindWorldMap.ServerPlugin.dll',
    'README-SERVER.md',
    'docker-compose.yml',
    'sailwind-server.service',
    'server.config.example.json',
    'start-server.bat',
    'start-server.sh'
)
foreach ($req in $requiredFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $stageDir $req))) {
        Fail "$req is missing from staged server directory: $stageDir"
    }
}
if (Test-Path -LiteralPath (Join-Path $stageDir 'server_identity.key')) {
    Fail "server_identity.key must not be in server archives: every server creates its own private key"
}
if (Test-Path -LiteralPath (Join-Path $stageDir 'server.config.json')) {
    Fail "server.config.json must not be pre-bundled in server archives (created on first launch so updates never overwrite user config)"
}

if ($NoZip) {
    Write-Host ("   staged: " + $stageDir)
}
else {
    $suffix = if ($useSelfContained) { "$runtimeLabel-selfcontained" } else { $runtimeLabel }
    $ext = if ($Format -eq 'TarGz') { '.tar.gz' } else { '.zip' }
    $archiveName = "SailwindCoop-Server-$resolvedVersion-$suffix$ext"
    $archivePath = Join-Path $outDir $archiveName
    $identity = Join-Path $PSScriptRoot 'check-release-identity.ps1'
    New-CheckedReleaseSet $outDir @($archiveName, "$archiveName.identity.json", "$archiveName.sha256", "SHA256SUMS") {
        param($candidateDirectory)
        $candidate = Join-Path $candidateDirectory $archiveName
        if ($Format -eq 'TarGz' -and $runtimeLabel.StartsWith('linux-', [StringComparison]::OrdinalIgnoreCase) -and
            [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)) {
            Write-WindowsLinuxTarGz $stageDir $candidate
        }
        elseif ($Format -eq 'TarGz') {
            if (-not (Get-Command tar -ErrorAction SilentlyContinue)) { Fail "tar executable not found; cannot create $archiveName" }
            & tar -czf $candidate -C $stageDir .
            if ($LASTEXITCODE -ne 0) { Fail "tar failed with exit code $LASTEXITCODE" }
        }
        else { [System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $candidate) }
        & $identity -Mode Record -Role server -Archive $candidate
        $shaLower = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash.ToLowerInvariant()
        $checksumLine = "$shaLower  $archiveName`n"
        [IO.File]::WriteAllText("$candidate.sha256", $checksumLine, [Text.UTF8Encoding]::new($false))

        $sumsPath = Join-Path $checksumBase 'SHA256SUMS'
        $sumsLines = New-Object 'System.Collections.Generic.SortedDictionary[string,string]' ([StringComparer]::Ordinal)
        if (Test-Path -LiteralPath $sumsPath) {
            foreach ($line in [IO.File]::ReadAllLines($sumsPath)) {
                if ($line -match '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') {
                    $entryFile = $Matches[2].Trim()
                    if ($entryFile.StartsWith("SailwindCoop-Server-$resolvedVersion-", [StringComparison]::OrdinalIgnoreCase) -and
                        [IO.Path]::GetFileName($entryFile) -ceq $entryFile -and
                        (Test-Path -LiteralPath (Join-Path $checksumBase $entryFile) -PathType Leaf)) {
                        $sumsLines[$entryFile] = $Matches[1].ToLowerInvariant()
                    }
                }
            }
        }
        $sumsLines[$archiveName] = $shaLower
        $sumsText = ($sumsLines.GetEnumerator() | ForEach-Object { "$($_.Value)  $($_.Key)" }) -join "`n"
        if ($sumsText.Length -gt 0) { $sumsText += "`n" }
        [IO.File]::WriteAllText((Join-Path $candidateDirectory 'SHA256SUMS'), $sumsText, [Text.UTF8Encoding]::new($false))
    } {
        param($candidateDirectory)
        & $identity -Mode Verify -Role server -Archive (Join-Path $candidateDirectory $archiveName)
    }
    $shaLower = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()

    $sizeMb = [math]::Round((Get-Item -LiteralPath $archivePath).Length / 1MB, 1)
    Write-Host ("   " + $archivePath + "  " + $sizeMb + " MB  sha256:" + $shaLower.Substring(0, 12))
}

Get-ChildItem -LiteralPath $stageDir -Recurse -File | ForEach-Object {
    Write-Host ("     " + $_.FullName.Substring($stageDir.Length + 1))
}

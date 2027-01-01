[CmdletBinding()]
param(
    [string]$GameDir,
    [string]$OutputDirectory,
    [switch]$SkipClientBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$GameDir) { $GameDir = $env:SAILWIND_GAME_DIR }
if (!$SkipClientBuild -and !$GameDir) { throw 'Set -GameDir or SAILWIND_GAME_DIR to verify the client starter, or explicitly pass -SkipClientBuild.' }
if ($GameDir) { $GameDir = (Resolve-Path -LiteralPath $GameDir).Path }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo 'dist/sdk' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
# A manifest must describe the source that was actually built and packaged, not an uncommitted checkout.
$sourceCommit = (& git -C $repo rev-parse --verify HEAD)
if ($LASTEXITCODE -ne 0 -or $sourceCommit -notmatch '^[0-9a-f]{40,64}$') { throw 'Cannot identify the source checkout.' }
function Assert-CleanSource {
    $dirty = @(& git -C $repo status --porcelain --untracked-files=normal)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot verify the source checkout.' }
    $head = (& git -C $repo rev-parse --verify HEAD)
    if ($LASTEXITCODE -ne 0 -or $head -ne $sourceCommit -or $dirty.Count -ne 0) {
        throw 'SDK source checkout must be clean and remain at the recorded commit. Commit changes or use a separate clean worktree.'
    }
}
Assert-CleanSource
$versionScript = Join-Path $PSScriptRoot 'Get-SdkVersions.ps1'
$versions = (& $versionScript -Json | ConvertFrom-Json -AsHashtable)
& $versionScript -Check
$stagingParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$stagingRoot = Join-Path $stagingParent ('sailwind-author-sdk-' + [Guid]::NewGuid().ToString('N'))
$stagingRoot = [IO.Path]::GetFullPath($stagingRoot)
$stage = Join-Path $stagingRoot 'bundle'
$build = Join-Path $stagingRoot 'contracts-build'
$utf8 = [Text.UTF8Encoding]::new($false)
$files = [ordered]@{
    'LICENSE' = 'LICENSE'
    'README.md' = 'Tools/ModApiSdk/README-SDK-PACKAGE.md'
    'AUTHOR-GUIDE.md' = 'docs/mod-api/AUTHOR-GUIDE.md'
    'VESSEL-ITEM-FIXTURES.md' = 'docs/mod-api/VESSEL-ITEM-FIXTURES.md'
    'VERSIONS.md' = 'docs/mod-api/VERSIONS.md'
    'CoopModBridge.cs' = 'Tools/ModApiSdk/CoopModBridge.cs'
    'New-WorldContentManifest.ps1' = 'Tools/ModApiSdk/New-WorldContentManifest.ps1'
    'Test-WorldPorts.ps1' = 'Tools/ModApiSdk/Test-WorldPorts.ps1'
    'Samples/MapPorts/port-berths.override.json' = 'Tools/ModApiSdk/Samples/MapPorts/port-berths.override.json'
    'Test-Sdk.ps1' = 'Tools/ModApiSdk/Test-Sdk.ps1'
    'ClientStarter/SailwindModStarter.cs' = 'Tools/ModApiSdk/ClientStarter/SailwindModStarter.cs'
    'ClientStarter/SailwindModStarter.csproj' = 'Tools/ModApiSdk/ClientStarter/SailwindModStarter.csproj'
    'ServerPluginTemplate/MySailwindPlugin.cs' = 'Tools/ServerPluginTemplate/MySailwindPlugin.cs'
    'ServerPluginTemplate/MySailwindPlugin.csproj' = 'Tools/ServerPluginTemplate/MySailwindPlugin.csproj'
    'ServerPluginTemplate/MySailwindPlugin.plugin.json' = 'Tools/ServerPluginTemplate/MySailwindPlugin.plugin.json'
    'ServerPluginTemplate/README.md' = 'Tools/ServerPluginTemplate/README.md'
    'Samples/LanternCrate/LanternCrate.csproj' = 'Tools/ModApiSamples/LanternCrate/LanternCrate.csproj'
    'Samples/LanternCrate/LanternPlugin.cs' = 'Tools/ModApiSamples/LanternCrate/LanternPlugin.cs'
    'Samples/LanternCrate/README.md' = 'Tools/ModApiSamples/LanternCrate/README.md'
    'Samples/LanternCrate/world-content.v1.json' = 'Tools/ModApiSamples/LanternCrate/world-content.v1.json'
    'Samples/OpenWorldSample/OpenWorldSample.csproj' = 'Tools/ModApiSamples/OpenWorldSample/OpenWorldSample.csproj'
    'Samples/OpenWorldSample/BoundWorldCounters.cs' = 'Tools/ModApiSamples/OpenWorldSample/BoundWorldCounters.cs'
    'Samples/OpenWorldSample/BoundItemTimers.cs' = 'Tools/ModApiSamples/OpenWorldSample/BoundItemTimers.cs'
    'Samples/OpenWorldSample/OpenWorldPlugin.cs' = 'Tools/ModApiSamples/OpenWorldSample/OpenWorldPlugin.cs'
    'Samples/OpenWorldSample/SavedWorldActions.cs' = 'Tools/ModApiSamples/OpenWorldSample/SavedWorldActions.cs'
    'Samples/OpenWorldSample/SavedActionsFile.cs' = 'Tools/ModApiSamples/OpenWorldSample/SavedActionsFile.cs'
    'Samples/OpenWorldSample/README.md' = 'Tools/ModApiSamples/OpenWorldSample/README.md'
    'Samples/DeckMechanicSample/DeckMechanicSample.csproj' = 'Tools/ModApiSamples/DeckMechanicSample/DeckMechanicSample.csproj'
    'Samples/DeckMechanicSample/DeckMechanicPlugin.cs' = 'Tools/ModApiSamples/DeckMechanicSample/DeckMechanicPlugin.cs'
    'Samples/DeckMechanicSample/README.md' = 'Tools/ModApiSamples/DeckMechanicSample/README.md'
    'Samples/ServerCompanionSample/ServerCompanionSample.csproj' = 'Tools/ModApiSamples/ServerCompanionSample/ServerCompanionSample.csproj'
    'Samples/ServerCompanionSample/ServerCompanionPlugin.cs' = 'Tools/ModApiSamples/ServerCompanionSample/ServerCompanionPlugin.cs'
    'Samples/ServerCompanionSample/ServerCompanionSample.plugin.json' = 'Tools/ModApiSamples/ServerCompanionSample/ServerCompanionSample.plugin.json'
    'Samples/ServerCompanionSample/README.md' = 'Tools/ModApiSamples/ServerCompanionSample/README.md'
}
$ref = 'ref/net10.0/SailwindCoop.Server.Contracts.dll'
$archivePath = $null
$sums = $null

function Build-Project([string[]]$DotnetArgs) {
    & dotnet build @DotnetArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed: $($DotnetArgs[0])" }
}

try {
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    foreach ($path in $files.Keys) {
        $dst = Join-Path $stage $path
        [IO.Directory]::CreateDirectory((Split-Path -Parent $dst)) | Out-Null
        $text = [IO.File]::ReadAllText((Join-Path $repo $files[$path])) -replace "\r\n", [string][char]10
        if ($path.EndsWith('.md')) {
            # Resolve links in the checkout, then point them at the corresponding SDK files.
            $sourceDir = Split-Path -Parent (Join-Path $repo $files[$path])
            $bundleDir = Split-Path -Parent $dst
            $text = [regex]::Replace($text, '\]\((?!https?://|#)([^)#]+)(#[^)]*)?\)', {
                param($link)
                $source = [IO.Path]::GetRelativePath($repo, (Join-Path $sourceDir $link.Groups[1].Value)).Replace('\', '/')
                $target = $files.Keys | Where-Object { $files[$_] -ceq $source } | Select-Object -First 1
                if (!$target) { throw "Missing SDK link target from $path to $source" }
                $relative = [IO.Path]::GetRelativePath($bundleDir, (Join-Path $stage $target)).Replace('\', '/')
                return '](' + $relative + $link.Groups[2].Value + ')'
            })
        }
        [IO.File]::WriteAllText($dst, $text, $utf8)
    }

    $contracts = Join-Path $repo 'ServerContracts/SailwindCoop.Server.Contracts.csproj'
    Build-Project @($contracts, '-c', 'Release', '--nologo', '--artifacts-path', $build, '-p:ProduceReferenceAssembly=true', '-p:ContinuousIntegrationBuild=true')
    $compiledReference = Join-Path $build 'obj/SailwindCoop.Server.Contracts/release/ref/SailwindCoop.Server.Contracts.dll'
    if (!(Test-Path -LiteralPath $compiledReference -PathType Leaf)) { throw 'The Contracts build did not emit a compile-only reference assembly.' }
    $assemblyName = [Reflection.AssemblyName]::GetAssemblyName($compiledReference)
    if ($assemblyName.Name -cne 'SailwindCoop.Server.Contracts' -or $assemblyName.Version.ToString(3) -ne $versions.serverContracts) {
        throw 'Built Contracts reference has an unexpected assembly identity.'
    }
    $refPath = Join-Path $stage $ref
    [IO.Directory]::CreateDirectory((Split-Path -Parent $refPath)) | Out-Null
    [IO.File]::Copy($compiledReference, $refPath)

    Build-Project @((Join-Path $stage 'ServerPluginTemplate/MySailwindPlugin.csproj'), '-c', 'Release', '--nologo')
    $serverOutput = Join-Path $stage 'ServerPluginTemplate/bin/Release'
    if ((Test-Path -LiteralPath (Join-Path $serverOutput 'SailwindCoop.Server.Contracts.dll')) -or
        !(Test-Path -LiteralPath (Join-Path $serverOutput 'MySailwindPlugin.dll'))) {
        throw 'Server starter output must include the plugin but not the Contracts DLL.'
    }
    Build-Project @((Join-Path $stage 'Samples/ServerCompanionSample/ServerCompanionSample.csproj'), '-c', 'Release', '--nologo')
    $companionOutput = Join-Path $stage 'Samples/ServerCompanionSample/bin/Release'
    if ((Test-Path -LiteralPath (Join-Path $companionOutput 'SailwindCoop.Server.Contracts.dll')) -or
        !(Test-Path -LiteralPath (Join-Path $companionOutput 'ServerCompanionSample.dll'))) {
        throw 'ServerCompanionSample output must include only its plugin DLL, not Contracts.'
    }
    if (!$SkipClientBuild) {
        Build-Project @((Join-Path $stage 'ClientStarter/SailwindModStarter.csproj'), '-c', 'Release', '--nologo', "-p:GameDir=$GameDir")
        Build-Project @((Join-Path $stage 'Samples/LanternCrate/LanternCrate.csproj'), '-c', 'Release', '--nologo', "-p:GameDir=$GameDir")
        Build-Project @((Join-Path $stage 'Samples/DeckMechanicSample/DeckMechanicSample.csproj'), '-c', 'Release', '--nologo', "-p:GameDir=$GameDir")
        $sampleOutput = Join-Path $stage 'Samples/LanternCrate/bin/Release/net46'
        [string[]]$sampleDlls = @(Get-ChildItem -LiteralPath $sampleOutput -Filter '*.dll' -File | Select-Object -ExpandProperty Name)
        if ($sampleDlls.Count -ne 1 -or $sampleDlls[0] -cne 'LanternCrate.dll') {
            throw 'The LanternCrate sample must output only its own DLL.'
        }
        $deckOutput = Join-Path $stage 'Samples/DeckMechanicSample/bin/Release/net46'
        [string[]]$deckDlls = @(Get-ChildItem -LiteralPath $deckOutput -Filter '*.dll' -File | Select-Object -ExpandProperty Name)
        if ($deckDlls.Count -ne 1 -or $deckDlls[0] -cne 'DeckMechanicSample.dll') {
            throw 'The DeckMechanicSample must output only its own DLL.'
        }
        Build-Project @((Join-Path $stage 'Samples/OpenWorldSample/OpenWorldSample.csproj'), '-c', 'Release', '--nologo', "-p:GameDir=$GameDir")
        $openOutput = Join-Path $stage 'Samples/OpenWorldSample/bin/Release/net46'
        [string[]]$openDlls = @(Get-ChildItem -LiteralPath $openOutput -Filter '*.dll' -File | Select-Object -ExpandProperty Name)
        if ($openDlls.Count -ne 1 -or $openDlls[0] -cne 'OpenWorldSample.dll') { throw 'OpenWorldSample must output only its own DLL.' }
        $clientOutput = Join-Path $stage 'ClientStarter/bin/Release/net46'
        [string[]]$clientDlls = @(Get-ChildItem -LiteralPath $clientOutput -Filter '*.dll' -File | Select-Object -ExpandProperty Name)
        if ($clientDlls.Count -ne 1 -or $clientDlls[0] -cne 'SailwindModStarter.dll') {
            throw 'The client starter must output just its own DLL, not loader/game/Coop DLLs.'
        }
    }

    Assert-CleanSource
    $hashes = [ordered]@{}
    foreach ($path in @($files.Keys) + @($ref)) {
        $hashes[$path] = (Get-FileHash -LiteralPath (Join-Path $stage $path) -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    $info = [ordered]@{
        schema = 1
        sourceBaseCommit = $sourceCommit
        versions = $versions
        verification = [ordered]@{
            clientStarterBuilt = !$SkipClientBuild
            serverStarterBuilt = $true
            lanternCrateBuilt = !$SkipClientBuild
            openWorldSampleBuilt = !$SkipClientBuild
            deckMechanicSampleBuilt = !$SkipClientBuild
            serverCompanionSampleBuilt = $true
        }
        files = $hashes
    }
    $json = ($info | ConvertTo-Json -Depth 8) -replace "\r\n", [string][char]10
    $manifestPath = Join-Path $stage 'sdk-manifest.json'
    [IO.File]::WriteAllText($manifestPath, $json + [char]10, $utf8)
    $id = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.Substring(0,12).ToLowerInvariant()
    $name = 'SailwindCoop-ModApiSdk-{0}-p{1}-abi{2}-{3}.zip' -f $versions.coopRelease, $versions.dedicatedWireProtocol, $versions.bridgeAbi, $id
    [IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
    $archivePath = Join-Path $OutputDirectory $name
    $tempZip = Join-Path $stagingRoot $name

    # Archive explicit entries only. Build outputs, game files, config and credentials are never traversed.
    $expected = @($hashes.Keys) + 'sdk-manifest.json'
    $zip = [IO.Compression.ZipFile]::Open($tempZip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($path in $expected) {
            $entry = $zip.CreateEntry($path, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $inputStream = [IO.File]::OpenRead((Join-Path $stage $path))
            try {
                $outputStream = $entry.Open()
                try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
            } finally { $inputStream.Dispose() }
        }
    } finally { $zip.Dispose() }

    $checked = [IO.Compression.ZipFile]::OpenRead($tempZip)
    try {
        $names = @($checked.Entries | ForEach-Object { $_.FullName })
        if ($names.Count -ne $expected.Count -or (Compare-Object $names $expected -CaseSensitive)) { throw 'SDK archive allowlist mismatch.' }
        $binaries = @($names | Where-Object { $_ -match '(?i)\.(dll|exe|so|dylib|zip|nupkg)$' })
        if ($binaries.Count -ne 1 -or $binaries[0] -cne $ref) { throw 'Unexpected runtime file in author SDK.' }
    } finally { $checked.Dispose() }

    $sha = (Get-FileHash -LiteralPath $tempZip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ([IO.File]::Exists($archivePath)) {
        if ((Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash -ine $sha) {
            throw "Refusing to overwrite an SDK with a mismatched archive hash: $archivePath"
        }
    } else {
        [IO.File]::Copy($tempZip, $archivePath)
    }
    $sums = "$sha  $name"
    [IO.File]::WriteAllText("$archivePath.sha256", $sums + [char]10, $utf8)
} finally {
    # Never recursively remove an unresolved or unexpectedly redirected directory.
    if (Test-Path -LiteralPath $stagingRoot -PathType Container) {
        $actual = Get-Item -LiteralPath $stagingRoot
        $expectedParent = $stagingParent.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
        if ($actual.FullName -ceq $stagingRoot -and $actual.Parent.FullName -ceq $expectedParent -and
            $actual.Name -cmatch '^sailwind-author-sdk-[0-9a-f]{32}$' -and
            !($actual.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $actual.FullName -Recurse -Force
        }
    }
}

Write-Output $archivePath
Write-Output $sums

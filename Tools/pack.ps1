<#
.SYNOPSIS
  Builds a release archive of one or both editions (and optionally the dedicated server) into dist\.

.DESCRIPTION
  Thunderstore  dist\SailwindCoop-<version>-thunderstore.zip   no mod download; mod manager package
  Full          dist\SailwindCoop-<version>.zip               everything; the install bundle with BepInEx
  Server        dist\SailwindCoop-Server-<version>-<runtime>.zip   standalone headless .NET 10 server

  "Full" and "Thunderstore" name the two editions of the code (with and without mod download), not
  kinds of archive. The full edition has exactly one archive, the install bundle, and it goes to
  GitHub only. The Thunderstore archive goes everywhere else (Thunderstore, Nexus Mods). There is
  no archive of the plugin alone.

  Each edition is built into its own staging folder under dist\stage\, so the game's plugin folder
  is not touched and a running game does not lock the build. The version comes from Plugin.cs and
  must match manifest.json.

.EXAMPLE
  pwsh Tools/pack.ps1                      # complete manual-install bundle
  pwsh Tools/pack.ps1 -Edition All          # also build Thunderstore
  pwsh Tools/pack.ps1 -Edition All -IncludeServer
  pwsh Tools/pack.ps1 -Edition Server -ServerRuntime linux-x64
  pwsh Tools/pack.ps1 -Edition Thunderstore
  pwsh Tools/pack.ps1 -PublishedArchive dist\SailwindCoop-0.4.3.zip   # new packaging, published plugin
  pwsh Tools/pack.ps1 -Edition All -OutputDirectory $env:TEMP\pack-trial   # dist\ is not touched
#>
param(
    [ValidateSet('All', 'Full', 'Thunderstore', 'Server')]
    [string]$Edition = 'Full',
    # Include the standalone dedicated server built by Tools\pack-server.ps1.
    [switch]$IncludeServer,
    # Target runtime passed to Tools\pack-server.ps1 when -Edition Server or -IncludeServer is set.
    [ValidateNotNullOrEmpty()]
    [string]$ServerRuntime = 'win-x64',
    # Package the dedicated server as self-contained (bundles .NET 10 runtime).
    [switch]$ServerSelfContained,
    # Archive format for the dedicated server bundle.
    [ValidateSet('Zip', 'TarGz')]
    [string]$ServerFormat = 'Zip',
    # Packaging-only update: preserve the published plugin instead of building development code.
    # Takes an install bundle or an archive made before it (the plugin files at the root).
    [string]$PublishedArchive,
    # Output directory for archives, staging and the loader cache. Defaults to dist\ in the repository.
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
. (Join-Path $PSScriptRoot 'New-CheckedReleaseArchive.ps1')
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
$repo = Split-Path -Parent $PSScriptRoot
$dist = if ($OutputDirectory) { [System.IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $repo 'dist' }
if ($PublishedArchive) { $PublishedArchive = [System.IO.Path]::GetFullPath($PublishedArchive) }
$releaseOutputDirectory = $dist

# manifest.json in the repository describes the Thunderstore edition; the full archive gets this text.
$fullDescription = 'Open World co-op mod for Sailwind over Steam, LAN, VPN or Dedicated Server. Multi-ship bubble worlds, teams & cargo ownership, 3D voice chat, custom avatars, mod sharing, shared wallet, crew sleep and deck dice.'

# The Steam libraries. Both editions carry them: Thunderstore allows them (support, 2026-10-07).
$steamLibraries = @('steam_api64.dll', 'Facepunch.Steamworks.Win64.dll')
$voiceLibraries = @('native\sailwind_opus.dll', 'native\sailwind_rnnoise.dll', 'native\Opus-LICENSE.txt', 'native\RNNoise-LICENSE.txt')

# Pin the official loader, not the developer's installed BepInEx/config folder.
$bepInExVersion = '5.4.23.5'
$bepInExSha256 = '82F9878551030F54657792C0740D9D51A09500EEAE1FBA21106B0C441E6732C4'

function IncludeLoader([string]$target) {
    $cache = Join-Path $releaseOutputDirectory 'cache'
    New-Item -ItemType Directory -Force $cache | Out-Null
    $loaderZip = Join-Path $cache "BepInEx_win_x64_$bepInExVersion.zip"
    if (-not (Test-Path $loaderZip)) {
        Invoke-WebRequest "https://github.com/BepInEx/BepInEx/releases/download/v$bepInExVersion/BepInEx_win_x64_$bepInExVersion.zip" -OutFile $loaderZip
    }
    if ((Get-FileHash $loaderZip -Algorithm SHA256).Hash -ne $bepInExSha256) { Fail 'BepInEx archive SHA256 mismatch' }
    Expand-Archive -LiteralPath $loaderZip -DestinationPath $target -Force
    foreach ($file in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'BepInEx\core\BepInEx.dll', 'BepInEx\core\BepInEx.Preloader.dll', 'BepInEx\core\0Harmony.dll') {
        if (-not (Test-Path (Join-Path $target $file))) { Fail "BepInEx loader file missing: $file" }
    }

    # Read notices and Doorstop source from Tools\ReleaseNotices so packaging uses the checked-in copies.
    # See SOURCES.md in that directory for their origins.
    $notices = Join-Path $PSScriptRoot 'ReleaseNotices'
    foreach ($file in 'BepInEx-LICENSE.txt', 'Doorstop-LICENSE.txt', 'Harmony-LICENSE.txt', 'Cecil-LICENSE.txt', 'MonoMod-LICENSE.txt', 'Opus-LICENSE.txt', 'RNNoise-LICENSE.txt') {
        if (-not (Test-Path (Join-Path $notices $file))) { Fail "Tools\ReleaseNotices\$file is missing" }
    }
    # The Doorstop source archive must match the binary version in the pinned loader bundle.
    $doorstopVersion = (Get-Content (Join-Path $target '.doorstop_version') -Raw).Trim()
    $doorstopSource = "UnityDoorstop-$doorstopVersion-source.zip"
    if (-not (Test-Path (Join-Path $notices $doorstopSource))) {
        Fail "the loader carries Doorstop $doorstopVersion, but Tools\ReleaseNotices\$doorstopSource is missing. Add the source of that tag (https://github.com/NeighTools/UnityDoorstop/releases/tag/v$doorstopVersion), check Doorstop-LICENSE.txt against it and remove the older source archive"
    }
    $otherSources = @(Get-ChildItem $notices -Filter 'UnityDoorstop-*-source.zip' | Where-Object { $_.Name -ne $doorstopSource })
    if ($otherSources.Count -gt 0) { Fail "Tools\ReleaseNotices holds Doorstop source of another version: $($otherSources.Name -join ', ')" }

    $licenses = Join-Path $target 'BepInEx\licenses'
    New-Item -ItemType Directory -Force $licenses | Out-Null
    Get-ChildItem $notices -File | Where-Object { $_.Name -ne 'SOURCES.md' } | Copy-Item -Destination $licenses
}

# The plugin files of a published archive: inside BepInEx\plugins\SailwindCoop of an install bundle,
# at the root of an archive made before the bundle (0.4.2 and earlier).
function PublishedPluginFolder([string]$archive, [string]$unpackTo) {
    if (-not (Test-Path -LiteralPath $archive)) { Fail "published archive not found: $archive" }
    if (Test-Path $unpackTo) { Remove-Item $unpackTo -Recurse -Force }
    Expand-Archive -LiteralPath $archive -DestinationPath $unpackTo
    foreach ($candidate in (Join-Path $unpackTo 'BepInEx\plugins\SailwindCoop'), $unpackTo) {
        if ((Test-Path (Join-Path $candidate 'manifest.json')) -and (Test-Path (Join-Path $candidate 'SailwindCoop.dll'))) { return $candidate }
    }
    Fail "$(Split-Path -Leaf $archive) is not a SailwindCoop archive: manifest.json and SailwindCoop.dll were found neither in BepInEx\plugins\SailwindCoop nor at its root"
}

function Fail([string]$message) { throw "pack: $message" }

if ($PublishedArchive -and $Edition -ne 'Full') { Fail '-PublishedArchive requires -Edition Full' }
if ($PublishedArchive -and $IncludeServer) { Fail '-PublishedArchive cannot be combined with -IncludeServer' }

$version = Get-PluginReleaseVersion (Get-Content -LiteralPath (Join-Path $repo 'Plugin.cs') -Raw)

$manifestPath = Join-Path $repo 'manifest.json'
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
if ($manifest.version_number -ne $version) { Fail "manifest.json says $($manifest.version_number), Plugin.cs says $version" }
if ($manifest.description.Length -gt 250) { Fail 'manifest.json description is longer than 250 characters' }
if ($fullDescription.Length -gt 250) { Fail 'the full edition description is longer than 250 characters' }

# Thunderstore requires a 256x256 PNG; width and height sit in the IHDR chunk.
$icon = [System.IO.File]::ReadAllBytes((Join-Path $repo 'icon.png'))
function BigEndianInt([byte[]]$bytes, [int]$at) {
    return ([int]$bytes[$at] * 16777216) + ([int]$bytes[$at + 1] * 65536) + ([int]$bytes[$at + 2] * 256) + [int]$bytes[$at + 3]
}
$iconWidth = BigEndianInt $icon 16
$iconHeight = BigEndianInt $icon 20
if ($iconWidth -ne 256 -or $iconHeight -ne 256) { Fail "icon.png is ${iconWidth}x${iconHeight}, Thunderstore needs 256x256" }

# Keep <!--full--> blocks in the Full archive and <!--thunderstore: ... --> blocks in the Thunderstore archive.
# This keeps mod-download instructions out of the Thunderstore listing.
$forbiddenInThunderstoreDocs = '(?i)full edition|полн\w+ редакци|sharing|ShareMods|AllowModDownload|\*\*Download\*\*|coop-installed|mods?\b.{0,60}download|download.{0,60}\bmods?\b|скач\w*.{0,40}мод|мод\w*.{0,40}скач'

function EditionDocument([string]$source, [string]$target, [string]$name) {
    $text = [System.IO.File]::ReadAllText($source)
    if ($name -eq 'Thunderstore') {
        # A marker alone on its line takes the line with it; one inside a line leaves the line break.
        $text = [regex]::Replace($text, '(?ms)^<!--full-->\r?\n.*?^<!--/full-->\r?\n', '')
        $text = [regex]::Replace($text, '(?s)<!--full-->.*?<!--/full-->', '')
        $text = [regex]::Replace($text, '(?s)<!--thunderstore:(.*?)-->', '$1')
    }
    else {
        $text = [regex]::Replace($text, '(?m)^<!--/?full-->\r?\n', '')
        $text = [regex]::Replace($text, '<!--/?full-->', '')
        $text = [regex]::Replace($text, '(?s)<!--thunderstore:.*?-->', '')
    }
    if ($text -match '<!--/?full-->|<!--thunderstore:') { Fail "unbalanced edition marker in $source" }
    if ($name -eq 'Thunderstore') {
        $number = 0
        foreach ($line in ($text -split '\r?\n')) {
            $number++
            if ($line -match $forbiddenInThunderstoreDocs) { Fail "the Thunderstore $(Split-Path -Leaf $source) line $number describes mod download or the full edition: $line" }
        }
    }
    # These guides are also read on Thunderstore and outside a checked-out repository.
    # Pin only known project links to the matching release, preserving optional anchors.
    $projectDocs = 'LICENSE|ROADMAP\.md|MULTIPLAYER_GUIDE\.md|MOD_COMPATIBILITY\.md|Server/README-SERVER\.md|docs/MOD_API_GUIDE\.md|docs/mod-api/README\.md|Tools/ModApiSdk/README-SDK-PACKAGE\.md'
    $projectLink = '(?<=\]\()(?<target>(?:\./)?(?:' + $projectDocs + '))(?=(?:#[^\s()]+)?\))'
    $text = [regex]::Replace($text, $projectLink, {
        param($match)
        $path = $match.Groups['target'].Value -replace '^\./', ''
        "https://github.com/pander33/SailwindCoop/blob/v$version/$path"
    })
    [System.IO.File]::WriteAllText($target, $text, [System.Text.UTF8Encoding]::new($false))
}

function Pack([string]$name) {
    $archiveStage = Join-Path $dist "stage\$name"
    if (Test-Path $archiveStage) { Remove-Item $archiveStage -Recurse -Force }
    # Full installs by extracting into the game root. Thunderstore keeps its package layout.
    $stage = if ($name -eq 'Full') { Join-Path $archiveStage 'BepInEx\plugins\SailwindCoop' } else { $archiveStage }
    New-Item -ItemType Directory -Force $stage | Out-Null

    Write-Host "== $name edition $version"
    if ($PublishedArchive) {
        # Only the plugin is taken from the published archive; its loader, if it had one, is replaced
        # by the pinned one below like in any other build.
        $unpacked = Join-Path $dist 'stage\published'
        $pluginFolder = PublishedPluginFolder $PublishedArchive $unpacked
        $publishedDllHash = (Get-FileHash -LiteralPath (Join-Path $pluginFolder 'SailwindCoop.dll') -Algorithm SHA256).Hash
        Copy-Item (Join-Path $pluginFolder '*') $stage -Recurse -Force
        $publishedPatcher = Join-Path $unpacked 'BepInEx\patchers\SailwindCoop'
        if (Test-Path $publishedPatcher) {
            New-Item -ItemType Directory -Force (Join-Path $archiveStage 'BepInEx\patchers') | Out-Null
            Copy-Item $publishedPatcher (Join-Path $archiveStage 'BepInEx\patchers') -Recurse
        }
        # The type name is plain ASCII in the assembly metadata.
        elseif ([System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes((Join-Path $pluginFolder 'SailwindCoop.dll'))).Contains('ManagedModOverrides')) {
            Fail 'the published archive has no BepInEx\patchers\SailwindCoop, which this version needs'
        }
        Remove-Item $unpacked -Recurse -Force
        $publishedManifest = Get-Content (Join-Path $stage 'manifest.json') -Raw | ConvertFrom-Json
        if ($publishedManifest.version_number -ne $version) { Fail 'published archive version does not match Plugin.Version' }
        # Keep release-specific gameplay instructions; update only installation from the current README.
        $newReadme = Join-Path $archiveStage 'installation-source.md'
        EditionDocument (Join-Path $repo 'README.md') $newReadme 'Full'
        $current = [System.IO.File]::ReadAllText($newReadme)
        $readmePath = Join-Path $stage 'README.md'
        $published = [System.IO.File]::ReadAllText($readmePath)
        # README files before 0.7.1 use level-three headings and include Russian installation instructions.
        # Preserve those instructions when repackaging an older release.
        $pattern = '(?s)#{2,3} [^\r\n]*Installation\r?\n.*?(?=\r?\n#{2,3} )'
        $replacement = [regex]::Match($current, $pattern).Value
        if (-not $replacement -or -not [regex]::IsMatch($published, $pattern)) { Fail 'README section missing: Installation' }
        $published = [regex]::Replace($published, $pattern, [System.Text.RegularExpressions.MatchEvaluator]{ param($match) $replacement })
        [System.IO.File]::WriteAllText($readmePath, $published, [System.Text.UTF8Encoding]::new($false))
        Remove-Item $newReadme
    }
    else {
        & dotnet build (Join-Path $repo 'SailwindCoop.csproj') -c Release --nologo -v quiet "-p:Edition=$name" "-p:OutputPath=$stage/"
        if ($LASTEXITCODE -ne 0) { Fail "$name build failed" }
        Get-ChildItem $stage -Filter *.pdb | Remove-Item -Force
        if ($name -eq 'Full') {
            # Restores the server's mod versions when a mod manager puts its own files back at launch.
            $patchers = Join-Path $archiveStage 'BepInEx\patchers\SailwindCoop'
            & dotnet build (Join-Path $repo 'Patcher\SailwindCoop.Patcher.csproj') -c Release --nologo -v quiet "-p:OutputPath=$patchers/"
            if ($LASTEXITCODE -ne 0) { Fail 'patcher build failed' }
            $extra = @(Get-ChildItem $patchers -Recurse -File | Where-Object { $_.Name -ne 'SailwindCoop.Patcher.dll' })
            if ($extra.Count -gt 0 -or -not (Test-Path (Join-Path $patchers 'SailwindCoop.Patcher.dll'))) { Fail "unexpected patcher output: $($extra.Name -join ', ')" }
        }

        foreach ($file in 'README.md', 'CHANGELOG.md', 'MULTIPLAYER_GUIDE.md', 'MOD_COMPATIBILITY.md') {
            EditionDocument (Join-Path $repo $file) (Join-Path $stage $file) $name
        }
        foreach ($file in 'LICENSE', 'icon.png') {
            Copy-Item (Join-Path $repo $file) $stage
        }
    }

    if ($name -eq 'Thunderstore') {
        Copy-Item $manifestPath $stage
        # Check that the Thunderstore assembly excludes mod transfer and installation code.
        Add-Type -LiteralPath (Join-Path $PSScriptRoot 'ThunderstoreMetadataGuard.cs')
        [ThunderstoreMetadataGuard]::Validate((Join-Path $stage 'SailwindCoop.dll'))
        # Check menu and log strings for the same feature.
        $psExe = if (Get-Command pwsh -ErrorAction SilentlyContinue) { 'pwsh' } else { 'powershell' }
        & $psExe -NoProfile -File (Join-Path $PSScriptRoot 'scan-strings.ps1') (Join-Path $stage 'SailwindCoop.dll')
        if ($LASTEXITCODE -ne 0) { Fail 'the Thunderstore SailwindCoop.dll contains mod download text (see above)' }
    }
    elseif (-not $PublishedArchive) {
        $full = $manifest | ConvertTo-Json -Depth 5 | ConvertFrom-Json
        $full.description = $fullDescription
        [System.IO.File]::WriteAllText((Join-Path $stage 'manifest.json'), ($full | ConvertTo-Json -Depth 5), [System.Text.UTF8Encoding]::new($false))
    }

    # Both archives redistribute these managed libraries. Keep the upstream
    # notices with each archive, not just with the optional BepInEx bundle.
    foreach ($notice in 'LiteNetLib-LICENSE.txt', 'Facepunch.Steamworks-LICENSE.txt') {
        $licensePath = Join-Path (Join-Path $PSScriptRoot 'ReleaseNotices') $notice
        if (-not (Test-Path -LiteralPath $licensePath -PathType Leaf)) { Fail "Missing required library notice: $notice" }
        Copy-Item -LiteralPath $licensePath -Destination $stage -Force
    }

    foreach ($file in @('SailwindCoop.dll', 'LiteNetLib.dll', 'sounds\landho.wav') + $steamLibraries + $voiceLibraries) {
        if (-not (Test-Path (Join-Path $stage $file))) { Fail "$file is missing from the $name archive" }
    }

    if ($name -eq 'Full') { IncludeLoader $archiveStage }

    $archiveName = if ($name -eq 'Full') { "SailwindCoop-$version.zip" } else { "SailwindCoop-$version-thunderstore.zip" }
    $zip = Join-Path $dist $archiveName
    $identity = Join-Path $PSScriptRoot 'check-release-identity.ps1'
    New-CheckedReleaseArchive $zip {
        param($candidate)
        # Includes the loader's hidden .doorstop_version file.
        [System.IO.Compression.ZipFile]::CreateFromDirectory($archiveStage, $candidate)
    } {
        param($candidate)
        if ($PublishedArchive) { & $identity -Mode Preserve -Archive $candidate -PublishedPluginHash $publishedDllHash }
        else { & $identity -Mode Record -Role client -Archive $candidate }
    } ([bool]$PublishedArchive)
    Write-Host ("   " + $zip + "  " + [math]::Round((Get-Item $zip).Length / 1MB, 1) + " MB")
    Get-ChildItem $archiveStage -Recurse -File | ForEach-Object { Write-Host ("     " + $_.FullName.Substring($archiveStage.Length + 1)) }
}

function PackServer {
    $packServerScript = Join-Path $PSScriptRoot 'pack-server.ps1'
    if (-not (Test-Path -LiteralPath $packServerScript)) { Fail 'Tools\pack-server.ps1 not found' }
    $serverParams = @{
        Runtime         = $ServerRuntime
        OutputDirectory = $dist
        PreviousChecksumDirectory = $releaseOutputDirectory
        Format          = $ServerFormat
        Version         = $version
    }
    if ($ServerSelfContained) { $serverParams.SelfContained = $true }
    $global:LASTEXITCODE = 0
    & $packServerScript @serverParams
    if ($LASTEXITCODE -ne 0) { Fail "Server packaging failed with exit code $LASTEXITCODE" }
}

if ($Edition -eq 'Server') {
    PackServer
}
else {
    $editions = if ($Edition -eq 'All') { 'Thunderstore', 'Full' } else { , $Edition }
    if (!$IncludeServer) {
        foreach ($name in $editions) { Pack $name }
    } else {
        $runtimeLabel = $ServerRuntime.Trim()
        if ($runtimeLabel -ieq 'portable') { $runtimeLabel = 'portable' }
        $suffix = if ($ServerSelfContained) { "$runtimeLabel-selfcontained" } else { $runtimeLabel }
        $ext = if ($ServerFormat -eq 'TarGz') { '.tar.gz' } else { '.zip' }
        $serverName = "SailwindCoop-Server-$version-$suffix$ext"
        $clientNames = @($editions | ForEach-Object {
            if ($_ -eq 'Full') { "SailwindCoop-$version.zip" } else { "SailwindCoop-$version-thunderstore.zip" }
        })
        $files = @($clientNames | ForEach-Object { $_; "$_.identity.json" }) +
            @($serverName, "$serverName.identity.json", "$serverName.sha256", 'SHA256SUMS')
        # All archives are first built on the destination volume at exact filenames. Only a
        # successful Pair check across EVERY client edition and the server allows promotion.
        New-CheckedReleaseSet $releaseOutputDirectory $files {
            param($setDir)
            $dist = $setDir
            foreach ($name in $editions) { Pack $name }
            PackServer
        } {
            param($setDir)
            $server = Join-Path $setDir $serverName
            foreach ($clientName in $clientNames) {
                & (Join-Path $PSScriptRoot 'check-release-identity.ps1') -Mode Pair -Archive (Join-Path $setDir $clientName) -ServerArchive $server
            }
        }
        Write-Host "Verified and promoted matched release set in $releaseOutputDirectory"
    }
}

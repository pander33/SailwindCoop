#Requires -Version 7.0
<#
.SYNOPSIS
    Verifies Dedicated, Embedded code paths and shared Classic contracts without running Sailwind.
.DESCRIPTION
    Run from a disposable checkout or worktree. MSBuild uses the game and BepInEx
    assemblies as reference inputs only. Smoke runners create and clean their
    own synthetic fixture directories under the regular system TEMP (.NET 4.6
    bounds path lengths). Both plugin binaries, loopback-only
    server world, status, logs and summary go to a new temporary directory.
    This is not a release, installation, or substitute for Unity acceptance.
#>
[CmdletBinding()]
param(
    [string]$GameDir = 'D:\SteamLibrary\steamapps\common\Sailwind',
    [switch]$NoRestore,
    [switch]$Measure
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not $IsWindows) {
    throw 'Client smoke needs Windows .NET Framework and the licensed game reference assemblies. Run WorldServerSmoke separately for Linux headless checks.'
}

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$game = (Resolve-Path -LiteralPath $GameDir).Path
foreach ($relative in 'Sailwind_Data/Managed/Assembly-CSharp.dll', 'BepInEx/core/BepInEx.dll', 'BepInEx/core/0Harmony.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $game $relative) -PathType Leaf)) {
        throw "Missing installed reference $relative"
    }
}

# Always use a new internally selected directory. No user-supplied output,
# world, profile, import, admin endpoint, or existing working state.
$stage = Join-Path ([System.IO.Path]::GetTempPath()) ('sw-accept-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
$gamePrefix = $game.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
if ([System.IO.Path]::GetFullPath($stage).StartsWith($gamePrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Temporary directory is under the installed game. Select a separate workstation TEMP.'
}
New-Item -ItemType Directory -Path $stage | Out-Null
Write-Host "Dedicated acceptance artifacts: $stage"
$logs = Join-Path $stage 'logs'
$full = Join-Path $stage 'full'
$thunderstore = Join-Path $stage 'thunderstore'
$server = Join-Path $stage 'server'
New-Item -ItemType Directory -Path $logs, $full, $thunderstore, $server | Out-Null
$steps = [System.Collections.Generic.List[object]]::new()
$oldEnv = @{}
foreach ($key in 'SAILWINDCOOP_SMOKE_PLUGIN', 'SAILWINDCOOP_SMOKE_THUNDERSTORE') {
    $oldEnv[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
}
$restoreArg = @()
if ($NoRestore) { $restoreArg = @('--no-restore') }

function Invoke-Step {
    param([string]$Name, [string]$Program, [string[]]$Arguments)
    Write-Host "`n=== $Name ==="
    $log = Join-Path $logs ($Name + '.log')
    $clock = [Diagnostics.Stopwatch]::StartNew()
    & $Program @Arguments 2>&1 | Tee-Object -FilePath $log | Out-Host
    $code = $LASTEXITCODE
    $steps.Add([ordered]@{
        name = $Name
        exitCode = $code
        seconds = [math]::Round($clock.Elapsed.TotalSeconds, 3)
        log = "logs/$Name.log"
    })
    if ($code -ne 0) { throw "$Name failed with exit $code. Details: $log" }
}

$revision = ''
$sourceModified = $null
$sha256 = [ordered]@{}
$standalone = [System.Collections.Generic.List[object]]::new()
$completed = $false
Push-Location -LiteralPath $repo
try {
    $revision = & git rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0 -or -not $revision) { throw 'Expected a versioned source checkout.' }
    $sourceModified = (& git status --porcelain --untracked-files=no | Measure-Object).Count -ne 0
    if ($LASTEXITCODE -ne 0) { throw 'Could not inventory tracked source changes.' }

    Invoke-Step -Name 'full-build' -Program 'dotnet' -Arguments (
        @('build', 'SailwindCoop.csproj', '-c', 'Release', '--nologo', '-p:Edition=Full',
            "-p:GameDir=$game", "-p:PluginDir=$full", "-p:OutputPath=$full/") + $restoreArg)
    Invoke-Step -Name 'thunderstore-build' -Program 'dotnet' -Arguments (
        @('build', 'SailwindCoop.csproj', '-c', 'Release', '--nologo', '-p:Edition=Thunderstore',
            "-p:GameDir=$game", "-p:PluginDir=$thunderstore", "-p:OutputPath=$thunderstore/") + $restoreArg)
    Invoke-Step -Name 'server-build' -Program 'dotnet' -Arguments (
        @('build', 'Server/SailwindCoop.Server.csproj', '-c', 'Release', '--nologo',
            "-p:OutputPath=$server/") + $restoreArg)

    $fullDll = Join-Path $full 'SailwindCoop.dll'
    $tsDll = Join-Path $thunderstore 'SailwindCoop.dll'
    $serverDll = Join-Path $server 'SailwindCoop.Server.dll'
    foreach ($dll in $fullDll, $tsDll, $serverDll) {
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Missing staged output $dll" }
    }
    $sha256['full/SailwindCoop.dll'] = (Get-FileHash -LiteralPath $fullDll -Algorithm SHA256).Hash
    $sha256['thunderstore/SailwindCoop.dll'] = (Get-FileHash -LiteralPath $tsDll -Algorithm SHA256).Hash
    $sha256['server/SailwindCoop.Server.dll'] = (Get-FileHash -LiteralPath $serverDll -Algorithm SHA256).Hash
    $pwsh = (Get-Process -Id $PID).Path
    Invoke-Step -Name 'thunderstore-strings' -Program $pwsh -Arguments (
        @('-NoProfile', '-File', 'Tools/scan-strings.ps1', $tsDll))

    $env:SAILWINDCOOP_SMOKE_PLUGIN = $fullDll
    $env:SAILWINDCOOP_SMOKE_THUNDERSTORE = $tsDll
    Invoke-Step -Name 'protocol' -Program 'dotnet' -Arguments (
        @('run', '--project', 'Tools/ProtocolSmoke/ProtocolSmoke.csproj', '-c', 'Release',
            "-p:GameDir=$game") + $restoreArg)
    Invoke-Step -Name 'native-core-contracts' -Program 'dotnet' -Arguments (
        @('run', '--project', 'Tools/NativeCoreProfileSmoke/NativeCoreProfileSmoke.csproj', '-c', 'Release',
            "-p:GameDir=$game") + $restoreArg + @('--', (Join-Path $game 'Sailwind_Data')))
    Invoke-Step -Name 'runtime-full' -Program 'dotnet' -Arguments (
        @('run', '--project', 'Tools/RuntimeSmoke/RuntimeSmoke.csproj', '-c', 'Release',
            "-p:GameDir=$game") + $restoreArg)
    $env:SAILWINDCOOP_SMOKE_PLUGIN = $tsDll
    Invoke-Step -Name 'runtime-thunderstore-dedicated' -Program 'dotnet' -Arguments (
        @('run', '--project', 'Tools/RuntimeSmoke/RuntimeSmoke.csproj', '-c', 'Release',
            '--no-build', '--', '--dedicated-parity-only'))
    Invoke-Step -Name 'world-server' -Program 'dotnet' -Arguments (
        @('run', '--project', 'Tools/WorldServerSmoke/WorldServerSmoke.csproj', '-c', 'Release') + $restoreArg)
    Invoke-Step -Name 'compat' -Program $pwsh -Arguments @('-NoProfile', '-File', 'Tools/CompatSmoke.ps1')

    $boot = Join-Path $stage 'boot'
    New-Item -ItemType Directory -Path $boot | Out-Null
    $world = Join-Path $boot 'world'
    $config = Join-Path $boot 'server.config.json'
    $statusPath = Join-Path $boot 'status.json'
    # A fresh Dedicated world requires a GUID. Persist the one chosen by
    # this invocation so the second boot verifies the same world, not a new one.
    $worldId = [Guid]::NewGuid().ToString('N')
    [ordered]@{
        WorldId = $worldId
        WorldName = 'Isolated Headless Acceptance'
        WorldDirectory = 'world'
        BindAddress = '127.0.0.1'
        MaxClients = 2
        EnableServerPlugins = $false
        AllowSteamFriendJoin = $false
    } | ConvertTo-Json | Set-Content -LiteralPath $config -Encoding utf8
    $bootArgs = @($serverDll, '--config', $config, '--world', $world,
        '--bind', '127.0.0.1', '--port', '0', '--status-file', $statusPath, '--smoke-boot', '--no-pause')
    function Assert-IsolatedBoot {
        param([string]$Name, $Manifest)
        $status = Get-Content -LiteralPath $statusPath -Raw | ConvertFrom-Json
        if ($status.state -ne 'stopped' -or $status.bindAddress -ne '127.0.0.1' -or
            $status.boundPort -le 0 -or $status.boundPort -gt 65535 -or $status.boundPort -eq 7777 -or
            $status.protocolVersion -ne 144 -or $status.worldId -ne $Manifest.WorldId -or
            [ulong]$status.lastOperationId -ne [ulong]$Manifest.LastOperationId) {
            throw "$Name did not report an isolated loopback bind and intact final checkpoint."
        }
        $standalone.Add([ordered]@{
            step = $Name
            protocol = $status.protocolVersion
            bind = $status.bindAddress
            port = $status.boundPort
            generation = $Manifest.Generation
            lastOperationId = $Manifest.LastOperationId
        })
    }
    Invoke-Step -Name 'standalone-boot' -Program 'dotnet' -Arguments $bootArgs
    $manifestPath = Join-Path $world 'current.manifest'
    $first = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    Assert-IsolatedBoot -Name 'standalone-boot' -Manifest $first
    Invoke-Step -Name 'standalone-restart' -Program 'dotnet' -Arguments $bootArgs
    $second = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    Assert-IsolatedBoot -Name 'standalone-restart' -Manifest $second
    if ($first.WorldId -ne $worldId -or $second.WorldId -ne $first.WorldId -or
        $second.Generation -le $first.Generation -or [ulong]$second.LastOperationId -lt [ulong]$first.LastOperationId) {
        throw 'Loopback restart did not advance an intact checkpoint.'
    }
    if ($Measure) {
        Invoke-Step -Name 'synthetic-server-performance' -Program 'dotnet' -Arguments @(
            'run', '--project', 'Tools/WorldServerSmoke/WorldServerSmoke.csproj', '-c', 'Release',
            '--no-build', '--', '--load-perf-acceptance')
    }
    Invoke-Step -Name 'diff-check' -Program 'git' -Arguments @('diff', '--check')
    $completed = $true
}
finally {
    Pop-Location
    foreach ($key in $oldEnv.Keys) {
        [Environment]::SetEnvironmentVariable($key, $oldEnv[$key], 'Process')
    }
    $summary = [ordered]@{
        revision = $revision
        completed = $completed
        trackedSourceModified = $sourceModified
        artifactSha256 = $sha256
        standalone = @($standalone.ToArray())
        liveUnity = 'not-run'
        linuxStandalone = 'not-run-by-this-windows-runner'
        steps = @($steps.ToArray())
    }
    $summary | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $stage 'summary.json') -Encoding utf8
    Write-Host "Dedicated acceptance summary: $(Join-Path $stage 'summary.json')"
}

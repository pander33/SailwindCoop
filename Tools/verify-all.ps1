<#
.SYNOPSIS
    Runs the full local build and smoke-test verification pipeline for SailwindCoop.
.DESCRIPTION
    First fails if product code gained Classic P2P references (Check-ClassicUsage.ps1).
    Builds Debug (unless -SkipDebug), Thunderstore (+ scan-strings), Full Release
    (into the checkout, without changing the installed game), DevConsole, SailwindCoop.Server,
    then runs ProtocolSmoke, RuntimeSmoke, WorldServerSmoke, CompatSmoke, release identity,
    and git diff --check.
    Note: smoke tests run on .NET Framework / stubs; gameplay still requires in-game Unity Mono verification.
#>
[CmdletBinding()]
param(
    [switch]$SkipDebug,
    [switch]$SkipDiffCheck
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Push-Location $repoRoot

$results = New-Object System.Collections.Generic.List[object]
$totalWatch = [System.Diagnostics.Stopwatch]::StartNew()

function Invoke-Step {
    param(
        [string]$Name,
        [scriptblock]$Action
    )
    Write-Host ("`n=== {0} ===" -f $Name) -ForegroundColor Cyan
    $global:LASTEXITCODE = 0
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $Action
    $code = $LASTEXITCODE
    $sw.Stop()
    if ($null -ne $code -and $code -ne 0) {
        throw ("Step '{0}' failed with exit code {1} after {2:F2}s" -f $Name, $code, $sw.Elapsed.TotalSeconds)
    }
    $results.Add([pscustomobject]@{ Step = $Name; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 2) })
}

$psExe = if (Get-Command pwsh -ErrorAction SilentlyContinue) { 'pwsh' } else { 'powershell' }

try {
    Invoke-Step 'Classic P2P references' {
        & $psExe -NoProfile -ExecutionPolicy Bypass -File Tools\Check-ClassicUsage.ps1
    }

    Invoke-Step 'SDK version table' {
        & $psExe -NoProfile -ExecutionPolicy Bypass -File Tools\ModApiSdk\Get-SdkVersions.ps1 -Check
    }

    if (-not $SkipDebug) {
        Invoke-Step 'Build Full (Debug)' {
            dotnet build SailwindCoop.csproj -c Debug -p:OutputPath=bin\Debug\ --nologo
        }
    }

    Invoke-Step 'Build Thunderstore (Release)' {
        dotnet build SailwindCoop.csproj -c Release -p:Edition=Thunderstore --nologo
    }

    Invoke-Step 'Scan Thunderstore DLL strings' {
        & $psExe -NoProfile -ExecutionPolicy Bypass -File Tools\scan-strings.ps1 bin\Thunderstore\SailwindCoop.dll
    }

    Invoke-Step 'Build Full (Release)' {
        dotnet build SailwindCoop.csproj -c Release --nologo
    }

    Invoke-Step 'Author SDK bridge and saved sample destination' {
        $resolvedGameDir = dotnet msbuild SailwindCoop.csproj -p:Configuration=Release -getProperty:GameDir
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($resolvedGameDir)) { throw 'Cannot resolve game reference directory.' }
        $gameDir = $resolvedGameDir.Trim()
        dotnet build Tools/ModApiSdk/Tests/ScopeBridgeSmoke.csproj -c Release "-p:GameDir=$gameDir" --nologo
        if ($LASTEXITCODE -ne 0) { throw 'ScopeBridgeSmoke failed to build.' }
        $smoke = 'Tools/ModApiSdk/Tests/bin/Release/net46/ScopeBridgeSmoke.exe'
        & $smoke current (Join-Path $repoRoot 'bin/Full/SailwindCoop.dll') $gameDir
        if ($LASTEXITCODE -ne 0) { throw 'Current source bridge smoke failed.' }
        & $smoke saved-action-target - $gameDir
    }

    Invoke-Step 'Build Patcher (Release)' {
        dotnet build Patcher\SailwindCoop.Patcher.csproj -c Release --nologo
    }

    Invoke-Step 'Build DevConsole (Release)' {
        dotnet build Tools\DevConsole\DevConsole.csproj -c Release --nologo
    }

    Invoke-Step 'Build ServerContracts (Release)' {
        dotnet build ServerContracts\SailwindCoop.Server.Contracts.csproj -c Release --nologo
    }

    Invoke-Step 'Build Server (Release)' {
        dotnet build Server\SailwindCoop.Server.csproj -c Release --nologo
    }

    Invoke-Step 'Classic in built DLLs' {
        & $psExe -NoProfile -ExecutionPolicy Bypass -Command "& Tools\Check-ClassicUsage.ps1 -Assembly bin\Full\SailwindCoop.dll, bin\Thunderstore\SailwindCoop.dll, Server\bin\Release\net10.0\SailwindCoop.Server.dll; exit `$LASTEXITCODE"
    }

    Invoke-Step 'Build BadLink (Release)' {
        dotnet build Tools\BadLink\BadLink.csproj -c Release --nologo
    }

    Invoke-Step 'Build WorldMap ServerPlugin (Release)' {
        dotnet build ServerPlugins\WorldMap\SailwindWorldMap.ServerPlugin.csproj -c Release --nologo
    }

    Invoke-Step 'ProtocolSmoke' {
        dotnet run --project Tools\ProtocolSmoke\ProtocolSmoke.csproj -c Release --nologo
    }

    Invoke-Step 'RuntimeSmoke' {
        dotnet run --project Tools\RuntimeSmoke\RuntimeSmoke.csproj -c Release --nologo
    }

    Invoke-Step 'PreparedMissionProjectionSmoke' {
        dotnet run --project Tools/PreparedMissionProjectionSmoke/PreparedMissionProjectionSmoke.csproj -c Release --nologo
    }

    Invoke-Step 'Native content admission (Unity boundary)' {
        dotnet run --project Tools/PrefabAdmissionSmoke/PrefabAdmissionSmoke.csproj -c Release --nologo
    }

    Invoke-Step 'WorldServerSmoke' {
        dotnet run --project Tools\WorldServerSmoke\WorldServerSmoke.csproj -c Release --nologo
    }

    Invoke-Step 'CompatSmoke' {
        & $psExe -NoProfile -ExecutionPolicy Bypass -File Tools\CompatSmoke.ps1
    }

    Invoke-Step 'Release identity' {
        & $psExe -NoProfile -ExecutionPolicy Bypass -File Tools\ReleaseIdentitySmoke.ps1
    }

    if (-not $SkipDiffCheck) {
        Invoke-Step 'git diff --check' {
            git diff --check
        }
    }

    $totalWatch.Stop()
    Write-Host ("`nAll {0} verification steps passed in {1:F2}s:" -f $results.Count, $totalWatch.Elapsed.TotalSeconds) -ForegroundColor Green
    foreach ($r in $results) {
        Write-Host ("  [OK] {0,-32} {1,6:F2}s" -f $r.Step, $r.Seconds)
    }
}
finally {
    Pop-Location
}

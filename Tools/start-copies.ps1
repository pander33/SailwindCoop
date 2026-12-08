<#
.SYNOPSIS
  Starts several copies of the game for a co-op test, each with its own Unity log and isolated client slot.

.DESCRIPTION
  Copies of the game started by hand all write to the same Player.log, line by line in turn, and
  the lines carry no time: what one copy logged cannot be told from the other. This script starts
  the first copy as usual (Player.log) and every further copy with Unity's -logFile, so copy 2
  writes Player-2.log, copy 3 Player-3.log, next to Player.log. The log of the previous run of a
  copy is kept as Player-N-prev.log, as the game does for Player.log.

  Each launched copy receives an explicit -coop-slot (0-based) so client identity, profile, name,
  and avatar selection stay deterministic regardless of startup timing. Optional flags reset secondary
  (or all) client profiles for fresh starting-location testing and optionally start a local
  SailwindCoop.Server dedicated world alongside the game windows.

.EXAMPLE
  pwsh Tools/start-copies.ps1
  pwsh Tools/start-copies.ps1 -Copies 3 -Fresh -StartServer -ResetServerWorld
  pwsh Tools/start-copies.ps1 -Copies 2 -FreshAll -NamePrefix "Sailor" -StartServer
  pwsh Tools/start-copies.ps1 -First 2 -Copies 1 -Fresh   # one more copy next to a game that is already running
#>
param(
    [ValidateRange(1, 5)][int]$Copies = 2,
    # Number of the first copy to start; 1 is the copy that writes Player.log.
    [ValidateRange(1, 5)][int]$First = 1,
    [string]$GameDir = (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent),
    # Delay between launches so the first copy claims the BepInEx log and DevConsole port 7778.
    [ValidateRange(0, 60)][int]$DelaySeconds = 3,
    # Reset character identity/profile/co-op slot files for secondary copies (copy >= 2) before launch.
    [switch]$Fresh,
    # Reset character identity/profile/co-op slot files for ALL launched copies (including copy 1).
    [switch]$FreshAll,
    # Optional player name prefix; copy N receives "<NamePrefix> N".
    [string]$NamePrefix = '',
    # Launch a local SailwindCoop.Server window alongside the game copies.
    [switch]$StartServer,
    # Wipe the local test server world directory before starting (requires -StartServer).
    [switch]$ResetServerWorld,
    # Skip building SailwindCoop.Server before launching -StartServer.
    [switch]$NoBuild,
    [ValidateRange(1, 65535)][int]$ServerPort = 7777
)

$ErrorActionPreference = 'Stop'
if ($ResetServerWorld -and -not $StartServer) {
    throw 'Pass -StartServer when using -ResetServerWorld.'
}

$exe = Join-Path $GameDir 'Sailwind.exe'
if (-not (Test-Path $exe)) { throw "Sailwind.exe not found in $GameDir; pass -GameDir." }

$repoRoot = Split-Path $PSScriptRoot -Parent
$logDir = Join-Path $env:USERPROFILE 'AppData\LocalLow\Raw Lion Workshop\Sailwind'
New-Item -ItemType Directory -Force $logDir | Out-Null

$last = $First + $Copies - 1
for ($copy = $First; $copy -le $last; $copy++) {
    if ($copy -eq 1) { continue }
    $log = Join-Path $logDir "Player-$copy.log"
    if (Test-Path $log) {
        try {
            Move-Item -Force $log (Join-Path $logDir "Player-$copy-prev.log")
        }
        catch {
            throw "Failed to rotate '$log' before launch (close any still-running copy #$copy first): $($_.Exception.Message)"
        }
    }
}

if ($StartServer) {
    $serverProj = Join-Path $repoRoot 'Server\SailwindCoop.Server.csproj'
    $serverExe = Join-Path $repoRoot 'Server\bin\Release\net10.0\SailwindCoop.Server.exe'
    if (-not $NoBuild) {
        Write-Host 'Building SailwindCoop.Server (Release)...'
        dotnet build $serverProj -c Release --nologo
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to build SailwindCoop.Server.csproj (exit code $LASTEXITCODE)."
        }
    }
    if (-not (Test-Path $serverExe)) {
        throw "SailwindCoop.Server.exe not found at $serverExe"
    }

    $serverDir = Join-Path $GameDir 'BepInEx\config\SailwindCoop\local-test-server'
    New-Item -ItemType Directory -Force $serverDir | Out-Null

    if ($ResetServerWorld) {
        $wipeTargets = @('world', 'generations', 'operations', 'current.manifest', 'current.manifest.bak', 'previous.manifest', 'previous.manifest.bak', 'template.save', 'template.save.bak', 'server.config.json', 'server.config.json.bak')
        foreach ($rel in $wipeTargets) {
            $full = Join-Path $serverDir $rel
            if (Test-Path $full) {
                try {
                    Remove-Item -Recurse -Force $full
                }
                catch {
                    throw "Failed to wipe '$full' (close any running SailwindCoop.Server instance first): $($_.Exception.Message)"
                }
            }
        }
        Write-Host "Reset local test server world: $serverDir"
    }

    $serverArgs = @('--world', ('"' + $serverDir + '"'), '--port', "$ServerPort", '--name', '"Local Test World"')
    Start-Process -FilePath $serverExe -WorkingDirectory (Split-Path $serverExe -Parent) -ArgumentList $serverArgs
    Write-Host "dedicated server (UDP $ServerPort): $serverDir"
    Start-Sleep -Seconds 1
}

$cleanPrefix = ($NamePrefix -replace '"', '').Trim()
for ($copy = $First; $copy -le $last; $copy++) {
    $slot = $copy - 1
    $launchArgs = [System.Collections.Generic.List[string]]::new()
    [void]$launchArgs.Add('-coop-slot')
    [void]$launchArgs.Add("$slot")

    if ($FreshAll -or ($Fresh -and $copy -ge 2)) {
        [void]$launchArgs.Add('-coop-fresh')
    }
    if (-not [string]::IsNullOrWhiteSpace($cleanPrefix)) {
        $playerName = ($cleanPrefix + ' ' + $copy).Trim()
        [void]$launchArgs.Add('-coop-name')
        [void]$launchArgs.Add(('"' + $playerName + '"'))
    }

    if ($copy -eq 1) {
        Start-Process -FilePath $exe -WorkingDirectory $GameDir -ArgumentList $launchArgs.ToArray()
        Write-Host "copy 1 (Client #1, slot 0): $(Join-Path $logDir 'Player.log')"
    }
    else {
        $log = Join-Path $logDir "Player-$copy.log"
        [void]$launchArgs.Add('-logFile')
        [void]$launchArgs.Add(('"' + $log + '"'))
        Start-Process -FilePath $exe -WorkingDirectory $GameDir -ArgumentList $launchArgs.ToArray()
        Write-Host "copy ${copy} (Client #$copy, slot $slot): $log"
    }

    if ($copy -lt $last) { Start-Sleep -Seconds $DelaySeconds }
}

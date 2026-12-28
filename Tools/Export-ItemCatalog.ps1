<#
.SYNOPSIS
  Exports the start values of every vanilla item from a running game to WorldServer/Data.

.DESCRIPTION
  Needs an isolated game copy (Tools/prepare-acceptance-copies.ps1) with DevConsole and a loaded world.
  Stops when the game is not the supported 1.0.7 build or when a plugin besides SailwindCoop and
  DevConsole is loaded, because the catalog must describe the unmodified game.

.EXAMPLE
  pwsh Tools/Export-ItemCatalog.ps1 -Port 7780
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 65535)][int]$Port = 7778,
    [string]$GameDir = $(if ($env:SAILWIND_DIR) { $env:SAILWIND_DIR } else { 'D:\SteamLibrary\steamapps\common\Sailwind' }),
    [string]$OutFile = (Join-Path (Split-Path $PSScriptRoot -Parent) 'WorldServer\Data\vanilla-items-107.tsv')
)

$ErrorActionPreference = 'Stop'
$console = Join-Path $PSScriptRoot 'DevConsole'
$reply = & (Join-Path $console 'devrun.ps1') -Port $Port -GameDir $GameDir -File (Join-Path $console 'export-item-catalog.snippet') -TimeoutSeconds 120
if (-not $reply) { throw 'The game did not answer.' }
$result = ($reply -join "`n") | ConvertFrom-Json
if (-not $result.ok) { throw "The export failed in the game: $reply" }

$lines = @($result.value.TrimEnd("`n") -split "`n")
$version, $hash, $expected, $plugins = $lines[0] -split "`t"
if ($version -ne '1.0.7' -or $hash -ne $expected) { throw "This is not the supported 1.0.7 build: $version $hash" }
$foreign = @($plugins -split ',' | Where-Object { $_ -and $_ -notin 'com.sailwind.coop', 'com.sailwind.coop.devconsole' })
if ($foreign) { throw "Other plugins are loaded: $($foreign -join ', ')" }
$rows = @($lines | Select-Object -Skip 1)
if (-not $rows) { throw 'No items were read. Load a world first.' }

[IO.File]::WriteAllText($OutFile, "# $version $hash`n" + ($rows -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
Write-Host "$($rows.Count) items -> $OutFile"

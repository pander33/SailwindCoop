
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $GameDir,
    [string] $EconomyOverhaulDll
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'The combined carrier smoke uses the Windows .NET Framework runtime for compiled client checks.' }
$repo = Split-Path -Parent $PSScriptRoot
$game = (Resolve-Path -LiteralPath $GameDir).Path
if (!$EconomyOverhaulDll) {
    $EconomyOverhaulDll = Join-Path $game 'BepInEx/plugins/EconomyOverhaul/EconomyOverhaul.dll'
}
$eo = (Resolve-Path -LiteralPath $EconomyOverhaulDll).Path
$native = (Resolve-Path -LiteralPath (Join-Path $game 'Sailwind_Data/Managed/Assembly-CSharp.dll')).Path
$output = Join-Path $repo ('bin/CarrierAcceptance/' + [Guid]::NewGuid().ToString('N'))
$plugin = Join-Path $output 'SailwindCoop.dll'
$oldPlugin = [Environment]::GetEnvironmentVariable('SAILWINDCOOP_SMOKE_PLUGIN', 'Process')

function Invoke-Dotnet([string] $Label, [string[]] $Cli) {
    Write-Host "`n=== $Label ==="
    & dotnet @Cli
    if ($LASTEXITCODE -ne 0) { throw "$Label failed (exit $LASTEXITCODE)." }
}
Push-Location -LiteralPath $repo
try {
    Invoke-Dotnet 'Native/EO payer and placement metadata' @(
        'run', '--project', 'Tools/EconomyOverhaulContractSmoke/EconomyOverhaulContractSmoke.csproj',
        '-c', 'Release', "-p:GameDir=$game", '--', $eo, $native)
    # The main project's default Release destination is the active BepInEx tree; always override it.
    Invoke-Dotnet 'Isolated Full client build' @(
        'build', 'SailwindCoop.csproj', '-c', 'Release', '-p:Edition=Full',
        "-p:GameDir=$game", "-p:OutputPath=$output", '--nologo')
    if (!(Test-Path -LiteralPath $plugin -PathType Leaf)) { throw "Expected fresh smoke input was not built: $plugin" }
    $env:SAILWINDCOOP_SMOKE_PLUGIN = $plugin
    Invoke-Dotnet 'Compiled client carrier, retry, and handover checks' @(
        'run', '--project', 'Tools/RuntimeSmoke/RuntimeSmoke.csproj', '-c', 'Release',
        "-p:GameDir=$game", '--', '--dedicated-parity-only')
    Invoke-Dotnet 'Classic and Dedicated protocol checks' @(
        'run', '--project', 'Tools/ProtocolSmoke/ProtocolSmoke.csproj', '-c', 'Release', "-p:GameDir=$game")
    Invoke-Dotnet 'Dedicated carrier fanout, storage age, and persistence fixtures' @(
        'run', '--project', 'Tools/WorldServerSmoke/WorldServerSmoke.csproj', '-c', 'Release',
        '--', '--dedicated-parity-only')
    Write-Host 'Offline carrier acceptance passed. Unity/Harmony, live billing, and two-client UI were not exercised.'
}
finally {
    [Environment]::SetEnvironmentVariable('SAILWINDCOOP_SMOKE_PLUGIN', $oldPlugin, 'Process')
    Pop-Location
}

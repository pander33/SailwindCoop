<#
.SYNOPSIS
  Builds isolated copies of the game for the Embedded A/B acceptance run. Never starts the game.

.DESCRIPTION
  Windows copies of Sailwind started from one folder, or from a plain folder copy, share
  Application.persistentDataPath and PlayerPrefs, so they share the real saves. -coop-slot and
  -logFile do not change that. Unity derives both locations from the company and product names in
  PlayerSettings, so every copy made here gets its own product name in
  Sailwind_Data/globalgamemanagers and Sailwind_Data/app.info.

  The new name has the same length as "Sailwind" (8 characters), so the serialized asset is patched
  in place without moving any other byte. The script refuses to continue unless the company and
  product strings occur exactly once, next to each other.

  Each copy contains the game, BepInEx core, SailwindCoop and DevConsole, with mod logging on.
  Configs, saves and other plugins of the installed game are not copied, and the installed game is
  only read. acceptance-run.json records the build under test and the launch commands.

.EXAMPLE
  dotnet build SailwindCoop.csproj -c Release
  dotnet build Tools/DevConsole/DevConsole.csproj -c Release
  pwsh Tools/prepare-acceptance-copies.ps1 -Destination D:\SailwindAcceptance\run1
#>
[CmdletBinding()]
param(
    # New folder for this run, outside the game folder. About 5 GB for each copy.
    [Parameter(Mandatory)][string]$Destination,
    [ValidateRange(1, 5)][int]$Copies = 2,
    [string]$GameDir = (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent),
    [string]$PluginDir = (Join-Path (Split-Path $PSScriptRoot -Parent) 'bin\Full'),
    [string]$DevConsoleDll = (Join-Path $PSScriptRoot 'DevConsole\bin\Release\SailwindCoopDevConsole.dll')
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
$company = 'Raw Lion Workshop'
$stockProduct = 'Sailwind'
$latin1 = [System.Text.Encoding]::GetEncoding(28591)

# Unity stores a string as int32 length, bytes, then zero padding to a multiple of four.
function Get-UnityString([string]$Text) {
    $padding = (4 - $Text.Length % 4) % 4
    $latin1.GetString([BitConverter]::GetBytes([int]$Text.Length)) + $Text + ([string][char]0 * $padding)
}

# Offset of the product name characters, or an exception when the layout is not the expected one.
function Find-ProductName([byte[]]$Asset, [string]$Product) {
    $text = $latin1.GetString($Asset)
    $prefix = Get-UnityString $company
    $needle = $prefix + (Get-UnityString $Product)
    $at = $text.IndexOf($needle, [StringComparison]::Ordinal)
    if ($at -lt 0 -or $text.IndexOf($needle, $at + 1, [StringComparison]::Ordinal) -ge 0) {
        throw "Expected exactly one '$company' / '$Product' pair in globalgamemanagers. The game build may have changed."
    }
    $at + $prefix.Length + 4
}

function Copy-Tree([string]$From, [string]$To) {
    & robocopy $From $To /E /XJ /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE for $From" }
    $global:LASTEXITCODE = 0
}

$GameDir = (Resolve-Path -LiteralPath $GameDir).Path.TrimEnd('\')
$Destination = [IO.Path]::GetFullPath($Destination).TrimEnd('\')
if (($Destination + '\').StartsWith($GameDir + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose a destination outside the game folder.'
}
if (Test-Path -LiteralPath $Destination) { throw "Destination already exists: $Destination" }

$sourceAsset = Join-Path $GameDir 'Sailwind_Data\globalgamemanagers'
$pluginDll = Join-Path $PluginDir 'SailwindCoop.dll'
$rootFiles = 'Sailwind.exe', 'UnityPlayer.dll', 'UnityCrashHandler64.exe', 'winhttp.dll', 'doorstop_config.ini'
foreach ($file in @($rootFiles | ForEach-Object { Join-Path $GameDir $_ }) + $sourceAsset, $pluginDll, $DevConsoleDll) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Required file not found: $file" }
}
$stockAsset = [IO.File]::ReadAllBytes($sourceAsset)
$nameOffset = Find-ProductName $stockAsset $stockProduct

$runId = [Guid]::NewGuid().ToString('N').Substring(0, 5)
$saveRoot = Join-Path $env:USERPROFILE "AppData\LocalLow\$company"
$clients = foreach ($index in 0..($Copies - 1)) {
    $label = [string][char]([int][char]'A' + $index)
    $product = "Sw$runId$label"
    if ($product.Length -ne $stockProduct.Length) { throw "Internal error: '$product' has the wrong length." }
    $saves = Join-Path $saveRoot $product
    if ((Test-Path -LiteralPath $saves) -or (Test-Path -LiteralPath "HKCU:\Software\$company\$product")) {
        throw "Data for product '$product' already exists. Run the script again."
    }
    [pscustomobject]@{
        Label = $label; Product = $product; Slot = $index
        Directory = Join-Path $Destination "client$label"; PersistentDataPath = $saves
    }
}

foreach ($client in $clients) {
    Write-Host "Copying client $($client.Label) -> $($client.Directory)"
    New-Item -ItemType Directory -Path $client.Directory | Out-Null
    foreach ($file in $rootFiles) { Copy-Item -LiteralPath (Join-Path $GameDir $file) -Destination $client.Directory }
    foreach ($tree in 'Sailwind_Data', 'MonoBleedingEdge', 'BepInEx\core') {
        Copy-Tree (Join-Path $GameDir $tree) (Join-Path $client.Directory $tree)
    }
    Copy-Tree $PluginDir (Join-Path $client.Directory 'BepInEx\plugins\SailwindCoop')
    $patcherDll = Join-Path $repoRoot 'bin\Patcher\SailwindCoop.Patcher.dll'
    if ((Split-Path $PluginDir -Leaf) -ne 'Thunderstore' -and (Test-Path -LiteralPath $patcherDll -PathType Leaf)) {
        $patcherDst = Join-Path $client.Directory 'BepInEx\patchers\SailwindCoop'
        New-Item -ItemType Directory -Path $patcherDst -Force | Out-Null
        Copy-Item -LiteralPath $patcherDll -Destination $patcherDst -Force
    }
    $consoleDir = Join-Path $client.Directory 'BepInEx\plugins\SailwindCoopDevConsole'
    New-Item -ItemType Directory -Path $consoleDir, (Join-Path $client.Directory 'BepInEx\config') | Out-Null
    Copy-Item -LiteralPath $DevConsoleDll -Destination $consoleDir
    [IO.File]::WriteAllText((Join-Path $client.Directory 'BepInEx\config\com.sailwind.coop.cfg'),
        "[Debug]`r`n`r`nEnableLogging = true`r`n")

    $assetPath = Join-Path $client.Directory 'Sailwind_Data\globalgamemanagers'
    $asset = [IO.File]::ReadAllBytes($assetPath)
    if ((Find-ProductName $asset $stockProduct) -ne $nameOffset) { throw 'The copied asset differs from the source.' }
    [Array]::Copy($latin1.GetBytes($client.Product), 0, $asset, $nameOffset, $stockProduct.Length)
    [IO.File]::WriteAllBytes($assetPath, $asset)
    [IO.File]::WriteAllText((Join-Path $client.Directory 'Sailwind_Data\app.info'), "$company`n$($client.Product)")

    # Read back from disk: the new name is in place and nothing else moved.
    $check = [IO.File]::ReadAllBytes($assetPath)
    $different = 0
    for ($i = 0; $i -lt $stockAsset.Length; $i++) { if ($check[$i] -ne $stockAsset[$i]) { $different++ } }
    if ($check.Length -ne $stockAsset.Length -or (Find-ProductName $check $client.Product) -ne $nameOffset -or
        $different -gt $stockProduct.Length) {
        throw "Product name check failed for client $($client.Label)."
    }
}

$launch = foreach ($client in $clients) {
    # The game folder must be the working directory: Doorstop resolves its target from it.
    "Start-Process '$($client.Directory)\Sailwind.exe' -WorkingDirectory '$($client.Directory)' " +
        "-ArgumentList '-coop-slot $($client.Slot) -logFile `"$($client.Directory)\Player.log`"'"
}
[ordered]@{
    createdUtc       = [DateTime]::UtcNow.ToString('o')
    commit           = (& git -C $repoRoot rev-parse HEAD)
    uncommittedFiles = @(& git -C $repoRoot status --porcelain).Count
    pluginSha256     = (Get-FileHash -LiteralPath $pluginDll -Algorithm SHA256).Hash
    gameSha256       = (Get-FileHash -LiteralPath (Join-Path $GameDir 'Sailwind_Data\Managed\Assembly-CSharp.dll') -Algorithm SHA256).Hash
    clients          = @($clients)
    launch           = @($launch)
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $Destination 'acceptance-run.json') -Encoding utf8NoBOM

Write-Host "`nReady: $Destination" -ForegroundColor Green
Write-Host 'Close the installed game, then start the copies in this order. DevConsole takes port 7778 for the first and 7779 for the second:'
$launch | ForEach-Object { Write-Host "  $_" }
Write-Host 'Confirm Application.persistentDataPath in every copy before New or Join. Expected:'
$clients | ForEach-Object { Write-Host "  $($_.Label): $($_.PersistentDataPath)" }

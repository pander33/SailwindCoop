<#
.SYNOPSIS
  Fails when product code refers to the removed Classic P2P symbols again.

.DESCRIPTION
  Counts source lines that mention each symbol in the shipped C# directories, tracked and new files
  alike, and compares them with Tools/classic-usage-baseline.json. Text after "//" does not count,
  so a comment may still name a removed type. Tools/ is not scanned: its smoke tests keep negative
  samples of the old protocol on purpose.

  A count may only go down. After removing references, run with -Update to lower the baseline.
  -Update never raises a number.

.EXAMPLE
  pwsh Tools/Check-ClassicUsage.ps1
  pwsh Tools/Check-ClassicUsage.ps1 -List IsP2PHost
  pwsh Tools/Check-ClassicUsage.ps1 -Update
#>
[CmdletBinding()]
param(
    [switch]$Update,
    # Print every counted line of one symbol, then exit.
    [string]$List,
    [string]$BaselinePath
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $BaselinePath) { $BaselinePath = Join-Path $PSScriptRoot 'classic-usage-baseline.json' }
$paths = 'Avatar', 'ModApi', 'Net', 'Runtime', 'Server', 'ServerContracts', 'ServerPlugins', 'Sync', 'Voice', 'WorldServer', 'Plugin.cs'
$symbols = [ordered]@{
    'CoopNet'                 = '\bCoopNet\b'
    'PeerSession'             = '\bPeerSession\b'
    'LinkState'               = '\bLinkState\b'
    'SaveTransferSync'        = '\bSaveTransferSync\b'
    'VersionForHost'          = '\bVersionForHost\b'
    'Role.Host/Client'        = '\bRole\.(Host|Client)\b'
    'IsP2PHost'               = '\bIsP2PHost\b'
    'IsP2PClientOrDedicated'  = '\bIsP2PClientOrDedicated\b'
    'RelayBubbleOrP2P'        = '\bRelayBubbleOrP2P\b'
    '_legacyIsHost'           = '\b_legacyIsHost\b'
    'LegacyP2P'               = '\bLegacyP2P\b'
    'ClassicP2PVersion'       = '\bClassicP2PVersion\b'
    'P2PConnectionKeyPrefix'  = '\bP2PConnectionKeyPrefix\b'
    'DedicatedRedirectMarker' = '\bDedicatedRedirectMarker\b'
    'SW_REDIRECT_DEDICATED'   = '\bSW_REDIRECT_DEDICATED\b'
    'ClassicLanCarrierAuth'   = '\bClassicLanCarrierAuth\b'
}

# Every code line that names a symbol: File, Line, Symbol, Text.
function Find-ClassicUsage {
    $raw = & git -C $repoRoot grep --untracked -n -I -E ($symbols.Values -join '|') -- $paths
    if ($LASTEXITCODE -gt 1) { throw "git grep failed with exit code $LASTEXITCODE." }
    foreach ($row in $raw) {
        $file, $line, $text = $row -split ':', 3
        if ($file -notlike '*.cs') { continue }
        $code = ($text -split '//', 2)[0]
        foreach ($name in $symbols.Keys) {
            if ($code -cmatch $symbols[$name]) {
                [pscustomobject]@{ File = $file; Line = [int]$line; Symbol = $name; Text = $text.Trim() }
            }
        }
    }
}

$found = @(Find-ClassicUsage)
if ($List) {
    if (-not $symbols.Contains($List)) { throw "Unknown symbol '$List'. Known: $($symbols.Keys -join ', ')." }
    $found | Where-Object Symbol -eq $List | ForEach-Object { '{0}:{1}: {2}' -f $_.File, $_.Line, $_.Text }
    exit 0
}

$current = [ordered]@{}
foreach ($name in $symbols.Keys) { $current[$name] = @($found | Where-Object Symbol -eq $name).Count }

$baseline = $null
if (Test-Path -LiteralPath $BaselinePath) {
    $baseline = Get-Content -LiteralPath $BaselinePath -Raw | ConvertFrom-Json
}
elseif (-not $Update) { throw "Baseline not found: $BaselinePath. Create it with -Update." }

$grown = [System.Collections.Generic.List[string]]::new()
$shrunk = $false
foreach ($name in $symbols.Keys) {
    $limit = if ($baseline -and $baseline.PSObject.Properties[$name]) { [int]$baseline.$name } elseif ($Update) { $current[$name] } else { 0 }
    $note = ''
    if ($current[$name] -gt $limit) { $grown.Add($name); $note = "  <-- limit $limit" }
    elseif ($current[$name] -lt $limit) { $shrunk = $true; $note = "  (was $limit)" }
    Write-Host ('  {0,-24} {1,4}{2}' -f $name, $current[$name], $note)
}

if ($grown.Count -gt 0) {
    Write-Host "New Classic P2P references: $($grown -join ', '). Use the WorldServer path instead." -ForegroundColor Red
    Write-Host "Locations: pwsh Tools/Check-ClassicUsage.ps1 -List '$($grown[0])'"
    exit 1
}
if ($Update) {
    $current | ConvertTo-Json | Set-Content -LiteralPath $BaselinePath -Encoding ascii
    Write-Host "Baseline written: $BaselinePath" -ForegroundColor Green
}
elseif ($shrunk) { Write-Host 'References were removed. Run with -Update to lower the baseline.' -ForegroundColor Yellow }
exit 0

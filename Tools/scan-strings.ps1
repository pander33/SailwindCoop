<#
.SYNOPSIS
  Lists the string literals of a .NET assembly that match a pattern.

.DESCRIPTION
  Tools/pack.ps1 scans the #US (user string) heap for text belonging to the Full edition’s mod-download feature.
  Exits with status 1 when something matches.

.EXAMPLE
  pwsh Tools/scan-strings.ps1 bin\Thunderstore\SailwindCoop.dll
#>
param(
    [Parameter(Mandatory = $true)][string]$Path,
    # Match download terms case-insensitively and the two Full-edition captions exactly as displayed.
    [string]$Pattern = '(?i:download|upload)|Sharing:|RESTART THE GAME|mod chunk|mod file|(?i:mods\b.{0,20}\b(were|are) installed)|waiting for a game restart|compared or shared|coop-installed|shared mods|not shared'
)

$ErrorActionPreference = 'Stop'
$stream = [System.IO.File]::OpenRead((Resolve-Path $Path))
try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
    $found = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::Ordinal)
    $handle = [System.Reflection.Metadata.Ecma335.MetadataTokens]::UserStringHandle(1)
    while (-not $handle.IsNil) {
        $text = $metadata.GetUserString($handle)
        if ($text -cmatch $Pattern) { [void]$found.Add($text) }
        $handle = [System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetNextHandle($metadata, $handle)
    }
}
finally { $stream.Dispose() }

foreach ($text in $found) {
    $line = $text -replace '\r?\n', '\n'
    Write-Host ('  ' + $line.Substring(0, [Math]::Min(150, $line.Length)))
}
Write-Host "$($found.Count) matching string(s) in $Path"
exit ([int]($found.Count -gt 0))

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Evidence,
    [Parameter(Mandatory)][string]$OutputPath,
    [switch]$ApproveDisposableReference
)

$ErrorActionPreference = 'Stop'
if (!$ApproveDisposableReference) { throw 'Use -ApproveDisposableReference only for observations from your disposable offline reference client.' }
if (!$Evidence.Count) { throw 'At least one carrier observation is required.' }
$carriers = [System.Collections.Generic.List[object]]::new()
$ids = [System.Collections.Generic.HashSet[int]]::new()
$foundation = $null
$keys = @('Format','GameBuild','GameVersion','GameAssemblySha256','FxMode','FxDay','Rates','MaximumDays','SmoothFx','EoAssemblySha256','EoSettingsSha256')
foreach ($path in $Evidence) {
    $record = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    if ($record.Format -ne 1 -or $record.GameBuild -ne '27229928' -or $record.GameVersion -ne '1.0.2' -or
        $record.Carriers.Count -ne 1 -or $record.Carriers[0].Items.Count -eq 0) {
        throw "Expected one captured native carrier: $path"
    }
    $descriptor = [ordered]@{}
    foreach ($key in $keys) {
        if ($record.Contains($key)) { $descriptor[$key] = $record[$key] }
    }
    if ($null -eq $foundation) { $foundation = $descriptor }
    elseif (($descriptor | ConvertTo-Json -Depth 8 -Compress) -cne ($foundation | ConvertTo-Json -Depth 8 -Compress)) {
        throw "Carrier evidence does not share the exact same reference profile and currency vector: $path"
    }
    $carrier = $record.Carriers[0]
    $id = [int]$carrier.CarrierId
    if ($id -lt 0 -or $id -gt 49 -or !$ids.Add($id)) { throw "Duplicate or invalid native carrier ID $id." }
    foreach ($item in $carrier.Items) {
        $age = [string]$item.NativeReadBackAge
        if (!$item.Contains('NativeReadBackAge') -or !$item.Contains('NativeReadBackFee') -or
            !$item.ObservedWithdrawFees.Contains($age) -or $item.ObservedWithdrawFees[$age] -ne $item.NativeReadBackFee) {
            throw "Missing native withdrawal cross-check for carrier $id prefab $($item.Prefab)."
        }
    }
    $carriers.Add($carrier)
}
$foundation['Carriers'] = @($carriers | Sort-Object CarrierId)
$full = [IO.Path]::GetFullPath($OutputPath)
$dir = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($full))
while ($dir -ne $null) {
    if (!$dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Use an existing output directory without reparse points.'
    }
    $dir = $dir.Parent
}
$bytes = [Text.UTF8Encoding]::new($false).GetBytes(($foundation | ConvertTo-Json -Depth 12))
$stream = [IO.File]::Open($full, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write($bytes, 0, $bytes.Length) }
finally { $stream.Dispose() }
Write-Output "Wrote $full. The server independently validates and pins it on first activation."

# Build and validate an exact-name candidate on the destination volume. A failed
# check must not replace the previous same-version archive or its identity proof.
function New-CheckedReleaseArchive([string]$Destination, [scriptblock]$Build, [scriptblock]$Check, [bool]$Historical = $false) {
    $target = [IO.Path]::GetFullPath($Destination)
    $parent = [IO.Path]::GetDirectoryName($target)
    $scratch = Join-Path $parent ('.release-candidate-' + [Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($scratch)
    $pending = Join-Path $scratch ([IO.Path]::GetFileName($target))
    try {
        & $Build $pending
        & $Check $pending
        if (!$Historical -and ![IO.File]::Exists("$pending.identity.json")) { throw 'Validated candidate has no identity sidecar' }
        [IO.File]::Move($pending, $target, $true)
        if ($Historical) { [IO.File]::Delete("$target.identity.json") }
        else { [IO.File]::Move("$pending.identity.json", "$target.identity.json", $true) }
    } finally {
        [IO.File]::Delete($pending)
        [IO.File]::Delete("$pending.identity.json")
        [IO.Directory]::Delete($scratch, $false)
    }
}

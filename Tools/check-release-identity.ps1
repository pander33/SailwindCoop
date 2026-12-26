<# Inspect payloads, not filenames. Record creates an immutable-content sidecar at packaging;
   Verify requires it still match; Pair requires both pinned packages from this exact checkout.
   Preserve checks historical packaging-only updates without falsely attributing the old DLL to HEAD. #>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Record','Verify','Inspect','Pair','Preserve')][string]$Mode,
    [ValidateSet('client','server')][string]$Role = 'client',
    [Parameter(Mandatory)][string]$Archive,
    [string]$ServerArchive,
    [string]$PublishedPluginHash
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $PSScriptRoot 'ReleaseIdentity/ReleaseIdentity.csproj'
$path = (Resolve-Path -LiteralPath $Archive).ProviderPath
if ($Mode -eq 'Preserve') {
    if ($PublishedPluginHash -notmatch '^[0-9a-fA-F]{64}$') { throw 'Expected SHA-256 of original published DLL' }
    $arguments = @('preserve', $path, $PublishedPluginHash)
} else {
    $commit = & git -C $root rev-parse --verify 'HEAD^{commit}'
    if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^(?:[0-9a-f]{40}|[0-9a-f]{64})$') { throw 'No exact release source commit' }
    $source = (& git -C $root show 'HEAD:Net/Protocol.cs') -join [Environment]::NewLine
    if ($LASTEXITCODE -ne 0 -or $source -notmatch '(?m)^\s*public const int Version = (\d+);') { throw 'No committed Protocol.Version' }
    $wire = $Matches[1]
    $pluginSource = (& git -C $root show 'HEAD:Plugin.cs') -join [Environment]::NewLine
    if ($LASTEXITCODE -ne 0) { throw 'No committed Plugin.Version' }
    . (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
    $version = Get-PluginReleaseVersion $pluginSource
    if ($Mode -eq 'Record') {
        # An informational version may still say HEAD when the actual build used edited/new sources.
        $dirty = & git -C $root status --porcelain --untracked-files=normal
        if ($LASTEXITCODE -ne 0 -or $dirty) { throw 'Pin release builds from a clean checkout into ignored dist or an external directory' }
    }
    if ($Mode -eq 'Pair') {
        if (!$ServerArchive) { throw 'Pair requires the actual -ServerArchive' }
        $arguments = @('pair', $path, (Resolve-Path -LiteralPath $ServerArchive).ProviderPath, $wire, $commit, $version)
    } else {
        $arguments = @($Mode.ToLowerInvariant(), $Role, $path, $wire, $commit, $version)
    }
}
& dotnet run --project $project -c Release -- @arguments
if ($LASTEXITCODE -ne 0) { throw "Release $Mode check failed (exit $LASTEXITCODE)" }

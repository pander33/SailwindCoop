# One version contract for local packaging and the CI tag resolver.
# The client version is Plugin.Version (not the general CLR assembly version).
function Get-PluginReleaseVersion([string]$Source) {
    if ($Source -cmatch '(?m)^\s*public const string Version = "((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))";') {
        return $Matches[1]
    }
    throw 'Plugin.Version must be a plain semantic Major.Minor.Patch in Plugin.cs'
}

function Resolve-ServerReleaseVersion([string]$PluginVersion, [string]$RequestedVersion) {
    if ([string]::IsNullOrWhiteSpace($RequestedVersion)) { return $PluginVersion }
    $clean = $RequestedVersion.Trim()
    # SemVer prerelease identifiers cannot be empty or numeric with leading zeroes.
    $parts = $clean -split '-', 2
    if ($clean -cnotmatch '^(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z' -or
        ($parts.Length -eq 2 -and $parts[1] -cmatch '(?:^|\.)0[0-9]+(?:\.|\z)')) {
        throw "Invalid SemVer release tag/version: $RequestedVersion"
    }
    $baseVersion = $parts[0]
    if ($baseVersion -cne $PluginVersion) {
        throw "Release tag/version $clean does not match Plugin.Version $PluginVersion"
    }
    return $clean
}

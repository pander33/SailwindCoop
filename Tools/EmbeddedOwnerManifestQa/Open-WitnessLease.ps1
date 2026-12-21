# Dot-source only in the supervising QA PowerShell process. This file does not
# provision a game, create a key, launch a process, or open a network endpoint.
function Open-EmbeddedOwnerWitnessLease {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Run,
        [Parameter(Mandatory)][string]$ExpectedSha256,
        [Parameter(Mandatory)][string]$ChildTempRoot
    )
    if ($Run -cnotmatch '\A[0-9a-f]{32}\z' -or $Run -eq ('0' * 32) -or
        $ExpectedSha256 -notmatch '\A[a-f0-9]{64}\z') {
        throw 'An exact nonzero QA run ID and externally recorded witness digest are required.'
    }
    function Get-CanonicalTemp([string]$Value) {
        if ([string]::IsNullOrWhiteSpace($Value) -or $Value.Length -lt 3 -or
            $Value.Substring(0,2) -notmatch '\A[A-Za-z]:\z' -or
            ($Value[2] -ne [char]92 -and $Value[2] -ne '/')) {
            throw 'The QA scratch directory must be an absolute local-drive path.'
        }
        $absolute = [IO.Path]::GetFullPath($Value)
        $drive = [IO.Path]::GetPathRoot($absolute)
        $trim = [char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
        $canonical = $absolute.TrimEnd($trim)
        if ($canonical.Length -le $drive.TrimEnd($trim).Length) {
            throw 'The QA scratch directory must be below its drive root.'
        }
        return $canonical
    }
    $tempRoot = Get-CanonicalTemp $ChildTempRoot
    if ((Get-CanonicalTemp $env:TEMP) -ine $tempRoot -or (Get-CanonicalTemp $env:TMP) -ine $tempRoot -or
        (Get-CanonicalTemp ([IO.Path]::GetTempPath())) -ine $tempRoot) {
        throw 'Supervisor TEMP/TMP/GetTempPath and the planned child TEMP/TMP must be identical.'
    }
    $packageRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($tempRoot, 'SailwindCoop.UnityQA',
        $Run, 'clientA', 'BepInEx', 'plugins', 'EmbeddedOwnerManifestQa'))
    $witness = [IO.Path]::Combine($packageRoot, 'SailwindCoop.EmbeddedOwnerManifestQa.dll')
    function Assert-RegularDirectoryChain([string]$Directory) {
        for ($dir = [IO.DirectoryInfo]::new($Directory); $null -ne $dir; $dir = $dir.Parent) {
            $attrs = [IO.File]::GetAttributes($dir.FullName)
            if (($attrs -band [IO.FileAttributes]::Directory) -eq 0 -or
                ($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Expected an ordinary, existing QA directory chain.'
            }
        }
    }
    function Assert-ExactWitness {
        Assert-RegularDirectoryChain $packageRoot
        $attrs = [IO.File]::GetAttributes($witness)
        if (($attrs -band ([IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint)) -ne 0) {
            throw 'The QA witness must be an ordinary file.'
        }
        $items = @([IO.Directory]::EnumerateFileSystemEntries($packageRoot) | Select-Object -First 2)
        if ($items.Count -ne 1 -or $items[0] -ine $witness) {
            throw 'Expected one exact witness file in the QA package directory.'
        }
    }

    Assert-ExactWitness
    $lease = [IO.File]::Open($witness, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        Assert-ExactWitness
        if ($lease.Length -le 0 -or $lease.Length -gt (1MB)) { throw 'Unexpected witness size.' }
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($lease)).Replace('-', '') }
        finally { $sha.Dispose() }
        if ($actual -ine $ExpectedSha256) { throw 'Witness does not match the reviewed digest.' }
        $lease.Position = 0
        # The caller retains the handle until the vetted A process exits.
        # Do not relax sharing if the standard loader refuses the open.
        return ,$lease
    }
    catch {
        $lease.Dispose()
        throw
    }
}

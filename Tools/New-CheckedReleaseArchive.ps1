# Build and validate exact-name candidates on the destination volume. File promotion
# is atomic per file, with backups retained until the entire set has been promoted.
# This protects a previous release against a refusal or a later failed file replacement;
# callers must still serialize pack invocations (there is no cross-process transaction).
function New-CheckedReleaseSet(
    [string]$DestinationDirectory, [string[]]$FileNames,
    [scriptblock]$BuildSet, [scriptblock]$CheckSet, [string[]]$DeleteNames = @()
) {
    $target = [IO.Path]::GetFullPath($DestinationDirectory)
    [void][IO.Directory]::CreateDirectory($target)
    $target = (Resolve-Path -LiteralPath $target).ProviderPath
    $workspace = Join-Path $target ('.release-candidate-' + [Guid]::NewGuid().ToString('N'))
    $candidate = Join-Path $workspace 'new'
    $backup = Join-Path $workspace 'backup'
    [void][IO.Directory]::CreateDirectory($candidate)
    [void][IO.Directory]::CreateDirectory($backup)
    $keepBackup = $false
    try {
        $allNames = @($FileNames) + @($DeleteNames | Where-Object { $null -ne $_ })
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($name in $allNames) {
            if (!$name -or $name -in @('.','..') -or $name -match '[\\/:]' -or
                $name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
                !$seen.Add($name)) { throw "Invalid or duplicate release filename: $name" }
        }
        & $BuildSet $candidate
        & $CheckSet $candidate
        # Reject directories and links, even for historical sidecar removal, before replacing any file.
        foreach ($name in $allNames) {
            $destination = Join-Path $target $name
            $item = Get-Item -LiteralPath $destination -Force -ErrorAction SilentlyContinue
            if ($item -and ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
                throw "Not a regular release file: $destination"
            }
        }
        foreach ($name in $FileNames) {
            $src = Join-Path $candidate $name
            $item = Get-Item -LiteralPath $src -Force -ErrorAction SilentlyContinue
            if (!$item -or $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Validated set is missing regular file: $name"
            }
        }
        $promoted = [Collections.Generic.List[object]]::new()
        try {
            foreach ($name in $allNames) {
                $destination = Join-Path $target $name
                $src = Join-Path $candidate $name
                $saved = Join-Path $backup $name
                if ($DeleteNames -contains $name) {
                    if ([IO.File]::Exists($destination)) {
                        [IO.File]::Move($destination, $saved)
                        $promoted.Add(@{Destination=$destination; Backup=$saved; HadFile=$true})
                    }
                } elseif ([IO.File]::Exists($destination)) {
                    [IO.File]::Replace($src, $destination, $saved)
                    $promoted.Add(@{Destination=$destination; Backup=$saved; HadFile=$true})
                } else {
                    # No overwrite: another writer racing this branch cannot lose its new file.
                    [IO.File]::Move($src, $destination)
                    $promoted.Add(@{Destination=$destination; Backup=$saved; HadFile=$false})
                }
            }
        } catch {
            $problem = $_
            for ($i = $promoted.Count - 1; $i -ge 0; $i--) {
                $step = $promoted[$i]
                try {
                    if ($step.HadFile) { [IO.File]::Move($step.Backup, $step.Destination, $true) }
                    else { [IO.File]::Delete($step.Destination) }
                } catch {
                    $keepBackup = $true
                    Write-Warning "Release rollback could not restore $($step.Destination); preserved recovery folder: $workspace"
                }
            }
            # Replace can report an error *after* creating a backup. Restore an unaccounted
            # original too. Never discard an original that a rollback could not restore.
            foreach ($original in @(Get-ChildItem -LiteralPath $backup -File -Force)) {
                if (!$seen.Contains($original.Name)) { $keepBackup = $true; continue }
                try { [IO.File]::Move($original.FullName, (Join-Path $target $original.Name), $true) }
                catch { $keepBackup = $true }
            }
            if ($keepBackup) { throw "Release promotion failed; recovery data preserved at $workspace : $problem" }
            throw $problem
        }
    } finally {
        if (!$keepBackup) {
            # Never recursively delete a computed path until its resolved parent and unique leaf
            # have been checked. The staging root was created by this invocation alone.
            try {
                $resolved = (Resolve-Path -LiteralPath $workspace).ProviderPath
                $item = Get-Item -LiteralPath $resolved -Force
                if ([IO.Path]::GetDirectoryName($resolved) -cne $target.TrimEnd([IO.Path]::DirectorySeparatorChar) -or
                    [IO.Path]::GetFileName($resolved) -notmatch '^\.release-candidate-[0-9a-f]{32}$' -or
                    ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "Unsafe staging cleanup path: $resolved"
                }
                Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction Stop
            } catch {
                # Cleanup is not publication. Report retained scratch/backup data instead of
                # claiming the already-promoted release failed and tempting a blind retry.
                Write-Warning "Release scratch cleanup incomplete at $workspace : $_"
            }
        }
    }
}

# Compatible single-archive entry point, including packaging-only historical output.
function New-CheckedReleaseArchive([string]$Destination, [scriptblock]$Build, [scriptblock]$Check, [bool]$Historical = $false) {
    $target = [IO.Path]::GetFullPath($Destination)
    $leaf = [IO.Path]::GetFileName($target)
    $names = if ($Historical) { @($leaf) } else { @($leaf, "$leaf.identity.json") }
    $deletes = @(); if ($Historical) { $deletes = @("$leaf.identity.json") }
    New-CheckedReleaseSet ([IO.Path]::GetDirectoryName($target)) $names {
        param($dir)
        & $Build (Join-Path $dir $leaf)
    } {
        param($dir)
        & $Check (Join-Path $dir $leaf)
    } $deletes
}

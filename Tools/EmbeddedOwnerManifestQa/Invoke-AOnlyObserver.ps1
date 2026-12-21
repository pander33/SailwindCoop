# Opt-in launcher, not a deployment/installation script. Do not execute -Launch
# before separate approval of the staged manifest, exact binaries, and driver.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Run,
    [Parameter(Mandatory)][string]$ChildTempRoot,
    [Parameter(Mandatory)][string]$WitnessSha256,
    [Parameter(Mandatory)][string]$CoopSha256,
    [Parameter(Mandatory)][string]$ProductAssetSha256,
    [Parameter(Mandatory)][string]$ExeSha256,
    [Parameter(Mandatory)][string]$PayloadManifestSha256,
    [Parameter(Mandatory)][string]$LiteNetLibSha256,
    [switch]$Launch
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Open-WitnessLease.ps1')
$lease = Open-EmbeddedOwnerWitnessLease -Run $Run -ExpectedSha256 $WitnessSha256 -ChildTempRoot $ChildTempRoot
$process = $null
$observed = $null
$inputLeases = [Collections.Generic.List[IO.FileStream]]::new()
$originalNonce = $env:SAILWIND_COOP_UNITY_QA_OBSERVE_NONCE
$oldRun = $env:SAILWIND_COOP_UNITY_QA_RUN
$oldWitness = $env:SAILWIND_COOP_UNITY_QA_OBSERVE_WITNESS_SHA
try {
    $root = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'SailwindCoop.UnityQA', $Run)
    $game = [IO.Path]::Combine($root, 'clientA')
    $exe = [IO.Path]::Combine($game, 'Sailwind.exe')
    $productAsset = [IO.Path]::Combine($game, 'Sailwind_Data', 'globalgamemanagers')
    $coop = [IO.Path]::Combine($game, 'BepInEx', 'plugins', 'SailwindCoop', 'SailwindCoop.dll')
    $lite = [IO.Path]::Combine($game, 'BepInEx', 'plugins', 'SailwindCoop', 'LiteNetLib.dll')
    function Assert-RegularPath([string]$Path) {
        for ($entry = [IO.FileInfo]::new($Path); $null -ne $entry;) {
            $attrs = [IO.File]::GetAttributes($entry.FullName)
            if (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'QA path alias refused.' }
            $entry = if ($entry -is [IO.FileInfo]) { $entry.Directory } else { $entry.Parent }
        }
        if (![IO.File]::Exists($Path)) { throw 'Missing regular QA file.' }
    }
    function Open-ApprovedInput([string]$Path, [string]$Expected) {
        if ($Expected -notmatch '\A[a-f0-9]{64}\z') { throw 'Exact input SHA-256 required.' }
        Assert-RegularPath $Path
        $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            Assert-RegularPath $Path
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
            finally { $sha.Dispose() }
            if ($actual -ine $Expected) { throw 'Staged QA input differs from its reviewed digest.' }
            $stream.Position = 0
            return ,$stream
        }
        catch { $stream.Dispose(); throw }
    }
    function Get-RegularFiles([string]$Directory) {
        foreach ($item in [IO.Directory]::EnumerateFileSystemEntries($Directory)) {
            $attrs = [IO.File]::GetAttributes($item)
            if (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Staged QA payload contains an alias.' }
            if (($attrs -band [IO.FileAttributes]::Directory) -ne 0) {
                Get-RegularFiles $item
            }
            else { $item }
        }
    }

    $manifestPath = [IO.Path]::Combine($root, 'approved-inputs.json')
    $manifestStream = Open-ApprovedInput $manifestPath $PayloadManifestSha256
    $inputLeases.Add($manifestStream)
    if ($manifestStream.Length -gt 1MB) { throw 'QA manifest is unreasonably large.' }
    $reader = [IO.StreamReader]::new($manifestStream, [Text.Encoding]::UTF8, $true, 4096, $true)
    try { $payload = ConvertFrom-Json -InputObject ($reader.ReadToEnd()) }
    finally { $reader.Dispose() }
    if ($payload.Count -lt 1 -or $payload.Count -gt 4096) { throw 'Invalid QA payload inventory.' }
    $approved = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $payload) {
        if ($entry.path -notmatch '\A[^:/\\]+(?:/[^:/\\]+)*\z' -or
            ($entry.path -split '/') -contains '.' -or ($entry.path -split '/') -contains '..') {
            throw 'Invalid relative QA input path.'
        }
        $path = [IO.Path]::GetFullPath([IO.Path]::Combine($game, $entry.path.Replace('/', [char]92)))
        if (!$path.StartsWith($game + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Out-of-copy QA input path.'
        }
        $approved.Add($path, $entry.sha256)
    }
    $found = @(Get-RegularFiles $game)
    if ($found.Count -ne $approved.Count) { throw 'Staged QA payload inventory differs.' }
    foreach ($path in $found) {
        if (!$approved.ContainsKey($path)) { throw 'Unexpected staged QA payload input.' }
        $inputLeases.Add((Open-ApprovedInput $path $approved[$path]))
    }
    $witnessPath = [IO.Path]::Combine($game, 'BepInEx', 'plugins', 'EmbeddedOwnerManifestQa',
        'SailwindCoop.EmbeddedOwnerManifestQa.dll')
    if ($approved[$productAsset] -ine $ProductAssetSha256 -or $approved[$coop] -ine $CoopSha256 -or
        $approved[$exe] -ine $ExeSha256 -or $approved[$witnessPath] -ine $WitnessSha256 -or
        $approved[$lite] -ine $LiteNetLibSha256) {
        throw 'Named QA pins must match the complete approved payload.'
    }
    foreach ($relative in @('winhttp.dll','doorstop_config.ini','BepInEx\core\BepInEx.Preloader.dll',
        'BepInEx\core\BepInEx.dll','BepInEx\core\Mono.Cecil.dll')) {
        if (!$approved.ContainsKey([IO.Path]::Combine($game,$relative))) { throw 'Approved loader bootstrap entry missing.' }
    }
    $doorstop = [IO.Path]::Combine($game, 'doorstop_config.ini')
    $expectedLoader = @(
        '[General]', 'enabled = true', 'target_assembly=BepInEx\core\BepInEx.Preloader.dll',
        'redirect_output_log = false', 'boot_config_override =', 'ignore_disable_switch = false',
        '[UnityMono]', 'dll_search_path_override =', 'debug_enabled = false'
    )
    if ([string]::Join("`n", [IO.File]::ReadAllLines($doorstop)) -cne [string]::Join("`n", $expectedLoader)) {
        throw 'Private loader bootstrap configuration differs from the fixed local recipe.'
    }
    $product = 'SailwindCoopUnityQA_' + $Run + '_A'
    $app = [IO.Path]::Combine($game, 'Sailwind_Data', 'app.info')
    Assert-RegularPath $app
    $appInfo = [IO.File]::ReadAllLines($app)
    if ($appInfo.Length -ne 2 -or $appInfo[0] -cne 'Raw Lion Workshop' -or $appInfo[1] -cne $product) {
        throw 'Exact fresh A-only product required.'
    }
    $config = [IO.Path]::Combine($game, 'BepInEx', 'config')
    $slots = [IO.Path]::Combine($game, 'qa-instances')
    $save = [IO.Path]::Combine($env:USERPROFILE, 'AppData', 'LocalLow', 'Raw Lion Workshop', $product)
    $log = [IO.Path]::Combine($root, 'Observer.Player.log')
    foreach ($path in @($config, $slots, $save, $log, [IO.Path]::Combine($root,'clientB'))) {
        if (Test-Path -LiteralPath $path) { throw 'QA product already has state or a second copy.' }
    }
    $pluginFiles = @([IO.Directory]::EnumerateFileSystemEntries([IO.Path]::Combine($game,'BepInEx','plugins')))
    if ($pluginFiles.Count -ne 2 -or @($pluginFiles | Where-Object { [IO.Path]::GetFileName($_) -cnotin
        @('SailwindCoop', 'EmbeddedOwnerManifestQa') }).Count -ne 0 -or
        @([IO.Directory]::EnumerateFileSystemEntries([IO.Path]::GetDirectoryName($coop))).Count -ne 2) {
        throw 'The A case requires only two exact plugin packages.'
    }
    if (!$Launch) {
        Write-Output "DRY RUN: canonical A product, exact Co-op/dependency/product/witness pins, fresh local state: $Run"
        return
    }

    if (Get-ChildItem Env: | Where-Object { $_.Name -match
        '\A(?:DOORSTOP_|BEPINEX_|MONO_|CORECLR_|COR_|DOTNET_STARTUP_HOOKS\z)' }) {
        throw 'Override loader environment is present; refusing the exact isolated observer.'
    }
    if (Get-Process -Name Sailwind -ErrorAction SilentlyContinue) {
        throw 'A Sailwind process is already open; the observer will not start or touch it.'
    }
    # Revalidate the exact root, fresh output and executable immediately before launch.
    Assert-RegularPath $exe
    $lastCheck = Open-EmbeddedOwnerWitnessLease -Run $Run -ExpectedSha256 $WitnessSha256 -ChildTempRoot $ChildTempRoot
    $lastCheck.Dispose()
    if (Test-Path -LiteralPath $log) { throw 'The observer output is not fresh.' }
    $nonce = [Guid]::NewGuid().ToString('N')
    $env:SAILWIND_COOP_UNITY_QA_OBSERVE_NONCE = $nonce
    $startedAt = [DateTime]::UtcNow
    $env:SAILWIND_COOP_UNITY_QA_RUN = $Run
    $env:SAILWIND_COOP_UNITY_QA_OBSERVE_WITNESS_SHA = $WitnessSha256
    $process = Start-Process -FilePath $exe -WorkingDirectory $game -WindowStyle Hidden -PassThru `
        -ArgumentList @('-logFile', ('"' + $log + '"'), '-screen-width', '960', '-screen-height', '540')
    function Confirm-TrackedProcess {
        return !$process.HasExited -and $process.ProcessName -ieq 'Sailwind' -and
            $process.Path -ieq $exe -and
            $process.StartTime.ToUniversalTime() -ge $startedAt.AddSeconds(-1)
    }
    if (!(Confirm-TrackedProcess)) { throw 'Could not verify exact freshly started A process identity.' }
    $expected ='[EmbeddedOwnerManifestQa] PASS loaded+catalog run=' + $Run + ' nonce=' + $nonce + ' sha256=' + $WitnessSha256.ToUpperInvariant()
    $failed = '[EmbeddedOwnerManifestQa] FAIL loaded+catalog run=' + $Run
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (Test-Path -LiteralPath $log) {
            Assert-RegularPath $log
            if ([IO.FileInfo]::new($log).Length -ge 4MB) { throw 'Observer output is too large.' }
            $lines = @(Get-Content -LiteralPath $log)
            if ($lines -ccontains $failed) { throw 'Private Unity witness observer refused the catalog.' }
            if ($lines -ccontains $expected) {
                # Original lease is still held; verify the exact path again.
                $recheck = Open-EmbeddedOwnerWitnessLease -Run $Run -ExpectedSha256 $WitnessSha256 -ChildTempRoot $ChildTempRoot
                $recheck.Dispose()
                Assert-RegularPath $log
                if (!(Confirm-TrackedProcess)) { throw 'A process identity changed before evidence acceptance.' }
                $observed = $expected
                break
            }
        }
        Start-Sleep -Milliseconds 250
    } while (!$process.HasExited -and $deadline.Elapsed.TotalSeconds -lt 75)
    if (!$observed) { throw 'The tracked A process did not emit exact positive native witness/catalog evidence.' }
}
finally {
    try {
        if ($null -ne $process) {
            try {
                if (!$process.HasExited -and $process.CloseMainWindow()) { [void]$process.WaitForExit(3000) }
                if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
            }
            catch {
                $observed = $null
                Write-Warning 'Exact observer teardown did not complete as expected; retaining input leases until the tracked process exits.'
                do {
                    try { $confirmedExited = $process.WaitForExit(1000) }
                    catch { $confirmedExited = $false; Start-Sleep -Seconds 1 }
                } until ($confirmedExited)
                throw
            }
            finally { $process.Dispose() }
        }
    }
    finally {
        foreach ($input in $inputLeases) { $input.Dispose() }
        $lease.Dispose()
        $env:SAILWIND_COOP_UNITY_QA_RUN = $oldRun
        $env:SAILWIND_COOP_UNITY_QA_OBSERVE_WITNESS_SHA = $oldWitness
        $env:SAILWIND_COOP_UNITY_QA_OBSERVE_NONCE = $originalNonce
    }
}
if ($observed) { Write-Output $observed }

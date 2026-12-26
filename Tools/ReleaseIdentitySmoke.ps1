# Offline release-gate smoke: isolated synthetic DLLs and archives, never dist or installed game files.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$guard = Join-Path $PSScriptRoot 'ReleaseIdentity'
if (-not (Test-Path -LiteralPath (Join-Path $guard 'ReleaseIdentity.csproj'))) {
    throw 'RED: no identity gate for two same-version release archives; a protocol/commit/hash mismatch is not rejected'
}
$dir = Join-Path ([IO.Path]::GetTempPath()) ('sailwind-release-identity-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($dir)
$sha = '0123456789abcdef0123456789abcdef01234567'
$other = 'aaaa456789abcdef0123456789abcdef01234567'
$passed = 0
function Check([bool]$ok, [string]$name) {
    if (!$ok) { throw "FAIL $name" }
    $script:passed++
    Write-Host "PASS $name"
}
function Guard([bool]$pass, [string]$why, [string[]]$argv) {
    if ($argv.Length -eq 5) { $argv += '0.20.0' } # exact fixture checkout base
    $out = & dotnet $tool @argv 2>&1
    $exit = $LASTEXITCODE
    if (($exit -eq 0) -ne $pass) { throw "FAIL $why (exit $exit): $out" }
    Check $true $why
}
function Fixture([string]$role, [int]$wire, [string]$rev, [string]$suffix, [bool]$tar, [string]$releaseVersion = "0.20.0", [string]$pluginVersion = "0.20.0") {
    $name = if ($role -eq 'client') { 'SailwindCoop' } else { 'SailwindCoop.Server' }
    $src = Join-Path $dir $suffix
    $null = New-Item -ItemType Directory -Path $src
    $infoVersion = if ($role -eq 'client') { '1.0.0' } else { $releaseVersion }
    $xml = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>' + $name + '</AssemblyName><InformationalVersion>' + $infoVersion + '+' + $rev + '</InformationalVersion><IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion></PropertyGroup></Project>'
    Set-Content -LiteralPath (Join-Path $src 'Fixture.csproj') -Value $xml -Encoding utf8
    Set-Content -LiteralPath (Join-Path $src 'Protocol.cs') -Value "namespace SailwindCoop.Net { public static class Protocol { public const int Version = $wire; } }" -Encoding utf8
    if ($role -eq 'client' -and $pluginVersion) {
        Set-Content -LiteralPath (Join-Path $src 'Plugin.cs') -Value ('namespace SailwindCoop { public static class Plugin { public const string Version = "' + $pluginVersion + '"; } }') -Encoding utf8
    }
    & dotnet build (Join-Path $src 'Fixture.csproj') -c Release -v:q --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Fixture build failed' }
    $stage = Join-Path $src 'stage'
    $dst = if ($role -eq 'client') { Join-Path $stage 'BepInEx/plugins/SailwindCoop' } else { $stage }
    $null = New-Item -ItemType Directory -Path $dst -Force
    Copy-Item -LiteralPath (Join-Path $src "bin/Release/net10.0/$name.dll") -Destination $dst
    if ($tar) {
        $p = Join-Path $dir "$suffix.tar.gz"
        & tar -czf $p -C $stage .
        if ($LASTEXITCODE -ne 0) { throw 'fixture tar failed' }
    } else {
        $p = Join-Path $dir "$suffix.zip"
        [IO.Compression.ZipFile]::CreateFromDirectory($stage, $p)
    }
    return $p
}
try {
    # Exercise the actual CI version resolver (only its local script block, no publishing).
    $yaml = [IO.File]::ReadAllText((Join-Path $root '.github/workflows/server-release.yml'))
    $resolver = [regex]::Match($yaml, '(?ms)^      - name: Resolve version\r?\n.*?^        run: \|\r?\n(.*?)^      - name:')
    if (!$resolver.Success) { throw 'CI version resolver not found' }
    $resolveVersion = [scriptblock]::Create([regex]::Replace($resolver.Groups[1].Value, '(?m)^ {10}', ''))
    $versionRoot = Join-Path $dir 'version-fixture'
    [void][IO.Directory]::CreateDirectory($versionRoot)
    [IO.File]::WriteAllText((Join-Path $versionRoot 'Plugin.cs'), 'public const string Version = "0.20.0";')
    $null = New-Item -ItemType Directory -Path (Join-Path $versionRoot 'Tools')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ReleaseVersion.ps1') -Destination (Join-Path $versionRoot 'Tools')
    $savedEnv = @{}
    foreach ($n in 'INPUT_TAG','REF_TYPE','REF_NAME','GITHUB_OUTPUT') { $savedEnv[$n] = [Environment]::GetEnvironmentVariable($n) }
    Push-Location $versionRoot
    try {
        $env:REF_TYPE = 'tag'; $env:REF_NAME = 'v0.21.0'; $env:INPUT_TAG = ''
        $env:GITHUB_OUTPUT = Join-Path $versionRoot 'output'
        $failed = $false
        try { & $resolveVersion } catch { $failed = $_.Exception.Message -like '*Plugin.Version*' }
        Check $failed 'CI refuses a tag whose base version differs from Plugin.Version'
        $env:REF_NAME = 'v0.20.0-rc.2'
        & $resolveVersion
        Check ((Get-Content -Raw -LiteralPath $env:GITHUB_OUTPUT) -match 'version=0\.20\.0-rc\.2') 'CI preserves prerelease suffix with the same base'
        [IO.File]::Delete($env:GITHUB_OUTPUT)
        $env:REF_NAME = 'v0.20.0-rc..2'
        $failed = $false
        try { & $resolveVersion } catch { $failed = $_.Exception.Message -like '*Invalid SemVer*' }
        Check ($failed -and !(Test-Path -LiteralPath $env:GITHUB_OUTPUT)) 'CI refuses malformed prerelease'
        $env:REF_TYPE = 'branch'; $env:INPUT_TAG = ''; $env:REF_NAME = 'develop'
        & $resolveVersion
        Check ((Get-Content -Raw -LiteralPath $env:GITHUB_OUTPUT) -match 'tag=v0\.20\.0') 'untagged dry-run defaults to Plugin.Version'
    } finally {
        Pop-Location
        foreach ($n in $savedEnv.Keys) { [Environment]::SetEnvironmentVariable($n, $savedEnv[$n]) }
    }
    & dotnet build $guard -c Release --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw 'ReleaseIdentity build failed' }
    $tool = Join-Path $guard 'bin/Release/net10.0/ReleaseIdentity.dll'
    # Exercise the production wrapper from a clean synthetic checkout. It must use committed
    # source protocol/HEAD, not a filename, working-copy constant, or caller-supplied digest.
    $checkout = Join-Path $dir 'release-source'
    $miniTools = Join-Path $checkout 'Tools'
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $checkout 'Net'), (Join-Path $miniTools 'ReleaseIdentity')
    foreach ($src in 'check-release-identity.ps1','ReleaseVersion.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $src) -Destination $miniTools
    }
    foreach ($src in 'Program.cs','ReleaseIdentity.csproj') {
        Copy-Item -LiteralPath (Join-Path $guard $src) -Destination (Join-Path $miniTools 'ReleaseIdentity')
    }
    Set-Content -LiteralPath (Join-Path $checkout '.gitignore') -Value "bin/`nobj/"
    Set-Content -LiteralPath (Join-Path $checkout 'Net/Protocol.cs') -Value "public const int Version = 149;"
    Copy-Item -LiteralPath (Join-Path $versionRoot 'Plugin.cs') -Destination $checkout
    & git -C $checkout init -q
    if ($LASTEXITCODE -ne 0) { throw 'fixture git init failed' }
    & git -C $checkout add -- .
    if ($LASTEXITCODE -ne 0) { throw 'fixture git add failed' }
    & git -c user.name='Release Fixture' -c user.email='fixture@example.invalid' -c commit.gpgSign=false -c core.hooksPath=no-fixture-hooks -C $checkout commit -qm fixture
    if ($LASTEXITCODE -ne 0) { throw 'fixture git commit failed' }
    $sha = & git -C $checkout rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0) { throw 'fixture git rev-parse failed' }
    $entry = Join-Path $miniTools 'check-release-identity.ps1'
    # Actual local packer entry point, isolated miniature input tree. The sentinel
    # stops the command before any publish if the version guard fails to reject.
    $packRoot = Join-Path $dir 'local-packer'
    $packTools = Join-Path $packRoot 'Tools'
    $null = New-Item -ItemType Directory -Force -Path $packTools, (Join-Path $packRoot 'Server'), (Join-Path $packRoot 'ServerPlugins/WorldMap')
    foreach ($src in 'pack-server.ps1','New-CheckedReleaseArchive.ps1','ReleaseVersion.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $src) -Destination $packTools
    }
    Copy-Item -LiteralPath (Join-Path $versionRoot 'Plugin.cs') -Destination $packRoot
    foreach ($stub in 'Server/SailwindCoop.Server.csproj','ServerPlugins/WorldMap/SailwindWorldMap.ServerPlugin.csproj','Server/README-SERVER.md','Server/docker-compose.yml','Server/sailwind-server.service','Server/server.config.example.json','Server/start-server.bat','Server/start-server.sh') {
        [IO.File]::WriteAllText((Join-Path $packRoot $stub),'stub')
    }
    $packOut = Join-Path $packRoot 'unpublished-output'
    $pack = Join-Path $packTools 'pack-server.ps1'
    $localReason = & {
        function dotnet { throw "Publish sentinel: $args" }
        try { & $pack -Runtime portable -NoZip -Version 0.21.0 -OutputDirectory $packOut }
        catch { $_.Exception.Message }
    }
    $localRejected = ($localReason -like '*Plugin.Version*') -and !(Test-Path -LiteralPath $packOut)
    $client = Fixture client 149 $sha 'client' $false
    $server = Fixture server 149 $sha 'server' $true
    $old = Fixture server 143 $sha 'historical' $false
    $wrong = Fixture server 149 $other 'different' $false
    Guard $true 'record actual ZIP client' @('record','client',$client,'149',$sha)
    Guard $true 'record actual TAR server' @('record','server',$server,'149',$sha)
    Guard $true 'matched pair' @('pair',$client,$server,'149',$sha)
    $wrongServerVersion = Fixture server 149 $sha 'wrong-server-version' $false '0.21.0'
    $badServerOutput = & dotnet $tool record server $wrongServerVersion 149 $sha 0.20.0 2>&1
    $serverVersionRejected = $LASTEXITCODE -ne 0
    Write-Host "Local pack mismatch refused: $localRejected; archive mismatch refused: $serverVersionRejected"
    Check ($localRejected -and $serverVersionRejected) 'local pack and actual server archive both refuse another semantic base'
    $localMalformed = & {
        function dotnet { throw "Publish sentinel: $args" }
        try { & $pack -Runtime portable -NoZip -Version 0.20.0-rc.02 -OutputDirectory $packOut }
        catch { $_.Exception.Message }
    }
    Check (($localMalformed -like '*Invalid SemVer*') -and !(Test-Path -LiteralPath $packOut)) 'local packer refuses malformed numeric prerelease before staging'
    $localPrerelease = & {
        function dotnet { throw "Publish sentinel: $args" }
        try { & $pack -Runtime portable -NoZip -Version 0.20.0-rc.2 -OutputDirectory $packOut }
        catch { $_.Exception.Message }
    }
    Check ($localPrerelease -like 'Publish sentinel: *-p:Version=0.20.0-rc.2*') 'local pack forwards the valid same-base prerelease to MSBuild'
    Guard $true 'pin wrong-base server only under its own base' @('record','server',$wrongServerVersion,'149',$sha,'0.21.0')
    Guard $false 'pair refuses individually pinned server with another base' @('pair',$client,$wrongServerVersion,'149',$sha)
    $rcServer = Fixture server 149 $sha 'prerelease' $false '0.20.0-rc.2'
    Guard $true 'pin actual same-base server prerelease' @('record','server',$rcServer,'149',$sha)
    Guard $true 'pair permits same-base prerelease with ordinary client version' @('pair',$client,$rcServer,'149',$sha)
    $badClient = Fixture client 149 $sha 'wrong-client-version' $false '0.20.0' '0.21.0'
    Guard $false 'record reads Plugin.Version, not client assembly 1.0.0' @('record','client',$badClient,'149',$sha)
    Guard $true 'pin alternate client only under its actual Plugin.Version' @('record','client',$badClient,'149',$sha,'0.21.0')
    Guard $false 'pair refuses a wrongly versioned archived client' @('pair',$badClient,$server,'149',$sha)
    $unknownClient = Fixture client 149 $sha 'unknown-client' $false '0.20.0' ''
    Guard $false 'historical client without Plugin.Version cannot mint current identity' @('record','client',$unknownClient,'149',$sha)
    $unknownDll = Join-Path $dir 'unknown-client/stage/BepInEx/plugins/SailwindCoop/SailwindCoop.dll'
    Guard $true 'historical unknown version still supports byte-preserving repack' @('preserve',$unknownClient,(Get-FileHash -LiteralPath $unknownDll).Hash)
    $oldPin = Get-Content -Raw -LiteralPath "$client.identity.json"
    $previous = $oldPin | ConvertFrom-Json
    $previous.Schema = 1
    $previous.PSObject.Properties.Remove('ReleaseVersion')
    Set-Content -LiteralPath "$client.identity.json" -Value ($previous | ConvertTo-Json)
    Guard $false 'old proof without version witness is not publishable' @('pair',$client,$server,'149',$sha)
    [IO.File]::WriteAllText("$client.identity.json",$oldPin)
    & $entry -Mode Record -Role client -Archive $client
    & $entry -Mode Pair -Archive $client -ServerArchive $server
    Check $true 'production pack/CI wrapper pins and pairs exact checkout version, commit and wire'
    $refused = $false
    try { & $entry -Mode Record -Role server -Archive $wrongServerVersion } catch { $refused = $_.Exception.Message -like '*Record check failed*' }
    Check $refused 'production wrapper refuses matching commit with wrong semantic base'
    Set-Content -LiteralPath (Join-Path $checkout 'Plugin.cs') -Value 'public const string Version = "0.21.0";'
    & $entry -Mode Pair -Archive $client -ServerArchive $server
    Check $true 'Pair compares against committed version, not altered working-tree Plugin.cs'
    Add-Content -LiteralPath (Join-Path $checkout 'Net/Protocol.cs') -Value '// a local edit'
    $refused = $false
    try { & $entry -Mode Record -Role server -Archive $server } catch { $refused = $_.Exception.Message -like '*clean checkout*' }
    Check $refused 'dirty checkout cannot pin release binary as committed source'
    Guard $false 'same version, different protocol' @('record','server',$old,'149',$sha)
    Guard $false 'same protocol, different commit' @('record','server',$wrong,'149',$sha)
    Guard $false 'wrong assembly role' @('record','server',$client,'149',$sha)
    # Pin a genuinely wrong-protocol server at its own identity, then present it to the matched
    # pair check. The previous good release destination must not be modified.
    Guard $true 'pin historical server at its own protocol' @('record','server',$old,'143',$sha)
    $validBefore = Join-Path $dir 'valid-release'
    [void][IO.Directory]::CreateDirectory($validBefore)
    . (Join-Path $PSScriptRoot 'New-CheckedReleaseArchive.ps1')
    foreach ($refusal in @(@{Archive=$old; Name='protocol'}, @{Archive=$wrongServerVersion; Name='semantic base'})) {
        $incompatible = $refusal.Archive
        $incompatibleName = Split-Path -Leaf $incompatible
        $pairNames = @('client.zip','client.zip.identity.json',$incompatibleName,"$incompatibleName.identity.json")
        foreach ($n in $pairNames) { [IO.File]::WriteAllText((Join-Path $validBefore $n), "previous $n") }
        $pairRefused = $false
        try {
            New-CheckedReleaseSet $validBefore $pairNames {
                param($setDir)
                foreach ($source in @($client, "$client.identity.json", $incompatible, "$incompatible.identity.json")) {
                    Copy-Item -LiteralPath $source -Destination $setDir
                }
            } {
                param($setDir)
                & dotnet $tool pair (Join-Path $setDir 'client.zip') (Join-Path $setDir $incompatibleName) 149 $sha 0.20.0 2>&1 | Out-Host
                if ($LASTEXITCODE -ne 0) { throw 'pair identity rejected' }
            }
        } catch { $pairRefused = $_.Exception.Message -ceq 'pair identity rejected' }
        $unchanged = @($pairNames | Where-Object { [IO.File]::ReadAllText((Join-Path $validBefore $_)) -cne "previous $_" }).Count -eq 0
        Check ($pairRefused -and $unchanged) "real $($refusal.Name) mismatch leaves prior release pair untouched"
    }
    $identity = Get-Content -Raw -LiteralPath "$client.identity.json" | ConvertFrom-Json
    Guard $true 'historical repack preserves original DLL without claiming HEAD' @('preserve',$client,$identity.AssemblySha256)
    Guard $false 'historical repack rejects different DLL bytes' @('preserve',$client,('f' * 64))
    $identity.AssemblySha256 = 'f' * 64
    Set-Content -LiteralPath "$client.identity.json" -Value ($identity | ConvertTo-Json)
    Guard $false 'modified manifest assembly hash' @('pair',$client,$server,'149',$sha)
    Guard $true 'fresh fixture pin' @('record','client',$client,'149',$sha)
    [IO.File]::AppendAllText($client,'changed bytes outside DLL')
    Guard $false 'modified archive bytes, same DLL/commit/protocol' @('pair',$client,$server,'149',$sha)
    [IO.File]::Delete("$server.identity.json")
    Guard $false 'server pair without proof is not publishable' @('verify','server',$server,'149',$sha)
    . (Join-Path $PSScriptRoot 'New-CheckedReleaseArchive.ps1')
    $final = Join-Path $dir 'release.zip'
    [IO.File]::WriteAllText($final,'previous release')
    [IO.File]::WriteAllText("$final.identity.json",'existing proof')
    try {
        New-CheckedReleaseArchive $final { param($p) [IO.File]::WriteAllText($p,'invalid candidate') } { throw 'refused fixture' }
        throw 'expected guard refusal'
    } catch { if ($_.Exception.Message -cne 'refused fixture') { throw } }
    Check (([IO.File]::ReadAllText($final) -ceq 'previous release') -and
        ([IO.File]::ReadAllText("$final.identity.json") -ceq 'existing proof')) 'failed candidate preserves previous archive and proof'
    # A directory at the proof pathname models a destination where proof promotion cannot succeed.
    [IO.File]::Delete("$final.identity.json")
    [void][IO.Directory]::CreateDirectory("$final.identity.json")
    [IO.File]::WriteAllText((Join-Path "$final.identity.json" 'marker'), 'untouched')
    $refused = $false
    try {
        New-CheckedReleaseArchive $final { param($p) [IO.File]::WriteAllText($p,'new archive') } {
            param($p) [IO.File]::WriteAllText("$p.identity.json", 'new proof')
        }
    } catch { $refused = $true }
    Check ($refused -and [IO.File]::ReadAllText($final) -ceq 'previous release' -and
        [IO.File]::ReadAllText((Join-Path "$final.identity.json" 'marker')) -ceq 'untouched') 'blocked sidecar preserves existing archive and directory'
    [IO.File]::Delete((Join-Path "$final.identity.json" 'marker'))
    [IO.Directory]::Delete("$final.identity.json")
    [IO.File]::WriteAllText("$final.identity.json",'existing proof')
    New-CheckedReleaseArchive $final { param($p) [IO.File]::WriteAllText($p,'historical') } { } $true
    Check (([IO.File]::ReadAllText($final) -ceq 'historical') -and ![IO.File]::Exists("$final.identity.json")) 'historical repack drops stale current-source pin'
    $pairDir = Join-Path $dir 'release-pair'
    [void][IO.Directory]::CreateDirectory($pairDir)
    $names = @('client.zip','client.zip.identity.json','server.tar.gz','server.tar.gz.identity.json','server.tar.gz.sha256','SHA256SUMS')
    foreach ($n in $names) { [IO.File]::WriteAllText((Join-Path $pairDir $n), "old $n") }
    function BuildPair($candidate) {
        # Exercise nested per-archive staging just like pack.ps1 -IncludeServer.
        $clientArchive = Join-Path $candidate 'client.zip'
        New-CheckedReleaseArchive $clientArchive { param($p) [IO.File]::WriteAllText($p,'new client.zip') } {
            param($p) [IO.File]::WriteAllText("$p.identity.json", 'new client.zip.identity.json')
        }
        foreach ($n in $names | Where-Object { !$_.StartsWith('client.zip') }) {
            [IO.File]::WriteAllText((Join-Path $candidate $n), "new $n")
        }
    }
    function PairIsOld {
        foreach ($n in $names) { if ([IO.File]::ReadAllText((Join-Path $pairDir $n)) -cne "old $n") { return $false } }
        return $true
    }
    $rejected = $false
    try {
        New-CheckedReleaseSet $pairDir $names { param($p) BuildPair $p } { throw 'pair mismatch' }
    } catch { $rejected = $_.Exception.Message -ceq 'pair mismatch' }
    Check ($rejected -and (PairIsOld)) 'pair mismatch refuses all staged candidates before promotion'
    # Windows provides deterministic rollback coverage: hold the SECOND destination open without
    # sharing deletion, so the first replacement succeeds and the second must fail. On Unix
    # rename has no such locking semantics; use a destination directory and preflight instead.
    $isWindowsHost = [Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)
    if ($isWindowsHost) {
        $blocked = [IO.File]::Open((Join-Path $pairDir $names[1]), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        $rejected = $false
        try {
            New-CheckedReleaseSet $pairDir $names { param($p) BuildPair $p } { }
        } catch { $rejected = $true }
        finally { $blocked.Dispose() }
        Check ($rejected -and (PairIsOld)) 'failed second promotion restores all previous pair bytes'
    } else {
        $blockedName = Join-Path $pairDir $names[1]
        [IO.File]::Delete($blockedName)
        [void][IO.Directory]::CreateDirectory($blockedName)
        $rejected = $false
        try { New-CheckedReleaseSet $pairDir $names { param($p) BuildPair $p } { }} catch { $rejected = $true }
        Check ($rejected -and [IO.Directory]::Exists($blockedName) -and
            [IO.File]::ReadAllText((Join-Path $pairDir $names[0])) -ceq "old $($names[0])") 'invalid second destination preserves first'
        [IO.Directory]::Delete($blockedName)
        [IO.File]::WriteAllText($blockedName,"old $($names[1])")
    }
    New-CheckedReleaseSet $pairDir $names { param($p) BuildPair $p } { }
    foreach ($n in $names) { if ([IO.File]::ReadAllText((Join-Path $pairDir $n)) -cne "new $n") { throw "missing promotion: $n" } }
    Check $true 'verified matched set promotes all packages and checksums together'
    Write-Host "Release identity smoke: $passed passed, 0 failed"
} finally {
    # Delete only the unique directory created by this invocation, never an externally derived path.
    $actual = [IO.Path]::GetFullPath($dir)
    $tmp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ([IO.Path]::GetDirectoryName($actual).TrimEnd([IO.Path]::DirectorySeparatorChar) -ceq $tmp -and
        [IO.Path]::GetFileName($actual) -match '^sailwind-release-identity-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}

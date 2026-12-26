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
    $out = & dotnet $tool @argv 2>&1
    $exit = $LASTEXITCODE
    if (($exit -eq 0) -ne $pass) { throw "FAIL $why (exit $exit): $out" }
    Check $true $why
}
function Fixture([string]$role, [int]$wire, [string]$rev, [string]$suffix, [bool]$tar) {
    $name = if ($role -eq 'client') { 'SailwindCoop' } else { 'SailwindCoop.Server' }
    $src = Join-Path $dir $suffix
    $null = New-Item -ItemType Directory -Path $src
    $xml = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>' + $name + '</AssemblyName><InformationalVersion>0.20.0+' + $rev + '</InformationalVersion><IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion></PropertyGroup></Project>'
    Set-Content -LiteralPath (Join-Path $src 'Fixture.csproj') -Value $xml -Encoding utf8
    Set-Content -LiteralPath (Join-Path $src 'Protocol.cs') -Value "namespace SailwindCoop.Net { public static class Protocol { public const int Version = $wire; } }" -Encoding utf8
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
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'check-release-identity.ps1') -Destination $miniTools
    foreach ($src in 'Program.cs','ReleaseIdentity.csproj') {
        Copy-Item -LiteralPath (Join-Path $guard $src) -Destination (Join-Path $miniTools 'ReleaseIdentity')
    }
    Set-Content -LiteralPath (Join-Path $checkout '.gitignore') -Value "bin/`nobj/"
    Set-Content -LiteralPath (Join-Path $checkout 'Net/Protocol.cs') -Value "public const int Version = 149;"
    & git -C $checkout init -q
    if ($LASTEXITCODE -ne 0) { throw 'fixture git init failed' }
    & git -C $checkout add -- .
    if ($LASTEXITCODE -ne 0) { throw 'fixture git add failed' }
    & git -c user.name='Release Fixture' -c user.email='fixture@example.invalid' -c commit.gpgSign=false -c core.hooksPath=no-fixture-hooks -C $checkout commit -qm fixture
    if ($LASTEXITCODE -ne 0) { throw 'fixture git commit failed' }
    $sha = & git -C $checkout rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0) { throw 'fixture git rev-parse failed' }
    $entry = Join-Path $miniTools 'check-release-identity.ps1'
    $client = Fixture client 149 $sha 'client' $false
    $server = Fixture server 149 $sha 'server' $true
    $old = Fixture server 143 $sha 'historical' $false
    $wrong = Fixture server 149 $other 'different' $false
    Guard $true 'record actual ZIP client' @('record','client',$client,'149',$sha)
    Guard $true 'record actual TAR server' @('record','server',$server,'149',$sha)
    Guard $true 'matched pair' @('pair',$client,$server,'149',$sha)
    & $entry -Mode Record -Role client -Archive $client
    & $entry -Mode Pair -Archive $client -ServerArchive $server
    Check $true 'production pack/CI wrapper pins and pairs exact checkout commit and wire'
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
    $pairNames = @('client.zip','client.zip.identity.json','historical.zip','historical.zip.identity.json')
    foreach ($n in $pairNames) { [IO.File]::WriteAllText((Join-Path $validBefore $n), "previous $n") }
    . (Join-Path $PSScriptRoot 'New-CheckedReleaseArchive.ps1')
    $pairRefused = $false
    try {
        New-CheckedReleaseSet $validBefore $pairNames {
            param($setDir)
            foreach ($source in @($client, "$client.identity.json", $old, "$old.identity.json")) {
                Copy-Item -LiteralPath $source -Destination $setDir
            }
        } {
            param($setDir)
            & dotnet $tool pair (Join-Path $setDir 'client.zip') (Join-Path $setDir 'historical.zip') 149 $sha 2>&1 | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'pair identity rejected' }
        }
    } catch { $pairRefused = $_.Exception.Message -ceq 'pair identity rejected' }
    $unchanged = @($pairNames | Where-Object { [IO.File]::ReadAllText((Join-Path $validBefore $_)) -cne "previous $_" }).Count -eq 0
    Check ($pairRefused -and $unchanged) 'real protocol mismatch leaves prior release pair untouched'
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

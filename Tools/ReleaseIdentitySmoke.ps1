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
    New-CheckedReleaseArchive $final { param($p) [IO.File]::WriteAllText($p,'historical') } { } $true
    Check (([IO.File]::ReadAllText($final) -ceq 'historical') -and ![IO.File]::Exists("$final.identity.json")) 'historical repack drops stale current-source pin'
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

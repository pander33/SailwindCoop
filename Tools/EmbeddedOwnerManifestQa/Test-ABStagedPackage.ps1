# Execute only against fresh synthetic files; this does not stage a game.
$ErrorActionPreference = 'Stop'
$check = Join-Path $PSScriptRoot 'Check-ABStagedPackage.ps1'
$tempParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([char[]]@('\', '/'))
$fakeTemp = Join-Path $tempParent ('SailwindCoop.M9Smoke.' + [Guid]::NewGuid().ToString('N'))
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$utf8 = [Text.UTF8Encoding]::new($false)
$passed = 0

function Put-FakeFile([string]$Path, [string]$Content) {
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    [IO.File]::WriteAllText($Path, $Content, $utf8)
}

function Write-ReviewedRows($Fixture, $Rows) {
    $json = ConvertTo-Json -InputObject @($Rows) -Depth 3
    Put-FakeFile $Fixture.Manifest $json
    $Fixture.Sha = (Get-FileHash -LiteralPath $Fixture.Manifest -Algorithm SHA256).Hash
}

function New-FakePair([switch]$AlternateB) {
    $run = [Guid]::NewGuid().ToString('N')
    $root = [IO.Path]::Combine($fakeTemp, 'SailwindCoop.UnityQA', $run)
    $a = Join-Path $root 'clientA'
    $bTarget = Join-Path $root 'clientB'
    $b = if ($AlternateB) { Join-Path $root 'ordinary-fixture-client' } else { $bTarget }
    $app = 'Sailwind_Data/app.info'
    $shared = @(
        'BepInEx/plugins/SailwindCoop/SailwindCoop.dll',
        'BepInEx/plugins/SailwindCoop/LiteNetLib.dll',
        'BepInEx/plugins/SailwindCoop/native/sailwind_opus.dll',
        'BepInEx/plugins/SailwindCoopDevConsole/SailwindCoopDevConsole.dll'
    )
    $witness = 'BepInEx/plugins/EmbeddedOwnerManifestQa/SailwindCoop.EmbeddedOwnerManifestQa.dll'
    $linefeed = [char]10
    Put-FakeFile (Join-Path $a $app) ("Raw Lion Workshop$linefeed" + "SailwindCoopUnityQA_" + $run + "_A$linefeed")
    Put-FakeFile (Join-Path $b $app) ("Raw Lion Workshop$linefeed" + "SailwindCoopUnityQA_" + $run + "_B$linefeed")
    foreach ($rel in $shared) {
        Put-FakeFile (Join-Path $a $rel) ('Fixture bytes, not a DLL: ' + $rel)
        Put-FakeFile (Join-Path $b $rel) ('Fixture bytes, not a DLL: ' + $rel)
    }
    Put-FakeFile (Join-Path $a $witness) 'Fixture observer bytes, not a DLL'
    $rows = foreach ($rel in (@($app, $witness) + $shared)) {
        @{ path = $rel; sha256 = (Get-FileHash -LiteralPath (Join-Path $a $rel) -Algorithm SHA256).Hash }
    }
    # Deliberately absent: supplemental preflight must not open game binaries.
    $rows += @{ path = 'Sailwind_Data/Managed/Assembly-CSharp.dll'; sha256 = ('2' * 64) }
    $fixture = @{ Run = $run; A = $a; B = $bTarget; BInput = $b; Manifest = (Join-Path $root 'approved-inputs.json');
        Sha = ''; App = $app; Coop = $shared[0]; Witness = $witness; Rows = $rows }
    Write-ReviewedRows $fixture $rows
    return $fixture
}

function Link-SyntheticInput([string]$Path) {
    $leaf = (Resolve-Path -LiteralPath $Path).Path
    if (!$leaf.StartsWith($fakeTemp + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'A hard-link fixture only uses this synthetic TEMP.'
    }
    $outsideRun = [IO.Path]::Combine($fakeTemp, 'outside-staged-run', [Guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($outsideRun))
    Copy-Item -LiteralPath $leaf -Destination $outsideRun
    Remove-Item -LiteralPath $leaf
    $null = New-Item -ItemType HardLink -Path $leaf -Target $outsideRun
}

function Check-FakePair($Fixture) {
    & $check -Run $Fixture.Run -ChildTempRoot $fakeTemp -PayloadManifestSha256 $Fixture.Sha
}

function Pass([string]$Name) {
    $script:passed++
    Write-Output "PASS $Name"
}

function Assert-Refused([string]$Expected, [scriptblock]$Body) {
    try { $null = & $Body }
    catch {
        if (!$_.Exception.Message.Contains($Expected)) { throw }
        return
    }
    throw "Expected a preflight refusal containing: $Expected"
}

try {
    $null = [IO.Directory]::CreateDirectory($fakeTemp)
    $env:TEMP = $env:TMP = $fakeTemp

    $f = New-FakePair
    $result = Check-FakePair $f
    if ($result.Mode -cne 'read-only-ab-package-preflight' -or $result.Launchable -ne $false -or
        $result.AppInfoRolesMatch -ne $true -or $result.SharedPluginFiles -ne 4 -or !$result.OwnerOnlyWitness) {
        throw 'Exact A/B package and role markers should pass as a diagnostic only.'
    }
    Pass 'One reviewed A manifest verifies both copies and only A has the witness'

    $f = New-FakePair
    Put-FakeFile (Join-Path $f.B $f.Coop) 'Different B plugin bytes'
    Assert-Refused 'differs from its reviewed SHA-256' { Check-FakePair $f }
    Pass 'A matched plugin cannot hide mismatched B bytes'

    $f = New-FakePair
    Put-FakeFile (Join-Path $f.B $f.App) ([IO.File]::ReadAllText((Join-Path $f.A $f.App)))
    Assert-Refused 'wrong B product' { Check-FakePair $f }
    Pass 'Copied A role cannot pass in B'

    $f = New-FakePair
    Put-FakeFile (Join-Path $f.B 'BepInEx/plugins/Unexpected/Extra.dll') 'Unexpected metadata fixture bytes'
    Assert-Refused 'Unexpected staged QA plugin directory' { Check-FakePair $f }
    Pass 'Unexpected peer plugin rejected before opening its bytes'

    $f = New-FakePair
    $f.Sha = '0' * 64
    Assert-Refused 'differs from its reviewed SHA-256' { Check-FakePair $f }
    Pass 'A manifest needs its independent SHA-256'

    $f = New-FakePair
    $other = New-FakePair
    [IO.File]::WriteAllBytes($f.Manifest, [IO.File]::ReadAllBytes($other.Manifest))
    $f.Sha = $other.Sha
    Assert-Refused 'differs from its reviewed SHA-256' { Check-FakePair $f }
    Pass 'An independently pinned manifest from another run is still wrong for this A product'

    $f = New-FakePair
    $rows = $f.Rows + @(@{ path = $f.Coop.ToUpperInvariant(); sha256 = ('2' * 64) })
    Write-ReviewedRows $f $rows
    Assert-Refused 'duplicate reviewed QA manifest path' { Check-FakePair $f }
    Pass 'Case-aliased duplicate pins are rejected even with a matching manifest digest'

    $f = New-FakePair
    Put-FakeFile (Join-Path $f.B $f.Witness) 'The same owner witness must not load in B'
    Assert-Refused 'Unexpected staged QA plugin directory' { Check-FakePair $f }
    Pass 'The reviewed owner-only witness may not be copied to B'

    $f = New-FakePair -AlternateB
    try {
        $null = New-Item -ItemType Junction -Path $f.B -Target $f.BInput
        Assert-Refused 'path kind or alias' { Check-FakePair $f }
        Pass 'A B-root junction with otherwise identical fixture bytes fails confinement'
    }
    finally {
        if ([IO.Directory]::Exists($f.B)) {
            if (!([IO.File]::GetAttributes($f.B) -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Expected to clean only the synthetic junction.'
            }
            [IO.Directory]::Delete($f.B)
        }
    }

    $f = New-FakePair
    $bLite = Join-Path $f.B 'BepInEx/plugins/SailwindCoop/LiteNetLib.dll'
    Remove-Item -LiteralPath $bLite
    Assert-Refused 'reviewed QA plugin file is missing' { Check-FakePair $f }
    # Last refusal must also release held A inputs.
    Put-FakeFile (Join-Path $f.A $f.Coop) 'A inputs unlocked after B refused.'
    Pass 'Missing B input fails and releases all held A input handles'

    $f = New-FakePair
    Assert-Refused 'planned child TEMP must agree' {
        & $check -Run $f.Run -ChildTempRoot (Join-Path $fakeTemp 'foreign-child-temp') -PayloadManifestSha256 $f.Sha
    }
    Pass 'A mismatched child TEMP is refused before inspecting the staged directories'

    $f = New-FakePair
    Link-SyntheticInput $f.Manifest
    $readLines = @(Select-String -LiteralPath $check -SimpleMatch -Pattern '.ComputeHash($stream)', '$reader.ReadToEnd()' |
        ForEach-Object { $_.LineNumber })
    if ($readLines.Count -ne 2) { throw 'Expected the checker''s two actual content-read expressions.' }
    $probes = @(Set-PSBreakpoint -Script $check -Line $readLines -Action { })
    try {
        Assert-Refused 'input handle has multiple, missing or unstable links' { Check-FakePair $f }
        if (@($probes | Where-Object HitCount -ne 0).Count) { throw 'Rejected manifest reached a content read.' }
        $ordinary = New-FakePair
        $null = Check-FakePair $ordinary
        if (@($probes | Where-Object HitCount -eq 0).Count) { throw 'Content-read control did not hit both breakpoints.' }
    }
    finally { Remove-PSBreakpoint -Breakpoint $probes }
    Pass 'A same-byte hard-linked manifest fails before either SHA-256 or UTF-8 read'

    $f = New-FakePair
    Link-SyntheticInput (Join-Path $f.B $f.App)
    Assert-Refused 'input handle has multiple, missing or unstable links' { Check-FakePair $f }
    Pass 'A same-byte hard-linked B app.info fails even though its role text matches'

    $f = New-FakePair
    Link-SyntheticInput (Join-Path $f.B $f.Coop)
    Assert-Refused 'input handle has multiple, missing or unstable links' { Check-FakePair $f }
    Pass 'A same-byte hard-linked B plugin fails even though the reviewed digest would match'

    $f = New-FakePair
    $p = Join-Path $f.A $f.Coop
    $stream = [IO.File]::Open($p, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        Assert-Refused 'resolves outside its exact staged path' {
            [SailwindCoop.Tools.EmbeddedOwnerQa.StagedInputHandle]::RequireSingleNamedFile(
                $stream.SafeFileHandle, (Join-Path $f.B $f.Coop))
        }
    }
    finally { $stream.Dispose() }
    Pass 'The exact Windows file handle cannot be vouched for using a different staged path'

    Write-Output "M9 staged QA package: $passed passed, 0 failed"
}
finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    if ([IO.Directory]::Exists($fakeTemp)) {
        $resolved = (Resolve-Path -LiteralPath $fakeTemp).Path
        if (![string]::Equals($resolved, $fakeTemp, [StringComparison]::OrdinalIgnoreCase) -or
            ![string]::Equals([IO.Path]::GetDirectoryName($resolved), $tempParent, [StringComparison]::OrdinalIgnoreCase) -or
            [IO.Path]::GetFileName($resolved) -notmatch '\ASailwindCoop\.M9Smoke\.[a-f0-9]{32}\z') {
            throw 'Unexpected synthetic-test cleanup target.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

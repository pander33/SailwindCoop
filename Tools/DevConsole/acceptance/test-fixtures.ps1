#Requires -Version 7.3
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$temp = [IO.Directory]::CreateTempSubdirectory('sailwind-snapshot-fixtures-').FullName
$aPath = Join-Path $temp 'a.json'
$bPath = Join-Path $temp 'b.json'
$mPath = Join-Path $temp 'acceptance-run.json'
$compare = Join-Path $PSScriptRoot 'compare-snapshots.ps1'
$invoke = Join-Path $PSScriptRoot 'invoke-acceptance.ps1'

function Save($Value, [string] $File) {
    ConvertTo-Json -InputObject $Value -Depth 10 | Set-Content -LiteralPath $File -Encoding utf8NoBOM
}
function Fixture([string] $Client) {
    $b = $Client -eq 'B'
    $items = @(foreach ($id in 17,23) {
        @{ id=$id; visible=$true; hasLedger=$true; owner='00000000-0000-0000-0000-000000000022'
           parentItemId=0; boatIndex=4; revision=8; tombstone=$false; holderNetId=0; slot=-1
           poseFrame='boat'; parent='Deck'; prefabIndex=$id; amount=1; x=1.5; y=2.3; z=3.0
           qx=0; qy=0; qz=0; qw=1; liters=($(if ($id -eq 17) {0} else {5})) }
    })
    @{ schema=1; client=$Client; slot=[int]$b; process=(102+[int]$b); joinTicket=1
       build=('a' * 40); pluginSha256=('b' * 64); published=$true; connected=$true
       world='00000000-0000-0000-0000-000000000011'; epoch='18446744073709551614'
       session=($(if ($b) {'18446744073709551613'} else {'18446744073709551612'}))
       player=($(if ($b) {'00000000-0000-0000-0000-000000000022'} else {'00000000-0000-0000-0000-000000000021'}))
       netId=(1+[int]$b); leader=1; bubble=2; bubbleEpoch=3; locked=$false; port=7777
       stage='Running'; generation='7'; items=$items }
}
function Assert-Comparison([string] $Name, $A, $B, [string[]] $Arguments, [string] $ExpectedMismatch) {
    Save $A $aPath
    Save $B $bPath
    $named = @{}
    for ($i = 0; $i -lt $Arguments.Count; $i += 2) { $named[$Arguments[$i].TrimStart('-')] = $Arguments[$i + 1] }
    $global:LASTEXITCODE = 0
    $raw = & $compare -Left $aPath -Right $bPath @named
    $code = $LASTEXITCODE
    $result = ConvertFrom-Json ($raw -join [Environment]::NewLine)
    if ($ExpectedMismatch) {
        if ($code -ne 1 -or $result.ok -or !(@($result.differences) -match $ExpectedMismatch)) {
            throw "$Name did not produce expected difference: $raw"
        }
    } elseif ($code -ne 0 -or !$result.ok) { throw "$Name failed: $raw" }
    "OK: $Name"
}

try {
    $a = Fixture A
    $b = Fixture B
    $b.items[0].qw = -1         # q and -q represent the same orientation.
    $b.items[0].x += 0.005   # Within pose tolerance.
    Assert-Comparison 'A/B forward, order and pose tolerance' $a $b @('-A4','Forward','-BottleId','17','-KettleId','23') ''
    $b.items[1].liters = 4
    Assert-Comparison 'deliberate volume mismatch' $a $b @('-A4','Forward','-BottleId','17','-KettleId','23') 'volume outside tolerance'
    $b = Fixture B
    foreach ($s in $a,$b) { $s.items[0].liters=5; $s.items[1].liters=0 }
    Assert-Comparison 'A/B reverse order' $a $b @('-A4','Reverse','-BottleId','17','-KettleId','23') ''
    $b.items[0].x += 1
    Assert-Comparison 'deliberate position mismatch' $a $b @() 'position outside tolerance'
    $b = Fixture B
    $b.items[0].qx=1; $b.items[0].qw=0
    Assert-Comparison 'deliberate rotation mismatch' (Fixture A) $b @() 'rotation outside tolerance'

    $a = Fixture A
    $aAfter = Fixture A
    $aAfter.joinTicket = 2; $aAfter.generation = '8'
    Assert-Comparison 'Continue generation and preserved items' $a $aAfter @('-Mode','Continue','-ExpectedGeneration','8') ''
    Assert-Comparison 'deliberate generation mismatch' $a $aAfter @('-Mode','Continue','-ExpectedGeneration','9') 'generation'
    $continued = @('-Mode','Continue','-ExpectedGeneration','8')
    Assert-Comparison 'same snapshot is not a new join' $aAfter $aAfter $continued 'joinTicket'
    $guestAfter = Fixture B
    $guestAfter.joinTicket = 2
    Assert-Comparison 'guest reuses transport ID after Continue' (Fixture B) $guestAfter $continued ''
    $guestAfter.joinTicket = 1; $guestAfter.process = 204
    Assert-Comparison 'restarted guest has a fresh ticket sequence' (Fixture B) $guestAfter $continued ''
    Assert-Comparison 'owner recovery still needs a new session' $a $aAfter @('-Mode','RecoverOwner') 'session'
    $aAfter.session = '18446744073709551610'
    Assert-Comparison 'owner reacquires route with new session' $a $aAfter @('-Mode','RecoverOwner') ''
    $b = Fixture B
    Assert-Comparison 'guest keeps route during owner recovery' $b (Fixture B) @('-Mode','RecoverGuest') ''
    $bAfter = Fixture B; $bAfter.session = '18446744073709551600'
    Assert-Comparison 'deliberate guest session replacement' $b $bAfter @('-Mode','RecoverGuest') 'session'

    # Boats, money, missions and belts.
    function Full([string] $Client) {
        $f = Fixture $Client
        $f.crew = '00000000-0000-0000-0000-000000000031'
        $f.boats = @(@{ index=10; name='dhow'; generation=1; leads=($Client -eq 'A'); live=$true; x=100.0; y=0.0; z=50.0
            qx=0; qy=0; qz=0; qw=1; speed=0.0; ropes='0.100,1.000'; wheelLocked=$false; anchorSet=$true; moorings='0>dock7#2'; mooringsAt='10.0,0.0,20.0'
            bilgeTilt='1.0'; colliderTilt='1.0'; hinges='0,0,0,1'; winches='0,0,-0.009,1.000'; anchorLocal='1,2,3'; sunk=$false
            hullDamage=0.0; waterLevel=0.0; oakum=1.0; parts='0,1'; colors='1,2,3,4,5'; sails='3@0 color=1'; modRig=''; refitError=$null })
        $f.wallet = @{ ready=$true; shared=$true; pending=0; balances='100,0,0,0' }
        $f.missions = @('4: port 1>2 good 7 delivered 0/5 price 300 due 9')
        $f.belt = @('0: id 17 prefab 17 amount 1.000'); $f.owned = '17,23'
        $f
    }
    $b = Full B
    $b.belt = @(); $b.owned = ''; $b.boats[0].x = 100.2
    Assert-Comparison 'peers agree on boats, shared money and missions' (Full A) $b @() ''
    foreach ($case in @(
            @('ropes', '0.100,0.500', 'rope 1'), @('ropes', '0.100', 'rope count'), @('moorings', '', 'moorings'),
            @('anchorSet', $false, 'anchorSet'), @('sails', '4@0 color=1', 'sails'), @('colors', '1,2,3,4,6', 'colors'),
            @('x', 101.0, 'position differs'), @('waterLevel', 0.3, 'waterLevel'), @('refitError', 'broken', 'could not be read'))) {
        $b = Full B; $b.boats[0][$case[0]] = $case[1]
        Assert-Comparison "deliberate boat mismatch: $($case[2])" (Full A) $b @() $case[2]
    }
    foreach ($case in @(@('bilgeTilt','90'), @('colliderTilt','90'), @('hinges','0.707,0,0,0.707'),
            @('winches','0,0,1,0'), @('anchorLocal','3,2,1'), @('sunk',$true))) {
        $b = Full B; $b.boats[0][$case[0]] = $case[1]
        Assert-Comparison "mechanism mismatch $($case[0])" (Full A) $b @() $case[0]
    }
    $b = Full B; $b.boats[0].winches = '0,0,-0.009,-1.000'; $b.boats[0].hinges = '0,0,0,-1'
    Assert-Comparison 'equivalent angles and quaternion signs' (Full A) $b @() ''
    # Nearly vertical winch across the x=90 deg Euler gimbal lock boundary: R_x(89.9)*R_z(45) vs -2*(R_x(90.1)*R_z(45)).
    $a = Full A; $b = Full B
    $a.boats[0].winches = '0.652711,-0.270362,0.270834,0.653851'
    $b.boats[0].winches = '-1.307702,0.541668,-0.540724,-1.305422'
    Assert-Comparison 'nearly vertical winch agrees across gimbal lock with normalization and opposite sign' $a $b @() ''
    # Nearly vertical winch with a real 120 deg handle twist mismatch: R_x(89.9)*R_z(0) vs R_x(89.9)*R_z(120).
    $a = Full A; $b = Full B
    $a.boats[0].winches = '0.706490,0.000000,0.000000,0.707723'
    $b.boats[0].winches = '0.353245,-0.611838,0.612907,0.353862'
    Assert-Comparison 'deliberate nearly vertical winch twist mismatch' $a $b @() 'winches'
    $b = Full B; $b.boats[0].winches = '0,0,0,0'
    Assert-Comparison 'deliberate zero winch quaternion rejected' (Full A) $b @() 'winches invalid quaternion'
    $b = Full B; $b.boats[0].winches = '45'
    Assert-Comparison 'deliberate raw Euler scalar winch rejected' (Full A) $b @() 'winches count'
    $b = Full B; $b.boats[0].mooringsAt = '10.4,0.0,20.0'
    Assert-Comparison 'the same dock measured on two copies' (Full A) $b @() ''
    $b = Full B; $b.boats[0].mooringsAt = '14.0,0.0,20.0'
    Assert-Comparison 'deliberate other dock with the same name' (Full A) $b @() 'mooring point'
    $a = Full A; $b = Full B; $a.boats[0].speed = 4.0; $b.boats[0].x = 130.0
    Assert-Comparison 'a moving boat is not judged by its pose' $a $b @() ''
    $b = Full B; $b.boats[0].live = $false; $b.boats[0].ropes = ''
    Assert-Comparison 'a boat of another bubble keeps only its parts' (Full A) $b @() ''
    $b = Full B; $b.boats = @()
    Assert-Comparison 'deliberate missing boat' (Full A) $b @() 'boat 10: missing'
    $b = Full B; $b.wallet.balances = '90,0,0,0'
    Assert-Comparison 'deliberate shared money mismatch' (Full A) $b @() 'wallet.balances'
    $b.crew = '00000000-0000-0000-0000-000000000032'; $b.missions = @()
    Assert-Comparison 'different crews have their own money and missions' (Full A) $b @() ''
    Assert-Comparison 'one old snapshot is not a match' (Full A) (Fixture B) @() 'boats: missing'
    $back = Full B; $back.joinTicket = 2; $back.session = '5'
    Assert-Comparison 'guest returns with everything' (Full B) $back @('-Mode','Rejoin') ''
    foreach ($case in @(@('belt', @(), 'belt'), @('owned', '17', 'owned items'), @('missions', @(), 'missions'))) {
        $back = Full B; $back.joinTicket = 2; $back[$case[0]] = $case[1]
        Assert-Comparison "deliberate loss after a rejoin: $($case[2])" (Full B) $back @('-Mode','Rejoin') $case[2]
    }
    $back = Full B; $back.joinTicket = 2; $back.wallet.pending = 1
    Assert-Comparison 'unsettled payment is not a result' (Full B) $back @('-Mode','Rejoin') 'not settled'
    Assert-Comparison 'the same session is not a rejoin' (Full B) (Full B) @('-Mode','Rejoin') 'joinTicket'
    $c = Full B; $c.client = 'C'; $c.slot = 2; $c.process = 104; $c.netId = 3; $c.session = '9'
    $c.player = '00000000-0000-0000-0000-000000000023'
    Assert-Comparison 'a third copy is compared like the second' (Full A) $c @() ''

    . (Join-Path $PSScriptRoot 'wait-conditions.ps1')
    function Status([hashtable] $Change) {
        $s = @{ title=$false; playing=$false; state='Connecting'; failure=''; reconnecting=$false; loading=$false; leading=$false; following=$false
                joinTicket=3; keyPrompt=$false; passcodePrompt=$false; spawnOptions=@() }
        foreach ($k in $Change.Keys) { $s[$k] = $Change[$k] }
        [pscustomobject]$s
    }
    function Assert-Wait([string] $Name, [hashtable] $Change, [string] $Until, [bool] $Met, [string] $Problem = '', [long] $After = 0) {
        $s = Status $Change
        if ((Test-WaitCondition $s $Until $After) -ne $Met) { throw "$Name`: expected $Met" }
        $got = Get-WaitProblem $s $Until $After
        if ($Problem ? $got -notmatch $Problem : $got) { throw "$Name`: unexpected problem '$got'" }
        "OK: wait, $Name"
    }
    Assert-Wait 'title' @{ title=$true; state='Idle' } Title $true
    Assert-Wait 'still connecting' @{} Playing $false
    Assert-Wait 'playing' @{ playing=$true } Playing $true
    Assert-Wait 'the old session does not count' @{ playing=$true } Playing $false '' 3
    Assert-Wait 'follower is not leading' @{ playing=$true; following=$true } Leading $false
    Assert-Wait 'spawn choice' @{ spawnOptions=@('0: region') } SpawnOrPlaying $true
    Assert-Wait 'spawn choice blocks playing' @{ spawnOptions=@('0: region') } Playing $false 'ChooseSpawn'
    Assert-Wait 'changed key' @{ keyPrompt=$true } Playing $false 'TrustKey'
    Assert-Wait 'refused join' @{ failure='The server is full.'; state='Failed' } Playing $false 'full'
    Assert-Wait 'a retry is not a failure' @{ failure='Lost.'; reconnecting=$true } Playing $false
    Assert-Wait 'an old failure is not the new join' @{ failure='Lost.' } Playing $false '' 3
    foreach ($case in @(@('a stopped server is not retried', @{ state='Failed' }, $true), @('connecting', @{}, $false),
            @('waiting for a retry', @{ state='Failed'; reconnecting=$true }, $false), @('loading', @{ state='Idle'; loading=$true }, $false))) {
        if ((Test-WaitDropped (Status $case[1]) Playing) -ne $case[2]) { throw "$($case[0]): expected $($case[2])" }
        "OK: wait, $($case[0])"
    }
    if (Test-WaitDropped (Status @{ state='Idle' }) Title) { throw 'Waiting for the title needs no session.' }
    Assert-Wait 'disconnected' @{ state='Failed' } Disconnected $true

    # This invalid fixture must fail before compiling or reaching any endpoint.
    $bad = @{ commit=('a' * 40); pluginSha256=('b' * 64); gameSha256=('c' * 64)
              clients=@(@{ Label='A'; Product='Sailwind'; Slot=0 }) }
    Save $bad $mPath
    $errorText = & pwsh -NoProfile -File $invoke -RunManifest $mPath -Client A -Action Verify 2>&1
    if ($LASTEXITCODE -eq 0 -or ($errorText -join ' ') -notmatch 'Invalid copy identity') {
        throw "Stock-product manifest did not fail closed: $errorText"
    }
    'OK: stock-product manifest rejected before any HTTP request'
} finally {
    foreach ($p in $aPath,$bPath,$mPath) { [IO.File]::Delete($p) }
    [IO.Directory]::Delete($temp)
}

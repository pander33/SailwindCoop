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
    $raw = & pwsh -NoProfile -File $compare -Left $aPath -Right $bPath @Arguments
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

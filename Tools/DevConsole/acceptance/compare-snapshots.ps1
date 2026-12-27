#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Left,
    [Parameter(Mandatory)] [string] $Right,
    [ValidateSet('Peers','Continue','Rejoin','RecoverOwner','RecoverGuest')] [string] $Mode = 'Peers',
    [double] $PositionTolerance = 0.02,
    [double] $RotationToleranceDegrees = 1.0,
    [double] $LiterTolerance = 0.01,
    # Boats rock at their moorings, so they get more room than items on a deck.
    [double] $BoatPositionTolerance = 0.5,
    [double] $BoatRotationToleranceDegrees = 5.0,
    [double] $BoatStillSpeed = 0.3,
    [long] $ExpectedGeneration,
    [ValidateSet('None','Forward','Reverse')] [string] $A4 = 'None',
    [uint32] $BottleId,
    [uint32] $KettleId
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
foreach ($t in $PositionTolerance, $RotationToleranceDegrees, $LiterTolerance,
        $BoatPositionTolerance, $BoatRotationToleranceDegrees, $BoatStillSpeed) {
    if (![double]::IsFinite($t) -or $t -lt 0) { throw 'Tolerances must be finite and nonnegative.' }
}
if ($A4 -ne 'None' -and (!$BottleId -or !$KettleId -or $BottleId -eq $KettleId)) {
    throw 'A4 requires distinct bottle and kettle IDs.'
}
function Snapshot([string] $File) {
    $s = Get-Content -LiteralPath $File -Raw | ConvertFrom-Json -AsHashtable
    foreach ($k in 'schema','client','slot','process','build','pluginSha256','published','connected','world','epoch',
        'session','player','netId','leader','bubble','bubbleEpoch','locked','stage','port','generation','items') {
        if (!$s.Contains($k)) { throw "Missing field '$k' in $File." }
    }
    $guid = [guid]::Empty
    $parsed = [uint64]0
    if ($s.schema -ne 1 -or $s.client -cnotin 'A','B','C','D','E' -or
        $s.slot -ne ([int][char]$s.client - [int][char]'A') -or !$s.connected -or !$s.published -or
        ![guid]::TryParse($s.world, [ref]$guid) -or $guid -eq [guid]::Empty -or
        ![guid]::TryParse($s.player, [ref]$guid) -or $guid -eq [guid]::Empty -or
        ![uint64]::TryParse($s.session, [ref]$parsed) -or $parsed -eq 0 -or
        ![uint64]::TryParse($s.epoch, [ref]$parsed) -or $parsed -eq 0 -or
        ![uint64]::TryParse($s.generation, [ref]$parsed) -or !$s.netId -or
        $s.build -notmatch '^[0-9a-f]{40}$' -or $s.pluginSha256 -notmatch '^[0-9a-f]{64}$') {
        throw "Not a published acceptance snapshot: $File."
    }
    $map = @{}
    foreach ($item in $s.items) {
        foreach ($k in 'id','visible','hasLedger','owner','parentItemId','boatIndex','revision','tombstone','holderNetId','slot') {
            if (!$item.Contains($k)) { throw "Missing item field '$k' in $File." }
        }
        if ($item.id -le 0 -or $map.ContainsKey([string]$item.id)) { throw "Invalid or duplicate ID in $File." }
        if ($item.visible) {
            foreach ($k in 'poseFrame','parent','prefabIndex','amount','liters','x','y','z','qx','qy','qz','qw') {
                if (!$item.Contains($k)) { throw "Missing visible-item field '$k' in $File." }
            }
            foreach ($k in 'amount','x','y','z','qx','qy','qz','qw') {
                if ($null -eq $item[$k] -or $item[$k] -is [string] -or ![double]::IsFinite([double]$item[$k])) {
                    throw "Invalid visible-item pose '$k' in $File."
                }
            }
            if ($null -ne $item.liters -and ($item.liters -is [string] -or
                ![double]::IsFinite([double]$item.liters) -or $item.liters -lt 0)) { throw "Invalid liters in $File." }
        }
        $map[[string]$item.id] = $item
    }
    $s.map = $map
    return $s
}

$a = Snapshot $Left
$b = Snapshot $Right
$diffs = [System.Collections.Generic.List[string]]::new()
function Equal($x, $y, [string] $Key) {
    if (($null -eq $x) -ne ($null -eq $y) -or $x -cne $y) { $diffs.Add("${Key}: '$x' != '$y'") }
}
function Different($x, $y, [string] $Key) {
    if ($x -ceq $y) { $diffs.Add("${Key}: unexpectedly unchanged ('$x')") }
}
foreach ($k in 'world','epoch','build','pluginSha256') { Equal $a[$k] $b[$k] $k }
if ($Mode -eq 'Peers') {
    Different $a.client $b.client 'client'
    Different $a.process $b.process 'process'
    Different $a.player $b.player 'player'
    Different $a.session $b.session 'session'
    foreach ($k in 'leader','bubble','bubbleEpoch') { Equal $a[$k] $b[$k] $k }
} else {
    Equal $a.client $b.client 'client'
    Equal $a.player $b.player 'player'
    if ($Mode -eq 'Rejoin') {
        # A guest leaves and returns, or the Dedicated server restarts. No generation is known here.
        if (!$a.Contains('joinTicket') -or !$b.Contains('joinTicket')) { throw 'Rejoin requires snapshots with a joinTicket.' }
        if ($a.process -eq $b.process -and [long]$b.joinTicket -le [long]$a.joinTicket) {
            $diffs.Add('joinTicket: no later client join in this process')
        }
    } elseif ($Mode -eq 'Continue') {
        if (!$PSBoundParameters.ContainsKey('ExpectedGeneration') -or $ExpectedGeneration -le 0) {
            throw 'Continue requires the verified final checkpoint generation from A.'
        }
        # A fresh Embedded transport allocates sessions from 1 again. The client
        # ticket advances on each join within the same running client.
        foreach ($s in $a,$b) {
            if (!$s.Contains('joinTicket') -or [long]$s.joinTicket -le 0 -or [long]$s.process -le 0) {
                throw 'Continue requires fresh snapshots with a process ID and a positive joinTicket.'
            }
        }
        if ($a.process -eq $b.process -and [long]$b.joinTicket -le [long]$a.joinTicket) {
            $diffs.Add('joinTicket: no later client join in this process')
        }
        if ($b.client -ceq 'A') { Equal ([long]$b.generation) $ExpectedGeneration 'generation' }
    } else {
        if ($Mode -eq 'RecoverOwner') { Equal $a.client 'A' 'client' } else { Different $a.client 'A' 'client' }
        Equal $a.process $b.process 'process'
        if ($Mode -eq 'RecoverOwner') {
            Different $a.session $b.session 'session'
            Equal $a.stage 'Running' 'before.stage'
            Equal $b.stage 'Running' 'after.stage'
            if ($a.port -le 0) { $diffs.Add('No UDP port in the original owner snapshot.') }
            Equal $a.port $b.port 'port'
            Equal $a.locked $b.locked 'locked'
        } else {
            Equal $a.session $b.session 'session'
            Equal $a.netId $b.netId 'netId'
        }
    }
}

foreach ($id in @($a.map.Keys) + @($b.map.Keys) | Sort-Object -Unique) {
    $l, $r = $a.map[$id], $b.map[$id]
    if ($null -eq $l -or $null -eq $r) { $diffs.Add("item ${id}: missing in one snapshot"); continue }
    foreach ($k in 'visible','hasLedger','owner','parentItemId','boatIndex','tombstone','slot') {
        Equal $l[$k] $r[$k] "item $id.$k"
    }
    if ($l.visible -and $r.visible) {
        foreach ($k in 'poseFrame','parent','prefabIndex') { Equal $l[$k] $r[$k] "item $id.$k" }
        # Reconnect can reassign net IDs; do not compare a transient identity across sessions.
        if ($Mode -in 'Peers','RecoverGuest') { Equal $l.holderNetId $r.holderNetId "item $id.holderNetId" }
        if ($l.slot -lt 0 -and $r.slot -lt 0 -and !$l.holderNetId -and !$r.holderNetId) {
            $p2 = 0.0; $na = 0.0; $nb = 0.0; $dot = 0.0
            foreach ($axis in 'x','y','z') { $delta = [double]$l[$axis] - [double]$r[$axis]; $p2 += $delta * $delta }
            foreach ($q in 'qx','qy','qz','qw') {
                $vl = [double]$l[$q]; $vr = [double]$r[$q]
                $dot += $vl * $vr; $na += $vl * $vl; $nb += $vr * $vr
            }
            if ([math]::Sqrt($p2) -gt $PositionTolerance) { $diffs.Add("item ${id}: local position outside tolerance") }
            if ($na -le 0 -or $nb -le 0 -or
                (2 * [math]::Acos([math]::Min(1.0, [math]::Abs($dot) / [math]::Sqrt($na * $nb))) * 180 / [math]::PI) -gt $RotationToleranceDegrees) {
                $diffs.Add("item ${id}: local rotation outside tolerance")
            }
        }
        if ([math]::Abs([double]$l.amount - [double]$r.amount) -gt .001) {
            $diffs.Add("item ${id}: amount outside tolerance")
        }
        if ($null -eq $l.liters -or $null -eq $r.liters) { Equal $l.liters $r.liters "item $id.liters" }
        elseif ([math]::Abs([double]$l.liters - [double]$r.liters) -gt $LiterTolerance) {
            $diffs.Add("item ${id}: volume outside tolerance")
        }
    } elseif (!$l.visible -and !$r.visible) {
        $diffs.Add("item ${id}: not visible in either snapshot; scene parity not proven")
    }
}

# Snapshots made before these sections existed have none of them; one side alone is a difference.
$skipped = [System.Collections.Generic.List[string]]::new()
$sections = @{}
foreach ($k in 'crew','boats','wallet','missions','belt','owned') {
    $sections[$k] = $a.Contains($k) -and $b.Contains($k)
    if ($a.Contains($k) -ne $b.Contains($k)) { $diffs.Add("${k}: missing in one snapshot") }
}
$peers = $Mode -eq 'Peers'
$sameCrew = $sections.crew -and $a.crew -and $a.crew -ceq $b.crew
function Close($x, $y, [double] $Tolerance, [string] $Key) {
    if ($null -eq $x -or $null -eq $y) { Equal $x $y $Key }
    elseif (!([math]::Abs([double]$x - [double]$y) -le $Tolerance)) { $diffs.Add("${Key}: '$x' != '$y'") }
}
function Numbers([string] $Csv) {
    @($Csv -split ',' | Where-Object { $_ } | ForEach-Object { [double]::Parse($_, [cultureinfo]::InvariantCulture) })
}
function Compare-Mechanisms($LeftBoat, $RightBoat, $Id) {
    if (!$LeftBoat.Contains('hinges') -and !$RightBoat.Contains('hinges')) { return }
    Equal $LeftBoat.sunk $RightBoat.sunk "boat $Id.sunk"
    foreach ($key in 'bilgeTilt','colliderTilt','hinges','winches','anchorLocal') {
        $x, $y = @(Numbers $LeftBoat[$key]), @(Numbers $RightBoat[$key])
        $isQuat = $key -in 'hinges','winches'
        $stride = if ($isQuat) { 4 } else { 1 }
        if ($x.Count -ne $y.Count -or $x.Count % $stride) { $diffs.Add("boat $Id.$key count"); continue }
        for ($i = 0; $i -lt $x.Count; $i += $stride) {
            $delta = [math]::Abs($x[$i] - $y[$i])
            if ($isQuat) {
                $dot = $nx = $ny = 0.0
                for ($j = $i; $j -lt $i + 4; $j++) {
                    $dot += $x[$j] * $y[$j]; $nx += $x[$j] * $x[$j]; $ny += $y[$j] * $y[$j]
                }
                if (![double]::IsFinite($dot) -or ![double]::IsFinite($nx) -or ![double]::IsFinite($ny) -or
                    $nx -le 1e-12 -or $ny -le 1e-12) {
                    $diffs.Add("boat $Id.$key invalid quaternion"); continue
                }
                $delta = 360 / [math]::PI * [math]::Acos([math]::Min(1.0, [math]::Abs($dot) / [math]::Sqrt($nx * $ny)))
            }
            $limit = if ($key -eq 'anchorLocal') { 1.0 } else { [math]::Max(10.0, $BoatRotationToleranceDegrees) }
            if (!($delta -le $limit)) { $diffs.Add("boat $Id.$key index $($i / $stride) differs by $delta") }
        }
    }
}
$boatCount = 0
if ($sections.boats) {
    $boatsA = @{}; foreach ($boat in $a.boats) { $boatsA[[string]$boat.index] = $boat }
    $boatsB = @{}; foreach ($boat in $b.boats) { $boatsB[[string]$boat.index] = $boat }
    foreach ($id in @($boatsA.Keys) + @($boatsB.Keys) | Sort-Object -Unique) {
        $l, $r = $boatsA[$id], $boatsB[$id]
        if ($null -eq $l -or $null -eq $r) { $diffs.Add("boat ${id}: missing in one snapshot"); continue }
        $boatCount++
        foreach ($k in 'name','parts','colors','sails','modRig') { Equal $l[$k] $r[$k] "boat $id.$k" }
        foreach ($s in $l,$r) { if ($s.refitError) { $diffs.Add("boat ${id}: parts could not be read: $($s.refitError)") } }
        if ($peers) { Equal $l.generation $r.generation "boat $id.generation" }
        # A copy knows the live state only of boats simulated in its own bubble.
        if (!$l.live -or !$r.live) { $skipped.Add("boat ${id}: ropes, moorings, damage and pose are not live in both snapshots"); continue }
        foreach ($k in 'wheelLocked','anchorSet','moorings') { Equal $l[$k] $r[$k] "boat $id.$k" }
        foreach ($k in 'hullDamage','waterLevel','oakum') { Close $l[$k] $r[$k] .02 "boat $id.$k" }
        # A dock is told apart by its place; its name repeats along the pier.
        $lm, $rm = @(Numbers $l.mooringsAt), @(Numbers $r.mooringsAt)
        for ($i = 0; $i -lt [math]::Max($lm.Count, $rm.Count); $i++) {
            if ($i -ge $lm.Count -or $i -ge $rm.Count -or [math]::Abs($lm[$i] - $rm[$i]) -gt 1) {
                $diffs.Add("boat ${id}: mooring point differs"); break
            }
        }
        $lr, $rr = @(Numbers $l.ropes), @(Numbers $r.ropes)
        if ($lr.Count -ne $rr.Count) { $diffs.Add("boat ${id}: rope count $($lr.Count) != $($rr.Count)") }
        else { for ($i = 0; $i -lt $lr.Count; $i++) { Close $lr[$i] $rr[$i] .02 "boat $id.rope $i" } }
        # Two commands are seconds apart, and only the leader reports a speed.
        if ([math]::Max([double]$l.speed, [double]$r.speed) -gt $BoatStillSpeed) {
            $skipped.Add("boat ${id}: moving, pose not compared"); continue
        }
        if ($peers) { Compare-Mechanisms $l $r $id }
        $distance = [math]::Sqrt((@('x','y','z') | ForEach-Object { [math]::Pow([double]$l[$_] - [double]$r[$_], 2) } | Measure-Object -Sum).Sum)
        if (!($distance -le $BoatPositionTolerance)) { $diffs.Add("boat ${id}: position differs by $([math]::Round($distance, 2)) m") }
        $dot = (@('qx','qy','qz','qw') | ForEach-Object { [double]$l[$_] * [double]$r[$_] } | Measure-Object -Sum).Sum
        $angle = 2 * [math]::Acos([math]::Min(1.0, [math]::Abs($dot))) * 180 / [math]::PI
        if (!($angle -le $BoatRotationToleranceDegrees)) { $diffs.Add("boat ${id}: rotation differs by $([math]::Round($angle, 1)) degrees") }
    }
}
if ($sections.wallet) {
    foreach ($s in $a,$b) {
        if (!$s.wallet.ready -or $s.wallet.pending) { $diffs.Add("wallet $($s.client): a payment is not settled yet; take the snapshot again") }
    }
    # Two players have the same money only when their crew shares it.
    if (!$peers -or ($sameCrew -and $a.wallet.shared -and $b.wallet.shared)) { Equal $a.wallet.balances $b.wallet.balances 'wallet.balances' }
    else { $skipped.Add('wallet: the players do not share one') }
}
if ($sections.missions) {
    if (!$peers -or $sameCrew) { Equal (@($a.missions) -join '; ') (@($b.missions) -join '; ') 'missions' }
    else { $skipped.Add('missions: different crews') }
}
if (!$peers) {
    if ($sections.crew) { Equal $a.crew $b.crew 'crew' }
    if ($sections.belt) { Equal (@($a.belt) -join '; ') (@($b.belt) -join '; ') 'belt' }
    if ($sections.owned) { Equal $a.owned $b.owned 'owned items' }
}
if ($A4 -ne 'None') {
    foreach ($s in $a,$b) {
        $bottle, $kettle = $s.map[[string]$BottleId], $s.map[[string]$KettleId]
        $expectedBottle = if ($A4 -eq 'Forward') { 0 } else { 5 }
        $expectedKettle = 5 - $expectedBottle
        if (!$bottle -or !$kettle -or !$bottle.visible -or !$kettle.visible -or
            $null -eq $bottle.liters -or $null -eq $kettle.liters -or
            [math]::Abs([double]$bottle.liters - $expectedBottle) -gt $LiterTolerance -or
            [math]::Abs([double]$kettle.liters - $expectedKettle) -gt $LiterTolerance -or
            [math]::Abs(([double]$bottle.liters + [double]$kettle.liters) - 5) -gt $LiterTolerance) {
            $diffs.Add("A4 $($s.client): expected visible bottle=$expectedBottle, kettle=$expectedKettle, total=5")
        }
    }
}

[ordered]@{ ok=($diffs.Count -eq 0); mode=$Mode; a4=$A4; items=$a.map.Count; boats=$boatCount
    skipped=@($skipped.ToArray()); differences=@($diffs.ToArray()) } |
    ConvertTo-Json -Depth 4
if ($diffs.Count -ne 0) { exit 1 }

#Requires -Version 7.3
<#
.SYNOPSIS
  Runs the first three Dedicated scenarios on two isolated copies that already show the title screen.

.DESCRIPTION
  S1  B leaves the world and comes back.
  S2  An item goes to B's belt and another one on the deck; the server saves, stops and starts again.
  S3  B buys an item and the server process is killed, at once and after three seconds.

  Starts and stops only its own server, on a new world, reachable from this computer only. The copies
  are never started or closed. Actions go through DevConsole, so buttons and menus are not covered.
  Writes report.json, report.md, the snapshots and the server log to -RunDirectory.
  The exit code is 0 only when every scenario passed.

.EXAMPLE
  pwsh Tools/DevConsole/acceptance/run-dedicated-smoke.ps1 -RunManifest D:\SailwindAcceptance\run1\acceptance-run.json -RunDirectory D:\SailwindAcceptance\run1-smoke
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $RunManifest,
    # New folder for the world, the logs and the report.
    [Parameter(Mandatory)] [string] $RunDirectory,
    [string] $ServerExe = (Join-Path $PSScriptRoot '..\..\..\Server\bin\Release\net10.0\SailwindCoop.Server.exe'),
    [ValidateRange(1,65535)] [int] $ServerPort = 7777,
    [ValidateRange(1,60)] [int] $SettleSeconds = 5,
    [ValidateRange(30,900)] [int] $JoinTimeoutSeconds = 240,
    # Starts, saves, kills, restarts and stops the server without any game copy.
    [switch] $ServerOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RunDirectory = [IO.Path]::GetFullPath($RunDirectory)
if (Test-Path -LiteralPath $RunDirectory) { throw "Choose a new folder: $RunDirectory" }
$ServerExe = (Resolve-Path -LiteralPath $ServerExe).Path
if (Get-NetUDPEndpoint -LocalPort $ServerPort -ErrorAction SilentlyContinue) { throw "UDP port $ServerPort is in use." }
[IO.Directory]::CreateDirectory($RunDirectory) | Out-Null
$serverLog = Join-Path $RunDirectory 'logs\server.log'
$fullLog = Join-Path $RunDirectory 'server-all.log'
$script:server = $null
$results = [System.Collections.Generic.List[object]]::new()

function Read-Shared([string] $Path) {
    if (!(Test-Path -LiteralPath $Path)) { return '' }
    $stream = [IO.FileStream]::new($Path, 'Open', 'Read', 'ReadWrite,Delete')
    try { [IO.StreamReader]::new($stream).ReadToEnd() } finally { $stream.Dispose() }
}

function Wait-ServerLog([string] $Pattern, [int] $After, [int] $Seconds) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt $Seconds) {
        $text = Read-Shared $serverLog
        if ($text.Length -gt $After -and $text.Substring($After) -match $Pattern) { return $Matches[0] }
        if ($script:server.HasExited) { throw "The server exited with code $($script:server.ExitCode). See $serverLog" }
        Start-Sleep -Milliseconds 200
    }
    throw "The server did not write '$Pattern' in $Seconds s."
}

function Start-Server {
    # The server renames the previous log on start; keep every run in one file.
    [IO.File]::AppendAllText($fullLog, (Read-Shared $serverLog))
    Remove-Item -LiteralPath $serverLog -ErrorAction Ignore
    $info = [Diagnostics.ProcessStartInfo]::new($ServerExe)
    foreach ($arg in '--config', (Join-Path $RunDirectory 'server.config.json'), '--world', (Join-Path $RunDirectory 'world'),
        '--port', "$ServerPort", '--bind', '127.0.0.1', '--no-pause') { $info.ArgumentList.Add($arg) }
    $info.WorkingDirectory = $RunDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $script:server = [Diagnostics.Process]::Start($info)
    # Drain both pipes; the server keeps the same lines in its own log.
    $script:server.BeginOutputReadLine(); $script:server.BeginErrorReadLine()
    Wait-ServerLog 'Started world=\S+' 0 60 | Out-Null
}

function Send-Server([string] $Command, [string] $Reply) {
    $at = (Read-Shared $serverLog).Length
    $script:server.StandardInput.WriteLine($Command)
    $script:server.StandardInput.Flush()
    Wait-ServerLog $Reply $at 60
}

function Stop-Server {
    if (!$script:server -or $script:server.HasExited) { return }
    $script:server.StandardInput.WriteLine('stop')
    $script:server.StandardInput.Flush()
    if (!$script:server.WaitForExit(60000)) { throw 'The server did not stop in 60 s.' }
    if ($script:server.ExitCode -ne 0) { throw "The server stopped with code $($script:server.ExitCode)." }
}

function Stop-ServerHard {
    $script:server.Kill()
    $script:server.WaitForExit()
}

function Game([string] $Client, [string] $Action, [hashtable] $More = @{}) {
    $json = & (Join-Path $PSScriptRoot 'invoke-acceptance.ps1') -RunManifest $RunManifest -Client $Client -Action $Action @More
    ConvertFrom-Json ($json -join "`n")
}

function Enter-World([string] $Client) {
    Game $Client Join @{ ServerPort=$ServerPort } | Out-Null
    $at = Game $Client WaitFor @{ Until='SpawnOrPlaying'; TimeoutSeconds=$JoinTimeoutSeconds }
    if (@($at.spawnOptions).Count -gt 0) { Game $Client ChooseSpawn | Out-Null }
    Game $Client WaitFor @{ Until='Playing'; TimeoutSeconds=$JoinTimeoutSeconds } | Out-Null
}

function Exit-World([string] $Client) {
    Game $Client Leave | Out-Null
    Game $Client WaitFor @{ Until='Title'; TimeoutSeconds=120 } | Out-Null
}

# "stop" tells the games that the server is closing, and they do not reconnect by design.
function Exit-StoppedWorld([string] $Client) {
    if ((Game $Client WaitFor @{ Until='Disconnected'; TimeoutSeconds=60 }).title) { return }
    # The game may already be on its way to the title, and then Leave is refused.
    try { Game $Client Leave | Out-Null } catch { Write-Verbose $_.Exception.Message }
    Game $Client WaitFor @{ Until='Title'; TimeoutSeconds=120 } | Out-Null
}

# After a crash the game should come back by itself. When it does not, say so and join by hand.
function Wait-Return([string] $Client, [long] $Ticket, [System.Collections.Generic.List[string]] $Problems) {
    try { Game $Client WaitFor @{ Until='Playing'; TimeoutSeconds=$JoinTimeoutSeconds; AfterTicket=$Ticket } | Out-Null }
    catch {
        $Problems.Add("$Client did not reconnect by itself: $($_.Exception.Message)")
        $now = Game $Client Status
        if (!$now.title) {
            Game $Client Disconnect | Out-Null
            if (!(Game $Client Status).title) { Exit-World $Client }
        }
        Enter-World $Client
    }
}

function Save-Snapshot([string] $Client, [string] $Name, [uint32[]] $Items = @()) {
    # A payment or a deck can still be settling; take the last of a few attempts.
    for ($try = 0; $try -lt 10; $try++) {
        $shot = Game $Client Snapshot @{ ItemId=$Items }
        if ($shot.published -and $shot.wallet.ready -and !$shot.wallet.pending) { break }
        Start-Sleep -Seconds 1
    }
    $file = Join-Path $RunDirectory "$Name-$Client.json"
    ConvertTo-Json -InputObject $shot -Depth 10 | Set-Content -LiteralPath $file -Encoding utf8NoBOM
    [pscustomobject]@{ File=$file; Value=$shot }
}

function Get-BeltIds([string] $Client) {
    foreach ($row in (Game $Client Snapshot).belt) { if ($row -match "\bid (\d+)\b") { [uint32]$Matches[1] } }
}

function Compare-Shots($Left, $Right, [string] $Mode, [System.Collections.Generic.List[string]] $Problems) {
    $raw = & (Join-Path $PSScriptRoot "compare-snapshots.ps1") -Left $Left.File -Right $Right.File -Mode $Mode
    $answer = try { ConvertFrom-Json ($raw -join "`n") } catch { throw "The comparison failed: $raw" }
    $pair = "$([IO.Path]::GetFileNameWithoutExtension($Left.File)) / $([IO.Path]::GetFileNameWithoutExtension($Right.File))"
    foreach ($difference in $answer.differences) { $Problems.Add("$pair, ${Mode}: $difference") }
    foreach ($skip in $answer.skipped) { $script:notes.Add("$pair, ${Mode}: not compared: $skip") }
}

function Scenario([string] $Id, [string] $Title, [scriptblock] $Body) {
    $script:notes = [System.Collections.Generic.List[string]]::new()
    $problems = [System.Collections.Generic.List[string]]::new()
    $started = [DateTime]::UtcNow
    $status = 'NOT RUN'
    if ($script:broken) { $script:notes.Add("Not run: $script:broken") }
    else {
        Write-Host "$Id $Title"
        try {
            $state = & $Body $problems
            $status = if ($problems.Count) { 'FAIL' } elseif ($state -eq 'NOT RUN') { 'NOT RUN' } else { 'PASS' }
        } catch {
            # The copies are in an unknown state now, so nothing later can be trusted.
            $status = 'FAIL'; $problems.Add($_.Exception.Message); $script:broken = "$Id was interrupted."
        }
    }
    Write-Host "  $status"
    $problems + $script:notes | ForEach-Object { Write-Host "    $_" }
    $results.Add([ordered]@{ id=$Id; title=$Title; status=$status; startedUtc=$started.ToString('o')
        seconds=[math]::Round(([DateTime]::UtcNow - $started).TotalSeconds, 1)
        problems=@($problems.ToArray()); notes=@($script:notes.ToArray()) })
}

function Buy-AndKill([System.Collections.Generic.List[string]] $Problems, [string] $Name, [int] $DelaySeconds) {
    $offers = @(Game B DiscoverShop @{ Reach=200 })
    $offer = $offers | Where-Object affordable | Select-Object -First 1
    if (!$offer) {
        $script:notes.Add($offers.Count ? "B cannot afford any of the $($offers.Count) cheapest goods nearby." :
            'No goods for sale within 200 m of B.')
        return 'NOT RUN'
    }
    $a, $b = (Save-Snapshot A "$Name-before"), (Save-Snapshot B "$Name-before")
    $bought = Game B Buy @{ Reach=200; ShopHandle=$offer.shopHandle }
    if ($DelaySeconds) { Start-Sleep -Seconds $DelaySeconds }
    Stop-ServerHard
    Start-Server
    Wait-Return A $a.Value.joinTicket $Problems
    Wait-Return B $b.Value.joinTicket $Problems
    Start-Sleep -Seconds $SettleSeconds
    # Wallet and inventory can be projected on different frames after a restart.
    for ($try = 0; $try -lt 5; $try++) {
        if ($try) { Start-Sleep -Seconds 3 }
        $after = Save-Snapshot B "$Name-after"
        $paid = [int]($b.Value.wallet.balances -split ',')[$offer.currency] - [int]($after.Value.wallet.balances -split ',')[$offer.currency]
        $had = @($b.Value.goods -split ',' | Where-Object { $_ -like "*:$($offer.prefabIndex)" })
        $has = @($after.Value.goods -split ',' | Where-Object { $_ -like "*:$($offer.prefabIndex)" })
        $new = @($has | Where-Object { $_ -notin $had })
        $lost = @($had | Where-Object { $_ -notin $has }) +
            @($b.Value.owned -split ',' | Where-Object { $_ -and $_ -notin ($after.Value.owned -split ',') })
        if (!$lost.Count -and (($paid -eq $offer.price -and $new.Count -eq 1) -or ($paid -eq 0 -and $new.Count -eq 0))) { break }
    }
    $script:notes.Add("$($offer.name), price $($offer.price): paid $paid, new items $($new.Count) [$($new -join ',')], sold locally: $($bought.soldLocally).")
    if ($lost.Count) { $Problems.Add("Items lost after the restart: $($lost -join ',').") }
    # A recovered trade must have both effects or neither, even on an immediate crash.
    if (!(($paid -eq $offer.price -and $new.Count -eq 1) -or ($paid -eq 0 -and $new.Count -eq 0))) {
        $Problems.Add('The item and payment did not recover together.')
    } elseif ($DelaySeconds -and !($paid -and $new.Count)) {
        $Problems.Add("A purchase made $DelaySeconds s before the crash was not saved whole.")
    }
}

$script:broken = ''
try {
    if ($ServerOnly) {
        Scenario 'S0' 'The server saves, survives a kill and stops' {
            Start-Server
            $script:notes.Add((Send-Server 'save' '\[Admin\] .*'))
            Stop-ServerHard
            Start-Server
            $script:notes.Add((Send-Server 'status' '\[Admin\] .*'))
            Stop-Server
        }
    } else {
        foreach ($client in 'A','B') {
            Game $client Verify | Out-Null
            $now = Game $client WaitFor @{ Until='Title'; TimeoutSeconds=30 }
            if (!$now.runInBackground) { Write-Warning "$client stops without the focus: keep both windows visible and watch for false timeouts." }
        }
        Start-Server

        Scenario 'S1' 'B leaves and comes back' {
            param($problems)
            Enter-World A
            Enter-World B
            Start-Sleep -Seconds $SettleSeconds
            $before = Save-Snapshot B 's1-before'
            Exit-World B
            Enter-World B
            Start-Sleep -Seconds $SettleSeconds
            $after = Save-Snapshot B 's1-after'
            Compare-Shots $before $after Rejoin $problems
            Compare-Shots (Save-Snapshot A 's1-after') $after Peers $problems
        }

        Scenario 'S2' 'Belt and deck survive a server restart' {
            param($problems)
            $ids = @(Game B Discover | Where-Object { $_.sold -and !$_.nailed -and !$_.big -and $_.slot -lt 0 -and !$_.holderNetId } |
                Select-Object -First 2 -ExpandProperty id)
            $wornByA = @()
            if ($ids.Count -lt 2) {
                # A new world has nothing on the pier, but each player starts with a belt item:
                # B lays its own down, and A keeps its own on the belt through the restart.
                $wornByA = @(Get-BeltIds A | Select-Object -First 1)
                $ids = @(Get-BeltIds B | Select-Object -First 1)
                if ($ids.Count) {
                    Game B Retrieve @{ ItemId=$ids[0] } | Out-Null
                    Game B Drop @{ ItemId=$ids[0] } | Out-Null
                }
            } else {
                Game B Take @{ ItemId=$ids[0] } | Out-Null
                Game B Belt @{ ItemId=$ids[0] } | Out-Null
            }
            if ($ids.Count -gt 1) {
                Game B Take @{ ItemId=$ids[1] } | Out-Null
                Game B Drop @{ ItemId=$ids[1] } | Out-Null
            }
            Start-Sleep -Seconds $SettleSeconds
            $a, $b = (Save-Snapshot A 's2-before' $wornByA), (Save-Snapshot B 's2-before' $ids)
            $script:notes.Add((Send-Server 'save' '\[Admin\] .*'))
            Stop-Server
            foreach ($client in 'A','B') { Exit-StoppedWorld $client }
            Start-Server
            foreach ($client in 'A','B') { Enter-World $client }
            Start-Sleep -Seconds $SettleSeconds
            $a2, $b2 = (Save-Snapshot A 's2-after' $wornByA), (Save-Snapshot B 's2-after' $ids)
            # Nobody sees into the belt of another player, so each one judges its own items.
            Compare-Shots $b $b2 Rejoin $problems
            if ($wornByA.Count) { Compare-Shots $a $a2 Rejoin $problems }
            Compare-Shots (Save-Snapshot A 's2-peer') (Save-Snapshot B 's2-peer') Peers $problems
            if ($ids.Count + $wornByA.Count -lt 2) { $script:notes.Add("One item on a belt and one on the ground are needed: none within 3 m of B, and a belt is empty."); 'NOT RUN' }
        }

        Scenario 'S3a' 'Purchase, server killed at once' { param($problems) Buy-AndKill $problems 's3a' 0 }
        Scenario 'S3b' 'Purchase, server killed after 3 s' { param($problems) Buy-AndKill $problems 's3b' 3 }
    }
} finally {
    try { Stop-Server }
    catch { Write-Warning $_.Exception.Message; if (!$script:server.HasExited) { Stop-ServerHard } }
    [IO.File]::AppendAllText($fullLog, (Read-Shared $serverLog))
    $manifest = if ($ServerOnly) { $null } else { Get-Content -LiteralPath $RunManifest -Raw | ConvertFrom-Json }
    $report = [ordered]@{
        finishedUtc=[DateTime]::UtcNow.ToString('o'); commit=${manifest}?.commit; pluginSha256=${manifest}?.pluginSha256
        serverSha256=(Get-FileHash -LiteralPath $ServerExe).Hash; scenarios=@($results.ToArray())
    }
    ConvertTo-Json -InputObject $report -Depth 6 | Set-Content -LiteralPath (Join-Path $RunDirectory 'report.json') -Encoding utf8NoBOM
    $lines = @("# Dedicated smoke, $($report.finishedUtc)", '', "Commit $($report.commit), plugin $($report.pluginSha256)", '',
        'Driven through DevConsole. Menus, voice and what the screen looks like are not covered.', '',
        '| Scenario | Result | Details |', '|---|---|---|')
    foreach ($row in $results) {
        $details = (@($row.problems) + @($row.notes) | ForEach-Object { $_ -replace '\|', '/' -replace '\s+', ' ' }) -join '<br>'
        $lines += "| $($row.id). $($row.title) | $($row.status) | $details |"
    }
    Set-Content -LiteralPath (Join-Path $RunDirectory 'report.md') -Value $lines -Encoding utf8NoBOM
    Write-Host "Report: $(Join-Path $RunDirectory 'report.md')"
}
if (!$results.Count -or @($results | Where-Object { $_.status -ne 'PASS' }).Count) { exit 1 }

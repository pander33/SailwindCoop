param(
    [int]$HostPort = 7778,
    [int]$ClientPort = 7779,
    [string]$SailwindDir = "D:\SteamLibrary\steamapps\common\Sailwind",
    [switch]$CheckClient,
    [switch]$ExercisePauseAndSit
)

$ErrorActionPreference = 'Stop'

function Invoke-DevStatus([int]$Port) {
    try {
        return Invoke-RestMethod -Uri "http://127.0.0.1:$Port/status" -TimeoutSec 5
    } catch {
        throw "DevConsole is not reachable on http://127.0.0.1:$Port/status ($($_.Exception.Message))"
    }
}

function Invoke-DevSnippet([int]$Port, [string]$Code) {
    $sdkRoot = (& dotnet --list-sdks | Select-Object -Last 1) -replace '^([^ ]+) \[(.*)\]$', '$2\$1'
    $csc = Join-Path $sdkRoot "Roslyn\bincore\csc.dll"
    if (-not (Test-Path $csc)) { throw "csc.dll not found at $csc" }

    $work = Join-Path ([IO.Path]::GetTempPath()) ("coop-smoke-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $work | Out-Null
    try {
        $name = "smoke_" + [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
        $trimmed = $Code.TrimEnd()
        $hasTopLevelReturn = $trimmed -match '(^|[;\}])\s*return\b[^;]*;\s*$'
        $body = if ($hasTopLevelReturn) { $trimmed } elseif ($trimmed.Contains(';')) { "$trimmed`r`nreturn null;" } else { "return (object)($trimmed);" }
        $src = @"
using System; using System.Collections; using System.Linq; using System.Collections.Generic; using UnityEngine;
using SailwindCoop; using SailwindCoop.Net; using SailwindCoop.Sync; using SailwindCoop.Runtime;
using SailwindCoop.DevConsole;
public static class Snippet { public static object Run() {
$body
} }
"@
        $csPath = Join-Path $work "$name.cs"
        $dllPath = Join-Path $work "$name.dll"
        $rspPath = Join-Path $work "refs.rsp"
        [IO.File]::WriteAllText($csPath, $src, [Text.UTF8Encoding]::new($false))

        $refs = @()
        Get-ChildItem (Join-Path $SailwindDir "Sailwind_Data\Managed\*.dll") | ForEach-Object { $refs += "-r:`"$($_.FullName)`"" }
        foreach ($extra in @(
            "BepInEx\core\BepInEx.dll",
            "BepInEx\plugins\SailwindCoop\SailwindCoop.dll",
            "BepInEx\plugins\SailwindCoop\LiteNetLib.dll",
            "BepInEx\plugins\SailwindCoopDevConsole\SailwindCoopDevConsole.dll"
        )) {
            $p = Join-Path $SailwindDir $extra
            if (Test-Path $p) { $refs += "-r:`"$p`"" }
        }
        [IO.File]::WriteAllLines($rspPath, $refs, [Text.UTF8Encoding]::new($false))

        $compileOut = & dotnet $csc -nologo -noconfig -nostdlib+ -target:library -debug- -utf8output -preferreduilang:en-US -nowarn:CS0162,CS1701,CS1702 "-out:$dllPath" "@$rspPath" $csPath 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw ("Snippet compilation failed:`n" + ($compileOut -join "`n"))
        }

        $bytes = [IO.File]::ReadAllBytes($dllPath)
        $res = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/run" -Method Post `
            -Headers @{ "X-DevConsole" = "1" } -ContentType "application/octet-stream" -Body $bytes -TimeoutSec 30
        if (-not $res.ok) {
            throw "DevConsole snippet error on port ${Port}: $($res.error)"
        }
        return $res
    } finally {
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "Checking DevConsole on host port $HostPort..."
$status = Invoke-DevStatus $HostPort
Write-Host ("Host status: " + ($status | ConvertTo-Json -Compress))

$probeCode = @'
var c = CoopBehaviour.Instance;
if (c == null) throw new Exception("CoopBehaviour missing");
if (!string.IsNullOrEmpty(PatchHealth.Blocker)) throw new Exception("PatchHealth blocker: " + PatchHealth.Blocker);
int itemCount = -1;
if (c.Items != null)
{
    var col = Dev.Get(c.Items, "_items") as ICollection;
    if (col != null) itemCount = col.Count;
}
int boatCount = c.Boats != null ? c.Boats.BoatCount : -1;
Dev.Print("role=" + c.Net.Role + " state=" + c.Net.State + " peers=" + c.Net.PeerCount + " rtt=" + c.Net.RttMs.ToString("0") +
          " playing=" + GameState.playing + " items=" + itemCount + " boats=" + boatCount + " txPkts=" + NetTrafficStats.TotalSentPackets);
Dev.Print("patchHealth=" + PatchHealth.Summary);
if (!string.IsNullOrEmpty(PatchHealth.ProblemDetails)) Dev.Print("patchProblems=" + PatchHealth.ProblemDetails);
return c.Net.State + "|" + c.Net.Role + "|" + c.Net.PeerCount + "|" + itemCount + "|" + boatCount + "|" + GameState.playing + "|" + PatchHealth.Summary;
'@

$hostRes = Invoke-DevSnippet $HostPort $probeCode
Write-Host ("Host probe OK: $($hostRes.value)")
foreach ($line in $hostRes.out) { Write-Host ("  " + $line) }
$hostParts = ($hostRes.value -split '\|', 7)

if ($CheckClient) {
    Write-Host "Checking DevConsole on client port $ClientPort..."
    $clientStatus = Invoke-DevStatus $ClientPort
    Write-Host ("Client status: " + ($clientStatus | ConvertTo-Json -Compress))
    $clientRes = Invoke-DevSnippet $ClientPort $probeCode
    Write-Host ("Client probe OK: $($clientRes.value)")
    foreach ($line in $clientRes.out) { Write-Host ("  " + $line) }
    $clientParts = ($clientRes.value -split '\|', 7)

    if ($hostParts[0] -eq 'Connected' -and $clientParts[0] -eq 'Connected') {
        if ([int]$hostParts[2] -lt 1 -or [int]$clientParts[2] -lt 1) {
            throw "Connected session reported < 1 peers (host=$($hostParts[2]), client=$($clientParts[2]))"
        }
        if ($hostParts[5] -eq 'True' -and $clientParts[5] -eq 'True') {
            if ([int]$hostParts[4] -ne [int]$clientParts[4]) {
                throw "BoatCount mismatch in connected session (host=$($hostParts[4]), client=$($clientParts[4]))"
            }
            if ([int]$hostParts[3] -ne [int]$clientParts[3]) {
                Write-Warning "Item count differs between host ($($hostParts[3])) and client ($($clientParts[3])) — inspect guest-only or unspawned items if unexpected."
            }
        }
    }
}

if ($ExercisePauseAndSit -and $hostParts[0] -eq 'Connected' -and $hostParts[5] -eq 'True') {
    $exerciseCode = @'
var c = CoopBehaviour.Instance;
if (c == null) throw new Exception("CoopBehaviour missing");
bool canPause = (bool)Dev.Get(c, "CanUseWorldPause");
bool wasManual = (bool)Dev.Get(c.Pause, "Manual");
bool pauseChecked = false;
if (canPause && c.Net.Role == Role.Host)
{
    try
    {
        Dev.Call(c.Pause, "SetManual", true);
        bool paused = (bool)Dev.Get(c, "WorldGameplayPaused");
        if (!paused) throw new Exception("WorldGameplayPaused did not become true after SetManual(true)");
        pauseChecked = true;
    }
    finally
    {
        Dev.Call(c.Pause, "SetManual", wasManual);
    }
}
bool sitChecked = false;
bool wasSitting = c.Sit != null && c.Sit.Sitting;
if (c.Sit != null && !wasSitting && c.Sit.CanSitNow())
{
    try
    {
        sitChecked = c.Sit.TrySit();
    }
    finally
    {
        if (c.Sit.Sitting) c.Sit.StandUp();
    }
}
Dev.Print("pauseChecked=" + pauseChecked + " sitChecked=" + sitChecked + " sittingAfter=" + (c.Sit != null && c.Sit.Sitting));
return pauseChecked + "|" + sitChecked;
'@
    $exRes = Invoke-DevSnippet $HostPort $exerciseCode
    Write-Host ("Host exercise OK: $($exRes.value)")
    foreach ($line in $exRes.out) { Write-Host ("  " + $line) }
}

$logFiles = Get-ChildItem -Path (Join-Path $SailwindDir "BepInEx") -Filter "LogOutput.log*" -File -ErrorAction SilentlyContinue
$logPattern = '(?m)(\[(Error|Fatal)\s*:\s*Sailwind LAN Co-op\][^\r\n]*|(?:NullReferenceException|InvalidOperationException)[^\r\n]*\r?\n(?:\s+at [^\r\n]*\r?\n){0,8}\s+at SailwindCoop\.[^\r\n]*)'
foreach ($log in $logFiles) {
    $raw = [IO.File]::ReadAllText($log.FullName)
    $m = [regex]::Matches($raw, $logPattern)
    if ($m.Count -gt 0) {
        $preview = ($m | Select-Object -First 5 | ForEach-Object { ($_.Value -replace '\r?\n\s+', ' | ') }) -join "`n"
        throw "SailwindCoop errors found in $($log.Name):`n$preview"
    }
}

Write-Host "DevConsole coop smoke PASSED."

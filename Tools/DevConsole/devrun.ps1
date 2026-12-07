<#
.SYNOPSIS
    Compiles a C# snippet against Sailwind's assemblies and executes it inside a running game via DevConsole.
.DESCRIPTION
    Native PowerShell replacement for devrun.sh (works in both Windows PowerShell 5.1 and PowerShell 7+).
    One expression (without ';') returns its value. Otherwise the code is compiled as a method body
    (use 'return x;' to return a value). Port defaults to 7778 (first game copy; second copy is 7779).
.EXAMPLE
    pwsh Tools/DevConsole/devrun.ps1 'CoopBehaviour.Instance.Net.Role'
    pwsh Tools/DevConsole/devrun.ps1 -Port 7779 'Dev.All<ShipItem>().Length'
    pwsh Tools/DevConsole/devrun.ps1 -Port 7778 -File snippet.cs
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Code,

    [Alias('p')]
    [ValidateRange(1, 65535)]
    [int]$Port = 7778,

    [Alias('f')]
    [string]$File,

    [string]$GameDir = $(if ($env:SAILWIND_DIR) { $env:SAILWIND_DIR } else { 'D:\SteamLibrary\steamapps\common\Sailwind' }),

    [ValidateRange(1, 300)]
    [int]$TimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'

if (-not [string]::IsNullOrEmpty($File)) {
    if (-not (Test-Path -LiteralPath $File)) {
        throw "Snippet file not found: $File"
    }
    $Code = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $File).Path, [System.Text.Encoding]::UTF8)
}

if ([string]::IsNullOrWhiteSpace($Code)) {
    throw "Usage: devrun.ps1 [-Port 7778] 'C# expression or statements' | -File snippet.cs"
}

$sdkLines = @(& dotnet --list-sdks 2>$null)
if ($sdkLines.Count -eq 0) {
    throw "No .NET SDK found via 'dotnet --list-sdks'."
}
$lastSdk = $sdkLines[-1].Trim()
if ($lastSdk -notmatch '^([^\s]+)\s+\[(.+)\]$') {
    throw "Could not parse SDK path from: $lastSdk"
}
$cscDll = Join-Path (Join-Path $Matches[2] $Matches[1]) 'Roslyn\bincore\csc.dll'
if (-not (Test-Path -LiteralPath $cscDll)) {
    throw "Roslyn compiler not found at: $cscDll"
}

$managedDir = Join-Path $GameDir 'Sailwind_Data\Managed'
if (-not (Test-Path -LiteralPath $managedDir)) {
    throw "Managed directory not found: $managedDir (override with -GameDir or SAILWIND_DIR)."
}

$workDir = Join-Path ([System.IO.Path]::GetTempPath()) ("sw_devrun_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $workDir | Out-Null

try {
    # Unique assembly name every call so Mono never returns a cached previously loaded snippet assembly
    $asmName = "snippet_{0}_{1}" -f ([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()), $PID
    $csPath = Join-Path $workDir "$asmName.cs"
    $rspPath = Join-Path $workDir 'refs.rsp'
    $dllPath = Join-Path $workDir "$asmName.dll"

    $body = if ($Code.Contains(';')) {
        "$Code`r`nreturn null;"
    }
    else {
        "return (object)(`r`n$Code`r`n);"
    }

    $source = @"
using System; using System.Linq; using System.Collections.Generic; using UnityEngine;
using SailwindCoop; using SailwindCoop.Net; using SailwindCoop.Sync; using SailwindCoop.Runtime;
using SailwindCoop.DevConsole;
public static class Snippet { public static object Run() {
#line 1 "snippet"
$body
} }
"@
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($csPath, $source, $utf8NoBom)

    $refs = New-Object System.Collections.Generic.List[string]
    foreach ($dll in (Get-ChildItem -LiteralPath $managedDir -Filter '*.dll' -File)) {
        $refs.Add("-r:`"$($dll.FullName)`"")
    }
    foreach ($extra in @(
        (Join-Path $GameDir 'BepInEx\core\BepInEx.dll'),
        (Join-Path $GameDir 'BepInEx\plugins\SailwindCoop\SailwindCoop.dll'),
        (Join-Path $GameDir 'BepInEx\plugins\SailwindCoop\LiteNetLib.dll'),
        (Join-Path $GameDir 'BepInEx\plugins\SailwindCoopDevConsole\SailwindCoopDevConsole.dll')
    )) {
        if (Test-Path -LiteralPath $extra) {
            $refs.Add("-r:`"$extra`"")
        }
    }
    [System.IO.File]::WriteAllLines($rspPath, $refs, $utf8NoBom)

    $compileOut = & dotnet $cscDll `
        -nologo -noconfig -nostdlib+ -target:library -debug- -utf8output -preferreduilang:en-US `
        -nowarn:CS0162,CS1701,CS1702 `
        "-out:$dllPath" "@$rspPath" $csPath 2>&1

    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $dllPath)) {
        foreach ($line in $compileOut) { [Console]::Error.WriteLine($line) }
        exit $(if ($LASTEXITCODE -ne 0) { $LASTEXITCODE } else { 1 })
    }

    $bytes = [System.IO.File]::ReadAllBytes($dllPath)
    $uri = "http://127.0.0.1:$Port/run"
    $req = [System.Net.HttpWebRequest]::Create($uri)
    $req.Method = 'POST'
    $req.ContentType = 'application/octet-stream'
    $req.Headers.Add('X-DevConsole', '1')
    $req.Timeout = $TimeoutSeconds * 1000
    $req.ReadWriteTimeout = $TimeoutSeconds * 1000
    $req.ContentLength = $bytes.Length

    $reqStream = $req.GetRequestStream()
    try {
        $reqStream.Write($bytes, 0, $bytes.Length)
    }
    finally {
        $reqStream.Dispose()
    }

    try {
        $resp = [System.Net.HttpWebResponse]$req.GetResponse()
    }
    catch [System.Net.WebException] {
        if ($null -ne $_.Exception.Response) {
            $resp = [System.Net.HttpWebResponse]$_.Exception.Response
        }
        else {
            throw
        }
    }

    try {
        $reader = New-Object System.IO.StreamReader($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
        try {
            $bodyText = $reader.ReadToEnd()
        }
        finally {
            $reader.Dispose()
        }
        Write-Output $bodyText
    }
    finally {
        $resp.Dispose()
    }
}
finally {
    if (Test-Path -LiteralPath $workDir) {
        Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

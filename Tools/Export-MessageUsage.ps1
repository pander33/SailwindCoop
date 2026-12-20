<#
.SYNOPSIS
    Index named wire references for the Classic removal audit. Output is CSV on stdout.
    References include senders, tests of a value and comments. A reference is not proof
    of a live route. Use ProtocolSmoke/RoutingMatrix.csv for the direction gates.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $symbols = 'MsgType|WorldAdminSubType|HelloExtClientFeatures|HelloExtServerFlags|ModFeatures'
    $hits = git grep -n -E "($symbols)\.[a-zA-Z0-9_]+" -- 'Runtime/*.cs' 'WorldServer/*.cs' 'Server/*.cs' 'ModApi/*.cs' 'Sync/*.cs' 'Voice/*.cs' 'Net/*.cs'
    if ($LASTEXITCODE) { throw 'Cannot index message references' }
    $rows = foreach ($hit in $hits) {
        $path, $line, $code = $hit -split ':', 3
        foreach ($match in [regex]::Matches($code, "\b($symbols)\.(\w+)")) {
            [pscustomobject]@{
                Kind = $match.Groups[1].Value
                Name = $match.Groups[2].Value
                Path = $path
                Line = [int]$line
            }
        }
    }
    $rows | Sort-Object Kind,Name,Path,Line -Unique | ConvertTo-Csv
}
finally { Pop-Location }

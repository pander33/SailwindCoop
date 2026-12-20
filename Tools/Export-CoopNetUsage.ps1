<#
.SYNOPSIS
    Inventory remaining client dependencies on CoopNet in a built plugin.
.DESCRIPTION
    Run after verify-all.ps1. Pipe the output to Export-Csv or Group-Object.
    Includes nested types and compiler-generated methods. An IL reference alone
    does not establish that the caller is reachable in a running WorldServer session.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Full', 'Thunderstore')]
    [string]$Edition = 'Full'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$cecil = Join-Path $PSScriptRoot 'RuntimeSmoke/bin/Release/net46/Mono.Cecil.dll'
$plugin = Join-Path $root "bin/$Edition/SailwindCoop.dll"
if (!(Test-Path -LiteralPath $cecil) -or !(Test-Path -LiteralPath $plugin)) {
    throw "Build RuntimeSmoke and the $Edition plugin before exporting the inventory."
}
Add-Type -Path $cecil
$legacy = 'SailwindCoop.Net.CoopNet'
$assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($plugin)
try {
    foreach ($type in $assembly.MainModule.GetTypes()) {
        $name = $type.FullName
        if ($name -eq $legacy -or $name.StartsWith("$legacy/")) { continue }
        foreach ($field in $type.Fields) {
            if ($field.FieldType.FullName -eq $legacy) {
                [pscustomobject]@{ Type = $name; Caller = $field.Name; Kind = 'Storage'; Member = 'CoopNet' }
            }
        }
        foreach ($method in $type.Methods) {
            if ($method.ReturnType.FullName -eq $legacy -or $method.Parameters.ParameterType.FullName -contains $legacy) {
                [pscustomobject]@{ Type = $name; Caller = $method.FullName; Kind = 'Signature'; Member = 'CoopNet' }
            }
            if (!$method.HasBody) { continue }
            foreach ($instruction in $method.Body.Instructions) {
                $ref = $instruction.Operand
                if ($ref -is [Mono.Cecil.MemberReference] -and $ref.DeclaringType.FullName -eq $legacy) {
                    [pscustomobject]@{ Type = $name; Caller = $method.FullName; Kind = 'Access'; Member = $ref.Name }
                }
            }
        }
    }
}
finally { $assembly.Dispose() }

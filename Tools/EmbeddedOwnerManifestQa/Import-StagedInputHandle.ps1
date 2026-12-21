# Private PowerShell 7 preflight helper, also linked by the inert tool launcher.
if (!('SailwindCoop.Tools.EmbeddedOwnerQa.StagedInputHandle' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'StagedInputHandle.cs')
}

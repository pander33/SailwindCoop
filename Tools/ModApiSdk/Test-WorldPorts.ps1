[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ServerPath,
    [Parameter(Mandatory)][string]$Path,
    [switch]$Json,
    [switch]$RequireNoRetainedBerths
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
$server = Get-Item -LiteralPath $ServerPath
$data = Get-Item -LiteralPath $Path
if ($data.PSIsContainer -or $server.PSIsContainer) { throw 'Supply a server program and an override file, not directories.' }
if ($server.Name -ieq 'SailwindCoop.Server.dll') {
    $runner = 'dotnet'
    $prefix = @($server.FullName)
} elseif ($server.Name -ieq 'SailwindCoop.Server.exe' -or $server.Name -ceq 'SailwindCoop.Server') {
    $runner = $server.FullName
    $prefix = @()
} else { throw 'Select the trusted SailwindCoop.Server.dll, SailwindCoop.Server.exe, or SailwindCoop.Server binary from your build.' }

# Do not hand a data path to a build that has not advertised this offline subcommand.
$helpText = & $runner @prefix --help --no-pause
if ($LASTEXITCODE -ne 0 -or -not ($helpText -cmatch '--check-port-override')) {
    throw 'This server build does not advertise --check-port-override. Use a matching build; no port file was submitted.'
}
$opts = @('--check-port-override', $data.FullName)
if ($Json) { $opts += '--json' }
if ($RequireNoRetainedBerths) { $opts += '--require-no-retained-berths' }
& $runner @prefix @opts
exit $LASTEXITCODE

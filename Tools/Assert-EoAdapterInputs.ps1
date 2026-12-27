param([Parameter(Mandatory)][string]$GameDll, [Parameter(Mandatory)][string]$EconomyDll)

$ErrorActionPreference = 'Stop'
$gameHash = (Get-FileHash -LiteralPath $GameDll).Hash
$modHash = (Get-FileHash -LiteralPath $EconomyDll).Hash
$version = [Reflection.AssemblyName]::GetAssemblyName($EconomyDll).Version
$legacy = $version -eq [version]'1.2.4.0' -and $modHash -eq '77E199FBDC1F6C2C292D213BC62CF548FA330E27CBF841363D5A2649AFCBB31F'
$modern = $version -eq [version]'1.3.3.0' -and $modHash -eq '428AAF5168C69E8097678ECF25442588D716D767A96A65BCFA7BC127F1A69EC2'
if (!$legacy -and !$modern) { throw 'Expected an official Economy Overhaul 1.2.4 or 1.3.3 binary.' }
if ($gameHash -ne '87D95676A47E1F31361F7EF46D9E319F38A00DFEF46E77CA9768260D2C96CDE8' -and
    !($legacy -and $gameHash -eq '218C096056C1838AC54BD9FA1A059B8BDD83549FA5ED3D5060739BCB134C6EC4')) {
    throw 'Unsupported Sailwind and Economy Overhaul adapter pair.'
}

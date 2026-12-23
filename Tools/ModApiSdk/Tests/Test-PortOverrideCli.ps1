[CmdletBinding()]
param([string]$ServerPath)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
if (!$ServerPath) { $ServerPath = Join-Path $repo 'Server/bin/Release/net10.0/SailwindCoop.Server.dll' }
$server = (Get-Item -LiteralPath $ServerPath).FullName
$sdk = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$sample = [IO.File]::ReadAllText((Join-Path $sdk 'Samples/MapPorts/port-berths.override.json'))
$dir = [IO.Directory]::CreateTempSubdirectory('sailwind-port-author-').FullName
$file = Join-Path $dir 'input.json'
$enc = [Text.UTF8Encoding]::new($false)
$script:cases = 0

function Assert-True([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}
function Check-Json([string]$Document, [int]$Exit, [string]$Text = '', [switch]$NoRetained) {
    [IO.File]::WriteAllText($file, $Document, $enc)
    $hash = (Get-FileHash -LiteralPath $file).Hash
    $opts = @('--check-port-override', $file, '--json')
    if ($NoRetained) { $opts += '--require-no-retained-berths' }
    $output = & dotnet $server @opts
    $code = $LASTEXITCODE
    Assert-True ($code -eq $Exit) "Expected $Exit, got $code. Output: $output"
    $obj = $output | ConvertFrom-Json
    Assert-True ($obj.scope -ceq 'ports-only' -and [bool]$obj.ok -eq ($Exit -eq 0)) 'Scope/outcome missing or contradictory.'
    if ($Text) { Assert-True (($obj.errors -join ' ') -match $Text) "Missing actionable error '$Text' in '$($obj.errors)'." }
    Assert-True ((Get-FileHash -LiteralPath $file).Hash -ceq $hash) 'The checker modified the source file.'
    $script:cases++
    return $obj
}
try {
    Push-Location -LiteralPath $dir
    $fresh = Check-Json $sample 0 -NoRetained
    $p = $fresh.ports[0]
    Assert-True ($p.portIndex -eq 200 -and $p.positionXZ[0] -eq 9123.25 -and $p.positionXZ[1] -eq -8456.5 -and
        $p.authoredBerths -eq 1 -and $p.retainedSurveyedBerths -eq 0 -and $p.anchorage -ceq 'authored' -and
        $p.firstCandidate.bollard -ceq 'example pier bow' -and $fresh.warnings.Count -eq 0 -and $fresh.digest -match '^[a-f0-9]{64}$') 'Fictional port was not actually resolved.'

    $moved = '{"ports":[{"portIndex":0,"portPos":[1200,1100],"berths":[{"boatPos":[1201,-0.5,1102],"firstBollard":"replacement bow"}]}]}'
    $observed = Check-Json $moved 0
    Assert-True ($observed.ports[0].movedVanillaCenter -and $observed.ports[0].retainedSurveyedBerths -gt 0 -and
        $observed.ports[0].firstCandidate.bollard -cne 'replacement bow' -and $observed.ports[0].anchorage -ceq 'surveyed' -and
        ($observed.warnings -join ' ') -match 'remain ahead' -and ($observed.warnings -join ' ') -match 'anchorage') 'Incomplete relocation must be visible.'
    $strict = Check-Json $moved 1 'cannot replace or relocate' -NoRetained
    Assert-True ($strict.ports[0].retainedSurveyedBerths -eq $observed.ports[0].retainedSurveyedBerths) 'Strict mode must report the same actual catalog.'
    $alias = Check-Json '{"ports":[{"portIndex":201,"pos":[5,9,7],"berths":[{"pos":[5,1,7],"rot":[0,0,0,1],"bollardA":"bow"}]}]}' 0
    Assert-True ($alias.ports[0].positionXZ[1] -eq 7 -and $alias.ports[0].firstCandidate.bollard -ceq 'bow') 'Supported aliases must use the runtime decoder.'

    $null = Check-Json '{"ports":[]}' 1 'nonempty array'
    $null = Check-Json '{"ports":[{"portIndex":1},{"portIndex":1}]}' 1 'Duplicate port 1'
    $null = Check-Json '{"ports":[{"portIndex":1,"PortIndex":2}]}' 1 'Duplicate property'
    $null = Check-Json '{"ports":[{"portIndex":200}]}' 1 'portPos'
    $null = Check-Json '{"ports":[{"portIndex":"2","portPos":[1,2]}]}' 1 'portIndex'
    $null = Check-Json '{"ports":[{"portIndex":2,"portPois":[1,2]}]}' 1 'portPois'
    $null = Check-Json '{"ports":[{"portIndex":200,"portPos":["2",3]}]}' 1 'finite JSON numbers'
    $null = Check-Json '{"ports":[{"portIndex":200,"portPos":[1e99,3]}]}' 1 'finite JSON numbers'
    $null = Check-Json '{"ports":[{"portIndex":200,"portPos":[0,1],"pos":[1,1]}]}' 1 'not both'
    $null = Check-Json '{"ports":[{"portIndex":2,"berths":[{"firstBollard":"bow"}]}]}' 1 'boatPos'
    $null = Check-Json '{"ports":[{"portIndex":2,"berths":[{"boatPos":[0,1,2],"firstBollard":null}]}]}' 1 'firstBollard'
    $null = Check-Json '{"ports":[{"portIndex":2,"anchorage":{"origin":[0,1,0],"waterward":[0,1,0]}}]}' 1 'horizontal direction'
    $null = Check-Json '{"ports":[{"portIndex":2,"anchorage":{"origin":[1,2,3],"waterward":[1,0,0],"baseDist":-1}}]}' 1 'WorldServer resolves this value'
    function Anchorage-Input([string]$Grid) { return '{"ports":[{"portIndex":200,"portPos":[1,2],"anchorage":{"origin":[1,0,2],"waterward":[1,0,0],' + $Grid + '}}]}' }
    $null = Check-Json (Anchorage-Input '"columns":3,"colOffsets":[-5,5]') 1 'columns.*colOffsets'
    $null = Check-Json (Anchorage-Input '"colOffsets":[-5,5],"colSpacing":28') 1 'colSpacing.*ignored'
    $equal = Check-Json (Anchorage-Input '"columns":2,"colOffsets":[-5,5]') 0
    Assert-True ($equal.ports[0].authoredAnchorageColumns -eq 2) 'Equal explicit count must resolve to two actual offsets.'
    $limit = Check-Json (Anchorage-Input '"columns":64,"colSpacing":4') 0
    Assert-True ($limit.ports[0].authoredAnchorageColumns -eq 64) 'Regular grid at the author budget did not resolve.'
    $null = Check-Json (Anchorage-Input '"columns":65') 1 'author.*64'
    $list64 = (1..64) -join ','
    $list65 = (1..65) -join ','
    $limit = Check-Json (Anchorage-Input ('"colOffsets":[' + $list64 + ']')) 0
    Assert-True ($limit.ports[0].authoredAnchorageColumns -eq 64) 'Explicit grid at the author budget did not resolve.'
    $null = Check-Json (Anchorage-Input ('"colOffsets":[' + $list65 + ']')) 1 'author.*64'
    $null = Check-Json (Anchorage-Input '"columns":64,"colSpacing":1e38') 1 'non-finite'
    function Anchorage-At([string]$Fields) { return '{"ports":[{"portIndex":200,"portPos":[1,2],"anchorage":{' + $Fields + '}}]}' }
    $overflow = Check-Json (Anchorage-At '"origin":[2e38,0,0],"waterward":[1,0,0],"baseDist":2e38,"columns":1') 1 'row 0, column 0.*non-finite' -NoRetained
    Assert-True (($overflow.errors -join ' ') -match 'fallback.*non-finite') 'The last-resort anchorage also overflows.'
    $null = Check-Json (Anchorage-At '"origin":[0,0,0],"waterward":[0,0,1],"rowStep":2e37,"columns":1') 1 'row [1-9][0-9]?, column 0.*non-finite'
    $null = Check-Json (Anchorage-At '"origin":[2e38,0,0],"waterward":[0,0,1],"lateral":[1,0,0],"colOffsets":[0,2e38]') 1 'row 0, column 1.*non-finite'
    $null = Check-Json (Anchorage-At '"origin":[1e38,0,0],"waterward":[1,0,0],"baseDist":1e38,"rowStep":1e35,"columns":2') 0
    $null = Check-Json (Anchorage-At '"origin":[2e38,0,0],"waterward":[-1,0,0],"baseDist":2e38,"columns":1') 0
    $null = Check-Json '{' 1 'JSON|open|depth'
    [IO.File]::WriteAllText($file, $sample, $enc)
    $plain = & dotnet $server --check-port-override $file
    Assert-True ($LASTEXITCODE -eq 0 -and ($plain -join ' ') -match 'First candidate: example pier bow') 'Human-readable actual berth missing.'
    $script:cases++
    $badArgs = & dotnet $server --check-port-override $file --smoke-boot 2>&1
    Assert-True ($LASTEXITCODE -eq 2 -and ($badArgs -join ' ') -match '--check-port-override') 'Mixed online/offline grammar was not refused.'
    $script:cases++
    $result = & pwsh -NoLogo -NoProfile -File (Join-Path $sdk 'Test-WorldPorts.ps1') -ServerPath $server -Path $file -Json -RequireNoRetainedBerths
    Assert-True ($LASTEXITCODE -eq 0 -and ($result | ConvertFrom-Json).ok) 'Documented SDK wrapper failed.'
    $script:cases++
    Assert-True ([IO.Directory]::GetFileSystemEntries($dir).Count -eq 1 -and [IO.File]::Exists($file)) 'Offline command created a world, config, or other file.'
    Write-Output "Port author CLI: $script:cases cases passed."
} finally {
    Pop-Location
    if ([IO.File]::Exists($file)) { [IO.File]::Delete($file) }
    [IO.Directory]::Delete($dir, $false)
}

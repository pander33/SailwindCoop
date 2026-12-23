#Requires -Version 7.3
[CmdletBinding(DefaultParameterSetName='Live')]
param(
    [Parameter(Mandatory, ParameterSetName='Live')] [string] $RunManifest,
    [Parameter(Mandatory, ParameterSetName='Live')] [ValidateSet('A','B')] [string] $Client,
    [Parameter(ParameterSetName='Live')] [ValidateRange(1,65535)] [int] $Port,
    [Parameter(ParameterSetName='Live')]
    [ValidateSet('Verify','Snapshot','Discover','Belt','Retrieve','Drop','PourThenBelt','BeltThenPour','CancelJoin','CancelRecovery',
        'DropOwnerLink','FailSaves','AllowSaves')]
    [string] $Action = 'Verify',
    [Parameter(ParameterSetName='Live')] [uint32[]] $ItemId = @(),
    # DropOwnerLink only: keep breaking every reconnect attempt for this long.
    [Parameter(ParameterSetName='Live')] [ValidateRange(0,300)] [int] $Seconds = 0,
    [Parameter(Mandatory, ParameterSetName='Compile')] [switch] $CompileOnly,
    [Parameter(Mandatory, ParameterSetName='Compile')] [string] $GameDir,
    [Parameter(Mandatory, ParameterSetName='Compile')] [string] $PluginDll,
    [Parameter(Mandatory, ParameterSetName='Compile')] [string] $DevConsoleDll
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Isolated Windows copies from prepare-acceptance-copies.ps1 are required.' }

function Resolve-AbsolutePath([string] $Path) {
    if (![IO.Path]::IsPathFullyQualified($Path) -or $Path -notmatch '^[A-Za-z]:[\\/]') {
        throw 'A fully qualified local drive path is required.'
    }
    [IO.Path]::GetFullPath($Path)
}

function Assert-NoReparse([string] $Path) {
    while ($Path) {
        if (Test-Path -LiteralPath $Path) {
            $attrs = [IO.File]::GetAttributes($Path)
            if ($attrs -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point refused: $Path" }
        }
        $Path = [IO.Path]::GetDirectoryName($Path)
    }
}

function Literal([string] $Value) {
    # Escaping every UTF-16 code unit keeps manifest paths out of the C# grammar.
    '"' + (-join ($Value.ToCharArray() | ForEach-Object { '\u{0:x4}' -f [int]$_ })) + '"'
}

if ($CompileOnly) {
    $stub = 'C:\NotUsedForAcceptanceCompilation'
    $row = @{ Directory=$stub; PersistentDataPath=$stub; Product='Sw00000A'; Slot=0 }
    $Client = 'A'
    $ItemId = 1, 2
} else {
    $manifestPath = Resolve-AbsolutePath $RunManifest
    if ([IO.Path]::GetFileName($manifestPath) -cne 'acceptance-run.json') { throw 'Expected acceptance-run.json.' }
    Assert-NoReparse $manifestPath
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
    $runDir = [IO.Path]::GetDirectoryName($manifestPath)
    if ($manifest.commit -notmatch '^[0-9a-f]{40}$' -or
        $manifest.pluginSha256 -notmatch '^[0-9a-f]{64}$' -or
        $manifest.gameSha256 -notmatch '^[0-9a-f]{64}$') { throw 'Run manifest identity is missing or invalid.' }
    $rows = @{}
    foreach ($label in 'A','B') {
        $matches = @($manifest.clients | Where-Object { $_.Label -ceq $label })
        if ($matches.Count -ne 1) { throw "Expected exactly one copy $label." }
        $member = $matches[0]
        if ($member.Product -cnotmatch ('^Sw[0-9a-f]{5}' + $label + '$') -or
            $member.Slot -ne ([int][char]$label - [int][char]'A')) { throw "Invalid copy identity: $label." }
        $member.Directory = Resolve-AbsolutePath $member.Directory
        $member.PersistentDataPath = Resolve-AbsolutePath $member.PersistentDataPath
        $expectedDirectory = Join-Path $runDir "client$label"
        $expectedSave = Join-Path $env:USERPROFILE "AppData\LocalLow\Raw Lion Workshop\$($member.Product)"
        if ($member.Directory -ine $expectedDirectory -or $member.PersistentDataPath -ine $expectedSave) {
            throw "Copy or save location is not the generated isolated path: $label."
        }
        Assert-NoReparse $member.Directory
        Assert-NoReparse $member.PersistentDataPath
        $rows[$label] = $member
    }
    if ($rows.A.Product.Substring(0,7) -cne $rows.B.Product.Substring(0,7)) { throw 'A and B belong to different runs.' }
    $row = $rows[$Client]
    $GameDir = $row.Directory
    $PluginDll = Join-Path $GameDir 'BepInEx\plugins\SailwindCoop\SailwindCoop.dll'
    $DevConsoleDll = Join-Path $GameDir 'BepInEx\plugins\SailwindCoopDevConsole\SailwindCoopDevConsole.dll'
    $info = Join-Path $GameDir 'Sailwind_Data\app.info'
    Assert-NoReparse $info
    $unityInfo = @(Get-Content -LiteralPath $info)
    if ($unityInfo.Count -ne 2 -or $unityInfo[0] -cne 'Raw Lion Workshop' -or $unityInfo[1] -cne $row.Product) {
        throw 'Selected copy app.info does not match the run manifest.'
    }
    $gameAssembly = Join-Path $GameDir 'Sailwind_Data\Managed\Assembly-CSharp.dll'
    foreach ($p in $PluginDll, $DevConsoleDll, $gameAssembly) { Assert-NoReparse $p }
    if ((Get-FileHash -LiteralPath $PluginDll).Hash -ine $manifest.pluginSha256 -or
        (Get-FileHash -LiteralPath $gameAssembly).Hash -ine $manifest.gameSha256) {
        throw 'Copy assemblies no longer match the run manifest.'
    }
    if (!$PSBoundParameters.ContainsKey('Port')) { $Port = 7778 + [int]$row.Slot }
    $count = $ItemId.Count
    if ($count -gt 32 -or 0 -in $ItemId -or @($ItemId | Select-Object -Unique).Count -ne $count) {
        throw 'Item IDs must be positive, distinct and at most 32.'
    }
    if ($Action -in 'Verify','Discover','CancelJoin','CancelRecovery','DropOwnerLink','FailSaves','AllowSaves' -and $count -ne 0) { throw 'This command takes no item ID.' }
    if ($Seconds -ne 0 -and $Action -ne 'DropOwnerLink') { throw '-Seconds belongs to DropOwnerLink.' }
    if ($Action -in 'Belt','Retrieve','Drop' -and $count -ne 1) { throw 'This command takes one item ID.' }
    if ($Action -in 'PourThenBelt','BeltThenPour' -and $count -ne 2) { throw 'Use -ItemId bottleId,kettleId.' }
}

$managed = Join-Path $GameDir 'Sailwind_Data\Managed'
$sdk = @(& dotnet --list-sdks)[-1]
if ($sdk -notmatch '^([^ ]+) \[(.+)\]$') { throw 'Roslyn SDK not available.' }
$csc = Join-Path (Join-Path $Matches[2] $Matches[1]) 'Roslyn\bincore\csc.dll'
$refs = @((Get-ChildItem -LiteralPath $managed -File -Filter '*.dll').FullName)
$refs += Join-Path $GameDir 'BepInEx\core\BepInEx.dll'
$refs += $PluginDll, $DevConsoleDll
foreach ($p in $refs) { if (!(Test-Path -LiteralPath $p -PathType Leaf)) { throw "Missing reference: $p" } }

$template = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Snippet.cs.txt') -Raw
$source = $template.Replace('__ACCEPTANCE_PATH__', (Literal $row.PersistentDataPath)).
    Replace('__ACCEPTANCE_COPY__', (Literal $row.Directory)).
    Replace('__ACCEPTANCE_PRODUCT__', (Literal $row.Product)).
    Replace('__ACCEPTANCE_LABEL__', (Literal $Client)).
    Replace('__ACCEPTANCE_SLOT__', [string]$row.Slot).
    Replace('__ACCEPTANCE_ITEMS__', (($ItemId | ForEach-Object { '{0}u' -f $_ }) -join ', ')).
    Replace('__ACCEPTANCE_SECONDS__', [string]$Seconds).
    Replace('__ACCEPTANCE_ACTION__', (Literal $Action))
$temp = [IO.Directory]::CreateTempSubdirectory('sailwind-acceptance-').FullName
$src, $rsp, $dll = 'Snippet.cs', 'refs.rsp', ((Split-Path -Leaf $temp) + '.dll') |
    ForEach-Object { Join-Path $temp $_ }
try {
    [IO.File]::WriteAllText($src, $source)
    [IO.File]::WriteAllLines($rsp, [string[]]($refs | ForEach-Object { '-r:"' + $_ + '"' }))
    & dotnet $csc -nologo -noconfig -nostdlib+ -target:library -warnaserror+ -nowarn:CS0162,CS1701,CS1702 "-out:$dll" "@$rsp" $src
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $dll -PathType Leaf)) { throw 'Snippet compilation failed; nothing sent.' }
    if ($CompileOnly) { 'OK: guarded acceptance snippet compiled. No HTTP request sent.'; return }

    # The only live endpoint is explicitly loopback. Never follow redirects or retry a mutation.
    $request = @{ Uri="http://127.0.0.1:$Port/run"; Method='Post'; NoProxy=$true; MaximumRedirection=0
        TimeoutSec=20; Headers=@{ 'X-DevConsole' = '1' }; ContentType='application/octet-stream'; InFile=$dll }
    $result = Invoke-RestMethod @request
    if (!$result.ok) { throw $result.error }
    if ($Action -in 'Snapshot','Verify') {
        $result.value | Add-Member -NotePropertyName build -NotePropertyValue $manifest.commit
        $result.value | Add-Member -NotePropertyName pluginSha256 -NotePropertyValue $manifest.pluginSha256
    }
    ConvertTo-Json -InputObject $result.value -Depth 10
} finally {
    # Delete only the three known files in our uniquely created temporary directory.
    foreach ($p in $src, $rsp, $dll) { [IO.File]::Delete($p) }
    [IO.Directory]::Delete($temp)
}

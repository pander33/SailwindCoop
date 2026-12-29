# Run in its own PowerShell process. Compiles ONLY the original and updated pure marker codecs, not the game.
[CmdletBinding()]param()
$ErrorActionPreference='Stop'
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$path='WorldServer/Storage/DurableWorldLayout.cs'
$old=(& git -c "safe.directory=$($root.Replace('\\','/'))" -C $root show "5676f37f713043fd5c5cb75f0ec5f14c224995f7:$path") -join [Environment]::NewLine
if ($LASTEXITCODE -ne 0) {throw 'Original marker source at 5676f37f is unavailable.'}
$new=[IO.File]::ReadAllText((Join-Path $root $path))
foreach($row in @(@('GalleyOld',$old),@('GalleyNew',$new))){
    $ns=$row[0];$src=$row[1].Replace('namespace SailwindCoop.WorldServer',"namespace $ns")
    $src+="namespace $ns { public static class Gate { public static byte[] Encode(uint mask) => DurableWorldLayout.Encode((DurableWorldFeatures)mask); public static bool Accepts(byte[] bytes) { try { DurableWorldLayout.Decode(bytes); return true; } catch (System.IO.InvalidDataException) { return false; } } } }"
    Add-Type -TypeDefinition $src
}
[uint32]$vanilla=32+512
$legacy=[GalleyOld.Gate]::Encode($vanilla); $normal=[GalleyNew.Gate]::Encode($vanilla);$galley=[GalleyNew.Gate]::Encode([uint32]($vanilla -bor (1 -shl 24)))
if ([Convert]::ToBase64String($legacy) -cne [Convert]::ToBase64String($normal)) { throw 'Vanilla stamp changed' }
if (!([GalleyOld.Gate]::Accepts($normal))) { throw 'Old reader rejected vanilla stamp' }
if ([GalleyOld.Gate]::Accepts($galley)) { throw 'Old reader accepted GAL1 stamp' }
if (!([GalleyNew.Gate]::Accepts($galley))) { throw 'New reader rejected GAL1 stamp' }
$recipe=[GalleyNew.Gate]::Encode([uint32](1 -shl 29))
if ([GalleyOld.Gate]::Accepts($recipe)) { throw 'Old reader accepted VIT1 stamp' }
if (!([GalleyNew.Gate]::Accepts($recipe))) { throw 'New reader rejected VIT1 stamp' }
'Galley downgrade marker: 6 passed, 0 failed (original reader 5676f37f).'

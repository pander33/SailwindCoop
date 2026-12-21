# Fixtures exercise the local release gate without loading candidate assemblies.
param([string]$ThunderstoreDll, [string]$FullDll)
$ErrorActionPreference = 'Stop'
Add-Type -LiteralPath (Join-Path $PSScriptRoot 'ThunderstoreMetadataGuard.cs')
$root = Join-Path (Split-Path -Parent $PSScriptRoot) ('bin/thunderstore-metadata-fixtures/' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
$allowed = @"
namespace SailwindCoop.Net {
    internal sealed class SteamClientRestartRequiredException : System.InvalidOperationException {}
    internal struct SteamClientInitLease {
        private enum State { None, Starting, ReadyOwned, RestartRequired }
        internal static int Current() { return (int)State.RestartRequired; }
    }
}
"@
function Fixture([string]$Name,[string]$Source) {
    $out = Join-Path $root ($Name + '.dll')
    Add-Type -TypeDefinition $Source -OutputAssembly $out
    return $out
}
function Reject([string]$Path,[string]$Expected) {
    try { [ThunderstoreMetadataGuard]::Validate($Path) }
    catch {
        if ($_.Exception.ToString().Contains($Expected)) { Write-Host "PASS reject $Expected"; return }
        throw
    }
    throw "Accepted an invalid metadata fixture: $Path (wanted $Expected)"
}
[ThunderstoreMetadataGuard]::Validate((Fixture 'steam' $allowed))
Write-Host 'PASS allow exact Steam lifecycle metadata'
Reject (Fixture 'property' ($allowed + 'namespace SailwindCoop.Sync { public class ModSync { public bool RestartRequired => true; } }')) 'property: RestartRequired'
Reject (Fixture 'getter' ($allowed + 'namespace SailwindCoop.Sync { public class ModSync { public bool get_RestartRequired() => true; } }')) 'method: get_RestartRequired'
Reject (Fixture 'phase' ($allowed + 'namespace SailwindCoop.Sync { public class ModSync { private enum Phase { Idle, RestartRequired } } }')) 'field: RestartRequired'
Reject (Fixture 'same-spelling' ($allowed + 'namespace SailwindCoop.Net { public struct OtherSteamLease { private enum State { RestartRequired } } }')) 'field: RestartRequired'
Reject (Fixture 'same-type-name' 'namespace AnotherNamespace { public class SteamClientRestartRequiredException : System.InvalidOperationException {} }') 'type: SteamClientRestartRequiredException'
Reject (Fixture 'nonsealed-shape' 'namespace SailwindCoop.Net { internal class SteamClientRestartRequiredException : System.InvalidOperationException {} }') 'type: SteamClientRestartRequiredException'
Reject (Fixture 'public-shape' 'namespace SailwindCoop.Net { public struct SteamClientInitLease { private enum State { RestartRequired } } }') 'field: RestartRequired'
Reject (Fixture 'nonframework-base' ('#pragma warning disable 0436' + [char]10 + 'namespace System { public class InvalidOperationException {} } namespace SailwindCoop.Net { internal sealed class SteamClientRestartRequiredException : System.InvalidOperationException {} }')) 'type: SteamClientRestartRequiredException'
$validImport = Fixture 'valid-import' 'namespace Tests { public class Native { [System.Runtime.InteropServices.DllImport("fixture", EntryPoint = "LocalCall")] public static extern void Call(); } }'
[ThunderstoreMetadataGuard]::Validate($validImport)
Write-Host 'PASS allow a fully accounted ordinary native import'
Reject (Fixture 'blocked-import' ($allowed + 'namespace Tests { public class Native { [System.Runtime.InteropServices.DllImport("fixture", EntryPoint = "RestartRequired")] public static extern void Call(); } }')) 'native import: RestartRequired'
Reject (Fixture 'other-transfer-markers' 'namespace Tests { public class ModFileTransfer {} }') 'ModFile'
$literal = Fixture 'only-text' 'namespace Tests { public class Message { public static string Text() => "shared mods"; } }'
[ThunderstoreMetadataGuard]::Validate($literal)
$pwsh = (Get-Process -Id $PID).Path
& $pwsh -NoProfile -File (Join-Path $PSScriptRoot 'scan-strings.ps1') $literal
if ($LASTEXITCODE -ne 1) { throw 'The unchanged user-string scanner did not reject Full-only UI text.' }
$bad = Join-Path $root 'invalid.dll'
[IO.File]::WriteAllBytes($bad, [byte[]](0, 1, 2, 3))
Reject $bad 'BadImageFormatException'
if ($ThunderstoreDll) {
    [ThunderstoreMetadataGuard]::Validate((Resolve-Path -LiteralPath $ThunderstoreDll).ProviderPath)
    Write-Host 'PASS allow the exact supplied Thunderstore DLL'
}
if ($FullDll) {
    Reject ((Resolve-Path -LiteralPath $FullDll).ProviderPath) 'contains restricted metadata'
}

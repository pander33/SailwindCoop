# Run with Windows PowerShell 5.1 (the release serializes the Framework/Mono NRBF format).
# Works offline with the genuine Player Home/SMH assemblies and an isolated native-format slot.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$VendorDll,[Parameter(Mandatory=$true)][string]$HelperDll,
    [string]$CoopDll,
    [string]$GameDir='D:\SteamLibrary\steamapps\common\Sailwind')
$ErrorActionPreference='Stop'
if (!$CoopDll) { $CoopDll=Join-Path $PSScriptRoot '..\bin\Full\SailwindCoop.dll' }
$root=Join-Path ([IO.Path]::GetTempPath()) ('home-slot-'+[guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
$ok=0
function Check($condition,[string]$name) { if(!$condition){throw $name}; $script:ok++; Write-Output "PASS $name" }
function Refuses([scriptblock]$body) { try { & $body | Out-Null; return $false } catch { return $true } }
function Bytes($obj) { $s=[IO.MemoryStream]::new(); try { [Runtime.Serialization.Formatters.Binary.BinaryFormatter]::new().Serialize($s,$obj); return ,$s.ToArray() } finally { $s.Dispose() } }
try {
    $dirs=@((Join-Path $GameDir 'Sailwind_Data\Managed'),(Join-Path $GameDir 'BepInEx\core'),(Split-Path (Resolve-Path $HelperDll)),(Split-Path (Resolve-Path $CoopDll)))
    $resolver=[ResolveEventHandler]{param($sender,$eventArgs) $n=[Reflection.AssemblyName]::new($eventArgs.Name).Name; foreach($d in $dirs){$p=Join-Path $d ($n+'.dll'); if([IO.File]::Exists($p)){return [Reflection.Assembly]::LoadFrom($p)}};return $null}
    [AppDomain]::CurrentDomain.add_AssemblyResolve($resolver)
    $v=[Reflection.Assembly]::LoadFrom((Resolve-Path $VendorDll)); $h=[Reflection.Assembly]::LoadFrom((Resolve-Path $HelperDll)); $c=[Reflection.Assembly]::LoadFrom((Resolve-Path $CoopDll))
    $game=[Reflection.Assembly]::LoadFrom((Join-Path $dirs[0] 'Assembly-CSharp.dll'))
    Check ($v.ManifestModule.ModuleVersionId.ToString() -eq '4ea982b5-8594-4b5e-a149-fba21656207a' -and
        $h.ManifestModule.ModuleVersionId.ToString() -eq '1fd023b6-d1da-4670-b634-7a64f69e7f91') 'qualified vendor 1.0.0 and helper 2.1.1 release assemblies'
    $pinType=$c.GetType('SailwindCoop.Sync.PlayerHomeSoloPin',$true)
    $flags=[Reflection.BindingFlags]'Static,Instance,Public,NonPublic'
    $capture=$pinType.GetMethod('CaptureNative',$flags); $verify=$pinType.GetMethod('RequirePublishedItems',$flags)
    $readLease=$pinType.GetMethod('OpenWitness',$flags)
    $slot=Join-Path $root 'slot3.save'; $moddir=Join-Path $root 'slot3';[IO.Directory]::CreateDirectory($moddir)|Out-Null
    $mod=Join-Path $moddir 'com.yourname.playerhome.save'
    $native=[Runtime.Serialization.FormatterServices]::GetUninitializedObject($game.GetType('SaveContainer',$true))
    $row=[Runtime.Serialization.FormatterServices]::GetUninitializedObject($game.GetType('SavePrefabData',$true));$row.instanceId=7133;$row.prefabIndex=89;$row.itemAmount=3;$row.itemHealth=.625;$row.isSold=$true;$row.inventorySlot=-1;$row.itemParentObject=-1
    $field=$native.GetType().GetField('savedPrefabs');$list=[Activator]::CreateInstance($field.FieldType);$list.Add($row);$field.SetValue($native,$list)
    [IO.File]::WriteAllBytes($slot,(Bytes $native))
    $data=[Activator]::CreateInstance($v.GetType('PlayerHome.SaveData',$true));$data.ownedIds.Add('tavern@32220_-5702')
    $store=[Activator]::CreateInstance($v.GetType('PlayerHome.Warehouse',$true));$store.homeId=$data.ownedIds[0]
    $stored=[Activator]::CreateInstance($v.GetType('PlayerHome.StoredItem',$true));$stored.prefab='crate';$stored.blob=[Convert]::ToBase64String((Bytes $row));$store.items.Add($stored);$data.warehouses.Add($store)
    $expected=Bytes $data;[IO.File]::WriteAllBytes($mod,$expected)
    # Only the test deserializes this fixture that it just authored with the real vendor type.
    $saved=[IO.MemoryStream]::new($expected,$false);try{$data=[Runtime.Serialization.Formatters.Binary.BinaryFormatter]::new().Deserialize($saved)}finally{$saved.Dispose()}
    $pin=$capture.Invoke($null,@($slot.PSObject.BaseObject,3,$data.PSObject.BaseObject,$v.PSObject.BaseObject,$native.PSObject.BaseObject)); Check ($null -ne $pin) 'genuine vendor title and nested native warehouse item captured'
    $verify.Invoke($pin,@($native.PSObject.BaseObject))|Out-Null; Check $true 'unchanged canonical serializable item retained'
    $row.itemAmount=2; Check (Refuses {$verify.Invoke($pin,@($native.PSObject.BaseObject))}) 'changed item cannot silently resurrect stale warehouse contents'
    Check (Refuses {$capture.Invoke($null,@($slot.PSObject.BaseObject,3,$data.PSObject.BaseObject,$v.PSObject.BaseObject,$native.PSObject.BaseObject))}) 'native slot and stale item in external file do not silently import'
    $row.itemAmount=3; $list.Add($row); Check (Refuses {$capture.Invoke($null,@($slot.PSObject.BaseObject,3,$data.PSObject.BaseObject,$v.PSObject.BaseObject,$native.PSObject.BaseObject))}) 'duplicate native item id refused'
    $list.RemoveAt(1);$list.Clear()
    Check (Refuses {$capture.Invoke($null,@($slot.PSObject.BaseObject,3,$data.PSObject.BaseObject,$v.PSObject.BaseObject,$native.PSObject.BaseObject))}) 'warehouse-only item is not silently discarded or resurrected'
    $list.Add($row)
    Check (Refuses {$capture.Invoke($null,@($slot.PSObject.BaseObject,2,$data.PSObject.BaseObject,$v.PSObject.BaseObject,$native.PSObject.BaseObject))}) 'selection cannot pick another slot'
    $lease=$readLease.Invoke($pin,@($slot.PSObject.BaseObject));try { Check (Refuses {[IO.File]::WriteAllBytes($mod,[byte[]]@(1,2,3))}) 'held sidecar cannot change during publication' } finally {$lease.Dispose()}
    [IO.File]::WriteAllBytes($mod,[byte[]]@(1,2,3));Check (Refuses {$readLease.Invoke($pin,@($slot.PSObject.BaseObject))}) 'sidecar replaced between import and publication detected'
    [IO.File]::WriteAllBytes($mod,$expected)
    Check ([Convert]::ToBase64String([IO.File]::ReadAllBytes($mod)) -ceq [Convert]::ToBase64String($expected)) 'original vendor file preserved byte-for-byte'
    Write-Output "PlayerHomeSlotBridge: $ok passed, 0 failed"
} finally {
    if($resolver){[AppDomain]::CurrentDomain.remove_AssemblyResolve($resolver)}
    $abs=[IO.Path]::GetFullPath($root); $temp=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')+'\'
    if($abs.StartsWith($temp,[StringComparison]::OrdinalIgnoreCase) -and (Split-Path -Leaf $abs) -match '^home-slot-[0-9a-f]{32}$'){Remove-Item -LiteralPath $abs -Force -Recurse}
}

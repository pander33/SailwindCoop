#Requires -Version 7.0
# .NET Framework refuses Unity internal calls when compiling NetTransform.SampleAt, even
# on an endpoint branch that does not invoke them. PowerShell Core can execute this branch.
# Does not start Unity or load a save; avoids interpolation requiring native Quaternion.Slerp.
[CmdletBinding()]
param(
    [string]$GameDir = 'D:\SteamLibrary\steamapps\common\Sailwind',
    [string]$Dll = (Join-Path $PSScriptRoot '..\bin\Full\SailwindCoop.dll')
)
$ErrorActionPreference = 'Stop'
foreach ($name in 'UnityEngine.CoreModule.dll','UnityEngine.dll','Assembly-CSharp.dll') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path "$GameDir\Sailwind_Data\Managed" $name))
}
foreach ($name in 'BepInEx.dll','0Harmony.dll') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path "$GameDir\BepInEx\core" $name))
}
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Dll))
$type = $assembly.GetType('SailwindCoop.Sync.VesselPoseStream', $true)
$hidden = [Reflection.BindingFlags]'Instance,NonPublic'
$zero = [UnityEngine.Vector3]::new(0,0,0)
$rot = [UnityEngine.Quaternion]::new(0,0,0,1)
$passed = 0
foreach ($pair in @(@(4,1),@(1,4),@(1,1),@(4,4))) {
    $stream = [Activator]::CreateInstance($type,$true)
    $pose = $type.GetField('_pose',$hidden).GetValue($stream)
    $pose.ToWorldPos = $null # no floating origin in an offline process
    $pose.ToWorldRot = $null
    foreach ($index in 0,1) {
        $rate = [float]$pair[$index]
        $push = [object[]]@([long](1000+50*$index),$zero,$rot,[UnityEngine.Vector3]::new(2*$rate,0,0),$rate)
        $type.GetMethod('Push',$hidden).Invoke($stream,$push)
    }
    foreach ($index in 0,1) {
        $buf = [object[]]@([double](1000+50*$index),$zero,$rot,$zero,$zero,[float]0)
        if (!$type.GetMethod('SampleAt',$hidden).Invoke($stream,$buf)) {throw 'Expected buffered vessel pose'}
        if ($buf[3].x -ne 2*$pair[$index] -or $buf[4].x -ne 2 -or $buf[5] -ne $pair[$index]) {
            throw "Wrong units at tick $($buf[0]): wire=$($buf[3].x), physical=$($buf[4].x), rate=$($buf[5])"
        }
        $passed++
        "rate=$($pair[0])-> $($pair[1]) tick=$($buf[0]) wire=$($buf[3].x) physical=$($buf[4].x)"
    }
}
"Combined vessel handoff samples: $passed passed, 0 failed"

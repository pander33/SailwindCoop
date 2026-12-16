# Exercise production pool coverage and native fallback without launching Unity.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = Get-Content -Raw (Join-Path $root 'Sync/Compat/EconomyOverhaulCompat.TraderVisuals.cs')
function Extract($signature) {
    $from = $source.IndexOf($signature,[StringComparison]::Ordinal)
    if ($from -lt 0) { throw "Missing production method: $signature" }
    $brace = $source.IndexOf('{',$from)
    $n = 1; $end = $brace + 1
    while ($n -gt 0 -and $end -lt $source.Length) {
        if ($source[$end] -eq '{') { ++$n }
        if ($source[$end] -eq '}') { --$n }
        ++$end
    }
    $source.Substring($from,$end-$from)
}
$head = @"
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
public class GameObject { }
public class EoTraderVisualMsg {
    public string[] Rigs;
    public Entry[] Actors {
        get { var a=new Entry[Rigs.Length]; for (int i=0;i<a.Length;i++) a[i]=new Entry { Rig=Rigs[i] }; return a; }
    }
    public struct Entry { public string Rig; }
    public static bool RegularId(int id)=>id>=0 && id<100000;
}
public static class Time { public static float time=4,unscaledTime=5; }
public static class EoTraderPoolProbe {
    public class Hull { public GameObject Go=new GameObject(); public bool Shown; public object Boat; }
    public class Visual { public Hull Copy; }
    public class Puppet { public Hull Copy; }
    public static class Native {
        public static float nextScan=10;
        public static readonly Dictionary<string,List<Hull>> pool=new Dictionary<string,List<Hull>>();
        public static readonly Dictionary<int,Visual> shown=new Dictionary<int,Visual>();
        public static object Template(string key)=>pool.ContainsKey(key)?new object():null;
    }
    public static class TraderView {
        public static FieldInfo Pool=typeof(Native).GetField("pool"), Shown=typeof(Native).GetField("shown"),
            Copy=typeof(Visual).GetField("Copy"), Go=typeof(Hull).GetField("Go"),
            CopyShown=typeof(Hull).GetField("Shown"), CopyBoat=typeof(Hull).GetField("Boat"),
            NextScan=typeof(Native).GetField("nextScan");
        public static readonly MethodInfo Template=typeof(Native).GetMethod("Template");
        public static readonly Dictionary<string,int> Need=new Dictionary<string,int>();
        public static readonly HashSet<object> Reclaim=new HashSet<object>();
        public static readonly Dictionary<int,Puppet> Puppets=new Dictionary<int,Puppet>();
        public static bool Mirroring;
        public static float RetryAt;
    }
    private static void StopMirroring() { TraderView.Mirroring=false; TraderView.Puppets.Clear(); }
    private static void Check(bool yes,string s) { if(!yes) throw new Exception(s); }

    public static void Run() {
        var localOffice=new Hull { Shown=true,Boat=new object() };
        var localNpc = new Hull { Shown=true,Boat=new object() };
        Native.pool["native"] = new List<Hull> { localOffice,localNpc,new Hull { Go=null } };
        Native.shown[100000] = new Visual { Copy=localOffice };
        Native.shown[0] = new Visual { Copy=localNpc };
        Check(CanRenderTraderView(new EoTraderVisualMsg { Rigs=new[]{"native"} }),
            "local regular copy is reclaimable");
        Check(!CanRenderTraderView(new EoTraderVisualMsg { Rigs=new[]{"native","native"} }),
            "do not replace local NPCs with a partial remote view: office and destroyed copies cannot satisfy it");
        Native.pool["native"].Add(new Hull());
        Check(CanRenderTraderView(new EoTraderVisualMsg { Rigs=new[]{"native","native"} }),
            "native free slot and regular reclaim satisfy demand");
        Check(!CanRenderTraderView(new EoTraderVisualMsg { Rigs=new[]{"missing"} }),
            "unknown template is not a fallback or substituted hull");
        TraderView.Mirroring=true;
        TraderView.Puppets[0] = new Puppet { Copy=localNpc };
        FallbackToNativeTraders();
        Check(!TraderView.Mirroring && TraderView.Puppets.Count==0 &&
            float.IsNegativeInfinity(Native.nextScan) && TraderView.RetryAt==6,"retry native immediately and back off remirroring");
    }
"@
$body = $head + (Extract 'private static bool CanRenderTraderView(') + (Extract 'private static void FallbackToNativeTraders(') + "}"
Add-Type -TypeDefinition $body
[EoTraderPoolProbe]::Run()
Write-Output 'PASS EO trader pool can satisfy a complete projection or leave native NPCs in control'

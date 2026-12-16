param([string]$GameDir)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$locator = Get-Content -Raw (Join-Path $root 'Sync/Boats/NpcBoatLocator.cs')
$stub = @"
namespace UnityEngine {
    public static class Time { public static int frameCount; }
}
namespace SailwindCoop.Runtime {
    public sealed class CoopLog { public struct Repeat {} }
}
namespace SailwindCoop {
    public static class Plugin {
        public class TestLog {
            public void ReportError(string where,string detail,ref Runtime.CoopLog.Repeat report) {
                throw new Exception(where+": "+detail);
            }
        }
        public static TestLog Logger=new TestLog();
    }
}
public sealed class NPCBoatController {
    public string Name;
    public NPCBoatController(string name) { Name=name; }
}
public sealed class SaveLoadManager {
    public static SaveLoadManager instance;
    private NPCBoatController[] npcBoats;
    public void Ready(params NPCBoatController[] slots) { npcBoats=slots; }
}
public static class VanillaNpcIdentityProbe {
    private static void Check(bool yes,string s) { if(!yes) throw new Exception(s); }

    public static void Run() {
        var a=new NPCBoatController("inactive Save ID 1");
        var b=new NPCBoatController("visible Save ID 2");
        var manager=new SaveLoadManager();
        UnityEngine.Time.frameCount=1;
        Check(!SailwindCoop.Sync.NpcBoatLocator.TryNetworkBoats(out _),"no identity without the scene");
        SaveLoadManager.instance=manager;
        Check(!SailwindCoop.Sync.NpcBoatLocator.TryNetworkBoats(out _) &&
            SailwindCoop.Sync.NpcBoatLocator.FindByIndex(0)==null,
            "a loading native list does not invent an active-hierarchy identity");
        manager.Ready(null,a,b);
        Check(!SailwindCoop.Sync.NpcBoatLocator.TryNetworkBoats(out _),"native lookup is scoped to the current frame");
        UnityEngine.Time.frameCount++;
        Check(SailwindCoop.Sync.NpcBoatLocator.TryNetworkBoats(out var ids) &&
            ids.Length==3 && SailwindCoop.Sync.NpcBoatLocator.FindByIndex(0)==null &&
            SailwindCoop.Sync.NpcBoatLocator.FindByIndex(1)==a &&
            !SailwindCoop.Sync.NpcBoatLocator.OwnsSlot(ids,0,b),
            "retry uses real indexed slots (unavailable/deactivated slots are not compacted)");
        var diagnostic=SailwindCoop.Sync.NpcBoatLocator.FindBoats();
        diagnostic.Reverse();
        Check(SailwindCoop.Sync.NpcBoatLocator.FindByIndex(1)==a,"diagnostics cannot reorder the native ID registry");
        manager.Ready(null,b,a);
        UnityEngine.Time.frameCount++;
        Check(SailwindCoop.Sync.NpcBoatLocator.TryNetworkBoats(out ids) &&
            !SailwindCoop.Sync.NpcBoatLocator.OwnsSlot(ids,1,a) &&
            SailwindCoop.Sync.NpcBoatLocator.OwnsSlot(ids,1,b),
            "cached controllers from a replaced roster cannot drive a stale slot");
        SaveLoadManager.instance=new SaveLoadManager();
        Check(!SailwindCoop.Sync.NpcBoatLocator.TryNetworkBoats(out _) &&
            SailwindCoop.Sync.NpcBoatLocator.FindByIndex(1)==null,
            "a replacement manager invalidates the cache immediately even in the same frame");
        SaveLoadManager.instance.Ready();
        UnityEngine.Time.frameCount++;
        Check(SailwindCoop.Sync.NpcBoatLocator.TryNetworkBoats(out ids) && ids.Length==0,
            "an initialized empty catalogue is distinct from absence");
    }
}
"@
$parts = $locator.IndexOf('namespace SailwindCoop.Sync')
Add-Type -TypeDefinition ($locator.Substring(0,$parts)+$stub+$locator.Substring($parts))
[VanillaNpcIdentityProbe]::Run()
Write-Output 'PASS native NPC IDs, no hierarchy fallback, initialization retry and stale binding invalidation'

if ($GameDir) {
    $base = (Resolve-Path -LiteralPath $GameDir).ProviderPath
    Add-Type -Path (Join-Path $base 'BepInEx/core/Mono.Cecil.dll')
    $assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $base 'Sailwind_Data/Managed/Assembly-CSharp.dll'))
    try {
        $manager = $assembly.MainModule.Types | Where-Object Name -CEQ 'SaveLoadManager'
        $field = $manager.Fields | Where-Object Name -CEQ 'npcBoats'
        if ($field.FieldType.FullName -cne 'NPCBoatController[]' -or $field.IsStatic) {
            throw 'The supplied game assembly does not expose a compatible native NPC slot list.'
        }
        Write-Output 'PASS installed game metadata has SaveLoadManager.npcBoats as a native instance array'
    }
    finally { $assembly.Dispose() }
}

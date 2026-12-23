# Exercise the production condition adapter against a minimal EO-shaped in-memory fixture.
# No game, third-party assembly, install, save, network transport or Harmony runtime required.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$adapter = Get-Content -Raw (Join-Path $root 'Sync/Compat/EconomyOverhaulCompat.Condition.cs')
$wire = Get-Content -Raw (Join-Path $root 'Net/Messages/EoCargoCondition.cs')
$fixture = @"
[assembly: AssemblyVersion("1.2.4.0")]
namespace UnityEngine { public class Component { } }
namespace HarmonyLib {
    public class Harmony { }
    public static class AccessTools {
        public static MethodInfo Method(Type t,string name,Type[] args) => t.GetMethod(name,args);
    }
}
namespace SailwindCoop.Net {
    [Flags] public enum ModFeatures : ulong { EconomyOverhaul=1, EconomyCargoCondition124=1UL<<37 }
    public class CoopNet {
        public bool Leader, Host, Negotiated;
        public static bool IsP2PHost(CoopNet net)=>net.Host;
    }
}
namespace SailwindCoop.Runtime {
    public class CoopBehaviour {
        public static readonly CoopBehaviour Instance=new CoopBehaviour();
        public readonly CoopNet Net=new CoopNet();
        public readonly DedicatedState Dedicated=new DedicatedState();
    }
    public class DedicatedState {
        public bool SupportsVerifiedCargoCondition;
    }
}
public class SaveablePrefab { public int instanceId=8, prefabIndex=21; }
public class Good {}
public class ShipItem {
    public bool sold=true;
    public Good CargoGood=new Good();
    public T GetComponent<T>() where T:class=>CargoGood as T;
    public EconomyOverhaul.CargoCondition Native=new EconomyOverhaul.CargoCondition();
    public Component GetComponent(Type t)=>Native;
    public float health=5;
}
namespace EconomyOverhaul {
    public class CargoState {
        public int id=8, prefab=21, exposure, principal=120;
        public float health=100, impact;
        public bool opened, fragile, loan=true;
    }
    public class CargoCondition : Component {
        public CargoState state=new CargoState();
        public ShipItem item;
        public SaveablePrefab save=new SaveablePrefab();
        public bool Wetting {get;set;}
        public bool Drying {get;set;}
        public float coveredFraction;
        public int ClockResets, Refreshes;
        public void RefreshHint() {}
        public void RefreshAppearance() { Refreshes++; }
        public void ResetConditionClock() { ClockResets++; }
        public static CargoState Track(ShipItem i) => World.Cargo[8]=i.Native.state;
    }
    public static class World {
        public static bool Ready=true, Loading;
        public static Dictionary<int,CargoState> Cargo=new Dictionary<int,CargoState>();
    }
}
namespace SailwindCoop.ModApi {
    internal static class ModSyncOwnership { internal static bool AdapterMayRun(string guid)=>true; }
}
namespace SailwindCoop.Sync {
    public class ItemSync {
        public static ItemSync Instance=new ItemSync();
        public bool IsRemoteSimulationItem(ShipItem item)=>true;
    }
    public static class SessionGateway {
        public static bool IsDedicatedActive;
        public static bool IsBubbleMember()=>!IsBubbleLeader();
        public static bool IsBubbleLeader()=>Runtime.CoopBehaviour.Instance.Net.Leader;
        public static bool HasRemoteModFeature(ModFeatures f)=>Runtime.CoopBehaviour.Instance.Net.Negotiated;
    }
    internal static partial class EconomyOverhaulCompat {
        private const string Guid="eo";
        private static readonly Assembly _assembly=typeof(EconomyOverhaulCompat).Assembly;
        private static Type T(string name)=>_assembly.GetType("EconomyOverhaul."+name);
        private static FieldInfo Field(string type,string name)=>T(type).GetField(name,
            BindingFlags.Static|BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public);
        private static void Fault(string name,Exception e)=>throw new Exception(name,e);
        private static bool Patch(Harmony h,string type,string method,string prefix)=>true;
        private static void Check(bool ok,string detail) { if(!ok) throw new Exception(detail); }

        internal static void Verify() {
            int ok=0,total=0;
            ApplyPhysical(new Harmony(),ref ok,ref total);
            Check(CargoConditionReady && ok==2,"metadata binding");
            var net=CoopBehaviour.Instance.Net;
            var item=new ShipItem();
            var c=item.Native;
            var row=new EoCargoCondition(61,14,30,0.8f);
            var fields=row.Append(null);
            ReceiveCondition(8,21,fields,item);
            Check(c.state.health==100 && BeforeConditionTick(c,item,c.save) && BeforeConditionHit(),"legacy session modified");
            net.Negotiated=true;
            SessionGateway.IsDedicatedActive=true;
            ReceiveCondition(8,21,fields,item);
            Check(c.state.health==100 && BeforeConditionTick(c,item,c.save) && BeforeConditionHit(),
                "personal capability misread as world-wide admission in a mixed dedicated world");
            CoopBehaviour.Instance.Dedicated.SupportsVerifiedCargoCondition=true;
            EconomyOverhaul.World.Loading=true;
            ReceiveCondition(8,21,fields,item);
            Check(c.state.health==100 && !BeforeConditionTick(c,item,c.save) && !BeforeConditionHit(),"loading/authority gate");
            EconomyOverhaul.World.Loading=false;
            Check(!BeforeConditionTick(c,item,c.save) && c.state.health==61 && c.state.impact==14 &&
                c.state.fragile && c.state.opened && c.state.exposure==2 && c.Wetting && c.coveredFraction==0.8f &&
                item.health==5 && c.state.principal==120 && c.state.loan && c.Refreshes==1,"projection or finance isolation");
            Check(CaptureCondition(item,8,21,null).Length==0,"follower published");
            net.Leader=true;
            Check(BeforeConditionTick(c,item,c.save) && BeforeConditionHit() && c.ClockResets==2,"promotion clock");
            Check(row.Matches(CaptureCondition(item,8,21,null)),"dedicated leader baseline");
            EconomyOverhaul.World.Cargo.Clear();
            ClearConditions();
            Check(row.Matches(CaptureCondition(item,8,21,null)) && EconomyOverhaul.World.Cargo.ContainsKey(8),
                "server checkout did not acquire a sample through EO's native tracking");
            SessionGateway.IsDedicatedActive=false;
            net.Negotiated=false;
            Check(CaptureCondition(item,8,21,fields).Length==0 && BeforeConditionTick(c,item,c.save) && BeforeConditionHit(),
                "a world outside a server session published or skipped its own cargo condition");
            ClearConditions();
        }
    }
}
public static class CargoProjectionProbe {
    public static void Run() => SailwindCoop.Sync.EconomyOverhaulCompat.Verify();
}
"@
$source = $adapter.Substring(0,$adapter.IndexOf('namespace SailwindCoop.Sync')) +
    $fixture + [Environment]::NewLine + $wire.Substring($wire.IndexOf('namespace SailwindCoop.Net')) +
    $adapter.Substring($adapter.IndexOf('namespace SailwindCoop.Sync'))
Add-Type -TypeDefinition $source
[CargoProjectionProbe]::Run()
Write-Output 'PASS EO condition projection, legacy, deferred load, isolated finance, leader handoff and Classic host (stub only)'

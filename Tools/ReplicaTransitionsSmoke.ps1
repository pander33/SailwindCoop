[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$replica = Get-Content (Join-Path $root 'Sync/Items/ItemSync.ReplicaContainers.cs') -Raw
$anchor = (Get-Content (Join-Path $root 'Sync/Boats/AnchorStateGate.cs') -Raw) -replace '(?m)^using System;\r?\n', ''
$stubs = @'
using System;
namespace UnityEngine {}
namespace SailwindCoop.Sync {
    public sealed partial class ItemSync {
        private class NativeBody { public bool detectCollisions=true, Kinematic; }
        private class NativeProxy {
            public bool attached,inStove,disableCol,enabled,ProxyCollider=true;
            private readonly NativeBody _body = new NativeBody();
            public NativeBody GetBody() => _body;
            public void ToggleCollider(bool active) { ProxyCollider=active; }
        }
        private class NativeItem {
            public float Scale=1, BeltScale=7;
            public bool Renderer, RootCollider=true, InStove;
            public int Crate, Cargo=-1;
            public NativeProxy Proxy = new NativeProxy();
            public NativeProxy GetItemRigidbody() => Proxy;
        }
        private class PoseMock { public int Clears; public void Clear(){Clears++;} }
        private class ItemEntry {
            public NativeItem Item = new NativeItem();
            public bool NativeContainerReplica, PendingDrop=true,PendingDropHandover=true,ClientFloatingOnCrest=true,
                PuppetSettled=true,PuppetApplied=true;
            public float DropBlendRemaining=9;
            public object RemotePose=new object(), FreePlayback=new object();
            public PoseMock Net=new PoseMock();
            public int HandClears;
            public void ClearHeldPose(){HandClears++;}
        }
        private sealed class Registry { public void Remove(NativeItem item){} }
        private Registry _solidCargo=new Registry();
        private static Registry _puppetAwaitingStart=new Registry();
        private void InvalidateLooseCache(){}
        private static void RestoreHiddenVisualsOnly(NativeItem item, bool restoreScale) {
            item.Renderer=true;
            if(restoreScale)item.Scale=item.BeltScale;
        }
        private static void SetRootCollider(NativeItem item,bool state){item.RootCollider=state;}
        private static void SetKinematic(NativeBody body,bool state){body.Kinematic=state;}
        private static bool InStove(ItemEntry e)=>e.Item.InStove;
        private static int CrateIdOf(ItemEntry e)=>e.Item.Crate;
        private static int CargoPortOf(NativeItem item)=>item.Cargo;
        private static void Check(bool state,string message) {
            if(!state)throw new Exception(message);
            Console.WriteLine("PASS "+message);
        }
        public static void CheckReplicaTransitions(){
            var sync=new ItemSync();
            var cart=new ItemEntry();
            cart.Item.Scale=0; cart.Item.Cargo=1;
            Check(sync.ApplyNativeContainerReplica(cart,0,1,true) && cart.Item.Scale==0 &&
                cart.Item.Renderer && !cart.Item.RootCollider && !cart.Item.Proxy.ProxyCollider &&
                cart.Item.Proxy.enabled && cart.Item.Proxy.GetBody().Kinematic && !cart.Item.Proxy.disableCol,
                "cart keeps native zero scale/driver and no collider without leaking crate flags");
            Check(cart.Net.Clears==1 && cart.HandClears==1 && cart.RemotePose==null && cart.FreePlayback==null &&
                !cart.PendingDrop && !cart.PendingDropHandover && cart.DropBlendRemaining==0 &&
                !cart.ClientFloatingOnCrest && !cart.PuppetSettled && !cart.PuppetApplied &&
                sync.PreserveNativeContainerPose(cart) && cart.Net.Clears==1,
                "old held and loose samples cannot move a stored replica");
            var crate=new ItemEntry();
            crate.Item.Scale=.33f; crate.Item.Crate=4;
            Check(sync.PreserveNativeContainerPose(crate) && crate.Item.Scale==.33f &&
                !crate.Item.RootCollider && crate.Item.Proxy.disableCol && crate.Item.Proxy.inStove && crate.Item.Proxy.attached,
                "crate keeps native inventory scale and flags instead of remote belt scale");
            crate.Item.Crate=0;
            Check(!sync.PreserveNativeContainerPose(crate),"released crate contents are no longer shielded from remote pose");
            var fuel=new ItemEntry();fuel.Item.InStove=true;
            Check(sync.PreserveNativeContainerPose(fuel) && fuel.Item.Scale==1 && fuel.Net.Clears==0,
                "stove fuel keeps its separate native path");
            var gate=new AnchorStateGate(); gate.Begin(7);
            Check(AnchorStateGate.MayChangeHolder(9,0) && AnchorStateGate.MayChangeHolder(9,9) &&
                !AnchorStateGate.MayChangeHolder(2,9) && gate.IsPickupDenied(2,7,2,9) &&
                !gate.IsPickupDenied(2,7,2,2) && !gate.IsPickupDenied(9,7,2,9) &&
                gate.Receive(11,2,7,2) && !gate.IsPickupDenied(2,7,2,9),
                "only losing pending hand is retracted; winner and unsolicited snapshots stay protected");
        }
    }
}
'@
$replica = $replica -replace '(?m)^using UnityEngine;\r?\n', ''
Add-Type -TypeDefinition ($stubs + $replica + $anchor) -IgnoreWarnings
[SailwindCoop.Sync.ItemSync]::CheckReplicaTransitions()

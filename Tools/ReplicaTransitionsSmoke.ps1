[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$replica = Get-Content (Join-Path $root 'Sync/Items/ItemSync.ReplicaContainers.cs') -Raw
$items = Get-Content (Join-Path $root 'Sync/Items/ItemSync.cs') -Raw
$reset = [regex]::Match($items, '(?ms)^        private static void ResetItemPose\(ItemEntry e\).*?^        }')
if (!$reset.Success) { throw 'Cannot find production ItemSync.ResetItemPose' }
$anchor = (Get-Content (Join-Path $root 'Sync/Boats/AnchorStateGate.cs') -Raw) -replace '(?m)^using System;\r?\n', ''
$stubs = @'
using System;
using System.Collections.Generic;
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
        private struct Vector3 { public static Vector3 zero => default; }
        private class ShipItem {
            public float Scale=1, BeltScale=7;
            public bool Renderer, RootCollider=true, InStove;
            public int Crate, Cargo=-1;
            public NativeProxy Proxy = new NativeProxy();
            public NativeProxy itemRigidbodyC => Proxy;
            public NativeProxy GetItemRigidbody() => Proxy;
        }
        private class PoseMock { public int Clears; public void Clear(){Clears++;} }
        private class ItemEntry {
            public int InstanceId;
            public ShipItem Item = new ShipItem();
            public bool NativeContainerReplica, PendingDrop=true,PendingDropHandover=true,ClientFloatingOnCrest=true,
                PuppetSettled=true,PuppetApplied=true;
            public float DropBlendRemaining=9;
            public bool ClientFloatChecked=true;
            public int ClientFloatProbeTries=2;
            public float ClientFloatLastStepTime=1f;
            public object RemotePose=new object(), FreePlayback=new object();
            public PoseMock Net=new PoseMock();
            public int HandClears;
            public void ClearHeldPose(){HandClears++;}
        }
        private sealed class Registry { public void Remove(ShipItem item){} }
        private sealed class PendingMemberships : Dictionary<int,ItemEntry> {
            public bool TryGet(int id,out ItemEntry entry)=>TryGetValue(id,out entry);
        }
        private readonly PendingMemberships _pendingBootstrapMemberships=new PendingMemberships();
        private readonly Dictionary<ShipItem,ItemEntry> _byItem=new Dictionary<ShipItem,ItemEntry>();
        private readonly Dictionary<ShipItem,bool> _hiddenVisuals=new Dictionary<ShipItem,bool>();
        private void SetRemoteInventoryVisual(ShipItem item,bool hidden) {
            item.Renderer=!hidden; item.Proxy.disableCol=hidden;
        }
        private void SetPuppet(ShipItem item,bool active){item.Proxy.enabled=!active;}
        private void MoveProxyToItem(ShipItem item,bool kinematic,Vector3 velocity){item.Proxy.GetBody().Kinematic=kinematic;}
        private Registry _solidCargo=new Registry();
        private static Registry _puppetAwaitingStart=new Registry();
        private void InvalidateLooseCache(){}
        private static void RestoreHiddenVisualsOnly(ShipItem item, bool restoreScale) {
            item.Renderer=true;
            if(restoreScale)item.Scale=item.BeltScale;
        }
        private static void SetRootCollider(ShipItem item,bool state){item.RootCollider=state;}
        private static void SetKinematic(NativeBody body,bool state){body.Kinematic=state;}
        private static bool InStove(ItemEntry e)=>e.Item.InStove;
        private static int CrateIdOf(ItemEntry e)=>e.Item.Crate;
        private static int CargoPortOf(ShipItem item)=>item.Cargo;
        private static void Check(bool state,string message) {
            if(!state)throw new Exception(message);
            Console.WriteLine("PASS "+message);
        }
        public static void CheckReplicaTransitions(){
            var sync=new ItemSync();
            var pending=new ItemEntry{InstanceId=42};
            pending.Item.Renderer=true;
            sync._byItem.Add(pending.Item,pending);
            sync._pendingBootstrapMemberships.Add(pending.InstanceId,pending);
            Check(sync.PreserveStoredItemOnPromotion(pending) && !pending.Item.Renderer &&
                !pending.Item.Proxy.disableCol && !pending.Item.Proxy.enabled && pending.Item.Proxy.GetBody().Kinematic &&
                !pending.PendingDrop && pending.HandClears==1 && pending.FreePlayback==null &&
                pending.DropBlendRemaining==0 && !pending.ClientFloatChecked,
                "pending membership stays hidden and frozen on promotion without a stale crate flag");
            sync._pendingBootstrapMemberships.Clear();
            Check(!sync.PreserveStoredItemOnPromotion(pending),"an ordinary loose item is eligible for promotion");
            sync._hiddenVisuals.Add(pending.Item,true);
            pending.FreePlayback=new object(); pending.DropBlendRemaining=1;
            Check(sync.PreserveStoredItemOnPromotion(pending) && pending.FreePlayback==null &&
                pending.DropBlendRemaining==0,"a hidden placeholder stays frozen after queue saturation");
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
$pose = "namespace SailwindCoop.Sync { public sealed partial class ItemSync { $($reset.Value) } }"
Add-Type -TypeDefinition ($stubs + $replica + $pose + $anchor) -IgnoreWarnings
[SailwindCoop.Sync.ItemSync]::CheckReplicaTransitions()

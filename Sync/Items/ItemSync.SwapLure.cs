using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // Invoked only for an expected ID from the private server receipt and that ID's
        // subsequent reliable authoritative spawn. Never call vendor Instantiate/Destroy.
        internal bool TryApplySwapLureGrant(SpawnObjectMsg msg)
        {
            if(SwapLureGrantFence.WaitForNativeReady(SessionGateway.IsDedicatedPlaying,_baselineReady,CoordSpace.Ready))return false;
            if(msg==null||msg.InstanceId<=0||
                msg.HolderNetId!=SessionGateway.LocalNetId()||!SwapLureWire.IsLure(msg.PrefabIndex)||!msg.Sold||
                msg.Revision==0)return true;
            if(IsStaleSwapLureGrant(msg))return true; // terminal: retire wait, never retry a newer custody cut
            var pointer=HostPointer();
            if(pointer==null)return false;
            int id=msg.InstanceId; uint holder=msg.HolderNetId;
            ShipItem item=null; ItemEntry entry=null; bool newlyBound=false;
            if(_byInstanceId.TryGetValue(id,out entry)) item=entry?.Item;
            if(item!=null&&pointer.GetHeldItem()==item)return true;
            if(pointer.GetHeldItem()!=null)return false; // never replace a different item on a late acknowledgement
            // Validate native class before creating a single object for the server identity.
            var directory=PrefabsDirectory.instance?.directory;
            if(directory==null||msg.PrefabIndex<0||msg.PrefabIndex>=directory.Length||
                directory[msg.PrefabIndex]?.GetComponent<ShipItemFishingHook>()==null)return false;
            var ledger=Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if(ledger==null)return false;
            if(!ledger.TryAcceptSnapshot((uint)id,msg.Revision,msg.BoatIndex,(uint)System.Math.Max(0,msg.CrateId),isBaseline:true,explicitRestore:false))return true;
            using(InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                if(item==null)
                {
                    item=SpawnClientItem(id,msg.PrefabIndex,msg.Frame,msg.BoatIndex,msg.Pos,msg.Rot,msg.Amount,msg.Health,true,false);
                    if(item==null)return false;
                    RecordHostSharedId(id);entry=BindClientSpawn(item,id,msg.PrefabIndex,confirmedGrant:true);
                    newlyBound=true;
                    if(entry==null||entry.Item!=item){_hostIds.Remove(id);_destroyingItems.Add(item);UnityEngine.Object.Destroy(item.gameObject);return false;}
                }
                if(entry.PrefabIndex!=msg.PrefabIndex||item.GetComponent<ShipItemFishingHook>()==null)return false;
                if(IsStaleSwapLureGrant(msg, justCreated:newlyBound))return true;

                entry.Revision=msg.Revision;
                SetHolder(entry,holder);
                if(pointer.GetHeldItem()!=null&&pointer.GetHeldItem()!=item){EnterRemoteHeldVisual(item,"waiting confirmed lure grant");return false;}
                RestoreHiddenVisualsOnly(item);RestoreInteractableLayer(item);SetPuppet(item,false);
                pointer.PickUpItem(item);
                if(pointer.GetHeldItem()!=item)return false;
                _localHeld[item]=holder;
                return true;
            }
        }
        private bool IsStaleSwapLureGrant(SpawnObjectMsg msg, bool justCreated = false)
        {
            int id=msg.InstanceId; uint self=msg.HolderNetId, rev=msg.Revision;
            if(SwapLureGrantFence.Retire(rev,GetTrackedRevision(id),_tombstones.Contains(id)||_localClaimed.Contains(id),false,0,self,false))return true;
            var ledger=Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if(ledger!=null&&ledger.TryGet((uint)id,out var row)&&SwapLureGrantFence.Retire(rev,row.Revision,row.IsTombstone,false,0,self,row.ParentItemId!=0||row.BoatIndex!=0))return true;
            if(!justCreated&&_byInstanceId.TryGetValue(id,out var entry)&&entry!=null&&
                SwapLureGrantFence.Retire(rev,entry.Revision,false,true,entry.HolderNetId,self,entry.InventorySlot>=0))return true;
            if(_pendingStates.TryGetValue(id,out var pending)&&SwapLureGrantFence.Retire(rev,pending.Revision,false,true,pending.HolderNetId,self,pending.InventorySlot>=0||pending.CrateId!=0||pending.CargoPort>=0))return true;
            if(_pendingSpawns.TryGetValue(id,out var spawn)&&SwapLureGrantFence.Retire(rev,spawn.Revision,false,true,spawn.HolderNetId,self,spawn.InventorySlot>=0||spawn.CrateId!=0||spawn.CargoPort>=0))return true;
            return false;
        }
    }
}

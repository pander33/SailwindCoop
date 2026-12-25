using System;
using SailwindCoop.Net;
using SailwindCoop.ModApi;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    public static partial class CoopModApiBridgeEntry
    {
        // The Ready grant is scoped to the current published world and assignment.
        public static bool TryGetHeraldMirrorRoute(out ulong worldEpoch,out uint bubbleId,out uint bubbleEpoch)
        {
            worldEpoch=0; bubbleId=bubbleEpoch=0;
            try
            {
                var coop=CoopBehaviour.Instance;
                if(coop==null) return false; // Unity fake-null, not a CLR null-conditional
                var client=coop.Dedicated; var a=coop.Authority;
                if (client==null || !client.HasPublishedWorldSession || !client.SupportsWorldContentScrollPresentation ||
                    !SessionGateway.IsGameplayConnected() || !GameState.playing || GameState.currentlyLoading ||
                    a?.HasBubbleAssignment!=true || client.WorldEpoch==0 || a.ActiveBubbleId==0 || a.ActiveBubbleEpoch==0) return false;
                worldEpoch=client.WorldEpoch; bubbleId=a.ActiveBubbleId; bubbleEpoch=a.ActiveBubbleEpoch; return true;
            }
            catch { worldEpoch=0; bubbleId=bubbleEpoch=0; return false; }
        }

        // Optional read-only custody witness: zero only means an accepted free
        // scroll, never a private belt/container or a not-yet-settled pickup/drop.
        public static bool TryGetHeraldMirrorCustody(Component item,out uint holderNetId)
        {
            holderNetId=0;
            try
            {
                return item!=null && ItemSync.Instance!=null &&
                    ItemSync.Instance.TryGetHeraldMirrorCustody(item as ShipItem ?? item.GetComponent<ShipItem>(),out holderNetId);
            }
            catch { holderNetId=0; return false; }
        }

        // Optional capability seam. No native object or caller-provided item ID
        // crosses the wire without a matching registered, accepted replica.
        public static bool TryGetHeraldMirrorItem(Component item, out uint itemId, out int prefab, out uint revision)
        {
            itemId=revision=0; prefab=0;
            try
            {
                return item != null && ItemSync.Instance != null &&
                    ItemSync.Instance.TryGetHeraldMirrorItem(item as ShipItem ?? item.GetComponent<ShipItem>(), out itemId,out prefab,out revision);
            }
            catch { itemId=revision=0; prefab=0; return false; }
        }
    }
}

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        internal bool TryGetHeraldMirrorCustody(ShipItem item,out uint holderNetId)
        {
            holderNetId=0;
            if(!TryGetHeraldMirrorItem(item,out _,out _,out _) || !_byItem.TryGetValue(item,out var entry) ||
                entry.PendingDrop || DeckAuthorityHeld(entry) || entry.InventorySlot>=0 || entry.NativeContainerReplica ||
                CrateIdOf(entry)!=0 || CargoPortOf(item)>=0 || InStove(entry) || IsHanging(item) || InPersonalInventory(item)) return false;
            if(entry.HolderNetId==0) return PublicScrollIsFreeNative(entry);
            holderNetId=entry.HolderNetId; return true;
        }

        internal bool TryGetHeraldMirrorItem(ShipItem item,out uint itemId,out int prefab,out uint revision)
        {
            itemId=revision=0; prefab=0;
            var coop=CoopBehaviour.Instance;
            if(coop==null) return false;
            var client=coop.Dedicated;
            if (client==null || !client.SupportsWorldContentScrollPresentation || !SessionGateway.IsGameplayConnected() ||
                item==null || !(item is ShipItemScroll) || !_byItem.TryGetValue(item,out var entry) ||
                !IsCurrentItemEntry(entry) || entry.InstanceId<=0 ||
                !ModApiRuntime.CanProjectHeraldGroundScroll(entry.PrefabIndex,item) ||
                !client.ItemLedger.TryGet((uint)entry.InstanceId,out var row) || row.IsTombstone || row.Revision==0 ||
                PublicScrollRetired(entry.InstanceId)) return false;
            // Ordinary ItemState advances the tracked entry before the separate
            // durable ledger; ground proofs may also carry a newer accepted revision.
            uint current=PublicScrollCurrentRevision(entry.InstanceId);
            if(current==0) return false;
            itemId=(uint)entry.InstanceId; prefab=entry.PrefabIndex; revision=current; return true;
        }
    }
}
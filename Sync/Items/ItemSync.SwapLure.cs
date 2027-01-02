using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private bool HasPendingDynamic(ShipItem item)
        {
            if (item == null || _pendingDynamic.Count == 0) return false;
            for (int i = 0; i < _pendingDynamic.Count; i++)
            {
                var p = _pendingDynamic[i];
                if (p != null && p.Item == item) return true;
            }
            return false;
        }

        internal bool TryPrepareSwapLureInputs(ShipItemFishingRod rod, PickupableItem input,
            out uint rodId, out uint rodRevision, out uint sourceId, out uint sourceRevision)
        {
            rodId = rodRevision = sourceId = sourceRevision = 0u;
            var source = input as ShipItem;
            if (rod == null || source == null ||
                !_byItem.TryGetValue(rod, out var rodEntry) || !_byItem.TryGetValue(source, out var sourceEntry) ||
                !IsCurrentItemEntry(rodEntry) || !IsCurrentItemEntry(sourceEntry))
                return false;
            if (rodEntry.InstanceId <= 0 || sourceEntry.InstanceId <= 0 ||
                !SwapLureWire.ValidId((uint)rodEntry.InstanceId) || !SwapLureWire.ValidId((uint)sourceEntry.InstanceId) ||
                rodEntry.PrefabIndex != SwapLureWire.RodPrefab || !SwapLureWire.IsLure(sourceEntry.PrefabIndex) ||
                _tombstones.Contains(rodEntry.InstanceId) || _tombstones.Contains(sourceEntry.InstanceId) ||
                _localClaimed.Contains(rodEntry.InstanceId) || _localClaimed.Contains(sourceEntry.InstanceId) ||
                _blockedDeckSpawns.ContainsKey(rodEntry.InstanceId) || _blockedDeckSpawns.ContainsKey(sourceEntry.InstanceId) ||
                HasPendingDynamic(rod))
                return false;

            uint myNetId = SessionGateway.LocalNetId();
            bool isLeader = IsHostSession;
            bool isMember = IsClientSession;
            bool rodInBelt = InPersonalInventory(rod) || rodEntry.InventorySlot >= 0 || IsBeltProjectionPending(rodEntry.InstanceId);
            bool sourceInBelt = InPersonalInventory(source) || sourceEntry.InventorySlot >= 0 || IsBeltProjectionPending(sourceEntry.InstanceId);
            bool rodInContainer = rodEntry.NativeContainerReplica || CrateIdOf(rodEntry) != 0 || CargoPortOf(rod) >= 0 || InStove(rodEntry);
            bool sourceInContainer = sourceEntry.NativeContainerReplica || CrateIdOf(sourceEntry) != 0 || CargoPortOf(source) >= 0 || InStove(sourceEntry);

            if (!BetterFishingLureContract.CanSubmitSwapLure(
                isBubbleLeader: isLeader,
                isBubbleMember: isMember,
                rodId: (uint)rodEntry.InstanceId,
                sourceId: (uint)sourceEntry.InstanceId,
                rodSold: rod.sold,
                rodNailed: rod.nailed,
                rodHeld: rod.held != null || LocalHand(rod) || rodEntry.HolderNetId != 0u,
                rodInBelt: rodInBelt,
                rodInContainer: rodInContainer,
                rodPendingDrop: rodEntry.PendingDrop,
                sourceSold: source.sold,
                sourceLocallyHeld: source == LocalHeldItem && LocalHand(source),
                sourceInBelt: sourceInBelt,
                sourceInContainer: sourceInContainer,
                deckAuthorityHeld: DeckAuthorityHeld(rodEntry) || DeckAuthorityHeld(sourceEntry),
                rodHostTracked: _hostIds.Contains(rodEntry.InstanceId),
                sourceHostTracked: _hostIds.Contains(sourceEntry.InstanceId),
                rodGatePending: rodEntry.Gate.Pending,
                sourceGatePending: sourceEntry.Gate.Pending,
                sourceConfirmedLocalHand: sourceEntry.ConfirmedLocalHand,
                sourceHolderNetId: sourceEntry.HolderNetId,
                localNetId: myNetId))
                return false;

            if (isLeader)
            {
                if ((!rodEntry.HasHostSentSpawn && !KnownServerItem(rodEntry.InstanceId)) ||
                    (!sourceEntry.HasHostSentSpawn && !KnownServerItem(sourceEntry.InstanceId)))
                    return false;
                // Leader pickups and rod scalar deltas (e.g., DetachHook -> health=0) stream via 15 Hz poses.
                // Flush ReliableOrdered states on Interactive ahead of SwapLureV1 so WorldServer sees
                // PlayerHand + settled rod health/revision.
                ushort rodBoat = rod.currentActualBoat != null ? BoatLocator.IndexOf(rod.currentActualBoat) : BoatLocator.NoBoat;
                if (rodBoat != BoatLocator.NoBoat && DeckAuthorityHeld(rodBoat)) return false;

                var rodState = BuildStateInto(rodEntry, _clock.ServerTick, new ItemStateMsg(), allowReuse: false,
                    includePose: true, authorRevision: false);
                ushort rodStateBoat = rodState.Frame == CoordFrame.Boat ? rodState.BoatIndex : BoatLocator.NoBoat;
                if (rodState.HolderNetId != 0u || rodState.InventorySlot >= 0 ||
                    rodState.CrateId != 0 || rodState.CargoPort >= 0 ||
                    DeckAuthorityHeld(rodStateBoat) || BlockHandoverItemMessage(rodState))
                    return false;
                if (rodState.Revision > rodEntry.Revision) rodEntry.Revision = rodState.Revision;
                if (!IsBeltProjectionPending(rodEntry.InstanceId) && !DeckAuthorityHeld(rodEntry) &&
                    !ItemSemanticState.Settled(rodEntry.LastSemantic, rodState, LampFull(rodEntry)))
                {
                    if (++rodEntry.Revision == 0) ++rodEntry.Revision;
                    rodEntry.LastSemantic = rodState;
                    rodState.Revision = rodEntry.Revision;
                    rodEntry.InstrumentEpoch.Observe(rodState.Revision, rodState.Requester, rodState.RequestId);
                    RecordHostSentPose(rodEntry, rodState, clearDeferredFar: true);
                    SessionGateway.Send(rodState, DeliveryMethod.ReliableOrdered);
                }

                var held = BuildStateInto(sourceEntry, _clock.ServerTick, new ItemStateMsg(), allowReuse: false,
                    includePose: true, authorRevision: false);
                ushort heldBoat = held.Frame == CoordFrame.Boat ? held.BoatIndex : BoatLocator.NoBoat;
                if (held.HolderNetId != myNetId || held.InventorySlot >= 0 ||
                    held.CrateId != 0 || held.CargoPort >= 0 ||
                    DeckAuthorityHeld(heldBoat) || BlockHandoverItemMessage(held))
                    return false;
                if (held.Revision > sourceEntry.Revision) sourceEntry.Revision = held.Revision;
                if (!IsBeltProjectionPending(sourceEntry.InstanceId) && !DeckAuthorityHeld(sourceEntry) &&
                    !ItemSemanticState.Settled(sourceEntry.LastSemantic, held, LampFull(sourceEntry)))
                {
                    if (++sourceEntry.Revision == 0) ++sourceEntry.Revision;
                    sourceEntry.LastSemantic = held;
                }
                held.Revision = sourceEntry.Revision;
                sourceEntry.InstrumentEpoch.Observe(held.Revision, held.Requester, held.RequestId);
                RecordHostSentPose(sourceEntry, held, clearDeferredFar: true);
                SessionGateway.Send(held, DeliveryMethod.ReliableOrdered);
            }

            uint rRev = GetTrackedRevision(rodEntry.InstanceId);
            uint sRev = GetTrackedRevision(sourceEntry.InstanceId);
            if (rRev == 0u || sRev == 0u) return false;
            rodId = (uint)rodEntry.InstanceId;
            rodRevision = rRev;
            sourceId = (uint)sourceEntry.InstanceId;
            sourceRevision = sRev;
            return true;
        }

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
